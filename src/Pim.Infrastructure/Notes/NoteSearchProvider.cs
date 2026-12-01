using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Modules;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Notes;

public sealed class NoteSearchProvider(
    PimDbContext db,
    ICurrentUserService currentUser,
    NoteMaterialUploadStore materials,
    NoteDerivedStore derived,
    NoteAsrTaskStore asrTasks,
    ILogger<NoteSearchProvider> logger) : ISearchProvider
{
    private static readonly Regex ImagePattern = new(@"!\[[^\]]*\]\([^)]*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LinkPattern = new(@"\[([^\]]*)\]\([^)]*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex MarkupPattern = new(@"[#*_>`~]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WhitespacePattern = new(@"\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string Domain => "note";

    public async Task<SearchProviderResponse> SearchAsync(SearchProviderQuery query, CancellationToken ct)
    {
        var owner = currentUser.UserId;
        if (owner is null || query.Terms.Count == 0)
            return new SearchProviderResponse(Domain, 0, Array.Empty<SearchResult>());

        var sources = await materials.ListSearchSourcesAsync(owner.Value, ct);
        var snapshots = await derived.ListSearchSnapshotsAsync(owner.Value, ct);
        var transcripts = await LoadTranscriptsAsync(owner.Value, sources, ct);
        var matches = new List<SearchResult>();

        foreach (var source in sources)
        {
            var allFields = ReadFields(source)
                .Select(field => field.VersionId is null &&
                        field.Name is "title" or "body" or "summary" or "overview" or "tags"
                    ? field with { VersionId = source.VersionId }
                    : field)
                .ToList();
            var fields = allFields
                .Where(field => IsSelectedField(field.Name, query.NoteFields))
                .ToList();
            if (snapshots.TryGetValue(source.NoteId, out var snapshot))
            {
                AddSelectedField(fields, query.NoteFields,
                    "record", "完整记录", snapshot.CompleteRecord, 48);
                AddSelectedField(fields, query.NoteFields,
                    "analysis", "独立分析", snapshot.IndependentAnalysis, 45);
            }
            if (IsSelectedField("transcript", query.NoteFields) &&
                transcripts.TryGetValue((source.NoteId, source.VersionId), out var noteTranscripts))
            {
                foreach (var transcript in noteTranscripts)
                    AddField(fields, "transcript", "转写", transcript.Text, 42,
                        transcript.Index, transcript.VersionId, transcript.TaskId,
                        transcript.SegmentIndex, transcript.EvidenceId);
            }

            var match = Match(fields, query);
            if (!match.Matches) continue;

            // The title is the note's display title even when `noteFields` excludes title
            // from matching. Reading it after filtering would throw for body/transcript-only
            // scopes and would also hide the note's real title in those results.
            var title = allFields.First(field => field.Name == "title").Text;
            // e139: the note's edit time is the trusted content save clock only. Accept time,
            // derived snapshot time and package roots must never stand in for it; when unknown
            // the field stays null so clients can show "编辑时间未知" and sort by creation time.
            var updatedAt = source.ContentSavedAtMillis is { } millis
                ? DateTimeOffset.FromUnixTimeMilliseconds(millis)
                : (DateTimeOffset?)null;
            var createdAt = ReadCreatedAt(source.InputJson) ?? source.CreatedAt;
            matches.Add(new SearchResult(
                "notes",
                "note",
                source.NoteId.ToString("D"),
                title,
                Snippet(fields, query.Terms),
                $"/native-notes?note={source.NoteId:D}",
                Domain: Domain,
                Score: match.Score,
                MatchedFields: match.MatchedFields,
                FieldLocations: match.FieldLocations,
                SourceState: "server",
                UpdatedAt: updatedAt,
                CreatedAt: createdAt,
                SortKey: $"{Domain}|{source.NoteId:D}"));
        }

        return new SearchProviderResponse(Domain, matches.Count, matches);
    }

    private static bool IsSelectedField(string field, IReadOnlySet<string>? selected)
    {
        if (selected is null) return true;
        // Recognized photo and handwriting text belong to the original-note class.
        return field is "photo" or "ink"
            ? selected.Contains("body")
            : selected.Contains(field);
    }

    private async Task<Dictionary<(Guid NoteId, Guid VersionId), List<TranscriptField>>>
        LoadTranscriptsAsync(
        Guid owner, IReadOnlyList<NativeNoteSearchSource> sources, CancellationToken ct)
    {
        var result = new Dictionary<(Guid NoteId, Guid VersionId), List<TranscriptField>>();
        var noteIds = sources.Select(source => source.NoteId).ToHashSet();
        if (noteIds.Count == 0) return result;
        var tasks = new List<NoteAsrState>();
        foreach (var (_, taskId) in asrTasks.Enumerate(owner))
        {
            try
            {
                var state = await asrTasks.ReadAsync(owner, taskId, ct);
                if (noteIds.Contains(state.NoteId)) tasks.Add(state);
            }
            catch (Exception error) when (error is IOException or JsonException
                or InvalidDataException or InvalidOperationException
                or Pim.Core.Exceptions.DomainException)
            {
                logger.LogWarning(error,
                    "Skipping an unreadable native-note ASR checkpoint during search");
            }
        }
        if (tasks.Count == 0) return result;

        var attemptIds = tasks.Where(task => task.AttemptId is not null)
            .Select(task => task.AttemptId!.Value).Distinct().ToArray();
        var attempts = attemptIds.Length == 0
            ? new Dictionary<Guid, NoteAsrAttemptEntity>()
            : await db.NoteAsrAttempts.AsNoTracking()
                .Where(row => row.OwnerId == owner && attemptIds.Contains(row.Id))
                .ToDictionaryAsync(row => row.Id, ct);
        var legacyLogs = new Dictionary<Guid, (Guid NoteId, Guid TaskId, Guid VersionId, int SegmentIndex)>();

        foreach (var task in tasks)
        {
            try
            {
                if (task.AttemptId is { } attemptId &&
                    attempts.TryGetValue(attemptId, out var attempt))
                {
                    // The same route-aware acceptance rule used by Claim/Complete/Repair and the
                    // public segment view. Search must not turn an unaccepted row into a hit.
                    var accepted = await NoteAsrAcceptedEvidence.LoadAsync(db, owner, attempt, task, ct);
                    foreach (var (segmentIndex, proof) in accepted.OrderBy(item => item.Key))
                    {
                        if (segmentIndex < 0 || segmentIndex >= task.Steps.Count) continue;
                        AddTranscript(task.NoteId, task.Request.TaskId, task.Request.VersionId,
                            segmentIndex, proof.Id, proof.ResultText);
                    }
                    continue;
                }
                // A checkpoint that names an attempt snapshot must never fall back to legacy
                // logs; a missing snapshot means the receipt is unreadable, not acceptable.
                if (task.AttemptId is not null) continue;
                // Legacy checkpoints predate the attempt snapshot. Their succeeded display log is
                // the only accepted receipt, so keep binding it to the checkpoint's real task,
                // version and zero-based step index instead of the old constant index 0.
                foreach (var step in task.Steps)
                {
                    if (step.Current.Status == "Succeeded" && step.Current.LogId is { } logId)
                        legacyLogs[logId] = (task.NoteId, task.Request.TaskId,
                            task.Request.VersionId, step.Index);
                }
            }
            catch (Exception error) when (error is IOException or JsonException
                or InvalidDataException or InvalidOperationException
                or Pim.Core.Exceptions.DomainException)
            {
                logger.LogWarning(error,
                    "Skipping an unreadable native-note ASR checkpoint during search");
            }
        }

        if (legacyLogs.Count > 0)
        {
            var logIds = legacyLogs.Keys.ToArray();
            var logs = await db.AiRequestLogs.AsNoTracking()
                .Where(log => log.UserId == owner && logIds.Contains(log.Id) &&
                    log.Status == "succeeded" && log.ResponseText != null)
                .Select(log => new { log.Id, log.ResponseText })
                .ToListAsync(ct);
            foreach (var log in logs)
            {
                if (string.IsNullOrWhiteSpace(log.ResponseText)) continue;
                var binding = legacyLogs[log.Id];
                AddTranscript(binding.NoteId, binding.TaskId, binding.VersionId,
                    binding.SegmentIndex, null, log.ResponseText);
            }
        }

        foreach (var items in result.Values)
            items.Sort((left, right) =>
            {
                var bySegment = left.SegmentIndex.CompareTo(right.SegmentIndex);
                return bySegment != 0 ? bySegment : left.TaskId.CompareTo(right.TaskId);
            });

        return result;

        void AddTranscript(Guid noteId, Guid taskId, Guid versionId, int segmentIndex,
            Guid? evidenceId, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var key = (noteId, versionId);
            if (!result.TryGetValue(key, out var items))
            {
                items = [];
                result[key] = items;
            }
            if (items.Any(item => item.TaskId == taskId && item.SegmentIndex == segmentIndex &&
                    string.Equals(item.Text, text, StringComparison.Ordinal)))
                return;
            items.Add(new TranscriptField(segmentIndex + 1, segmentIndex, taskId, versionId,
                evidenceId, text));
        }
    }

    private static List<SearchField> ReadFields(NativeNoteSearchSource source)
    {
        using var document = JsonDocument.Parse(source.InputJson);
        var note = document.RootElement.GetProperty("note");
        var title = note.TryGetProperty("title", out var titleNode) &&
                    titleNode.ValueKind == JsonValueKind.String
            ? titleNode.GetString() ?? "未命名笔记"
            : "未命名笔记";
        var fields = new List<SearchField>
        {
            new("title", "标题", title, 70)
        };
        if (note.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var block in blocks.EnumerateArray())
            {
                index++;
                if (!block.TryGetProperty("kind", out var kind) ||
                    kind.GetString() != "markdown" ||
                    !block.TryGetProperty("text", out var text) ||
                    text.ValueKind != JsonValueKind.String)
                    continue;
                AddField(fields, "body", "正文", text.GetString() ?? "", 58, index);
            }
        }
        AddOptionalText(note, fields, "body", "正文", 58);
        AddOptionalText(note, fields, "summary", "总结", 46);
        AddOptionalText(note, fields, "overview", "概览", 44);
        if (note.TryGetProperty("tags", out var tags))
        {
            var value = tags.ValueKind switch
            {
                JsonValueKind.Array => string.Join(' ', tags.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString())),
                JsonValueKind.String => tags.GetString() ?? "",
                _ => ""
            };
            AddField(fields, "tags", "标签", value, 38);
        }
        return fields;
    }

    private static void AddOptionalText(JsonElement note, ICollection<SearchField> fields,
        string name, string label, double score)
    {
        if (note.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            AddField(fields, name, label, value.GetString() ?? "", score);
    }

    private static void AddSelectedField(ICollection<SearchField> fields,
        IReadOnlySet<string>? selected, string name, string label, string text, double score,
        int? index = null)
    {
        if (!IsSelectedField(name, selected)) return;
        AddField(fields, name, label, text, score, index);
    }

    private static void AddField(ICollection<SearchField> fields, string name, string label,
        string text, double score, int? index = null, Guid? versionId = null,
        Guid? taskId = null, int? segmentIndex = null, Guid? evidenceId = null,
        string? sourceId = null, bool pending = false)
    {
        if (!string.IsNullOrWhiteSpace(text))
            fields.Add(new SearchField(name, label, text, score, index, sourceId, versionId,
                taskId, segmentIndex, evidenceId, pending));
    }

    private static MatchResult Match(IReadOnlyList<SearchField> fields, SearchProviderQuery query)
    {
        var matchedTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedFields = new List<string>();
        var locations = new List<SearchFieldLocation>();
        var seenLabels = new HashSet<string>(StringComparer.Ordinal);
        var seenTranscriptLocations = new HashSet<string>(StringComparer.Ordinal);
        double score = 0;
        foreach (var field in fields)
        {
            var hits = query.Terms
                .Where(term => field.Text.Contains(term, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (hits.Length == 0) continue;
            foreach (var term in hits)
            {
                matchedTerms.Add(term);
                score += field.Name == "title"
                    ? TitleScore(field.Text, term)
                    : field.Score;
            }
            var newLabel = seenLabels.Add(field.Label);
            if (newLabel) matchedFields.Add(field.Label);
            // A transcript location is keyed by the receipt identity, so two ASR tasks that hit
            // the same segment still expose both readable task/version identities in one result.
            // Other fields keep the existing one-location-per-label shape.
            if (field.TaskId is not null && field.SegmentIndex is not null)
            {
                var identity =
                    $"{field.VersionId}|{field.TaskId}|{field.SegmentIndex}|{field.EvidenceId}";
                if (!seenTranscriptLocations.Add(identity)) continue;
            }
            else if (!newLabel) continue;
            locations.Add(new SearchFieldLocation(
                field.Name,
                field.Label,
                field.Index,
                field.SourceId,
                Excerpt(field.Text, query.Terms),
                field.VersionId,
                field.TaskId,
                field.SegmentIndex,
                field.EvidenceId,
                field.Pending));
        }

        var matches = query.Match == SearchMatchMode.All
            ? query.Terms.All(term => matchedTerms.Contains(term))
            : matchedTerms.Count > 0;
        return new MatchResult(matches, score, matchedFields, locations);
    }

    private static string Excerpt(string text, IReadOnlyList<string> terms, int maxLength = 60)
    {
        var plain = WhitespacePattern.Replace(text, " ").Trim();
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

    private static double TitleScore(string title, string term)
    {
        if (string.Equals(title.Trim(), term, StringComparison.OrdinalIgnoreCase)) return 120;
        if (title.StartsWith(term, StringComparison.OrdinalIgnoreCase)) return 90;
        return 70;
    }

    private static string Snippet(IReadOnlyList<SearchField> fields, IReadOnlyList<string> terms,
        int maxLength = 180)
    {
        var candidate = fields
            .Where(field => field.Name != "title")
            .FirstOrDefault(field => terms.Any(term =>
                field.Text.Contains(term, StringComparison.OrdinalIgnoreCase)));
        var plain = StripMarkdown(candidate?.Text ?? fields[0].Text);
        if (plain.Length == 0) return string.Empty;
        var positions = terms
            .Select(term => plain.IndexOf(term, StringComparison.OrdinalIgnoreCase))
            .Where(index => index >= 0)
            .ToArray();
        var first = positions.Length == 0 ? 0 : positions.Min();
        var start = Math.Max(0, first - maxLength / 4);
        var end = Math.Min(plain.Length, start + maxLength);
        if (end - start < maxLength && start > 0) start = Math.Max(0, end - maxLength);
        var text = plain[start..end].Trim();
        return (start > 0 ? "…" : string.Empty) + text + (end < plain.Length ? "…" : string.Empty);
    }

    private static string StripMarkdown(string value)
    {
        var withoutImages = ImagePattern.Replace(value, " ");
        var withoutLinks = LinkPattern.Replace(withoutImages, "$1");
        var withoutMarkup = MarkupPattern.Replace(withoutLinks, " ");
        return WhitespacePattern.Replace(withoutMarkup, " ").Trim();
    }

    private static DateTimeOffset? ReadCreatedAt(string inputJson)
    {
        try
        {
            using var document = JsonDocument.Parse(inputJson);
            if (!document.RootElement.TryGetProperty("note", out var note) ||
                !note.TryGetProperty("createdAtMillis", out var value) ||
                !value.TryGetInt64(out var millis) ||
                millis is < 0 or > 253402300799999)
                return null;
            return DateTimeOffset.FromUnixTimeMilliseconds(millis);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record SearchField(
        string Name,
        string Label,
        string Text,
        double Score,
        int? Index = null,
        string? SourceId = null,
        Guid? VersionId = null,
        Guid? TaskId = null,
        int? SegmentIndex = null,
        Guid? EvidenceId = null,
        bool Pending = false);

    private sealed record TranscriptField(
        int Index,
        int SegmentIndex,
        Guid TaskId,
        Guid VersionId,
        Guid? EvidenceId,
        string Text);

    private sealed record MatchResult(
        bool Matches,
        double Score,
        IReadOnlyList<string> MatchedFields,
        IReadOnlyList<SearchFieldLocation> FieldLocations);
}
