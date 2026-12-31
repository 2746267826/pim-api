using System.Globalization;
using System.Text.RegularExpressions;
using Pim.Core.Modules;

namespace Pim.Api.Search;

internal static partial class SearchIndexQueryEngine
{
    private const double TitlePriority = 10_000;

    internal static IReadOnlyList<SearchResult> Search(
        IReadOnlyList<SearchIndexDocument> documents,
        IReadOnlyList<string> terms,
        SearchMatchMode matchMode,
        IReadOnlySet<string>? noteFields)
    {
        var hits = documents
            .Select(document => MatchDocument(document, terms, matchMode, noteFields))
            .Where(hit => hit is not null)
            .Select(hit => hit!)
            .ToArray();

        var results = new List<SearchResult>();
        foreach (var group in hits.GroupBy(hit => (hit.Document.Domain, hit.Document.ObjectId)))
        {
            var matchedDocuments = group.ToArray();
            if (string.Equals(group.Key.Domain, "note", StringComparison.Ordinal))
                results.Add(BuildNoteResult(matchedDocuments));
            else
                results.AddRange(matchedDocuments.Select(BuildSingleResult));
        }
        return results;
    }

    internal static IReadOnlyList<SearchResult> Sort(
        IReadOnlyList<SearchResult> items, SearchSort sort)
    {
        IOrderedEnumerable<SearchResult> ordered = sort switch
        {
            SearchSort.RecentEdited => items
                .OrderByDescending(item => item.UpdatedAt)
                .ThenByDescending(item => item.CreatedAt ?? DateTimeOffset.MinValue),
            SearchSort.RecentCreated => items
                .OrderByDescending(item => item.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(item => item.UpdatedAt ?? DateTimeOffset.MinValue),
            _ => items
                .OrderByDescending(item => item.Score)
                .ThenByDescending(item => item.UpdatedAt)
                .ThenByDescending(item => item.CreatedAt ?? DateTimeOffset.MinValue)
        };

        return ordered
            .ThenBy(item => item.Domain, StringComparer.Ordinal)
            .ThenBy(item => item.Type, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ThenBy(item => item.EventOccurrence?.RecurrenceId ?? string.Empty, StringComparer.Ordinal)
            .Select(item => item with { SortKey = BuildSortKey(item, sort) })
            .ToArray();
    }

    private static SearchDocumentHit? MatchDocument(
        SearchIndexDocument document,
        IReadOnlyList<string> terms,
        SearchMatchMode matchMode,
        IReadOnlySet<string>? noteFields)
    {
        if (string.Equals(document.Domain, "note", StringComparison.Ordinal) &&
            noteFields is { Count: 0 })
            return null;

        var matchedTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedFields = new List<MatchedIndexField>();
        double score = 0;
        var titleMatched = false;
        foreach (var field in document.Fields)
        {
            if (string.Equals(document.Domain, "note", StringComparison.Ordinal) &&
                !IsSelectedNoteField(field.Name, noteFields))
                continue;

            var fieldTerms = terms
                .Where(term => field.Text.Contains(term, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (fieldTerms.Length == 0) continue;

            foreach (var term in fieldTerms)
            {
                matchedTerms.Add(term);
                if (string.Equals(field.Name, "title", StringComparison.Ordinal))
                {
                    titleMatched = true;
                    score += TitleScore(field.Text, term);
                }
                else
                {
                    score += field.Score;
                }
            }
            matchedFields.Add(new MatchedIndexField(field, fieldTerms));
        }

        var matches = matchMode == SearchMatchMode.All
            ? terms.All(matchedTerms.Contains)
            : matchedTerms.Count > 0;
        if (!matches) return null;
        if (titleMatched) score += TitlePriority;
        return new SearchDocumentHit(document, score, matchedFields);
    }

    private static SearchResult BuildSingleResult(SearchDocumentHit hit)
    {
        var locations = BuildLocations(hit.Fields);
        var matchedFields = locations.Select(location => location.Field)
            .Distinct(StringComparer.Ordinal).ToArray();
        return new SearchResult(
            hit.Document.ModuleName,
            hit.Document.Type,
            hit.Document.ObjectId,
            hit.Document.Title,
            Snippet(hit.Fields),
            hit.Document.Url,
            hit.Document.Domain,
            hit.Score,
            matchedFields,
            locations,
            hit.Document.EventOccurrence,
            "server",
            hit.Document.UpdatedAt,
            hit.Document.CreatedAt,
            HasConflict: hit.Document.HasConflict);
    }

    private static SearchResult BuildNoteResult(IReadOnlyList<SearchDocumentHit> hits)
    {
        var current = hits.FirstOrDefault(hit => hit.Document.IsCurrent);
        var best = hits
            .OrderByDescending(hit => hit.Score)
            .ThenByDescending(hit => hit.Document.IsCurrent)
            .ThenBy(hit => hit.Document.DocumentId, StringComparer.Ordinal)
            .First();
        var display = current ?? best;

        var currentPositions = current?.Fields
            .GroupBy(item => PositionKey(item.Field), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.SelectMany(item => item.Terms)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                StringComparer.Ordinal) ?? new Dictionary<string, HashSet<string>>(
                    StringComparer.Ordinal);
        var visibleFields = hits
            .OrderByDescending(hit => hit.Document.IsCurrent)
            .SelectMany(hit => hit.Fields.Select(field => new VisibleField(
                hit.Document,
                field,
                !hit.Document.IsCurrent &&
                currentPositions.TryGetValue(PositionKey(field.Field), out var currentTerms) &&
                field.Terms.Any(currentTerms.Contains))))
            .Where(item => !item.Excluded)
            .ToArray();
        var locations = BuildLocations(visibleFields.Select(item => item.Field).ToArray());
        var score = visibleFields
            .GroupBy(item => item.Document.DocumentId, StringComparer.Ordinal)
            .Sum(document => document.Sum(item => item.Field.Terms.Sum(term =>
                    item.Field.Field.Name == "title"
                        ? TitleScore(item.Field.Field.Text, term)
                        : item.Field.Field.Score)) +
                (document.Any(item => item.Field.Field.Name == "title") ? TitlePriority : 0));

        return new SearchResult(
            display.Document.ModuleName,
            display.Document.Type,
            display.Document.ObjectId,
            current?.Document.Title ?? best.Document.Title,
            Snippet(best.Fields),
            display.Document.Url,
            display.Document.Domain,
            score,
            locations.Select(location => location.Field).Distinct(StringComparer.Ordinal).ToArray(),
            locations,
            SourceState: display.Document.IsCurrent ? "server" : "pending_confirmation",
            UpdatedAt: display.Document.UpdatedAt,
            CreatedAt: display.Document.CreatedAt,
            HasConflict: hits.Any(hit => hit.Document.HasConflict),
            IsPinned: display.Document.IsPinned,
            IsFavorite: display.Document.IsFavorite,
            FolderPath: display.Document.FolderPath);
    }

    private static IReadOnlyList<SearchFieldLocation> BuildLocations(
        IReadOnlyList<MatchedIndexField> fields)
    {
        var locations = new List<SearchFieldLocation>();
        var seenLocations = new HashSet<(
            string Field, string Label, Guid? VersionId, int? Index, string? SourceId,
            Guid? TaskId, int? SegmentIndex, Guid? EvidenceId)>();
        foreach (var matched in fields)
        {
            var field = matched.Field;
            var isTranscriptSegment = field.Name == "transcript";
            var identity = (field.Name, field.Label, field.VersionId,
                isTranscriptSegment ? field.Index : null,
                isTranscriptSegment ? field.SourceId : null,
                isTranscriptSegment ? field.TaskId : null,
                isTranscriptSegment ? field.SegmentIndex : null,
                isTranscriptSegment ? field.EvidenceId : null);
            if (!seenLocations.Add(identity)) continue;
            locations.Add(new SearchFieldLocation(
                field.Name,
                field.Label,
                field.Index,
                field.SourceId,
                Excerpt(field.Text, matched.Terms),
                field.VersionId,
                field.TaskId,
                field.SegmentIndex,
                field.EvidenceId,
                field.Pending));
        }
        return locations;
    }

    private static string Snippet(IReadOnlyList<MatchedIndexField> fields, int maxLength = 180)
    {
        var field = fields.FirstOrDefault(item => item.Field.Name != "title") ??
                    fields.FirstOrDefault();
        if (field is null) return string.Empty;
        var plain = StripMarkdown(field.Field.Text);
        if (plain.Length == 0) return string.Empty;
        var first = field.Terms
            .Select(term => plain.IndexOf(term, StringComparison.OrdinalIgnoreCase))
            .Where(index => index >= 0)
            .DefaultIfEmpty(0)
            .Min();
        var start = Math.Max(0, first - maxLength / 4);
        var end = Math.Min(plain.Length, start + maxLength);
        if (end - start < maxLength && start > 0) start = Math.Max(0, end - maxLength);
        var value = plain[start..end].Trim();
        return (start > 0 ? "…" : string.Empty) + value + (end < plain.Length ? "…" : string.Empty);
    }

    private static string Excerpt(string text, IReadOnlyList<string> terms, int maxLength = 60)
    {
        var plain = WhitespacePattern().Replace(text, " ").Trim();
        if (plain.Length == 0) return string.Empty;
        var first = terms
            .Select(term => plain.IndexOf(term, StringComparison.OrdinalIgnoreCase))
            .Where(index => index >= 0)
            .DefaultIfEmpty(0)
            .Min();
        var start = Math.Max(0, first - maxLength / 3);
        var end = Math.Min(plain.Length, start + maxLength);
        if (end - start < maxLength && start > 0) start = Math.Max(0, end - maxLength);
        var value = plain[start..end].Trim();
        return (start > 0 ? "…" : string.Empty) + value + (end < plain.Length ? "…" : string.Empty);
    }

    private static bool IsSelectedNoteField(string field, IReadOnlySet<string>? selected)
    {
        if (selected is null) return true;
        if (field is "image" or "handwriting") return selected.Contains("body");
        if (field == "record") return selected.Contains("summary");
        if (field == "analysis") return selected.Contains("overview");
        return selected.Contains(field);
    }

    private static double TitleScore(string title, string term)
    {
        if (string.Equals(title.Trim(), term, StringComparison.OrdinalIgnoreCase)) return 120;
        if (title.StartsWith(term, StringComparison.OrdinalIgnoreCase)) return 90;
        return 70;
    }

    private static string PositionKey(SearchIndexField field) => string.Join('|',
        field.Name, field.Label, field.Index?.ToString(CultureInfo.InvariantCulture) ?? "",
        field.SourceId ?? "",
        field.Name == "transcript" ? field.VersionId?.ToString("D") ?? "" : "",
        field.Name == "transcript" ? field.TaskId?.ToString("D") ?? "" : "",
        field.Name == "transcript" ? field.SegmentIndex?.ToString(CultureInfo.InvariantCulture) ?? "" : "",
        field.Name == "transcript" ? field.EvidenceId?.ToString("D") ?? "" : "");

    private static string BuildSortKey(SearchResult item, SearchSort sort)
    {
        var primary = sort switch
        {
            SearchSort.RecentEdited => string.Join('|',
                OptionTime(item.UpdatedAt), OptionTime(item.CreatedAt)),
            SearchSort.RecentCreated => string.Join('|',
                OptionTime(item.CreatedAt), OptionTime(item.UpdatedAt)),
            _ => string.Join('|',
                item.Score.ToString("R", CultureInfo.InvariantCulture),
                OptionTime(item.UpdatedAt),
                OptionTime(item.CreatedAt))
        };
        return string.Join('|', primary, item.Domain, item.Type, item.Id,
            item.EventOccurrence?.RecurrenceId ?? string.Empty);
    }

    private static string OptionTime(DateTimeOffset? value) =>
        value is { } stamp ? stamp.ToString("O", CultureInfo.InvariantCulture) : "none";

    private static string StripMarkdown(string value)
    {
        var withoutImages = ImagePattern().Replace(value, " ");
        var withoutLinks = LinkPattern().Replace(withoutImages, "$1");
        var withoutMarkup = MarkupPattern().Replace(withoutLinks, " ");
        return WhitespacePattern().Replace(withoutMarkup, " ").Trim();
    }

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex ImagePattern();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"[#*_>\x60~]+", RegexOptions.CultureInvariant)]
    private static partial Regex MarkupPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();

    private sealed record MatchedIndexField(SearchIndexField Field, IReadOnlyList<string> Terms);

    private sealed record SearchDocumentHit(
        SearchIndexDocument Document, double Score, IReadOnlyList<MatchedIndexField> Fields);

    private sealed record VisibleField(
        SearchIndexDocument Document, MatchedIndexField Field, bool Excluded);
}
