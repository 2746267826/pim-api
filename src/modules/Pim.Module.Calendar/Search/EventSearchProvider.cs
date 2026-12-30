using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Pim.Core.Modules;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Pim.Module.Calendar.Search;

public sealed class EventSearchProvider(
    PimDbContext db,
    ICurrentUserService currentUser,
    RecurrenceService? recurrence = null) : ISearchProvider, ISearchIndexProvider
{
    private readonly RecurrenceService _recurrence = recurrence ??
        new RecurrenceService(NullLogger<RecurrenceService>.Instance);

    public string Domain => "event";

    public async Task<SearchProviderResponse> SearchAsync(SearchProviderQuery query, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        if (userId is null) return new SearchProviderResponse(Domain, 0, Array.Empty<SearchResult>());

        var events = await db.Set<EventEntity>()
            .AsNoTracking()
            .Where(item => item.Calendar.UserId == userId &&
                item.DeletedAt == null && item.Calendar.DeletedAt == null)
            .ToListAsync(ct);

        var matches = new List<SearchResult>();
        foreach (var item in events)
        {
            var participants = EventFieldCodec.DeserializeAttendees(item.AttendeesJson)
                .Select(attendee => attendee.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var people = participants;

            var fields = new List<SearchField>
            {
                new("title", "标题", item.Title, 70),
                new("description", "描述", item.Description ?? string.Empty, 35),
                new("location", "地点", item.Location ?? string.Empty, 40),
                new("participants", "参与人", string.Join(' ', people), 40)
            };
            var meeting = item.IsOnlineMeeting ? MeetingProviderLabel(item.OnlineMeetingProvider) : string.Empty;
            if (!string.IsNullOrWhiteSpace(meeting))
                fields.Add(new("meetingLink", "会议链接", meeting, 35));
            var occurrenceText = SearchScoring.DateText(item.DtStart);
            if (item.IsSeriesMaster || item.IsException || !string.IsNullOrWhiteSpace(item.RRule))
                fields.Add(new("recurrence", "重复日程", occurrenceText, 30));

            var match = SearchScoring.Match(fields, query);
            if (!match.Matches) continue;

            var occurrence = new SearchEventOccurrence(
                item.Id,
                item.RecurrenceId,
                item.SeriesMasterId ?? (item.IsSeriesMaster ? item.Id : null),
                item.DtStart);
            matches.Add(new SearchResult(
                "calendar",
                "event",
                item.Id.ToString("D"),
                item.Title,
                SearchScoring.Snippet(fields, query.Terms),
                $"/calendar?event={item.Id:D}",
                Domain: Domain,
                Score: match.Score,
                MatchedFields: match.MatchedFields,
                FieldLocations: match.FieldLocations,
                EventOccurrence: occurrence,
                SourceState: "server",
                UpdatedAt: item.UpdatedAt,
                CreatedAt: item.CreatedAt,
                SortKey: $"{Domain}|{item.Id:D}|{item.RecurrenceId ?? string.Empty}"));
        }

        return new SearchProviderResponse(Domain, matches.Count, matches);
    }

    public async Task<IReadOnlyList<SearchIndexDocument>> BuildIndexAsync(
        Guid ownerId, CancellationToken ct)
    {
        var events = await db.Set<EventEntity>()
            .AsNoTracking()
            .Where(item => item.Calendar.UserId == ownerId &&
                item.DeletedAt == null && item.Calendar.DeletedAt == null)
            .ToListAsync(ct);
        var documents = new List<SearchIndexDocument>();

        foreach (var item in events.Where(item => string.IsNullOrWhiteSpace(item.RRule) && !item.IsException &&
                     item.OutlookEventType != "occurrence"))
            documents.Add(BuildDocument(item, item.Id, null, null, item.DtStart, false));

        var exceptions = events.Where(item => item.IsException && item.SeriesMasterId is not null)
            .GroupBy(item => item.SeriesMasterId!.Value)
            .ToDictionary(group => group.Key, group => group.ToArray());
        foreach (var master in events.Where(item => !item.IsException &&
                     !string.IsNullOrWhiteSpace(item.RRule)))
        {
            var series = new List<EventEntity> { master };
            if (exceptions.TryGetValue(master.Id, out var seriesExceptions))
                series.AddRange(seriesExceptions);

            var (start, end) = RecurrenceSearchWindow(master, DateTimeOffset.UtcNow);
            foreach (var expanded in _recurrence.ExpandEventsV2(series, start, end))
            {
                var eventId = expanded.SeriesMasterId ?? expanded.Entity.Id;
                documents.Add(BuildDocument(
                    expanded.Entity,
                    eventId,
                    expanded.RecurrenceId,
                    expanded.SeriesMasterId,
                    expanded.OccurrenceStart,
                    isRecurring: true));
            }
        }
        return documents;
    }

    private SearchIndexDocument BuildDocument(
        EventEntity item,
        Guid eventId,
        string? recurrenceId,
        Guid? seriesMasterId,
        DateTimeOffset occurrenceStart,
        bool isRecurring)
    {
        var participants = EventFieldCodec.DeserializeAttendees(item.AttendeesJson)
            .Select(attendee => attendee.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var people = participants;

        var fields = new List<SearchField>
        {
            new("title", "标题", item.Title, 70),
            new("description", "描述", item.Description ?? string.Empty, 35),
            new("location", "地点", item.Location ?? string.Empty, 40),
            new("participants", "参与人", string.Join(' ', people), 40)
        };
        var meeting = item.IsOnlineMeeting ? MeetingProviderLabel(item.OnlineMeetingProvider) : string.Empty;
        if (!string.IsNullOrWhiteSpace(meeting))
            fields.Add(new SearchField("meetingLink", "会议链接", meeting, 35));
        if (isRecurring)
            fields.Add(new SearchField("recurrence", "重复日程",
                SearchScoring.DateText(occurrenceStart), 30));

        var occurrence = new SearchEventOccurrence(
            eventId,
            recurrenceId,
            seriesMasterId,
            occurrenceStart);
        var documentId = recurrenceId is null
            ? eventId.ToString("D")
            : $"{eventId:D}|{recurrenceId}";
        var occurrenceQuery = recurrenceId is null
            ? string.Empty
            : $"&occurrence={Uri.EscapeDataString(recurrenceId)}";

        return new SearchIndexDocument(
            documentId,
            eventId.ToString("D"),
            Domain,
            "calendar",
            "event",
            item.Title,
            $"/calendar?event={eventId:D}{occurrenceQuery}",
            fields.Select(field => new SearchIndexField(
                field.Name, field.Label, field.Text, field.BaseScore, field.Index)).ToArray(),
            item.UpdatedAt,
            item.CreatedAt,
            occurrence);
    }

    private static string MeetingProviderLabel(string? provider) => provider?.Trim().ToLowerInvariant() switch
    {
        "teams" => "Microsoft Teams",
        "zoom" => "Zoom",
        "meet" => "Google Meet",
        "other" => "在线会议",
        _ => string.Empty
    };

    private static (DateTimeOffset Start, DateTimeOffset End) RecurrenceSearchWindow(
        EventEntity master, DateTimeOffset now)
    {
        var rule = master.RRule ?? string.Empty;
        var count = RuleInteger(rule, "COUNT");
        var interval = Math.Max(1, RuleInteger(rule, "INTERVAL") ?? 1);
        var until = RuleUntil(rule);
        var frequency = RuleText(rule, "FREQ");
        var (past, future) = frequency switch
        {
            "SECONDLY" => (TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30)),
            "MINUTELY" => (TimeSpan.FromDays(3), TimeSpan.FromDays(3)),
            "HOURLY" => (TimeSpan.FromDays(150), TimeSpan.FromDays(150)),
            "DAILY" => (TimeSpan.FromDays(365 * 5), TimeSpan.FromDays(365 * 5)),
            "WEEKLY" => (TimeSpan.FromDays(365 * 20), TimeSpan.FromDays(365 * 20)),
            "MONTHLY" => (TimeSpan.FromDays(365 * 100), TimeSpan.FromDays(365 * 100)),
            _ => (TimeSpan.FromDays(365 * 1000), TimeSpan.FromDays(365 * 1000))
        };
        var start = now - past;
        var endDate = now + future;
        if (master.DtStart > now)
        {
            start = master.DtStart.AddDays(-1);
            endDate = master.DtStart + future;
        }
        else
        {
            start = start > master.DtStart.AddDays(-1)
                ? start
                : master.DtStart.AddDays(-1);
        }

        var lastPossibleOccurrence = until;
        if (count is not null)
        {
            var countEnd = EstimatedCountEnd(master.DtStart, rule, count, interval);
            if (lastPossibleOccurrence is null || countEnd < lastPossibleOccurrence)
                lastPossibleOccurrence = countEnd;
        }
        if (lastPossibleOccurrence is { } finiteEnd)
        {
            var boundedEnd = finiteEnd >= DateTimeOffset.MaxValue.AddDays(-2)
                ? DateTimeOffset.MaxValue.AddDays(-2)
                : finiteEnd.AddDays(1);
            if (boundedEnd < endDate) endDate = boundedEnd;
        }
        return (start, endDate);
    }

    private static DateTimeOffset EstimatedCountEnd(
        DateTimeOffset start, string rule, int? count, int interval)
    {
        if (count is null) return start.AddYears(100);
        var unit = RuleText(rule, "FREQ") switch
        {
            "SECONDLY" => TimeSpan.FromSeconds(1),
            "MINUTELY" => TimeSpan.FromMinutes(1),
            "HOURLY" => TimeSpan.FromHours(1),
            "DAILY" => TimeSpan.FromDays(1),
            "WEEKLY" => TimeSpan.FromDays(7),
            "MONTHLY" => TimeSpan.FromDays(31),
            _ => TimeSpan.FromDays(366)
        };
        var ticks = (decimal)unit.Ticks * count.Value * interval;
        var remaining = DateTimeOffset.MaxValue.Ticks - start.Ticks;
        if (ticks >= remaining) return DateTimeOffset.MaxValue.AddDays(-2);
        return start.AddTicks((long)ticks);
    }

    private static int? RuleInteger(string rule, string name)
    {
        var value = RuleText(rule, name);
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static string? RuleText(string rule, string name)
    {
        var prefix = name + "=";
        return rule.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(part => part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?
            .Substring(prefix.Length).ToUpperInvariant();
    }

    private static DateTimeOffset? RuleUntil(string rule)
    {
        var value = RuleText(rule, "UNTIL");
        if (value is null) return null;
        var formats = new[] { "yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmmss", "yyyyMMdd" };
        if (!DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return null;
        return new DateTimeOffset(parsed, TimeSpan.Zero);
    }
}
