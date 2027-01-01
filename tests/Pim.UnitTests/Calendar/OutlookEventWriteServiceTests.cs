using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pim.Core.Exceptions;
using Pim.Core.Operations;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Operations;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.Files.Entities;
using Xunit;

namespace Pim.UnitTests.Calendar;

public sealed class OutlookEventWriteServiceTests
{
    // Unique database names isolate test state while a shared internal provider avoids
    // creating a new EF provider for each context.
    private static readonly InMemoryDatabaseRoot SharedDatabaseRoot = new();
    private static readonly ServiceProvider SharedEfServiceProvider = new ServiceCollection()
        .AddEntityFrameworkInMemoryDatabase()
        // PimDbContext normally replaces this service in EF's internal provider.
        .AddSingleton<IModelCacheKeyFactory, PimDbContextModelCacheKeyFactory>()
        .BuildServiceProvider();
    private static readonly Guid UserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid OtherUserId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid OpId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly Guid BatchIdSeed = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    private const string DescriptionSecret = "secret-description-body-test";
    private const string GraphEventJson = """
    {
        "@odata.etag": "etag-1",
        "id": "graph-event-1",
        "subject": "Test Subject",
        "body": {"contentType": "text", "content": "Test desc"},
        "start": {"dateTime": "2026-07-08T09:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-07-08T10:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Room A"},
        "isAllDay": false,
        "type": "singleInstance",
        "seriesMasterId": null,
        "recurrence": null,
        "iCalUId": "ical-1",
        "changeKey": "change-1",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC"
    }
    """;

    private const string LatestGraphEventJson = """
    {
        "@odata.etag": "latest-etag",
        "id": "graph-event-1",
        "subject": "Latest Subject",
        "body": {"contentType": "text", "content": "Latest desc"},
        "start": {"dateTime": "2026-07-08T11:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-07-08T12:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Room B"},
        "isAllDay": false,
        "type": "singleInstance",
        "seriesMasterId": null,
        "recurrence": null,
        "iCalUId": "ical-1",
        "changeKey": "change-latest",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC"
    }
    """;

    private const string LatestConflictGraphEventJson = """
    {
        "@odata.etag": "latest-etag",
        "id": "graph-event-1",
        "subject": "Latest Subject",
        "body": {"contentType": "html", "content": "<p>Sanitized latest description</p><script>RAW-CONFLICT-BODY-MARKER</script>"},
        "start": {"dateTime": "2026-07-08T11:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-07-08T12:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Room B"},
        "FUTURE-CONFLICT-FIELD-MARKER": "TOKEN-CONFLICT-MARKER"
    }
    """;

    private const string SeriesOccurrenceListJson = """
    {
        "value": [
            {
                "@odata.etag": "W/\"occ-etag\"",
                "id": "graph-occ-real-1",
                "subject": "Series Master",
                "body": {"contentType": "text", "content": "Occurrence description"},
                "start": {"dateTime": "2026-07-09T09:00:00.0000000Z", "timeZone": "UTC"},
                "end": {"dateTime": "2026-07-09T10:00:00.0000000Z", "timeZone": "UTC"},
                "location": {"displayName": "Room A"},
                "isAllDay": false,
                "type": "occurrence",
                "seriesMasterId": "graph-series-1",
                "originalStart": "2026-07-09T09:00:00.0000000Z",
                "originalStartTimeZone": "UTC",
                "originalEndTimeZone": "UTC",
                "iCalUId": "ical-series",
                "changeKey": "change-occ",
                "recurrence": null
            }
        ]
    }
    """;

    private const string SeriesOccurrenceExceptionJson = """
    {
        "@odata.etag": "W/\"occ-updated-etag\"",
        "id": "graph-occ-real-1",
        "subject": "Changed occurrence",
        "body": {"contentType": "text", "content": "Occurrence description"},
        "start": {"dateTime": "2026-07-09T11:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-07-09T12:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Room A"},
        "isAllDay": false,
        "type": "exception",
        "seriesMasterId": "graph-series-1",
        "originalStart": "2026-07-09T09:00:00.0000000Z",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC",
        "iCalUId": "ical-series",
        "changeKey": "change-occ-updated",
        "recurrence": null
    }
    """;

    private const string SeriesMasterCreatedJson = """
    {
        "@odata.etag": "W/\"series-etag\"",
        "id": "graph-series-new",
        "subject": "Recurring Created",
        "body": {"contentType": "text", "content": "Recurring description"},
        "start": {"dateTime": "2026-07-08T09:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-07-08T10:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Room A"},
        "isAllDay": false,
        "type": "seriesMaster",
        "seriesMasterId": null,
        "recurrence": {
            "pattern": {"type": "daily", "interval": 1},
            "range": {
                "type": "numbered",
                "startDate": "2026-07-08",
                "numberOfOccurrences": 5,
                "recurrenceTimeZone": "UTC"
            }
        },
        "iCalUId": "ical-series-new",
        "changeKey": "change-series",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC"
    }
    """;

    // ---------- Tests ----------

    [Fact]
    public async Task Create_SendsStableTransactionIdThenPersistsGraphResult()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            Operation: "create",
            CalendarBindingId: bindingId,
            EventId: null,
            Draft: MakeDraft(calendarId),
            Scope: "instance",
            ClientOperationId: OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        Assert.NotNull(result.Event);
        Assert.Equal("graph-event-1", result.Event!.OutlookEventId);
        Assert.Equal("etag-1", result.Event.OutlookEtag);
        Assert.Equal(OpId, result.Event.ClientOperationId);
        Assert.True(result.Event.UndoAvailable);
        Assert.False(result.Event.RequiresConfirmation);
        Assert.Equal(OpId, result.ClientOperationId);
        Assert.False(result.RequiresConfirmation);
        Assert.True(result.UndoAvailable);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.NotNull(stored);
        Assert.Equal("Test Subject", stored!.Title);

        var req = Assert.Single(handler.Requests);
        var body = await req.Content!.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.Equal(OpId.ToString("D"), json.RootElement.GetProperty("transactionId").GetString());

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("completed", batch.Status);
        Assert.Equal(1, batch.CreatedCount);
    }

    [Fact]
    public async Task Create_TimedEventWithIanaZone_SendsGraphWindowsZoneAndLocalWallClock()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create",
            bindingId,
            null,
            MakeDraft(calendarId) with
            {
                DtStart = new DateTimeOffset(2026, 7, 12, 13, 0, 0, TimeSpan.Zero),
                DtEnd = new DateTimeOffset(2026, 7, 12, 14, 30, 0, TimeSpan.Zero),
                TimeZoneId = "America/New_York",
                RRule = "FREQ=DAILY;COUNT=3",
            },
            "instance",
            OpId);

        await service.ExecuteAsync(UserId, request, default);

        var body = await Assert.Single(handler.Requests).Content!.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;

        var start = root.GetProperty("start");
        Assert.Equal("2026-07-12T09:00:00.0000000", start.GetProperty("dateTime").GetString());
        Assert.Equal("Eastern Standard Time", start.GetProperty("timeZone").GetString());
        var end = root.GetProperty("end");
        Assert.Equal("2026-07-12T10:30:00.0000000", end.GetProperty("dateTime").GetString());
        Assert.Equal("Eastern Standard Time", end.GetProperty("timeZone").GetString());

        var range = root.GetProperty("recurrence").GetProperty("range");
        Assert.Equal("2026-07-12", range.GetProperty("startDate").GetString());
        Assert.Equal("Eastern Standard Time", range.GetProperty("recurrenceTimeZone").GetString());
    }

    [Fact]
    public async Task Create_AllDayEventWithIndependentDates_SendsLocalDatesInsteadOfUtcShiftedDates()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);

        // 上海 2026-07-12 00:00 的绝对时刻是 2026-07-11T16:00Z。写回必须以独立
        // allDayStartDate/allDayEndDateExclusive 为准，不能截取 UTC 日期退成 07-11。
        var request = new OutlookWriteRequest(
            "create",
            bindingId,
            null,
            MakeDraft(calendarId) with
            {
                DtStart = new DateTimeOffset(2026, 7, 12, 0, 0, 0, TimeSpan.FromHours(8)),
                DtEnd = new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.FromHours(8)),
                IsAllDay = true,
                TimeZoneId = "Asia/Shanghai",
                AllDayStartDate = new DateOnly(2026, 7, 12),
                AllDayEndDateExclusive = new DateOnly(2026, 7, 13),
            },
            "instance",
            OpId);

        await service.ExecuteAsync(UserId, request, default);

        var body = await Assert.Single(handler.Requests).Content!.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;

        var start = root.GetProperty("start");
        Assert.Equal("2026-07-12T00:00:00.0000000", start.GetProperty("dateTime").GetString());
        Assert.Equal("China Standard Time", start.GetProperty("timeZone").GetString());
        var end = root.GetProperty("end");
        Assert.Equal("2026-07-13T00:00:00.0000000", end.GetProperty("dateTime").GetString());
        Assert.Equal("China Standard Time", end.GetProperty("timeZone").GetString());
        Assert.True(root.GetProperty("isAllDay").GetBoolean());
    }

    [Fact]
    public async Task Create_SeriesMaster_UndoDeletesTheActualSeries()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, SeriesMasterCreatedJson);
        handler.Enqueue(HttpStatusCode.OK, SeriesMasterCreatedJson);
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null,
            MakeDraft(calendarId) with { RRule = "FREQ=DAILY;COUNT=5" },
            "instance", OpId);

        var created = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", created.Status);
        Assert.True(created.UndoAvailable);
        Assert.Contains("重复日程系列", created.UserMessage);
        Assert.True(created.Event!.IsSeriesMaster);
        Assert.Equal("seriesMaster", created.Event.OutlookEventType);
        Assert.Contains("recurrence", await Assert.Single(handler.Requests).Content!.ReadAsStringAsync());

        var undo = await service.UndoAsync(UserId, OpId, default);

        await AssertWriteStatusWithDiagnosticsAsync(db, undo, "deleted");
        Assert.False(undo.UndoAvailable);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        var delete = handler.Requests[2];
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.Contains("/events/graph-series-new", delete.RequestUri!.AbsoluteUri);
        Assert.DoesNotContain("/instances", delete.RequestUri.AbsoluteUri);
        Assert.Equal("W/\"series-etag\"", delete.Headers.IfMatch.ToString());

        db.ChangeTracker.Clear();
        var master = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.OutlookEventId == "graph-series-new");
        Assert.NotNull(master.DeletedAt);
        var originalOperation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync(
            o => o.ClientOperationId == OpId);
        Assert.Equal("used", originalOperation.UndoState);
        var undoOperation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync(
            o => o.UndoOfOperationId == originalOperation.Id);
        Assert.Equal("completed", undoOperation.State);
        Assert.Equal("series", undoOperation.Scope);
    }

    // ---------- 工单 04：Outlook 写回链路也要能设置 PIM 原生「期间静音」 ----------

    [Fact]
    public async Task Create_AppliesPimNativeIsMuted_LocallyOnly()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            Operation: "create",
            CalendarBindingId: bindingId,
            EventId: null,
            Draft: MakeDraft(calendarId) with { IsMuted = true },
            Scope: "instance",
            ClientOperationId: OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        Assert.True(result.Event!.IsMuted);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.True(stored.IsMuted);

        // 静音是 PIM 原生字段：绝不能出现在发给 Graph 的报文里
        var body = await Assert.Single(handler.Requests).Content!.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.TryGetProperty("isMuted", out _));
        Assert.False(json.RootElement.TryGetProperty("is_muted", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_ReplacesIsMutedFromDraft(bool draftIsMuted)
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var existing = await db.Set<EventEntity>().FirstAsync(e => e.Id == eventId);
        existing.IsMuted = !draftIsMuted;
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId) with { IsMuted = draftIsMuted }, "instance", OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        Assert.Equal(draftIsMuted, result.Event!.IsMuted);
        Assert.Equal(draftIsMuted, (await db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == eventId)).IsMuted);
    }

    [Fact]
    public async Task Update_LegacyAllDayMetadata_PreservesAbsoluteBoundsWithoutInventingDates()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var existing = await db.Set<EventEntity>().FirstAsync(e => e.Id == eventId);
        existing.IsAllDay = true;
        existing.AllDayStartDate = null;
        existing.AllDayEndDateExclusive = null;
        existing.DtStart = new DateTimeOffset(2026, 7, 12, 1, 30, 0, TimeSpan.Zero);
        existing.DtEnd = new DateTimeOffset(2026, 7, 13, 1, 30, 0, TimeSpan.Zero);
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, """
        {
            "@odata.etag": "updated-etag",
            "id": "graph-event-1",
            "subject": "Renamed legacy all day",
            "body": {"contentType": "text", "content": "Test desc"},
            "start": {"dateTime": "2026-07-12T01:30:00.0000000Z", "timeZone": "UTC"},
            "end": {"dateTime": "2026-07-13T01:30:00.0000000Z", "timeZone": "UTC"},
            "location": {"displayName": "Room A"},
            "isAllDay": true,
            "type": "singleInstance",
            "seriesMasterId": null,
            "recurrence": null,
            "iCalUId": "ical-1",
            "changeKey": "change-updated",
            "originalStartTimeZone": "UTC",
            "originalEndTimeZone": "UTC"
        }
        """);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "update",
            bindingId,
            eventId,
            MakeDraft(calendarId) with
            {
                Title = "Renamed legacy all day",
                IsAllDay = true,
                DtStart = existing.DtStart,
                DtEnd = existing.DtEnd,
            },
            "instance",
            OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        var body = await Assert.Single(handler.Requests).Content!.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        var start = json.RootElement.GetProperty("start");
        var end = json.RootElement.GetProperty("end");
        Assert.Equal("2026-07-12T01:30:00.0000000", start.GetProperty("dateTime").GetString());
        Assert.Equal("2026-07-13T01:30:00.0000000", end.GetProperty("dateTime").GetString());
        Assert.Equal("UTC", start.GetProperty("timeZone").GetString());
        Assert.Equal("UTC", end.GetProperty("timeZone").GetString());
    }

    [Fact]
    public async Task Update_AllDayWithIndependentDates_MissingDraftDates_FailsBeforeGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var existing = await db.Set<EventEntity>().FirstAsync(e => e.Id == eventId);
        existing.IsAllDay = true;
        existing.AllDayStartDate = new DateOnly(2026, 7, 12);
        existing.AllDayEndDateExclusive = new DateOnly(2026, 7, 13);
        existing.DtStart = new DateTimeOffset(2026, 7, 11, 16, 0, 0, TimeSpan.Zero);
        existing.DtEnd = new DateTimeOffset(2026, 7, 12, 16, 0, 0, TimeSpan.Zero);
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "update",
            bindingId,
            eventId,
            MakeDraft(calendarId) with
            {
                IsAllDay = true,
                DtStart = existing.DtStart,
                DtEnd = existing.DtEnd,
            },
            "instance",
            OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var exception = await Assert.ThrowsAsync<DomainException>(
            () => service.ExecuteAsync(UserId, request, default));

        Assert.Equal(02009, exception.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    [Fact]
    public async Task Update_TimedToAllDay_MissingDraftDates_FailsBeforeGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var existing = await db.Set<EventEntity>().FirstAsync(e => e.Id == eventId);
        Assert.False(existing.IsAllDay);

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "update",
            bindingId,
            eventId,
            MakeDraft(calendarId) with
            {
                IsAllDay = true,
                DtStart = new DateTimeOffset(2026, 7, 8, 0, 0, 0, TimeSpan.Zero),
                DtEnd = new DateTimeOffset(2026, 7, 9, 0, 0, 0, TimeSpan.Zero),
            },
            "instance",
            OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var exception = await Assert.ThrowsAsync<DomainException>(
            () => service.ExecuteAsync(UserId, request, default));

        Assert.Equal(02009, exception.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    [Fact]
    public async Task Update_LegacyAllDay_ChangedAbsoluteBoundsWithoutDates_FailsBeforeGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var existing = await db.Set<EventEntity>().FirstAsync(e => e.Id == eventId);
        existing.IsAllDay = true;
        existing.AllDayStartDate = null;
        existing.AllDayEndDateExclusive = null;
        existing.DtStart = new DateTimeOffset(2026, 7, 12, 1, 30, 0, TimeSpan.Zero);
        existing.DtEnd = new DateTimeOffset(2026, 7, 13, 1, 30, 0, TimeSpan.Zero);
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "update",
            bindingId,
            eventId,
            MakeDraft(calendarId) with
            {
                IsAllDay = true,
                DtStart = existing.DtStart.AddHours(1),
                DtEnd = existing.DtEnd.AddHours(1),
            },
            "instance",
            OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var exception = await Assert.ThrowsAsync<DomainException>(
            () => service.ExecuteAsync(UserId, request, default));

        Assert.Equal(02009, exception.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    [Fact]
    public async Task Create_AllDayWithoutIndependentDates_RejectedBeforeGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "create",
            bindingId,
            null,
            MakeDraft(calendarId) with { IsAllDay = true },
            "instance",
            OpId);

        var exception = await Assert.ThrowsAsync<DomainException>(
            () => service.ExecuteAsync(UserId, request, default));

        Assert.Equal(02009, exception.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Create_GraphFailure_UnknownReceiptCorrelatesBatch()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.InternalServerError, """{"error":{"code":"ServerError"}}""");
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("unknown", result.Status);
        Assert.Equal("PROVIDER_UNAVAILABLE", result.ErrorCode);
        Assert.Equal(OpId, result.ClientOperationId);
        Assert.False(result.NoChangesApplied);
        Assert.Contains("clientOperationId", result.UserMessage);

        Assert.False(await db.Set<EventEntity>().AnyAsync());

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
        Assert.Equal(0, batch.ConfirmationCount);
        Assert.Equal(batch.Id, result.OutlookSyncBatchId);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("unknown", operation.State);
        Assert.Equal(batch.Id, operation.OutlookSyncBatchId);
    }

    [Theory]
    [InlineData(400, "invalid-request", "GRAPH_BAD_REQUEST", true, false)]
    [InlineData(403, "forbidden", "GRAPH_FORBIDDEN", true, false)]
    [InlineData(404, "not-found", "GRAPH_EVENT_NOT_FOUND", true, false)]
    [InlineData(409, "conflict", "CONFLICT", true, false)]
    [InlineData(429, "error", "PROVIDER_RATE_LIMITED", false, true)]
    [InlineData(500, "unknown", "PROVIDER_UNAVAILABLE", false, true)]
    [InlineData(503, "unknown", "PROVIDER_UNAVAILABLE", false, true)]
    public async Task Create_GraphFailure_ClassifiesDeterministicAndRetryableStatuses(
        int statusCode, string expectedStatus, string expectedCode,
        bool noChangesApplied, bool retryHint)
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue((HttpStatusCode)statusCode);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(expectedCode, result.ErrorCode);
        Assert.Equal(OpId, result.ClientOperationId);
        Assert.Equal(noChangesApplied, result.NoChangesApplied);
        Assert.False(await db.Set<EventEntity>().AnyAsync());
        if (expectedStatus == "unknown")
            Assert.Contains("同一 clientOperationId", result.UserMessage);
        else if (retryHint)
            Assert.Contains("新的 clientOperationId", result.UserMessage);
        else
            Assert.DoesNotContain("同一 clientOperationId", result.UserMessage);

        var batch = Assert.Single(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
        Assert.Equal("failed", batch.Status);
        Assert.Contains(expectedCode, batch.ErrorsJson);
        Assert.Equal(batch.Id, result.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Create_FailedResultReplay_DoesNotIssueGraphWriteAgainForSameId()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.BadRequest);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var failed = await service.ExecuteAsync(UserId, request, default);
        var replay = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("invalid-request", failed.Status);
        Assert.Equal("invalid-request", replay.Status);
        Assert.True(replay.Replayed);
        Assert.Equal(failed.OutlookSyncBatchId, replay.OutlookSyncBatchId);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Create_CallerCancellation_RethrowsButPersistsCancelledLedger()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        using var callerCts = new CancellationTokenSource();
        handler.Enqueue(_ =>
        {
            callerCts.Cancel();
            throw new OperationCanceledException(callerCts.Token);
        });
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ExecuteAsync(UserId, request, callerCts.Token));

        db.ChangeTracker.Clear();
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("unknown", operation.State);
        Assert.Equal("CANCELLED", operation.ErrorCode);
        Assert.False(await db.Set<EventEntity>().AnyAsync());
        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal("failed", batch.Status);
        Assert.Contains("cancelled", batch.ErrorsJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Create_ReplayUpsertsExistingLocalEvent_NoDuplicateRow()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var r1 = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("created", r1.Status);

        var r2 = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("created", r2.Status);
        Assert.True(r2.Replayed);
        Assert.Single(handler.Requests);

        var events = await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.OutlookEventId == "graph-event-1").ToListAsync();
        Assert.Single(events);
        Assert.Single(await db.Set<OutlookWritebackOperationEntity>().ToListAsync());
    }

    [Fact]
    public async Task Update_SendsExactIfMatch_NoTransactionId_AppliesGraphResponse()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        Assert.NotNull(result.Event);

        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Patch, req.Method);
        var ifMatch = req.Headers.IfMatch.FirstOrDefault();
        Assert.NotNull(ifMatch);
        Assert.True(ifMatch!.IsWeak);
        Assert.Equal("\"expected-etag\"", ifMatch.Tag);

        var body = await req.Content!.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.TryGetProperty("transactionId", out _));
        Assert.False(json.RootElement.TryGetProperty("recurrence", out _));

        var stored = await db.Set<EventEntity>().FirstAsync(e => e.Id == eventId);
        Assert.Equal("Updated Subject", stored.Title);
    }

    [Fact]
    public async Task Update_BlankExplicitEtagIsRejectedWithoutGraphRead()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: " ");

        var exception = await Assert.ThrowsAsync<DomainException>(
            () => service.ExecuteAsync(UserId, request, default));

        Assert.Equal(02009, exception.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookWritebackOperationEntity>().ToListAsync());
    }

    [Fact]
    public async Task Update_GraphFailure_LocalUnchangedAndUnknownReceiptCorrelatesBatch()
    {
        await using var db = CreateDb();
        var (connId, bindingId, calId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.InternalServerError);
        var service = CreateService(db, handler);

        var snapshot = await SnapshotEventWriteStateAsync(db, eventId);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calId), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("unknown", result.Status);
        Assert.Equal("PROVIDER_UNAVAILABLE", result.ErrorCode);
        Assert.False(result.NoChangesApplied);

        db.ChangeTracker.Clear();
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Equal(snapshot.Title, stored.Title);
        Assert.Equal(snapshot.DtStart, stored.DtStart);

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
        Assert.Equal(batch.Id, result.OutlookSyncBatchId);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal(batch.Id, operation.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Update_412_ReturnsConflictLatest_LocalAndAuditUnchanged()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("conflict", result.Status);
        Assert.NotNull(result.LatestEvent);
        Assert.Equal("latest-etag", result.LatestEtag);
        Assert.Equal("Latest Subject", result.LatestEvent!.Title);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Equal("Original Title", stored.Title);

        Assert.False(await db.AuditLogs.AnyAsync());

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.ConflictCount);
        Assert.Equal(0, batch.ConfirmationCount);
    }

    [Fact]
    public async Task Update_409_ReturnsConflictLatest_LocalAndAuditUnchanged()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Conflict);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("conflict", result.Status);
        Assert.NotNull(result.LatestEvent);
        Assert.Equal("latest-etag", result.LatestEtag);
        Assert.Equal("Latest Subject", result.LatestEvent!.Title);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Equal("Original Title", stored.Title);

        Assert.False(await db.AuditLogs.AnyAsync());
    }

    [Fact]
    public async Task Update_412_ConflictLatestIncludesRemoteAttachmentReferences()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.OK, """
            {"value":[
                {"@odata.type":"#microsoft.graph.fileAttachment",
                 "id":"att-1","name":"Report.pdf","contentType":"application/pdf","size":2048,"isInline":false}
            ]}
            """);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("conflict", result.Status);
        var latestEvent = Assert.IsType<EventResponse>(result.LatestEvent);
        var attachment = Assert.Single(latestEvent.AttachmentReferences ?? []);
        Assert.Equal("outlook", attachment.Kind);
        Assert.Equal("att-1", attachment.Id);
        Assert.Equal("Report.pdf", attachment.Name);
    }

    [Fact]
    public async Task Update412_AttachmentHydrationReauth_PropagatesReauth_ConnectionStateReauth()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.Unauthorized);
        handler.Enqueue(HttpStatusCode.Unauthorized);
        var tokens = new FakeOutlookAccessTokenProvider();
        var service = CreateService(db, handler, tokens);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("reauth-required", result.Status);
        Assert.Equal("REAUTH_REQUIRED", result.ErrorCode);

        var conn = await db.Set<OutlookConnectionEntity>().FirstAsync();
        Assert.Equal("reauth-required", conn.Status);
        Assert.Equal("interaction-required", conn.TokenHealth);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Equal("Original Title", stored.Title);
        Assert.Null(stored.DeletedAt);

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
        Assert.Contains("reauth-required", batch.ErrorSummary);
    }

    [Fact]
    public async Task Update412_AttachmentHydrationCancellation_OperationCanceledPropagates()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var cts = new CancellationTokenSource();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException();
        });
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ExecuteAsync(UserId, request, cts.Token));

        db.ChangeTracker.Clear();
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Equal("Original Title", stored.Title);
        Assert.Null(stored.DeletedAt);
        Assert.False(await db.AuditLogs.AnyAsync());

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
        Assert.NotNull(batch.FinishedAt);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal(batch.Id, operation.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Update412_AttachmentHydrationFailure_StillReturnsConflictWithoutAttachments()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.InternalServerError, """{"error":{"code":"ServerError"}}""");
        var logger = new CapturingLogger<OutlookEventWriteService>();
        var service = CreateService(db, handler, logger: logger);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("conflict", result.Status);
        Assert.NotNull(result.LatestEvent);
        Assert.Equal("Latest Subject", result.LatestEvent!.Title);
        Assert.Empty(result.LatestEvent.AttachmentReferences ?? []);

        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        var loggedText = string.Join("\n", logger.Entries.Select(entry => entry.Message));
        Assert.Contains(operation.Id.ToString("D"), loggedText);
        Assert.DoesNotContain("graph-event-1", loggedText);
        Assert.DoesNotContain("latest-etag", loggedText);
        Assert.DoesNotContain("change-latest", loggedText);
        Assert.All(logger.Entries, entry => Assert.Null(entry.Exception));
    }

    [Fact]
    public async Task Update_412_ConflictReturnsSanitizedLatestEvent_NoRawJsonOrSecrets()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.OK, LatestConflictGraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        static string? GetPropertyStringIgnoreCase(JsonElement element, string name)
        {
            if (TryGetPropertyIgnoreCase(element, name, out var value) &&
                value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
            return null;
        }

        var serialized = JsonSerializer.Serialize(result);
        using var json = JsonDocument.Parse(serialized);
        var root = json.RootElement;

        var status = GetPropertyStringIgnoreCase(root, "status");
        Assert.NotNull(status);
        Assert.Equal("conflict", status);

        var latestEtag = GetPropertyStringIgnoreCase(root, "latestEtag");
        Assert.NotNull(latestEtag);
        Assert.Contains("latest-etag", latestEtag);

        Assert.True(TryGetPropertyIgnoreCase(root, "latestEvent", out var latestEvent));
        Assert.Equal(JsonValueKind.Object, latestEvent.ValueKind);

        var title = GetPropertyStringIgnoreCase(latestEvent, "title");
        Assert.NotNull(title);
        Assert.NotEmpty(title);

        var description = GetPropertyStringIgnoreCase(latestEvent, "description");
        Assert.NotNull(description);
        Assert.Equal("<p>Sanitized latest description</p>", description);
        Assert.DoesNotContain("<script", description);
        Assert.False(TryGetPropertyIgnoreCase(root, "latestOutlookJson", out _));
        Assert.False(TryGetPropertyIgnoreCase(root, "externalMetadataJson", out _));
        Assert.DoesNotContain("RAW-CONFLICT-BODY-MARKER", serialized);
        Assert.DoesNotContain("FUTURE-CONFLICT-FIELD-MARKER", serialized);
        Assert.DoesNotContain("TOKEN-CONFLICT-MARKER", serialized);
    }

    [Fact]
    public async Task Delete204_SoftDeletesWithSingleAudit()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", result.Status);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.NotNull(stored.DeletedAt);
        Assert.Equal(OpId, stored.DeletedByOperationId);
        Assert.Equal("outlook-writeback", stored.DeletedByOperationKind);

        var audits = await db.AuditLogs.ToListAsync();
        var audit = Assert.Single(audits);
        Assert.Equal("calendar_event", audit.ResourceType);
        Assert.Equal("outlook.event.delete", audit.Action);

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("completed", batch.Status);
        Assert.Equal(0, batch.ConfirmationCount);
    }

    [Fact]
    public async Task Delete404_IdempotentSuccessWithSingleAudit()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NotFound);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", result.Status);
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.NotNull(stored.DeletedAt);

        var audits = await db.AuditLogs.ToListAsync();
        var audit = Assert.Single(audits);
        Assert.Equal("calendar_event", audit.ResourceType);
        Assert.Equal("outlook.event.delete", audit.Action);
    }

    [Fact]
    public async Task Delete_CompletionSaveFailure_IsRetryableNotOutcomeUnknown()
    {
        var db = CreateCountingDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        db.ResetSaveCallCount();
        db.ThrowOnCallNumber = 2;
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var first = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("error", first.Status);
        Assert.Equal("LOCAL_STATE_PENDING", first.ErrorCode);
        Assert.False(first.NoChangesApplied);
        db.ChangeTracker.Clear();
        var afterFailure = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("failed", afterFailure.State);
        Assert.Equal("LOCAL_STATE_PENDING", afterFailure.ErrorCode);
        Assert.NotEqual("OPERATION_OUTCOME_UNKNOWN", afterFailure.ErrorCode);
        Assert.Null((await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId)).DeletedAt);
        var failedBatch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal("failed", failedBatch.Status);
        Assert.Contains("local-state-pending", failedBatch.ErrorsJson);
        Assert.Single(handler.Requests);

        var retried = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", retried.Status);
        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, handler.Requests[0].Method);
        db.ChangeTracker.Clear();
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("completed", operation.State);
        Assert.Equal(2, operation.AttemptCount);
        Assert.Equal("completed",
            (await db.Set<OutlookSyncBatchEntity>().SingleAsync()).Status);
        Assert.NotNull((await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId)).DeletedAt);
    }

    [Fact]
    public async Task Delete412_LocalUnchanged_ReturnsLatestRemote()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("conflict", result.Status);
        Assert.NotNull(result.LatestEvent);
        Assert.Equal("Latest Subject", result.LatestEvent!.Title);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Null(stored.DeletedAt);

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.ConflictCount);
    }

    [Fact]
    public async Task ReadOnlyBinding_Rejected_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var binding = await db.Set<OutlookCalendarBindingEntity>().FirstAsync(b => b.Id == bindingId);
        binding.CanEdit = false;
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Equal(02009, ex.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RemoteMissingBinding_Rejected_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var binding = await db.Set<OutlookCalendarBindingEntity>().FirstAsync(b => b.Id == bindingId);
        binding.RemoteState = "remote-missing";
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task NotConnected_Rejected_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var conn = await db.Set<OutlookConnectionEntity>().FirstAsync();
        conn.Status = "reauth-required";
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CrossUserBinding_Rejected_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(OtherUserId, request, default));
        Assert.Equal(02005, ex.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CrossBindingEvent_Rejected_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var otherBindingId = Guid.NewGuid();
        db.Set<OutlookCalendarBindingEntity>().Add(new OutlookCalendarBindingEntity
        {
            Id = otherBindingId,
            ConnectionId = (await db.Set<OutlookConnectionEntity>().FirstAsync()).Id,
            PimCalendarId = (await db.Set<CalendarEntity>().FirstAsync()).Id,
            GraphCalendarId = "cal-other",
            CanEdit = true,
            RemoteState = "active",
            Name = "Other"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", otherBindingId, eventId, MakeDraft(Guid.NewGuid()), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task LegacyUnboundEvent_Rejected_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        evt.OutlookSyncState = "legacy-unbound";
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MissingOutlookEventId_Rejected_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        evt.OutlookEventId = null;
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task InvalidOperation_Rejected()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var service = CreateService(db, new ScriptedHttpMessageHandler());

        var request = new OutlookWriteRequest(
            "invalid", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Equal(02009, ex.ErrorCode);
    }

    [Fact]
    public async Task EmptyClientOperationId_Rejected()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var service = CreateService(db, new ScriptedHttpMessageHandler());

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", Guid.Empty);

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
    }

    [Fact]
    public async Task Create_MissingDraft_Rejected()
    {
        await using var db = CreateDb();
        var (_, bindingId, _) = await SetupStandardAsync(db, UserId);
        var service = CreateService(db, new ScriptedHttpMessageHandler());

        var request = new OutlookWriteRequest(
            "create", bindingId, null, null, "instance", OpId);

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
    }

    [Fact]
    public async Task Update_MissingDraft_Rejected()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var service = CreateService(db, new ScriptedHttpMessageHandler());

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
    }

    [Fact]
    public async Task Delete_MissingEventId_Rejected()
    {
        await using var db = CreateDb();
        var (_, bindingId, _) = await SetupStandardAsync(db, UserId);
        var service = CreateService(db, new ScriptedHttpMessageHandler());

        var request = new OutlookWriteRequest(
            "delete", bindingId, null, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
    }

    [Fact]
    public async Task Update_MissingExpectedEtag_ReadsLatestGraphEtagBeforePatch()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Patch, handler.Requests[1].Method);
        Assert.Equal("latest-etag", handler.Requests[1].Headers.IfMatch.ToString());
    }

    [Fact]
    public async Task Update_SparsePatchSendsOnlyCallerMappedGraphFields()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);
        using var patchJson = JsonDocument.Parse("""{"title":"Sparse title"}""");
        var patch = PatchEventRequest.Parse(patchJson.RootElement);
        var expectedUpdatedAt = await db.Set<EventEntity>()
            .Where(entity => entity.Id == eventId)
            .Select(entity => entity.UpdatedAt)
            .SingleAsync();
        var expectedEtag = "W/\"explicit-etag\"";
        var requestHash = OutlookEventWriteService.ComputeSparseRequestHash(
            UserId,
            eventId,
            "instance",
            null,
            null,
            expectedEtag,
            expectedUpdatedAt,
            patch.CanonicalJson);
        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: expectedEtag,
            ExpectedUpdatedAt: expectedUpdatedAt,
            SparseBodyJson: patch.CanonicalJson);

        var result = await service.ExecuteAsync(UserId, request, default, requestHash);

        Assert.Equal("updated", result.Status);
        var graphRequest = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Patch, graphRequest.Method);
        Assert.Equal(expectedEtag, graphRequest.Headers.IfMatch.ToString());
        using var payload = JsonDocument.Parse(await graphRequest.Content!.ReadAsStringAsync());
        Assert.Equal(new[] { "subject" }, payload.RootElement.EnumerateObject()
            .Select(property => property.Name).ToArray());
        Assert.Equal("Sparse title", payload.RootElement.GetProperty("subject").GetString());
    }

    [Fact]
    public async Task Update_SparsePatchPersistsPimOnlyFieldsAfterGraphResponseMapping()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson("Graph title"));
        var service = CreateService(db, handler);
        using var patchJson = JsonDocument.Parse("""
            {
                "title":"Graph title",
                "uid":"pim-event-uid",
                "organizer":{"name":"PIM organizer","email":"organizer@example.test"},
                "onlineMeetingUrl":"https://meet.example.test/pim-room",
                "externalLink":"https://files.example.test/pim-item",
                "isMuted":true
            }
            """);
        var patch = PatchEventRequest.Parse(patchJson.RootElement);
        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, null, "instance", OpId,
            SparseBodyJson: patch.CanonicalJson);

        var result = await service.ExecuteAsync(UserId, request, default);

        await AssertWriteStatusWithDiagnosticsAsync(db, result, "updated");
        Assert.Equal("Graph title", result.Event?.Title);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        using var graphPayload = JsonDocument.Parse(await handler.Requests[1].Content!.ReadAsStringAsync());
        Assert.Equal(new[] { "subject" }, graphPayload.RootElement.EnumerateObject()
            .Select(property => property.Name).ToArray());

        db.ChangeTracker.Clear();
        var stored = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == eventId);
        Assert.Equal("pim-event-uid", stored.Uid);
        Assert.Equal(new EventPersonDto("PIM organizer", "organizer@example.test"),
            EventFieldCodec.DeserializePerson(stored.OrganizerJson, stored.Organizer));
        Assert.Equal("https://meet.example.test/pim-room", stored.OnlineMeetingUrl);
        Assert.Equal("https://files.example.test/pim-item", stored.ExternalLink);
        Assert.True(stored.IsMuted);
    }

    [Fact]
    public async Task Update_SparseExplicitNullAttendeesSendsEmptyGraphList()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);
        using var patchJson = JsonDocument.Parse("""{"attendees":null}""");
        var patch = PatchEventRequest.Parse(patchJson.RootElement);
        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"explicit-etag\"",
            SparseBodyJson: patch.CanonicalJson);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        using var payload = JsonDocument.Parse(
            await Assert.Single(handler.Requests).Content!.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Array, payload.RootElement.GetProperty("attendees").ValueKind);
        Assert.Empty(payload.RootElement.GetProperty("attendees").EnumerateArray());
    }

    [Fact]
    public async Task Update_SparseExplicitNullUsesSameClearDefaultsAsLocalPatch()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var localEvent = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == eventId);
        localEvent.TimeZoneId = "America/New_York";
        localEvent.SourceTimeZoneId = "Eastern Standard Time";
        await db.SaveChangesAsync();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);
        using var patchJson = JsonDocument.Parse(
            "{\"timeZoneId\":null,\"showAs\":null,\"importance\":null,\"sensitivity\":null,\"categories\":null,\"attendees\":null,\"isReminderOn\":null,\"isOnlineMeeting\":null}");
        var patch = PatchEventRequest.Parse(patchJson.RootElement);

        var result = await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest(
                "update", bindingId, eventId, null, "instance", OpId,
                ExpectedEtag: "W/\"explicit-etag\"",
                SparseBodyJson: patch.CanonicalJson),
            default);

        Assert.Equal("updated", result.Status);
        using var payload = JsonDocument.Parse(
            await Assert.Single(handler.Requests).Content!.ReadAsStringAsync());
        Assert.Equal("UTC", payload.RootElement.GetProperty("start").GetProperty("timeZone").GetString());
        Assert.Equal("free", payload.RootElement.GetProperty("showAs").GetString());
        Assert.Equal("normal", payload.RootElement.GetProperty("importance").GetString());
        Assert.Equal("normal", payload.RootElement.GetProperty("sensitivity").GetString());
        Assert.Empty(payload.RootElement.GetProperty("categories").EnumerateArray());
        Assert.Empty(payload.RootElement.GetProperty("attendees").EnumerateArray());
        Assert.False(payload.RootElement.GetProperty("isReminderOn").GetBoolean());
        Assert.False(payload.RootElement.GetProperty("isOnlineMeeting").GetBoolean());
        Assert.Null(localEvent.TimeZoneId);
        Assert.Null(localEvent.SourceTimeZoneId);
        Assert.Null(localEvent.OriginalStartTimeZone);
        Assert.Null(localEvent.OriginalEndTimeZone);
    }

    [Fact]
    public async Task CalendarMismatch_Rejected()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var otherCalendarId = Guid.NewGuid();
        db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = otherCalendarId,
            UserId = UserId,
            Name = "Other",
            IsDefault = false
        });
        await db.SaveChangesAsync();

        var service = CreateService(db, new ScriptedHttpMessageHandler());

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(otherCalendarId), "instance", OpId);

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
    }

    [Fact]
    public async Task NonemptyRRule_Allowed_SendsGraphRecurrence()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);

        var draft = MakeDraft(calendarId) with { RRule = "FREQ=WEEKLY;COUNT=3" };
        var request = new OutlookWriteRequest(
            "create", bindingId, null, draft, "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("created", result.Status);
        var req = Assert.Single(handler.Requests);
        var body = await req.Content!.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.True(json.RootElement.TryGetProperty("recurrence", out var recurrence));
        var pattern = recurrence.GetProperty("pattern");
        Assert.Equal("weekly", pattern.GetProperty("type").GetString());
        var range = recurrence.GetProperty("range");
        Assert.Equal("numbered", range.GetProperty("type").GetString());
        Assert.Equal(3, range.GetProperty("numberOfOccurrences").GetInt32());
    }

    [Fact]
    public async Task Update_InstanceTarget_CorrectGraphId()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        await service.ExecuteAsync(UserId, request, default);

        var req = Assert.Single(handler.Requests);
        Assert.Contains("graph-event-1", req.RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task OriginalEventIdPointingAtAnotherEvent_IsRejectedBeforeGraph(string operation)
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId, firstEventId) = await SetupUpdateAsync(db, UserId);
        var secondEventId = Guid.NewGuid();
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = secondEventId,
            CalendarId = calendarId,
            Uid = "second@outlook",
            Title = "Second Event",
            DtStart = new DateTimeOffset(2026, 7, 8, 11, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero),
            Source = "outlook",
            Status = "CONFIRMED",
            OutlookEventId = "graph-event-2",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "singleInstance",
            OutlookEtag = "W/\"second-etag\""
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);
        var request = operation == "update"
            ? new OutlookWriteRequest(
                "update", bindingId, secondEventId, MakeDraft(calendarId),
                "instance", OpId, OriginalEventId: firstEventId)
            : new OutlookWriteRequest(
                "delete", bindingId, secondEventId, null,
                "instance", OpId, OriginalEventId: firstEventId);

        var ex = await Assert.ThrowsAsync<DomainException>(
            () => service.ExecuteAsync(UserId, request, default));

        Assert.Equal(02009, ex.ErrorCode);
        Assert.Contains("originalEventId", ex.Message);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
        Assert.Empty(await db.Set<OutlookWritebackOperationEntity>().ToListAsync());
        db.ChangeTracker.Clear();
        var first = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == firstEventId);
        var second = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == secondEventId);
        Assert.Equal("Original Title", first.Title);
        Assert.Equal("Second Event", second.Title);
        Assert.Null(first.DeletedAt);
        Assert.Null(second.DeletedAt);
    }

    [Fact]
    public async Task OriginalEventIdPointingAtNonMaster_IsRejectedBeforeGraph()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "delete",
            bindingId,
            Guid.NewGuid(),
            null,
            "instance",
            OpId,
            OriginalEventId: eventId,
            RecurrenceId: "2026-07-09T09:00:00.0000000Z");

        var ex = await Assert.ThrowsAsync<DomainException>(
            () => service.ExecuteAsync(UserId, request, default));

        Assert.Equal(02009, ex.ErrorCode);
        Assert.Contains("系列主事件", ex.Message);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task DeletedCalendar_RejectsWriteBeforeSyntheticFallback(string operation)
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var calendar = await db.Set<CalendarEntity>().SingleAsync(c => c.Id == calendarId);
        calendar.DeletedAt = new DateTimeOffset(2026, 7, 8, 0, 0, 0, TimeSpan.Zero);
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);
        var request = operation == "update"
            ? new OutlookWriteRequest(
                "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId)
            : new OutlookWriteRequest(
                "delete", bindingId, eventId, null, "instance", OpId);

        var ex = await Assert.ThrowsAsync<DomainException>(
            () => service.ExecuteAsync(UserId, request, default));

        Assert.Equal(02005, ex.ErrorCode);
        Assert.Contains("日历不存在", ex.Message);
        Assert.Empty(handler.Requests);
        db.ChangeTracker.Clear();
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
        Assert.Empty(await db.Set<OutlookWritebackOperationEntity>().ToListAsync());
    }

    [Fact]
    public async Task Update_SyntheticOccurrence_ResolvesOccurrenceId_PersistsException_NotMaster()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var syntheticOccurrenceId = SyntheticOccurrenceId(masterId, recurrenceId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceListJson);
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update",
            bindingId,
            syntheticOccurrenceId,
            MakeDraft(calendarId) with { Title = "Changed occurrence" },
            "instance",
            OpId,
            OriginalEventId: masterId,
            RecurrenceId: recurrenceId);

        var result = await service.ExecuteAsync(UserId, request, default);

        await AssertWriteStatusWithDiagnosticsAsync(db, result, "updated");
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("/graph-series-1/instances", handler.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        var patch = handler.Requests[2];
        Assert.Equal(HttpMethod.Patch, patch.Method);
        Assert.Contains("graph-occ-real-1", patch.RequestUri!.AbsoluteUri);
        Assert.DoesNotContain("/graph-series-1", patch.RequestUri!.AbsolutePath);
        Assert.Equal("W/\"occ-updated-etag\"", patch.Headers.IfMatch.ToString());

        db.ChangeTracker.Clear();
        var master = await db.Set<EventEntity>().IgnoreQueryFilters().SingleAsync(e => e.Id == masterId);
        Assert.Equal("Series Master", master.Title);
        var exception = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.OutlookEventId == "graph-occ-real-1");
        Assert.True(exception.IsException);
        Assert.False(exception.IsSeriesMaster);
        Assert.Equal(masterId, exception.SeriesMasterId);
        Assert.Equal(recurrenceId, exception.RecurrenceId);
        Assert.Equal("Changed occurrence", exception.Title);
        Assert.Null(exception.DeletedAt);
        Assert.True(master.UpdatedAt > DateTimeOffset.MinValue);

        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("completed", operation.State);
        Assert.Equal(exception.Id, operation.ResultEventId);
        Assert.Equal("available", operation.UndoState);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("instance")]
    public async Task Patch_StaleMasterAddressedOccurrenceReturnsOccurrenceSnapshot(string? scope)
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var master = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == masterId);
        master.UpdatedAt = new DateTimeOffset(2026, 7, 8, 8, 0, 0, TimeSpan.Zero);
        await db.SaveChangesAsync();
        var expectedUpdatedAt = master.UpdatedAt.AddTicks(-1);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceListJson);
        var service = CreateService(db, handler);
        var gateway = new OutlookCalendarWritebackGateway(db, service);
        using var patchJson = JsonDocument.Parse("{\"title\":\"Changed occurrence\"}");
        var patch = PatchEventRequest.Parse(patchJson.RootElement);

        var result = await gateway.PatchAsync(
            UserId,
            masterId,
            patch,
            scope,
            recurrenceId,
            masterId,
            OpId,
            Guid.NewGuid(),
            expectedEtag: null,
            expectedUpdatedAt: expectedUpdatedAt,
            ct: default);

        Assert.NotNull(result);
        Assert.Equal("conflict", result.Status);
        Assert.Equal(SyntheticOccurrenceId(masterId, recurrenceId), result.LatestEvent?.Id);
        Assert.Equal(masterId, result.LatestEvent?.SeriesMasterId);
        Assert.True(result.LatestEvent?.IsException == true);
        Assert.Equal(recurrenceId, result.LatestEvent?.RecurrenceId);
        Assert.Equal(
            new DateTimeOffset(2026, 7, 9, 9, 0, 0, TimeSpan.Zero),
            result.LatestEvent?.DtStart);
        Assert.Equal(1, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
    }

    [Fact]
    public async Task Update_SyntheticOccurrence_NotFound_ReturnsStructuredBatchFailureWithoutPatchingMaster()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"value":[]}""");
        var service = CreateService(db, handler);

        using var patchJson = JsonDocument.Parse("""{"title":"Must not update master"}""");
        var patch = PatchEventRequest.Parse(patchJson.RootElement);
        var request = new OutlookWriteRequest(
            "update",
            bindingId,
            SyntheticOccurrenceId(masterId, recurrenceId),
            null,
            "instance",
            OpId,
            OriginalEventId: masterId,
            RecurrenceId: recurrenceId,
            SparseBodyJson: patch.CanonicalJson);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("not-found", result.Status);
        Assert.Equal("GRAPH_EVENT_NOT_FOUND", result.ErrorCode);
        Assert.Equal(OpId, result.ClientOperationId);
        Assert.True(result.NoChangesApplied);
        var get = Assert.Single(handler.Requests);
        Assert.Contains("/graph-series-1/instances", get.RequestUri!.AbsoluteUri);

        db.ChangeTracker.Clear();
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("failed", operation.State);
        Assert.Equal("GRAPH_EVENT_NOT_FOUND", operation.ErrorCode);
        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal("failed", batch.Status);
        Assert.Contains("GRAPH_EVENT_NOT_FOUND", batch.ErrorsJson);

        var master = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == masterId);
        Assert.Equal("Series Master", master.Title);
        Assert.Null(master.DeletedAt);
        Assert.Empty(await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.SeriesMasterId == masterId && e.IsException)
            .ToListAsync());
    }

    [Fact]
    public async Task Update_SyntheticOccurrence_DoesNotMatchGraphOccurrenceOneSecondAway()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, _) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        const string requestedRecurrenceId = "2026-07-09T09:00:01Z";
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceListJson);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "update",
            bindingId,
            SyntheticOccurrenceId(masterId, requestedRecurrenceId),
            MakeDraft(calendarId),
            "instance",
            OpId,
            OriginalEventId: masterId,
            RecurrenceId: requestedRecurrenceId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("not-found", result.Status);
        Assert.Equal(1, handler.Requests.Count);
        Assert.Contains("/graph-series-1/instances", handler.Requests[0].RequestUri!.AbsoluteUri);
        Assert.DoesNotContain(handler.Requests, graphRequest => graphRequest.Method == HttpMethod.Patch);
    }

    [Theory]
    [InlineData("update", 403, "forbidden", "GRAPH_FORBIDDEN", 1)]
    [InlineData("update", 429, "error", "PROVIDER_RATE_LIMITED", 3)]
    [InlineData("update", 500, "error", "PROVIDER_UNAVAILABLE", 3)]
    [InlineData("delete", 403, "forbidden", "GRAPH_FORBIDDEN", 1)]
    [InlineData("delete", 429, "error", "PROVIDER_RATE_LIMITED", 3)]
    [InlineData("delete", 503, "error", "PROVIDER_UNAVAILABLE", 3)]
    public async Task SyntheticOccurrence_TargetResolutionFailure_IsStructuredBatchFailure(
        string operationName, int statusCode, string expectedStatus,
        string expectedErrorCode, int expectedGraphAttempts)
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var handler = new ScriptedHttpMessageHandler();
        for (var attempt = 0; attempt < expectedGraphAttempts; attempt++)
            handler.Enqueue((HttpStatusCode)statusCode);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            operationName,
            bindingId,
            SyntheticOccurrenceId(masterId, recurrenceId),
            operationName == "update" ? MakeDraft(calendarId) : null,
            "instance",
            OpId,
            OriginalEventId: masterId,
            RecurrenceId: recurrenceId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(expectedErrorCode, result.ErrorCode);
        Assert.Equal(OpId, result.ClientOperationId);
        Assert.True(result.NoChangesApplied);
        Assert.Equal(expectedGraphAttempts, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.All(handler.Requests, r =>
            Assert.Contains("/graph-series-1/instances", r.RequestUri!.AbsoluteUri));

        db.ChangeTracker.Clear();
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("failed", operation.State);
        Assert.Equal(expectedErrorCode, operation.ErrorCode);
        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal("failed", batch.Status);
        Assert.Contains(expectedErrorCode, batch.ErrorsJson);

        var master = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == masterId);
        Assert.Equal("Series Master", master.Title);
        Assert.Null(master.DeletedAt);
        Assert.Empty(await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.SeriesMasterId == masterId && e.IsException)
            .ToListAsync());
    }

    [Fact]
    public async Task SyntheticOccurrence_TargetResolutionTimeout_IsStructuredPreflightFailure()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueTimeout();
        handler.EnqueueTimeout();
        handler.EnqueueTimeout();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete",
            bindingId,
            SyntheticOccurrenceId(masterId, recurrenceId),
            null,
            "instance",
            OpId,
            OriginalEventId: masterId,
            RecurrenceId: recurrenceId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("error", result.Status);
        Assert.Equal("PROVIDER_TIMEOUT", result.ErrorCode);
        Assert.Equal(OpId, result.ClientOperationId);
        Assert.True(result.NoChangesApplied);
        Assert.Contains("尚未写入任何内容", result.UserMessage);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));

        db.ChangeTracker.Clear();
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("failed", operation.State);
        Assert.Equal("PROVIDER_TIMEOUT", operation.ErrorCode);
        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal("failed", batch.Status);
        Assert.Contains("PROVIDER_TIMEOUT", batch.ErrorsJson);
    }

    [Fact]
    public async Task Update_SyntheticOccurrence_UsesRecurrenceIdFromDraftBody()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceListJson);
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update",
            bindingId,
            SyntheticOccurrenceId(masterId, recurrenceId),
            MakeDraft(calendarId) with
            {
                Title = "Changed occurrence",
                RecurrenceId = recurrenceId
            },
            "instance",
            OpId,
            OriginalEventId: masterId);

        var result = await service.ExecuteAsync(UserId, request, default);

        await AssertWriteStatusWithDiagnosticsAsync(db, result, "updated");
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("/graph-series-1/instances", handler.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.Contains("graph-occ-real-1", handler.Requests[2].RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Update_SeriesMaster_InstanceScopeWithoutRecurrenceId_RejectedBeforeGraph()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, _) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update",
            bindingId,
            masterId,
            MakeDraft(calendarId),
            "instance",
            OpId);

        var ex = await Assert.ThrowsAsync<DomainException>(
            () => service.ExecuteAsync(UserId, request, default));

        Assert.Equal(02009, ex.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    [Fact]
    public async Task Delete_SyntheticOccurrence_DeletesOccurrence_AndCancelsLocalException_NotMaster()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var syntheticOccurrenceId = SyntheticOccurrenceId(masterId, recurrenceId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceListJson);
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        handler.Enqueue(HttpStatusCode.NoContent);
        var timeProvider = new StubTimeProvider
        {
            UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero)
        };
        var service = CreateService(db, handler, timeProvider: timeProvider);

        var request = new OutlookWriteRequest(
            "delete",
            bindingId,
            syntheticOccurrenceId,
            null,
            "instance",
            OpId,
            OriginalEventId: masterId,
            RecurrenceId: recurrenceId);

        var result = await service.ExecuteAsync(UserId, request, default);

        await AssertWriteStatusWithDiagnosticsAsync(db, result, "deleted");
        Assert.False(result.UndoAvailable);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        var delete = handler.Requests[2];
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.Contains("graph-occ-real-1", delete.RequestUri!.AbsoluteUri);
        Assert.DoesNotContain("/graph-series-1", delete.RequestUri!.AbsolutePath);
        Assert.Equal("W/\"occ-updated-etag\"", delete.Headers.IfMatch.ToString());

        db.ChangeTracker.Clear();
        var master = await db.Set<EventEntity>().IgnoreQueryFilters().SingleAsync(e => e.Id == masterId);
        Assert.Null(master.DeletedAt);
        Assert.Equal("Series Master", master.Title);

        var exception = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.OutlookEventId == "graph-occ-real-1");
        Assert.True(exception.IsException);
        Assert.Equal(masterId, exception.SeriesMasterId);
        Assert.Equal(recurrenceId, exception.RecurrenceId);
        Assert.Equal("CANCELLED", exception.Status);
        Assert.Null(exception.DeletedAt);

        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("completed", operation.State);
        Assert.Equal("unavailable", operation.UndoState);
        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal(1, batch.UpdatedCount);
        using var perCalendar = JsonDocument.Parse(batch.PerCalendarJson);
        Assert.Equal(1, perCalendar.RootElement[0].GetProperty("deletedCount").GetInt32());
    }

    [Fact]
    public async Task Update_ExistingOccurrenceException_UsesItsGraphId_WithoutInstanceLookup()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var master = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == masterId);
        var expectedMasterUpdatedAt = new DateTimeOffset(2026, 7, 8, 8, 0, 0, TimeSpan.Zero);
        master.UpdatedAt = expectedMasterUpdatedAt;
        var exceptionId = Guid.NewGuid();
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = exceptionId,
            CalendarId = calendarId,
            Uid = "ical-series",
            Title = "Existing exception",
            DtStart = new DateTimeOffset(2026, 7, 9, 11, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 7, 9, 12, 0, 0, TimeSpan.Zero),
            Source = "outlook",
            Status = "CONFIRMED",
            IsException = true,
            SeriesMasterId = masterId,
            RecurrenceId = recurrenceId,
            OutlookEventId = "graph-occ-real-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "exception",
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEtag = "W/\"occ-etag\"",
            UpdatedAt = expectedMasterUpdatedAt.AddMinutes(1)
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        var service = CreateService(db, handler);
        using var patchJson = JsonDocument.Parse("""{"title":"Updated occurrence"}""");
        var sparsePatch = PatchEventRequest.Parse(patchJson.RootElement);

        var request = new OutlookWriteRequest(
            "update",
            bindingId,
            SyntheticOccurrenceId(masterId, recurrenceId),
            null,
            "instance",
            OpId,
            OriginalEventId: masterId,
            RecurrenceId: recurrenceId,
            ExpectedUpdatedAt: expectedMasterUpdatedAt,
            SparseBodyJson: sparsePatch.CanonicalJson);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Contains("graph-occ-real-1", handler.Requests[0].RequestUri!.AbsoluteUri);
        var patch = handler.Requests[1];
        Assert.Contains("graph-occ-real-1", patch.RequestUri!.AbsoluteUri);
        Assert.Equal("W/\"occ-updated-etag\"", patch.Headers.IfMatch.ToString());
        Assert.Equal(exceptionId, result.Event!.Id);
        Assert.True(master.UpdatedAt > expectedMasterUpdatedAt);

        var staleRetry = request with { ClientOperationId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee") };
        var staleConflict = await service.ExecuteAsync(UserId, staleRetry, default);
        Assert.Equal("conflict", staleConflict.Status);
        Assert.Equal("CONFLICT", staleConflict.ErrorCode);
        Assert.True(staleConflict.NoChangesApplied);
        Assert.Equal(exceptionId, staleConflict.LatestEvent?.Id);
        Assert.Equal("Changed occurrence", staleConflict.LatestEvent?.Title);
        Assert.NotNull(staleConflict.OutlookSyncBatchId);
        Assert.Equal(2, handler.Requests.Count);
        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        Assert.Equal(2, batches.Count);
        var conflictBatch = batches.Single(batch => batch.Id == staleConflict.OutlookSyncBatchId);
        Assert.Equal("failed", conflictBatch.Status);
        Assert.Equal(1, conflictBatch.ConflictCount);
        var conflictOperation = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(operation => operation.ClientOperationId == staleRetry.ClientOperationId);
        Assert.Equal("conflict", conflictOperation.State);
        Assert.Equal(conflictBatch.Id, conflictOperation.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Update_SeriesTarget_UsesMasterId()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var eventId = Guid.NewGuid();
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = eventId,
            CalendarId = calendarId,
            Uid = "series-event",
            Title = "Series Event",
            DtStart = DateTimeOffset.UtcNow,
            DtEnd = DateTimeOffset.UtcNow.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occurrence-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, MasterUpdateResponseJson());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "series", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        var req = Assert.Single(handler.Requests);
        Assert.Contains("graph-series-1", req.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Update_SeriesSparseTitleOnStoredException_PreservesOmittedMasterPimFields()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var master = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == masterId);
        var masterFileId = Guid.NewGuid();
        var exceptionFileId = Guid.NewGuid();
        var fileProvider = new FileProviderEntity
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            Provider = "onedrive",
            AccountId = "series-patch-test-account",
            Status = "connected"
        };
        db.Set<FileProviderEntity>().Add(fileProvider);
        db.Set<FileItemEntity>().AddRange(
            new FileItemEntity
            {
                Id = masterFileId,
                ProviderId = fileProvider.Id,
                Provider = fileProvider,
                Name = "Master.pdf",
                ExternalFileId = "master-file",
                ItemType = "file"
            },
            new FileItemEntity
            {
                Id = exceptionFileId,
                ProviderId = fileProvider.Id,
                Provider = fileProvider,
                Name = "Occurrence.pdf",
                ExternalFileId = "occurrence-file",
                ItemType = "file"
            });
        var masterAttachment = new EventAttachmentReferenceDto(
            "pimFile", masterFileId.ToString("D"), "Master.pdf");
        var exceptionAttachment = new EventAttachmentReferenceDto(
            "pimFile", exceptionFileId.ToString("D"), "Occurrence.pdf");
        master.IsMuted = false;
        master.AttachmentReferencesJson = EventFieldCodec.SerializeAttachments([masterAttachment]);

        var exceptionId = Guid.NewGuid();
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = exceptionId,
            CalendarId = calendarId,
            Uid = "ical-series",
            Title = "Stored occurrence exception",
            DtStart = new DateTimeOffset(2026, 7, 9, 11, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 7, 9, 12, 0, 0, TimeSpan.Zero),
            Source = "outlook",
            Status = "CONFIRMED",
            IsMuted = true,
            AttachmentReferencesJson = EventFieldCodec.SerializeAttachments([exceptionAttachment]),
            IsException = true,
            SeriesMasterId = masterId,
            RecurrenceId = recurrenceId,
            OutlookEventId = "graph-occ-real-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "exception",
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEtag = "W/\"occ-etag\""
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, MasterUpdateResponseJson());
        var service = CreateService(db, handler);
        using var patchJson = JsonDocument.Parse("{\"title\":\"Updated series title\"}");
        var patch = PatchEventRequest.Parse(patchJson.RootElement);
        var request = new OutlookWriteRequest(
            "update", bindingId, exceptionId, null, "series", OpId,
            ExpectedEtag: "W/\"master-etag\"",
            RecurrenceId: recurrenceId,
            SparseBodyJson: patch.CanonicalJson);

        var result = await service.ExecuteAsync(UserId, request, default);

        await AssertWriteStatusWithDiagnosticsAsync(db, result, "updated");
        Assert.Equal(masterId, result.Event!.Id);
        var graphPatch = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Patch, graphPatch.Method);
        Assert.Contains("graph-series-1", graphPatch.RequestUri!.AbsoluteUri);
        using var graphPayload = JsonDocument.Parse(await graphPatch.Content!.ReadAsStringAsync());
        Assert.Equal(new[] { "subject" }, graphPayload.RootElement.EnumerateObject()
            .Select(property => property.Name).ToArray());
        Assert.Equal("Updated series title", graphPayload.RootElement.GetProperty("subject").GetString());

        db.ChangeTracker.Clear();
        var storedMaster = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == masterId);
        Assert.False(storedMaster.IsMuted);
        Assert.Equal(masterFileId.ToString("D"), Assert.Single(
            EventFieldCodec.DeserializeAttachments(storedMaster.AttachmentReferencesJson)).Id);
        var storedException = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == exceptionId);
        Assert.True(storedException.IsMuted);
        Assert.Equal(exceptionFileId.ToString("D"), Assert.Single(
            EventFieldCodec.DeserializeAttachments(storedException.AttachmentReferencesJson)).Id);
    }

    [Fact]
    public async Task Update_Series412OnStoredExceptionReturnsMasterSnapshot()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var masterId = Guid.NewGuid();
        var exceptionId = Guid.NewGuid();
        var masterUpdatedAt = new DateTimeOffset(2026, 7, 8, 8, 0, 0, TimeSpan.Zero);
        var exceptionUpdatedAt = masterUpdatedAt.AddHours(2);
        var recurrenceId = new DateTimeOffset(2026, 7, 9, 9, 0, 0, TimeSpan.Zero).ToString("O");
        var masterAttachment = new EventAttachmentReferenceDto("pimFile", "master-local-file", "Master.pdf");
        db.Set<EventEntity>().AddRange(
            new EventEntity
            {
                Id = masterId,
                CalendarId = calendarId,
                Uid = "ical-series",
                Title = "Stored master snapshot",
                DtStart = new DateTimeOffset(2026, 7, 8, 9, 0, 0, TimeSpan.Zero),
                DtEnd = new DateTimeOffset(2026, 7, 8, 10, 0, 0, TimeSpan.Zero),
                Source = "outlook",
                Status = "CONFIRMED",
                IsSeriesMaster = true,
                RRule = "FREQ=DAILY;COUNT=5",
                IsMuted = true,
                AttachmentReferencesJson = EventFieldCodec.SerializeAttachments([masterAttachment]),
                UpdatedAt = masterUpdatedAt,
                OutlookEventId = "graph-series-1",
                OutlookCalendarBindingId = bindingId,
                OutlookConnectionId = connectionId,
                OutlookEventType = "seriesMaster",
                OutlookEtag = "W/\"master-etag\""
            },
            new EventEntity
            {
                Id = exceptionId,
                CalendarId = calendarId,
                Uid = "ical-series",
                Title = "Stored exception snapshot",
                DtStart = new DateTimeOffset(2026, 7, 9, 11, 0, 0, TimeSpan.Zero),
                DtEnd = new DateTimeOffset(2026, 7, 9, 12, 0, 0, TimeSpan.Zero),
                Source = "outlook",
                Status = "CONFIRMED",
                IsException = true,
                SeriesMasterId = masterId,
                RecurrenceId = recurrenceId,
                IsMuted = false,
                UpdatedAt = exceptionUpdatedAt,
                OutlookEventId = "graph-occ-real-1",
                OutlookSeriesMasterId = "graph-series-1",
                OutlookCalendarBindingId = bindingId,
                OutlookConnectionId = connectionId,
                OutlookEventType = "exception",
                OutlookEtag = "W/\"exception-etag\""
            });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.OK, MasterUpdateResponseJson("graph-series-1", "latest-master-etag"));
        handler.Enqueue(HttpStatusCode.OK, "{\"value\":[]}");
        var service = CreateService(db, handler);
        using var patchJson = JsonDocument.Parse("{\"title\":\"Requested series title\"}");
        var patch = PatchEventRequest.Parse(patchJson.RootElement);
        var request = new OutlookWriteRequest(
            "update", bindingId, exceptionId, null, "series", OpId,
            ExpectedEtag: "W/\"stale-master-etag\"",
            SparseBodyJson: patch.CanonicalJson);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("conflict", result.Status);
        Assert.True(result.NoChangesApplied);
        var latestEvent = Assert.IsType<EventResponse>(result.LatestEvent);
        Assert.Equal(masterId, latestEvent.Id);
        Assert.Equal("Updated Master", latestEvent.Title);
        Assert.Equal(masterUpdatedAt, latestEvent.UpdatedAt);
        Assert.True(latestEvent.IsSeriesMaster);
        Assert.False(latestEvent.IsException);
        Assert.True(latestEvent.IsMuted);
        Assert.Equal(masterAttachment.Id, Assert.Single(latestEvent.AttachmentReferences ?? []).Id);
        Assert.Equal("latest-master-etag", result.LatestEtag);
        Assert.Equal(result.LatestEtag, latestEvent.OutlookEtag);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Patch, handler.Requests[0].Method);
        Assert.Contains("/events/graph-series-1", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.Contains("/events/graph-series-1", handler.Requests[1].RequestUri!.AbsolutePath);

        db.ChangeTracker.Clear();
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal(batch.Id, result.OutlookSyncBatchId);
        Assert.Equal(batch.Id, operation.OutlookSyncBatchId);
        Assert.Equal("conflict", operation.State);
        Assert.Equal(1, batch.ConflictCount);
        Assert.Equal("Stored master snapshot", (await db.Set<EventEntity>()
            .SingleAsync(entity => entity.Id == masterId)).Title);
        Assert.Equal("Stored exception snapshot", (await db.Set<EventEntity>()
            .SingleAsync(entity => entity.Id == exceptionId)).Title);
    }

    [Fact]
    public async Task Update_SeriesOccurrence_IfMatchUsesLatestGraphMasterEtagWhenNoExplicitEtag()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        SeedSeriesMasterAndOccurrence(db, connectionId, bindingId, calendarId);
        await db.SaveChangesAsync();
        var occurrence = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstAsync(e => e.OutlookEventId == "graph-occ-1");

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(
            HttpStatusCode.OK,
            MasterUpdateResponseJson("graph-series-1", "graph-latest-master-etag"));
        handler.Enqueue(
            HttpStatusCode.OK,
            MasterUpdateResponseJson("graph-series-1", "graph-updated-master-etag"));
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, occurrence.Id, MakeDraft(calendarId), "series", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Contains("graph-series-1", handler.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Equal(HttpMethod.Patch, handler.Requests[1].Method);
        Assert.Equal("graph-latest-master-etag", handler.Requests[1].Headers.IfMatch.ToString());
    }

    [Fact]
    public async Task Update_SeriesOccurrence_ExplicitEtagIsNeverSilentlyReplaced()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        SeedSeriesMasterAndOccurrence(db, connectionId, bindingId, calendarId);
        await db.SaveChangesAsync();
        var occurrence = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstAsync(e => e.OutlookEventId == "graph-occ-1");

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, MasterUpdateResponseJson("graph-series-1"));
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, occurrence.Id, MakeDraft(calendarId), "series", OpId,
            ExpectedEtag: "W/\"caller-saw-this-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        var req = Assert.Single(handler.Requests);
        Assert.Equal("W/\"caller-saw-this-etag\"", req.Headers.IfMatch.ToString());
    }

    [Fact]
    public async Task Delete_SeriesOccurrence_IfMatchUsesLatestGraphMasterEtagWhenNoExplicitEtag()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        SeedSeriesMasterAndOccurrence(db, connectionId, bindingId, calendarId);
        await db.SaveChangesAsync();
        var occurrence = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstAsync(e => e.OutlookEventId == "graph-occ-1");

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(
            HttpStatusCode.OK,
            MasterUpdateResponseJson("graph-series-1", "graph-latest-master-etag"));
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, occurrence.Id, null, "series", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", result.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Contains("graph-series-1", handler.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Equal(HttpMethod.Delete, handler.Requests[1].Method);
        Assert.Equal("graph-latest-master-etag", handler.Requests[1].Headers.IfMatch.ToString());
    }

    [Fact]
    public async Task Delete_SeriesOccurrence_ExplicitEtagSkipsGraphPreReadAndUsesExactIfMatch()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        SeedSeriesMasterAndOccurrence(db, connectionId, bindingId, calendarId);
        await db.SaveChangesAsync();
        var occurrence = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstAsync(e => e.OutlookEventId == "graph-occ-1");

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "delete", bindingId, occurrence.Id, null, "series", OpId,
            ExpectedEtag: "W/\"caller-saw-this-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", result.Status);
        var graphRequest = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, graphRequest.Method);
        Assert.Equal("W/\"caller-saw-this-etag\"", graphRequest.Headers.IfMatch.ToString());
    }

    [Fact]
    public async Task Update_SeriesOccurrence_NoLocalMasterRow_FallsBackToRequestEtag()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var occurrenceId = Guid.NewGuid();
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = occurrenceId,
            CalendarId = calendarId,
            Uid = "occ",
            Title = "Occurrence",
            DtStart = DateTimeOffset.UtcNow,
            DtEnd = DateTimeOffset.UtcNow.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, MasterUpdateResponseJson("graph-series-1"));
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, occurrenceId, MakeDraft(calendarId), "series", OpId,
            ExpectedEtag: "W/\"occ-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        var req = Assert.Single(handler.Requests);
        Assert.Contains("graph-series-1", req.RequestUri!.AbsoluteUri);
        Assert.Equal("W/\"occ-etag\"", req.Headers.IfMatch.ToString());
    }

    [Fact]
    public async Task Update_SeriesOccurrence_SoftDeletedMasterRow_UsesLatestGraphMasterEtag()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        SeedSeriesMasterAndOccurrence(db, connectionId, bindingId, calendarId);
        await db.SaveChangesAsync();
        var master = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstAsync(e => e.OutlookEventId == "graph-series-1");
        master.DeletedAt = DateTimeOffset.UtcNow.AddDays(-1);
        master.DeletedByOperationId = Guid.NewGuid();
        master.DeletedByOperationKind = "outlook-writeback";
        await db.SaveChangesAsync();
        var occurrence = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstAsync(e => e.OutlookEventId == "graph-occ-1");

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(
            HttpStatusCode.OK,
            MasterUpdateResponseJson("graph-series-1", "graph-latest-master-etag"));
        handler.Enqueue(
            HttpStatusCode.OK,
            MasterUpdateResponseJson("graph-series-1", "graph-updated-master-etag"));
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, occurrence.Id, MakeDraft(calendarId), "series", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Contains("graph-series-1", handler.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Equal(HttpMethod.Patch, handler.Requests[1].Method);
        Assert.Equal("graph-latest-master-etag", handler.Requests[1].Headers.IfMatch.ToString());
    }

    [Fact]
    public async Task Delete_SeriesTarget_SoftDeletesMasterAndOccurrences()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var masterId = Guid.NewGuid();
        var occId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = masterId,
            CalendarId = calendarId,
            Uid = "master",
            Title = "Series Master",
            DtStart = now,
            DtEnd = now.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-series-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "seriesMaster"
        });
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = occId,
            CalendarId = calendarId,
            Uid = "occ",
            Title = "Occurrence",
            DtStart = now.AddDays(1),
            DtEnd = now.AddDays(1).AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, masterId, null, "series", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("deleted", result.Status);

        var deleted = await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.DeletedAt != null && e.OutlookCalendarBindingId == bindingId)
            .ToListAsync();
        Assert.Equal(2, deleted.Count);
    }

    [Fact]
    public async Task InstanceScope_DoesNotUseSeriesMasterId()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var eventId = Guid.NewGuid();
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = eventId,
            CalendarId = calendarId,
            Uid = "instance",
            Title = "Instance",
            DtStart = DateTimeOffset.UtcNow,
            DtEnd = DateTimeOffset.UtcNow.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-instance-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        await service.ExecuteAsync(UserId, request, default);

        var req = Assert.Single(handler.Requests);
        Assert.Contains("graph-instance-1", req.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task SeriesUpdate_DoesNotReplaceOccurrenceRowGraphId()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var occId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = occId,
            CalendarId = calendarId,
            Uid = "occ",
            Title = "Occurrence",
            DtStart = now,
            DtEnd = now.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, MasterUpdateResponseJson("graph-series-1"));
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, occId, MakeDraft(calendarId), "series", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("updated", result.Status);

        var occ = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == occId);
        Assert.Equal("graph-occ-1", occ.OutlookEventId);
    }

    [Fact]
    public async Task BatchConfirmationCount_ZeroAndNoBodyInJson()
    {
        // Create success
        {
            await using var db = CreateDb(
                $"writeback-batch-confirmation-create-{Guid.NewGuid():N}", SharedDatabaseRoot);
            var (_, bid, cid) = await SetupStandardAsync(db, UserId);
            var h = new ScriptedHttpMessageHandler();
            h.Enqueue(HttpStatusCode.Created, GraphEventJson);
            var s = CreateService(db, h);
            await s.ExecuteAsync(UserId, new OutlookWriteRequest(
                "create", bid, null, MakeDraft(cid), "instance", Guid.NewGuid()), default);
            var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
            Assert.Equal(0, batch.ConfirmationCount);
            Assert.DoesNotContain(DescriptionSecret, batch.PerCalendarJson);
            Assert.DoesNotContain(DescriptionSecret, batch.ErrorsJson);
        }

        // Update conflict
        {
            await using var db = CreateDb(
                $"writeback-batch-confirmation-update-{Guid.NewGuid():N}", SharedDatabaseRoot);
            var (_, bid, cid, eid) = await SetupUpdateAsync(db, UserId);
            var h = new ScriptedHttpMessageHandler();
            h.Enqueue(HttpStatusCode.PreconditionFailed);
            h.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
            var s = CreateService(db, h);
            await s.ExecuteAsync(UserId, new OutlookWriteRequest(
                "update", bid, eid, MakeDraft(cid), "instance", Guid.NewGuid(),
                ExpectedEtag: "W/\"e\""), default);
            var batch = await db.Set<OutlookSyncBatchEntity>().OrderByDescending(b => b.StartedAt).FirstAsync();
            Assert.Equal(0, batch.ConfirmationCount);
            Assert.DoesNotContain(DescriptionSecret, batch.PerCalendarJson);
            Assert.DoesNotContain(DescriptionSecret, batch.ErrorsJson);
        }

        // Delete fail
        {
            await using var db = CreateDb(
                $"writeback-batch-confirmation-delete-{Guid.NewGuid():N}", SharedDatabaseRoot);
            var (_, bid, _, eid) = await SetupUpdateAsync(db, UserId);
            var h = new ScriptedHttpMessageHandler();
            h.Enqueue(HttpStatusCode.InternalServerError);
            var s = CreateService(db, h);
            try { await s.ExecuteAsync(UserId, new OutlookWriteRequest(
                "delete", bid, eid, null, "instance", Guid.NewGuid(),
                ExpectedEtag: "W/\"e\""), default); } catch { }
            var batch = await db.Set<OutlookSyncBatchEntity>().OrderByDescending(b => b.StartedAt).FirstAsync();
            Assert.Equal(0, batch.ConfirmationCount);
            Assert.DoesNotContain(DescriptionSecret, batch.ErrorsJson);
        }
    }

    [Fact]
    public async Task SecondUnauthorized_ReturnsReauth_UpdatesConnection_LocalUnchanged()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Unauthorized);
        handler.Enqueue(HttpStatusCode.Unauthorized);
        var tokens = new FakeOutlookAccessTokenProvider();
        var service = CreateService(db, handler, tokens);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.NotNull(result);
        Assert.Equal("reauth-required", result.Status);
        Assert.NotNull(result.ErrorCode);

        var conn = await db.Set<OutlookConnectionEntity>().FirstAsync();
        Assert.Equal("reauth-required", conn.Status);
        Assert.Equal("interaction-required", conn.TokenHealth);
        Assert.NotNull(conn.LastError);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Equal("Original Title", stored.Title);
        Assert.Null(stored.DeletedAt);

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
    }

    [Fact]
    public async Task Create_NonemptyEventId_Rejected()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var service = CreateService(db, new ScriptedHttpMessageHandler());

        var request = new OutlookWriteRequest(
            "create", bindingId, Guid.NewGuid(), MakeDraft(calendarId), "instance", OpId);

        await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
    }

    [Fact]
    public async Task Delete_MissingExpectedEtag_ReadsLatestGraphEtagBeforeDelete()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", result.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Delete, handler.Requests[1].Method);
        Assert.Equal("latest-etag", handler.Requests[1].Headers.IfMatch.ToString());
    }

    // ---------- Fix 1: Exact batch ownership and reauthentication ----------

    [Fact]
    public async Task UpdateReauth_ExactBatchFailed_UnrelatedNewerNormalBatchUnchanged()
    {
        await using var db = CreateDb();
        var timeProvider = new StubTimeProvider { UtcNowValue = DateTimeOffset.UtcNow };
        var (connectionId, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);

        var unrelatedBatch = new OutlookSyncBatchEntity
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            ConnectionId = connectionId,
            Provider = "outlook",
            Mode = "normal",
            Status = "running",
            StartedAt = timeProvider.UtcNowValue.AddHours(1)
        };
        db.Set<OutlookSyncBatchEntity>().Add(unrelatedBatch);
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Unauthorized);
        handler.Enqueue(HttpStatusCode.Unauthorized);
        var tokens = new FakeOutlookAccessTokenProvider();
        var service = CreateService(db, handler, tokens, timeProvider);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("reauth-required", result.Status);

        var unrelated = await db.Set<OutlookSyncBatchEntity>()
            .FirstAsync(b => b.Id == unrelatedBatch.Id);
        Assert.Equal("running", unrelated.Status);

        var conn = await db.Set<OutlookConnectionEntity>().FirstAsync();
        Assert.Equal("reauth-required", conn.Status);
        Assert.NotNull(conn.LastError);
    }

    [Fact]
    public async Task CreateReauth_ExactBatchFailed()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Unauthorized);
        handler.Enqueue(HttpStatusCode.Unauthorized);
        var tokens = new FakeOutlookAccessTokenProvider();
        var service = CreateService(db, handler, tokens);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("reauth-required", result.Status);
        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal("writeback", batch.Mode);
        Assert.Equal(0, batch.ConfirmationCount);

        var conn = await db.Set<OutlookConnectionEntity>().FirstAsync();
        Assert.Equal("reauth-required", conn.Status);
        Assert.Null(await db.Set<EventEntity>().FirstOrDefaultAsync());
    }

    // ---------- Fix 2: Reauth/cancellation during 412 recovery ----------

    [Fact]
    public async Task Update412ThenDouble401_ReauthPropagates_ConnectionReauthBatchFailed()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.Unauthorized);
        handler.Enqueue(HttpStatusCode.Unauthorized);
        var tokens = new FakeOutlookAccessTokenProvider();
        var service = CreateService(db, handler, tokens);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("reauth-required", result.Status);
        Assert.Equal("REAUTH_REQUIRED", result.ErrorCode);

        var conn = await db.Set<OutlookConnectionEntity>().FirstAsync();
        Assert.Equal("reauth-required", conn.Status);
        Assert.Equal("interaction-required", conn.TokenHealth);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Equal("Original Title", stored.Title);
        Assert.Null(stored.DeletedAt);

        Assert.False(await db.AuditLogs.AnyAsync());

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
        Assert.NotNull(batch.ErrorSummary);
    }

    // ---------- Fix 3: Cancellation and post-Graph persistence ----------

    [Fact]
    public async Task Create_GraphTimeout_ReturnsStructuredUnknownRetryReceipt()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueTimeout();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", result.Status);
        Assert.Equal("PROVIDER_TIMEOUT", result.ErrorCode);
        Assert.Equal(OpId, result.ClientOperationId);
        Assert.False(result.NoChangesApplied);
        Assert.Contains("clientOperationId", result.UserMessage);

        Assert.False(await db.Set<EventEntity>().AnyAsync());
        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
        Assert.NotNull(batch.FinishedAt);
        Assert.Equal(batch.Id, result.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Update_GraphTimeout_ReturnsStructuredUnknownRetryReceipt()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueTimeout();
        var service = CreateService(db, handler);

        var snapshot = await SnapshotEventWriteStateAsync(db, eventId);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", result.Status);
        Assert.Equal("PROVIDER_TIMEOUT", result.ErrorCode);
        Assert.Equal(OpId, result.ClientOperationId);
        Assert.False(result.NoChangesApplied);

        db.ChangeTracker.Clear();
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Equal(snapshot.Title, stored.Title);

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.NotNull(batch.FinishedAt);
        Assert.Equal(batch.Id, result.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Update_UnknownWrite_ReconcilesMatchingGraphPayloadWithoutSecondPatch()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var draft = MakeDraft(calendarId);
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueTimeout();
        handler.Enqueue(HttpStatusCode.OK, GraphEventMatchingDraftJson(draft));
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, draft, "instance", OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var unknown = await service.ExecuteAsync(UserId, request, default);
        var recovered = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", unknown.Status);
        Assert.Equal("updated", recovered.Status);
        Assert.Equal(unknown.OutlookSyncBatchId, recovered.OutlookSyncBatchId);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Patch, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("completed", operation.State);
        Assert.Equal(unknown.OutlookSyncBatchId, operation.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Update_UnknownWrite_ReconcilesPersistedExceptionOnlyForItsMasterAndRecurrence()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var master = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == masterId);
        master.UpdatedAt = new DateTimeOffset(2026, 7, 8, 8, 0, 0, TimeSpan.Zero);
        var exceptionId = Guid.NewGuid();
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = exceptionId,
            CalendarId = calendarId,
            Uid = "ical-series",
            Title = "Changed occurrence",
            DtStart = new DateTimeOffset(2026, 7, 9, 11, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 7, 9, 12, 0, 0, TimeSpan.Zero),
            Source = "outlook",
            Status = "CONFIRMED",
            IsException = true,
            SeriesMasterId = masterId,
            RecurrenceId = recurrenceId,
            OutlookEventId = "graph-occ-real-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "exception",
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEtag = "W/\"occ-etag\""
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueTimeout();
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        var service = CreateService(db, handler);
        using var patchJson = JsonDocument.Parse("{\"title\":\"Changed occurrence\"}");
        var request = new OutlookWriteRequest(
            "update", bindingId, SyntheticOccurrenceId(masterId, recurrenceId), MakeDraft(calendarId),
            "instance", OpId, ExpectedEtag: "W/\"occ-etag\"",
            OriginalEventId: masterId, RecurrenceId: recurrenceId,
            ExpectedUpdatedAt: master.UpdatedAt,
            SparseBodyJson: PatchEventRequest.Parse(patchJson.RootElement).CanonicalJson);

        var unknown = await service.ExecuteAsync(UserId, request, default);
        var recovered = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", unknown.Status);
        Assert.Equal("updated", recovered.Status);
        Assert.Equal(unknown.OutlookSyncBatchId, recovered.OutlookSyncBatchId);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Patch, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        var storedException = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == exceptionId);
        Assert.Equal(masterId, storedException.SeriesMasterId);
        Assert.Equal(recurrenceId, storedException.RecurrenceId);
        Assert.True(master.UpdatedAt > request.ExpectedUpdatedAt);
    }

    [Fact]
    public async Task Update_UnknownWrite_ChangedPersistedExceptionIdentityRemainsUnknown()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var (masterId, recurrenceId) = await SeedSyntheticOccurrenceSeriesAsync(
            db, connectionId, bindingId, calendarId);
        var exceptionId = Guid.NewGuid();
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = exceptionId,
            CalendarId = calendarId,
            Uid = "ical-series",
            Title = "Changed occurrence",
            DtStart = new DateTimeOffset(2026, 7, 9, 11, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 7, 9, 12, 0, 0, TimeSpan.Zero),
            Source = "outlook",
            Status = "CONFIRMED",
            IsException = true,
            SeriesMasterId = masterId,
            RecurrenceId = recurrenceId,
            OutlookEventId = "graph-occ-real-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "exception",
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEtag = "W/\"occ-etag\""
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueTimeout();
        handler.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        var service = CreateService(db, handler);
        using var patchJson = JsonDocument.Parse("{\"title\":\"Changed occurrence\"}");
        var request = new OutlookWriteRequest(
            "update", bindingId, exceptionId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"occ-etag\"", OriginalEventId: masterId,
            RecurrenceId: recurrenceId,
            SparseBodyJson: PatchEventRequest.Parse(patchJson.RootElement).CanonicalJson);

        var unknown = await service.ExecuteAsync(UserId, request, default);
        var storedException = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == exceptionId);
        storedException.RecurrenceId = "2026-07-16T09:00:00.0000000+00:00";
        await db.SaveChangesAsync();

        var unresolved = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", unknown.Status);
        Assert.Equal("unknown", unresolved.Status);
        Assert.Equal(unknown.OutlookSyncBatchId, unresolved.OutlookSyncBatchId);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Patch, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.Equal("2026-07-16T09:00:00.0000000+00:00", storedException.RecurrenceId);
        Assert.Equal("unknown", (await db.Set<OutlookWritebackOperationEntity>().SingleAsync()).State);
    }

    [Fact]
    public async Task Update_UnknownWrite_MismatchingGraphPayloadRemainsUnknownWithoutSecondPatch()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueTimeout();
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var unknown = await service.ExecuteAsync(UserId, request, default);
        var unresolved = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", unknown.Status);
        Assert.Equal("unknown", unresolved.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Patch, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.Equal(1, handler.Requests.Count(graphRequest => graphRequest.Method == HttpMethod.Patch));
        Assert.Equal(unknown.OutlookSyncBatchId, unresolved.OutlookSyncBatchId);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("unknown", operation.State);
    }

    [Fact]
    public async Task Delete_UnknownWrite_FinalizesLocallyOnlyAfterExactGraphTargetIsMissing()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.EnqueueTimeout();
        handler.Enqueue(HttpStatusCode.NotFound);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId);

        var unknown = await service.ExecuteAsync(UserId, request, default);
        var recovered = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", unknown.Status);
        Assert.Equal("deleted", recovered.Status);
        Assert.Equal(unknown.OutlookSyncBatchId, recovered.OutlookSyncBatchId);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Delete, handler.Requests[1].Method);
        Assert.Equal(HttpMethod.Get, handler.Requests[2].Method);
        Assert.Equal(1, handler.Requests.Count(graphRequest => graphRequest.Method == HttpMethod.Delete));
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().SingleAsync(e => e.Id == eventId);
        Assert.NotNull(stored.DeletedAt);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("completed", operation.State);
        Assert.Equal(unknown.OutlookSyncBatchId, operation.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Delete_UnknownWrite_ExistingRemoteTargetRemainsUnknownWithoutSecondDelete()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.EnqueueTimeout();
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId);

        var unknown = await service.ExecuteAsync(UserId, request, default);
        var unresolved = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", unknown.Status);
        Assert.Equal("unknown", unresolved.Status);
        Assert.Equal(unknown.OutlookSyncBatchId, unresolved.OutlookSyncBatchId);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(1, handler.Requests.Count(graphRequest => graphRequest.Method == HttpMethod.Delete));
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().SingleAsync(e => e.Id == eventId);
        Assert.Null(stored.DeletedAt);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("unknown", operation.State);
        Assert.Equal(unknown.OutlookSyncBatchId, operation.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Delete_ExpiredProcessingClaim_ReconcilesMissingTargetOnPersistedBatch()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var clock = new StubTimeProvider();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.EnqueueTimeout();
        handler.Enqueue(HttpStatusCode.NotFound);
        var service = CreateService(db, handler, timeProvider: clock);
        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId);

        var unknown = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("unknown", unknown.Status);
        Assert.NotNull(unknown.OutlookSyncBatchId);

        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal(unknown.OutlookSyncBatchId, operation.OutlookSyncBatchId);
        Assert.NotNull(operation.ResultJson);
        operation.State = "processing";
        operation.UpdatedAt = clock.GetUtcNow() - TimeSpan.FromMinutes(5);
        operation.ConcurrencyVersion++;
        await db.SaveChangesAsync();

        var recovered = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", recovered.Status);
        Assert.Equal(unknown.OutlookSyncBatchId, recovered.OutlookSyncBatchId);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Delete, handler.Requests[1].Method);
        Assert.Equal(HttpMethod.Get, handler.Requests[2].Method);
        Assert.Single(handler.Requests.Where(graphRequest => graphRequest.Method == HttpMethod.Delete));

        db.ChangeTracker.Clear();
        var completedOperation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("completed", completedOperation.State);
        Assert.Equal(unknown.OutlookSyncBatchId, completedOperation.OutlookSyncBatchId);
        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal(unknown.OutlookSyncBatchId, batch.Id);
        Assert.Equal("completed", batch.Status);
        Assert.NotNull((await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(entity => entity.Id == eventId)).DeletedAt);
    }

    // ---------- Fix 1 (task): 412 recovery cancellation ----------

    [Fact]
    public async Task Update412BecauseOfTimeoutDuringGetEvent_ReturnsStructuredFailure()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var snapshot = await SnapshotEventWriteStateAsync(db, eventId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.EnqueueTimeout();
        handler.EnqueueTimeout();
        handler.EnqueueTimeout();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", result.Status);
        Assert.Equal("PROVIDER_TIMEOUT", result.ErrorCode);
        Assert.True(result.NoChangesApplied);
        Assert.Equal(OpId, result.ClientOperationId);

        db.ChangeTracker.Clear();
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Equal(snapshot.Title, stored.Title);
        Assert.Null(stored.DeletedAt);
        Assert.False(await db.AuditLogs.AnyAsync());

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
        Assert.NotNull(batch.FinishedAt);
    }

    [Fact]
    public async Task Delete412BecauseOfTimeoutDuringGetEvent_ReturnsStructuredFailure()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.EnqueueTimeout();
        handler.EnqueueTimeout();
        handler.EnqueueTimeout();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", result.Status);
        Assert.Equal("PROVIDER_TIMEOUT", result.ErrorCode);
        Assert.True(result.NoChangesApplied);
        Assert.Equal(OpId, result.ClientOperationId);

        db.ChangeTracker.Clear();
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Null(stored.DeletedAt);
        Assert.False(await db.AuditLogs.AnyAsync());

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
        Assert.NotNull(batch.FinishedAt);
        Assert.NotNull(batch.ErrorSummary);
        Assert.Contains("delete", batch.PerCalendarJson);
    }

    // ---------- Fix 2 (task): running batch meaningful history ----------

    [Fact]
    public async Task Create_RunningBatchInspectedAtRequestTime_HasParsableHistory()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var capturedBatchJson = new List<string>();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(_ =>
        {
            var batch = db.Set<OutlookSyncBatchEntity>().AsNoTracking()
                .OrderByDescending(b => b.StartedAt)
                .First();
            capturedBatchJson.Add(JsonSerializer.Serialize(new
            {
                batch.Status,
                batch.ConfirmationCount,
                batch.PerCalendarJson,
                batch.StepsJson
            }));
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(GraphEventJson, Encoding.UTF8, "application/json")
            };
        });
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        await service.ExecuteAsync(UserId, request, default);

        Assert.Single(capturedBatchJson);
        using var captured = JsonDocument.Parse(capturedBatchJson[0]);
        Assert.Equal("running", captured.RootElement.GetProperty("Status").GetString());
        Assert.Equal(0, captured.RootElement.GetProperty("ConfirmationCount").GetInt32());

        var perCalJson = captured.RootElement.GetProperty("PerCalendarJson").GetString();
        Assert.NotNull(perCalJson);
        Assert.NotEmpty(perCalJson);
        using var perCal = JsonDocument.Parse(perCalJson);
        Assert.True(perCal.RootElement.GetArrayLength() > 0);
        var entry = perCal.RootElement[0];
        Assert.Equal("running", entry.GetProperty("status").GetString());
        Assert.Equal("create", entry.GetProperty("operation").GetString());
        Assert.NotNull(entry.GetProperty("bindingId").GetString());
        Assert.NotNull(entry.GetProperty("calendarName").GetString());
        Assert.Equal(0, entry.GetProperty("createdCount").GetInt32());
        Assert.True(entry.GetProperty("timestamp").ValueKind != JsonValueKind.Null);
        Assert.DoesNotContain(DescriptionSecret, perCalJson);

        var stepsJson = captured.RootElement.GetProperty("StepsJson").GetString();
        Assert.NotNull(stepsJson);
        Assert.NotEmpty(stepsJson);
        using var steps = JsonDocument.Parse(stepsJson);
        Assert.True(steps.RootElement.GetArrayLength() > 0);
        var step = steps.RootElement[0];
        Assert.Equal("graph-create", step.GetProperty("step").GetString());
        Assert.Equal("running", step.GetProperty("status").GetString());
    }

    // ---------- Fix 3 (task): completion write remains a single atomic save ----------

    [Fact]
    public async Task Create_StartLedgerThenSingleAtomicCompletionSave()
    {
        var db = CreateCountingDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        db.ResetSaveCallCount();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);

        var audit = new CalendarAuditWriter(new AuditLogService(db));
        var tokens = new FakeOutlookAccessTokenProvider();
        var timeProvider = new StubTimeProvider();
        var factory = new StubHttpClientFactory(handler);
        var graph = new GraphCalendarClient(factory, tokens, timeProvider);
        var service = new OutlookEventWriteService(
            db, graph, audit, timeProvider, NullLogger<OutlookEventWriteService>.Instance);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        Assert.NotNull(result.Event);

        db.ChangeTracker.Clear();
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.NotNull(stored);

        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("completed", batch.Status);
        Assert.Equal(1, batch.CreatedCount);

        // Save 1 reserves the idempotency operation; save 2 starts the batch;
        // save 3 commits event + completed batch together; save 4 persists the audit row.
        Assert.Equal(4, db.SaveCallCount);
        Assert.Single(await db.AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Create_CompletionSaveFailure_ReconcilesUnknownUsingStableTransactionId()
    {
        var db = CreateCountingDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        db.ResetSaveCallCount();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var logger = new CapturingLogger<OutlookEventWriteService>();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler, logger: logger);
        db.ThrowOnCallNumber = 2;

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var first = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", first.Status);
        Assert.Equal("OPERATION_OUTCOME_UNKNOWN", first.ErrorCode);
        Assert.Equal(OpId, first.ClientOperationId);
        Assert.False(first.NoChangesApplied);
        Assert.Contains("先在 Outlook 核对", first.UserMessage);

        db.ChangeTracker.Clear();
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("unknown", operation.State);
        Assert.Equal("OPERATION_OUTCOME_UNKNOWN", operation.ErrorCode);
        Assert.Empty(await db.Set<EventEntity>().IgnoreQueryFilters().ToListAsync());
        Assert.Single(handler.Requests);

        var replay = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("created", replay.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Single(await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(entity => entity.OutlookEventId == "graph-event-1").ToListAsync());
        var loggedText = string.Join("\n", logger.Entries.Select(entry => entry.Message));
        Assert.Contains(operation.Id.ToString("D"), loggedText);
        Assert.DoesNotContain("graph-event-1", loggedText);
        Assert.DoesNotContain("etag-1", loggedText);
        Assert.DoesNotContain("change-1", loggedText);
        Assert.All(logger.Entries, entry => Assert.Null(entry.Exception));
    }

    // ---------- Fix 4 (task): restore soft-deleted series master ----------

    [Fact]
    public async Task SeriesUpdate_RestoresSoftDeletedMaster_OccurrenceGraphIdUnchanged()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var occId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var softDeleteOpId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        var oldDeletedAt = now.AddDays(-30);

        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = Guid.NewGuid(),
            CalendarId = calendarId,
            Uid = "master@outlook",
            Title = "Old Master",
            DtStart = now,
            DtEnd = now.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-series-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "seriesMaster",
            DeletedAt = oldDeletedAt,
            DeletedByOperationId = softDeleteOpId,
            DeletedByOperationKind = "outlook-writeback"
        });
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = occId,
            CalendarId = calendarId,
            Uid = "occ@outlook",
            Title = "Occurrence",
            DtStart = now.AddDays(1),
            DtEnd = now.AddDays(1).AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, MasterUpdateResponseJson("graph-series-1"));
        var timeProvider = new StubTimeProvider { UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero) };
        var service = CreateService(db, handler, timeProvider: timeProvider);

        var request = new OutlookWriteRequest(
            "update", bindingId, occId, MakeDraft(calendarId), "series", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);

        db.ChangeTracker.Clear();
        var occ = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == occId);
        Assert.Equal("graph-occ-1", occ.OutlookEventId);
        Assert.Null(occ.DeletedAt);

        var master = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OutlookEventId == "graph-series-1"
                && e.OutlookCalendarBindingId == bindingId);
        Assert.NotNull(master);
        Assert.Null(master!.DeletedAt);
        Assert.Null(master.DeletedByOperationId);
        Assert.Null(master.DeletedByOperationKind);
        var expected = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, master.UpdatedAt);
        Assert.Equal(expected, master.DtStamp);
        Assert.Equal("Updated Master", master.Title);

        var all = await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.OutlookCalendarBindingId == bindingId).ToListAsync();
        Assert.Equal(2, all.Count);
    }

    [Fact]
    public async Task Create_CompletedBatchHasTimestampsAndSafeHistory()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var timeProvider = new StubTimeProvider { UtcNowValue = DateTimeOffset.UtcNow };
        var service = CreateService(db, handler, timeProvider: timeProvider);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        await service.ExecuteAsync(UserId, request, default);

        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.NotNull(batch.FinishedAt);
        Assert.True(batch.UpdatedAt >= batch.StartedAt);

        Assert.False(string.IsNullOrEmpty(batch.PerCalendarJson));
        Assert.DoesNotContain(DescriptionSecret, batch.PerCalendarJson);
        Assert.DoesNotContain("secret", batch.PerCalendarJson, StringComparison.OrdinalIgnoreCase);
        using var perCal = JsonDocument.Parse(batch.PerCalendarJson);
        Assert.True(perCal.RootElement.GetArrayLength() > 0);

        Assert.False(string.IsNullOrEmpty(batch.StepsJson));
        using var steps = JsonDocument.Parse(batch.StepsJson);
        Assert.True(steps.RootElement.GetArrayLength() > 0);
    }

    [Fact]
    public async Task UpdateConflict_PerCalendarAndStepsPopulated_NoSecretContent()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        await service.ExecuteAsync(UserId, request, default);

        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.False(string.IsNullOrEmpty(batch.PerCalendarJson));
        Assert.DoesNotContain(DescriptionSecret, batch.PerCalendarJson);
        Assert.False(string.IsNullOrEmpty(batch.StepsJson));
    }

    [Fact]
    public async Task CreateFailure_ErrorsJsonSanitized_NoRawExceptionMessage()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.InternalServerError, """{"error":{"code":"ServerError","message":"A secret internal detail"}}""");
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        try { await service.ExecuteAsync(UserId, request, default); } catch { }

        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.DoesNotContain(DescriptionSecret, batch.ErrorsJson);
        Assert.DoesNotContain("secret", batch.ErrorsJson, StringComparison.OrdinalIgnoreCase);

        Assert.False(string.IsNullOrEmpty(batch.PerCalendarJson));
        Assert.False(string.IsNullOrEmpty(batch.StepsJson));
    }

    [Fact]
    public async Task DeleteSuccess_PerCalendarAndStepsPopulated()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        await service.ExecuteAsync(UserId, request, default);

        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.False(string.IsNullOrEmpty(batch.PerCalendarJson));
        Assert.False(string.IsNullOrEmpty(batch.StepsJson));
        Assert.NotNull(batch.FinishedAt);
        Assert.Equal(0, batch.ConfirmationCount);
    }

    // ---------- Fix 5: Series master persistence ----------

    [Fact]
    public async Task SeriesUpdate_NewMasterPersisted_OccurrenceGraphIdUnchanged_DbHasTwoEntities()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var occId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = occId,
            CalendarId = calendarId,
            Uid = "occ",
            Title = "Occurrence",
            DtStart = now,
            DtEnd = now.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, MasterUpdateResponseJson("graph-series-1"));
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, occId, MakeDraft(calendarId), "series", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("updated", result.Status);

        var occ = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == occId);
        Assert.Equal("graph-occ-1", occ.OutlookEventId);

        var master = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OutlookEventId == "graph-series-1"
                && e.OutlookCalendarBindingId == bindingId);
        Assert.NotNull(master);
        Assert.NotEqual(occId, master!.Id);
        Assert.NotEqual(default, master.CreatedAt);
        Assert.NotEqual(default, master.UpdatedAt);

        var all = await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.OutlookCalendarBindingId == bindingId).ToListAsync();
        Assert.Equal(2, all.Count);
    }

    [Fact]
    public async Task SeriesUpdate_ExistingMasterUpdatedInPlace_OccurrenceGraphIdUnchanged()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var masterId = Guid.NewGuid();
        var occId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = masterId,
            CalendarId = calendarId,
            Uid = "master",
            Title = "Original Master",
            DtStart = now,
            DtEnd = now.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-series-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "seriesMaster"
        });
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = occId,
            CalendarId = calendarId,
            Uid = "occ",
            Title = "Occurrence",
            DtStart = now.AddDays(1),
            DtEnd = now.AddDays(1).AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, MasterUpdateResponseJson("graph-series-1"));
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, occId, MakeDraft(calendarId), "series", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("updated", result.Status);

        var master = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == masterId);
        Assert.Equal("Updated Master", master.Title);

        var occ = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == occId);
        Assert.Equal("graph-occ-1", occ.OutlookEventId);

        var all = await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.OutlookCalendarBindingId == bindingId).ToListAsync();
        Assert.Equal(2, all.Count);
    }

    // ---------- R03: MCP/API Outlook writeback guarantees ----------

    [Fact]
    public async Task Create_SameIdDifferentPayload_ReturnsIdempotencyConflictWithoutGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        await service.ExecuteAsync(UserId, request, default);
        var changed = request with
        {
            Draft = MakeDraft(calendarId) with { Title = "Different payload" }
        };
        var replay = await service.ExecuteAsync(UserId, changed, default);

        Assert.Equal("conflict", replay.Status);
        Assert.Equal("IDEMPOTENCY_CONFLICT", replay.ErrorCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ProcessingOperation_BlocksConcurrentReplayWithoutGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.InternalServerError);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var failed = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("unknown", failed.Status);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        operation.State = "processing";
        await db.SaveChangesAsync();

        var replay = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("conflict", replay.Status);
        Assert.Equal("OPERATION_IN_PROGRESS", replay.ErrorCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ProcessingOperation_StaleLegacyLeaseWithoutRequestSnapshotStaysUnknown()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.InternalServerError);
        var clock = new StubTimeProvider();
        var service = CreateService(db, handler, timeProvider: clock);
        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var failed = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("unknown", failed.Status);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        operation.State = "processing";
        operation.RequestJson = null;
        operation.UpdatedAt = clock.GetUtcNow() - TimeSpan.FromMinutes(3);
        await db.SaveChangesAsync();

        var replay = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", replay.Status);
        Assert.Equal("OPERATION_OUTCOME_UNKNOWN", replay.ErrorCode);
        Assert.Single(handler.Requests);
        Assert.Equal("unknown", operation.State);
        Assert.Equal(1, operation.AttemptCount);
    }

    [Fact]
    public async Task Create_UnknownProviderOutcome_RetryReusesTransactionIdAndSucceeds()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.InternalServerError);
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var failed = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("unknown", failed.Status);
        Assert.Equal("PROVIDER_UNAVAILABLE", failed.ErrorCode);
        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        Assert.Equal(2, handler.Requests.Count);
        var transactionIds = new List<string?>();
        foreach (var graphRequest in handler.Requests)
        {
            using var body = JsonDocument.Parse(await graphRequest.Content!.ReadAsStringAsync());
            transactionIds.Add(body.RootElement.GetProperty("transactionId").GetString());
        }
        Assert.Equal(2, transactionIds.Count);
        Assert.All(transactionIds, transactionId => Assert.Equal(OpId.ToString("D"), transactionId));
        Assert.Single(await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.OutlookEventId == "graph-event-1").ToListAsync());
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("completed", operation.State);
        Assert.Equal(2, operation.AttemptCount);
        Assert.Equal(2, (await db.Set<OutlookSyncBatchEntity>().ToListAsync()).Count);
    }

    [Fact]
    public async Task Create_UnknownReplayWithDeletedPimFile_RemainsUnknownWithoutAnotherGraphRequest()
    {
        await using var db = CreateDb();
        PimDbContext.RegisterModuleAssembly(typeof(FileItemEntity).Assembly);
        var (_, item) = SeedFileItem(db, UserId);
        await db.SaveChangesAsync();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.InternalServerError);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "create", bindingId, null,
            MakeDraft(calendarId) with
            {
                AttachmentReferences = new[]
                {
                    new EventAttachmentReferenceDto("pimFile", item.Id.ToString(), item.Name)
                }
            },
            "instance", OpId);

        var first = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("unknown", first.Status);
        Assert.NotNull(first.OutlookSyncBatchId);

        item.IsDeleted = true;
        await db.SaveChangesAsync();
        var replay = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("unknown", replay.Status);
        Assert.Equal("OPERATION_OUTCOME_UNKNOWN", replay.ErrorCode);
        Assert.Equal(first.OutlookSyncBatchId, replay.OutlookSyncBatchId);
        Assert.Single(handler.Requests);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("unknown", operation.State);
        Assert.Equal(first.OutlookSyncBatchId, operation.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Create_ConcurrentUnknownRetries_OnlyOneClaimsAndSendsRemoteCreate()
    {
        const string databaseName = "writeback-concurrent-unknown-claim";
        var root = SharedDatabaseRoot;
        await using var setupDb = CreateDb(databaseName, root);
        var (_, bindingId, calendarId) = await SetupStandardAsync(setupDb, UserId);
        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);
        var failedHandler = new ScriptedHttpMessageHandler();
        failedHandler.Enqueue(HttpStatusCode.InternalServerError);
        var failedService = CreateService(setupDb, failedHandler);
        var unknown = await failedService.ExecuteAsync(UserId, request, default);
        Assert.Equal("unknown", unknown.Status);

        var barrier = new ClaimSaveBarrier();
        await using var firstDb = CreateClaimBarrierDb(databaseName, root, barrier);
        await using var secondDb = CreateClaimBarrierDb(databaseName, root, barrier);
        var sharedHandler = new CountingHttpMessageHandler();
        sharedHandler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var firstService = CreateService(firstDb, sharedHandler);
        var secondService = CreateService(secondDb, sharedHandler);

        var firstRetry = firstService.ExecuteAsync(UserId, request, default);
        var secondRetry = secondService.ExecuteAsync(UserId, request, default);
        var outcomes = await Task.WhenAll(firstRetry, secondRetry);

        Assert.Equal(1, sharedHandler.RequestCount);
        Assert.Contains(outcomes, result => result.Status == "created");
        Assert.Contains(outcomes, result => result.ErrorCode == "OPERATION_IN_PROGRESS");
        await using var verifyDb = CreateDb(databaseName, root);
        Assert.Single(await verifyDb.Set<EventEntity>().IgnoreQueryFilters()
            .Where(entity => entity.OutlookEventId == "graph-event-1").ToListAsync());
        var operation = await verifyDb.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("completed", operation.State);
    }

    [Fact]
    public async Task Create_LostCompletionAcknowledgement_DoesNotReplaceCompletedReceiptWithUnknown()
    {
        const string databaseName = "writeback-completed-ack-loss-create";
        var root = SharedDatabaseRoot;
        await using var setupDb = CreateDb(databaseName, root);
        var (_, bindingId, calendarId) = await SetupStandardAsync(setupDb, UserId);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(databaseName, root)
            .UseInternalServiceProvider(SharedEfServiceProvider)
            .Options;
        await using var db = new ThrowAfterCompletedWritebackSaveDbContext(options);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        Assert.Equal(1, handler.Requests.Count);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("completed", operation.State);
        Assert.Equal(result.OutlookSyncBatchId, operation.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Delete_LostCompletionAcknowledgement_DoesNotReplaceCompletedReceiptWithPending()
    {
        const string databaseName = "writeback-completed-ack-loss-delete";
        var root = SharedDatabaseRoot;
        await using var setupDb = CreateDb(databaseName, root);
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(setupDb, UserId);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(databaseName, root)
            .UseInternalServiceProvider(SharedEfServiceProvider)
            .Options;
        await using var db = new ThrowAfterCompletedWritebackSaveDbContext(options);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);
        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        await AssertWriteStatusWithDiagnosticsAsync(db, result, "deleted");
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Delete, handler.Requests[1].Method);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("completed", operation.State);
        Assert.Equal(result.OutlookSyncBatchId, operation.OutlookSyncBatchId);
    }

    [Fact]
    public async Task Update_WithoutLocalEtag_FetchesLatestEtagFromGraph()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().IgnoreQueryFilters().SingleAsync(e => e.Id == eventId);
        evt.OutlookEtag = null;
        await db.SaveChangesAsync();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var result = await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest("update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId),
            default);

        Assert.Equal("updated", result.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Patch, handler.Requests[1].Method);
        Assert.Equal("latest-etag", handler.Requests[1].Headers.IfMatch.ToString());
    }

    [Fact]
    public async Task Update_WithoutLocalEtag_PreWriteGet404_ReturnsNotFoundWithoutRemoteWrite()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId);
        evt.OutlookEtag = null;
        await db.SaveChangesAsync();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NotFound);
        var service = CreateService(db, handler);

        var snapshot = await SnapshotEventWriteStateAsync(db, eventId);
        var result = await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest(
                "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId),
            default);

        Assert.Equal("not-found", result.Status);
        Assert.Equal("GRAPH_EVENT_NOT_FOUND", result.ErrorCode);
        Assert.Equal(OpId, result.ClientOperationId);
        Assert.True(result.NoChangesApplied);
        var get = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, get.Method);
        Assert.DoesNotContain(
            handler.Requests, r => r.Method == HttpMethod.Patch);

        db.ChangeTracker.Clear();
        Assert.Equal(snapshot, await SnapshotEventWriteStateAsync(db, eventId));

        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("failed", operation.State);
        Assert.Equal("GRAPH_EVENT_NOT_FOUND", operation.ErrorCode);
        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal("failed", batch.Status);
        Assert.Contains("GRAPH_EVENT_NOT_FOUND", batch.ErrorsJson);
    }

    [Fact]
    public async Task Update_WithoutLocalEtag_PreReadTimeout_IsPreflightErrorNotUnknown()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId);
        evt.OutlookEtag = null;
        await db.SaveChangesAsync();
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueTimeout();
        handler.EnqueueTimeout();
        handler.EnqueueTimeout();
        var service = CreateService(db, handler);

        var snapshot = await SnapshotEventWriteStateAsync(db, eventId);
        var result = await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest(
                "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId),
            default);

        Assert.Equal("error", result.Status);
        Assert.Equal("PROVIDER_TIMEOUT", result.ErrorCode);
        Assert.Equal(OpId, result.ClientOperationId);
        Assert.True(result.NoChangesApplied);
        Assert.Contains("尚未写入任何内容", result.UserMessage);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));

        db.ChangeTracker.Clear();
        Assert.Equal(snapshot, await SnapshotEventWriteStateAsync(db, eventId));

        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal("failed", operation.State);
        Assert.Equal("PROVIDER_TIMEOUT", operation.ErrorCode);
        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal("failed", batch.Status);
        Assert.Contains("PROVIDER_TIMEOUT", batch.ErrorsJson);
    }

    [Fact]
    public async Task Undo_Create_DeletesEventAndRejectsSecondUndo()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);
        var created = await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest("create", bindingId, null, MakeDraft(calendarId), "instance", OpId),
            default);
        Assert.True(created.UndoAvailable);

        var undo = await service.UndoAsync(UserId, OpId, default);

        await AssertWriteStatusWithDiagnosticsAsync(db, undo, "deleted");
        Assert.False(undo.UndoAvailable);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.Equal(HttpMethod.Delete, handler.Requests[2].Method);
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.NotNull(stored.DeletedAt);
        var original = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == OpId);
        Assert.Equal("used", original.UndoState);

        await Assert.ThrowsAsync<DomainException>(() => service.UndoAsync(UserId, OpId, default));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Undo_Update_RestoresPreviousDraft()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        handler.Enqueue(HttpStatusCode.OK, RestoredOriginalEventJson());
        var service = CreateService(db, handler);

        await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest(
                "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
                ExpectedEtag: "W/\"original-etag\""),
            default);
        var undo = await service.UndoAsync(UserId, OpId, default);

        Assert.Equal("updated", undo.Status);
        var undoBody = await handler.Requests[1].Content!.ReadAsStringAsync();
        Assert.Contains("Original Title", undoBody);
        Assert.Contains(DescriptionSecret, undoBody);
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().SingleAsync(e => e.Id == eventId);
        Assert.Equal("Original Title", stored.Title);
    }

    [Fact]
    public async Task Undo_Delete_RecreatesFromSnapshot()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        handler.Enqueue(HttpStatusCode.Created, RestoredOriginalEventJson("graph-event-restored"));
        var service = CreateService(db, handler);

        var deleted = await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest(
                "delete", bindingId, eventId, null, "instance", OpId,
                ExpectedEtag: "W/\"original-etag\""),
            default);
        Assert.Equal("deleted", deleted.Status);

        var undo = await service.UndoAsync(UserId, OpId, default);

        Assert.Equal("created", undo.Status);
        var undoBody = await handler.Requests[1].Content!.ReadAsStringAsync();
        Assert.Contains("Original Title", undoBody);
        var restored = await db.Set<EventEntity>()
            .SingleAsync(e => e.OutlookEventId == "graph-event-restored");
        Assert.Equal("Original Title", restored.Title);
    }

    [Fact]
    public async Task Undo_Update_ConflictThenRetryWithSameDeterministicIdSucceeds()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.OK, """{"value":[]}""");
        handler.Enqueue(request => request.Headers.IfMatch.ToString() == "latest-etag"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    RestoredOriginalEventJson(), Encoding.UTF8, "application/json")
            }
            : new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
        var service = CreateService(db, handler);

        await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest(
                "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
                ExpectedEtag: "W/\"original-etag\""),
            default);

        handler.EnforceIfMatch = true;
        handler.CurrentEtag = "latest-etag";

        var conflict = await service.UndoAsync(UserId, OpId, default);

        Assert.Equal("conflict", conflict.Status);
        Assert.Equal("CONFLICT", conflict.ErrorCode);
        Assert.True(conflict.NoChangesApplied);

        db.ChangeTracker.Clear();
        var original = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == OpId);
        var undoOperation = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.UndoOfOperationId == original.Id);
        var deterministicUndoId = undoOperation.ClientOperationId;
        Assert.Equal("conflict", undoOperation.State);

        var retried = await service.UndoAsync(UserId, OpId, default);

        Assert.Equal("updated", retried.Status);
        Assert.NotEqual("IDEMPOTENCY_CONFLICT", retried.ErrorCode);
        Assert.Equal(deterministicUndoId, retried.ClientOperationId);
        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal("updated-etag", handler.Requests[1].Headers.IfMatch.ToString());
        Assert.Equal(HttpMethod.Patch, handler.Requests[^1].Method);
        Assert.Equal("latest-etag", handler.Requests[^1].Headers.IfMatch.ToString());

        db.ChangeTracker.Clear();
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId);
        Assert.Equal("Original Title", stored.Title);
        var completedUndo = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.UndoOfOperationId == original.Id);
        Assert.Equal(deterministicUndoId, completedUndo.ClientOperationId);
        Assert.Equal("completed", completedUndo.State);
        Assert.Equal(2, completedUndo.AttemptCount);
    }

    [Fact]
    public async Task Undo_InProgress_ExpiredChildLeaseIsReclaimedAndRetried()
    {
        const string databaseName = "writeback-undo-expired-child-reclaim";
        var root = SharedDatabaseRoot;
        await using var db = CreateDb(databaseName, root);
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var clock = new StubTimeProvider
        {
            UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero)
        };
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.InternalServerError);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler, timeProvider: clock);

        await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest(
                "create", bindingId, null, MakeDraft(calendarId), "instance", OpId),
            default);
        var failedUndo = await service.UndoAsync(UserId, OpId, default);
        Assert.Equal("unknown", failedUndo.Status);
        Assert.Equal("PROVIDER_UNAVAILABLE", failedUndo.ErrorCode);
        Assert.False(failedUndo.NoChangesApplied);

        var original = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == OpId);
        var undoOperation = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.UndoOfOperationId == original.Id);
        original.UndoState = "in-progress";
        original.UpdatedAt = clock.GetUtcNow() - TimeSpan.FromMinutes(5);
        undoOperation.State = "processing";
        undoOperation.UpdatedAt = clock.GetUtcNow() - TimeSpan.FromMinutes(3);
        await db.SaveChangesAsync();
        await using var staleDb = CreateDb(databaseName, root);
        var staleOriginal = await staleDb.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(operation => operation.ClientOperationId == OpId);
        await using var staleChildDb = CreateDb(databaseName, root);
        var staleUndo = await staleChildDb.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(operation => operation.UndoOfOperationId == staleOriginal.Id);
        var staleOriginalVersion = staleOriginal.ConcurrencyVersion;
        var staleUndoVersion = staleUndo.ConcurrencyVersion;

        var recovered = await service.UndoAsync(UserId, OpId, default);

        await AssertWriteStatusWithDiagnosticsAsync(db, recovered, "deleted");
        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.Equal(HttpMethod.Delete, handler.Requests[2].Method);
        Assert.Equal(HttpMethod.Get, handler.Requests[3].Method);
        Assert.Equal(HttpMethod.Delete, handler.Requests[^1].Method);

        db.ChangeTracker.Clear();
        var storedEvent = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.NotNull(storedEvent.DeletedAt);
        var completedOriginal = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == OpId);
        Assert.Equal("used", completedOriginal.UndoState);
        var completedUndo = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.UndoOfOperationId == completedOriginal.Id);
        Assert.Equal("completed", completedUndo.State);
        Assert.Equal(2, completedUndo.AttemptCount);
        Assert.True(completedOriginal.ConcurrencyVersion > staleOriginalVersion);
        Assert.True(completedUndo.ConcurrencyVersion > staleUndoVersion);

        staleOriginal.UndoState = "available";
        staleOriginal.ConcurrencyVersion++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => staleDb.SaveChangesAsync());
        staleDb.ChangeTracker.Clear();
        var protectedOriginal = await staleDb.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == OpId);
        Assert.Equal("used", protectedOriginal.UndoState);

        staleUndo.State = "failed";
        staleUndo.ConcurrencyVersion++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => staleChildDb.SaveChangesAsync());
        staleChildDb.ChangeTracker.Clear();
        var protectedUndo = await staleChildDb.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.UndoOfOperationId == protectedOriginal.Id);
        Assert.Equal("completed", protectedUndo.State);
    }

    [Fact]
    public async Task Undo_InProgress_FreshChildLeaseStillBlocksWithoutGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var clock = new StubTimeProvider
        {
            UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero)
        };
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        handler.Enqueue(HttpStatusCode.InternalServerError);
        var service = CreateService(db, handler, timeProvider: clock);

        await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest(
                "create", bindingId, null, MakeDraft(calendarId), "instance", OpId),
            default);
        await service.UndoAsync(UserId, OpId, default);

        var original = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == OpId);
        var undoOperation = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.UndoOfOperationId == original.Id);
        original.UndoState = "in-progress";
        original.UpdatedAt = clock.GetUtcNow() - TimeSpan.FromMinutes(5);
        undoOperation.State = "processing";
        undoOperation.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync();

        var blocked = await service.UndoAsync(UserId, OpId, default);

        Assert.Equal("conflict", blocked.Status);
        Assert.Equal("OPERATION_IN_PROGRESS", blocked.ErrorCode);
        Assert.Equal(2, handler.Requests.Count);

        db.ChangeTracker.Clear();
        var stillOriginal = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == OpId);
        Assert.Equal("in-progress", stillOriginal.UndoState);
        var stillUndo = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.UndoOfOperationId == stillOriginal.Id);
        Assert.Equal("processing", stillUndo.State);
    }

    [Fact]
    public async Task Gateway_ProviderFailure_ReturnsSanitizedUnknownReceiptWithBatchCorrelation()
    {
        await using var db = CreateDb();
        var (_, _, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueException(new HttpRequestException(
            "token=super-secret RAW-GRAPH-BODY-MARKER"));
        var service = CreateService(db, handler);
        var gateway = new OutlookCalendarWritebackGateway(db, service);

        var result = await gateway.CreateAsync(
            UserId, MakeDraft(calendarId), Guid.NewGuid(), default);

        Assert.NotNull(result);
        Assert.Equal("unknown", result!.Status);
        Assert.Equal("PROVIDER_UNAVAILABLE", result.ErrorCode);
        Assert.DoesNotContain("super-secret", result.ErrorMessage);
        Assert.DoesNotContain("RAW-GRAPH-BODY-MARKER", result.UserMessage);
        var batch = await db.Set<OutlookSyncBatchEntity>().SingleAsync();
        Assert.Equal(batch.Id, result.OutlookSyncBatchId);
        var operation = await db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal(batch.Id, operation.OutlookSyncBatchId);
    }

    [Theory]
    [InlineData(false, "Eastern Standard Time", "2026-07-08T10:00:00.0000000")]
    [InlineData(true, "UTC", "2026-07-08T14:00:00.0000000")]
    public async Task Gateway_UpdateTimeZone_DistinguishesOmissionAndExplicitNull(
        bool clear, string expectedZone, string expectedStart)
    {
        await using var db = CreateDb();
        var (_, _, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var entity = await db.Set<EventEntity>().SingleAsync(e => e.Id == eventId);
        entity.TimeZoneId = "America/New_York";
        entity.SourceTimeZoneId = "Eastern Standard Time";
        await db.SaveChangesAsync();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var gateway = new OutlookCalendarWritebackGateway(db, CreateService(db, handler));
        var json = JsonSerializer.SerializeToNode(new
        {
            calendarId,
            title = "Updated Subject",
            dtStart = "2026-07-08T14:00:00Z",
            dtEnd = "2026-07-08T15:00:00Z",
        })!.AsObject();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var omitted = JsonSerializer.Deserialize<UpdateEventRequest>(json, options)!;
        json["timeZoneId"] = null;
        var explicitNull = JsonSerializer.Deserialize<UpdateEventRequest>(json, options)!;
        var request = clear ? explicitNull : omitted;

        var result = await gateway.UpdateAsync(
            UserId, eventId, request, "instance", null, null, OpId, "W/\"original-etag\"", default);

        Assert.Equal("updated", result?.Status);
        var body = await Assert.Single(handler.Requests).Content!.ReadAsStringAsync();
        using var payload = JsonDocument.Parse(body);
        var start = payload.RootElement.GetProperty("start");
        Assert.Equal(expectedZone, start.GetProperty("timeZone").GetString());
        Assert.Equal(expectedStart, start.GetProperty("dateTime").GetString());

        // A receipt must still distinguish clearing the zone from keeping it after the row is gone.
        entity.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var conflict = await gateway.UpdateAsync(
            UserId, eventId, clear ? omitted : explicitNull, "instance", null, null, OpId,
            "W/\"original-etag\"", default);
        Assert.Equal("IDEMPOTENCY_CONFLICT", conflict?.ErrorCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Gateway_UpdateReplayWithoutEvent_ValidatesPayloadHash()
    {
        await using var db = CreateDb();
        var (_, _, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);
        var gateway = new OutlookCalendarWritebackGateway(db, service);
        var request = new UpdateEventRequest(
            CalendarId: calendarId,
            Title: "Updated Subject",
            Description: "Updated desc",
            Location: "Room C",
            DtStart: new DateTimeOffset(2026, 7, 8, 14, 0, 0, TimeSpan.Zero),
            DtEnd: new DateTimeOffset(2026, 7, 8, 15, 0, 0, TimeSpan.Zero),
            RRule: null,
            TimeZoneId: "UTC");

        async Task<OutlookWriteResult?> UpdateAsync(UpdateEventRequest body)
            => await gateway.UpdateAsync(
                UserId,
                eventId,
                body,
                "instance",
                recurrenceId: null,
                originalEventId: null,
                clientOperationId: OpId,
                expectedEtag: "W/\"original-etag\"",
                ct: default);

        var updated = (await UpdateAsync(request))!;
        Assert.Equal("updated", updated.Status);
        Assert.Single(handler.Requests);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId);
        stored.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var replay = (await UpdateAsync(request))!;
        Assert.Equal("updated", replay.Status);
        Assert.True(replay.Replayed);
        Assert.Single(handler.Requests);

        var conflict = (await UpdateAsync(
            request with { Title = "Different Subject" }))!;
        Assert.Equal("conflict", conflict.Status);
        Assert.Equal("IDEMPOTENCY_CONFLICT", conflict.ErrorCode);
        Assert.Single(handler.Requests);

        var removed = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId);
        db.Set<EventEntity>().Remove(removed);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var replayAfterRemove = (await UpdateAsync(request))!;
        Assert.Equal("updated", replayAfterRemove.Status);
        Assert.True(replayAfterRemove.Replayed);
        Assert.Single(handler.Requests);

        var conflictAfterRemove = (await UpdateAsync(
            request with { Title = "Different Subject" }))!;
        Assert.Equal("conflict", conflictAfterRemove.Status);
        Assert.Equal("IDEMPOTENCY_CONFLICT", conflictAfterRemove.ErrorCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Gateway_UpdateReplayUsesRequestHashBeforeLocalDraftCanChange()
    {
        await using var db = CreateDb();
        var (_, _, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);
        var gateway = new OutlookCalendarWritebackGateway(db, service);
        var callerRequest = new UpdateEventRequest(
            CalendarId: calendarId,
            Title: "Updated Subject",
            Description: "Updated desc",
            Location: "Room C",
            DtStart: new DateTimeOffset(2026, 7, 8, 14, 0, 0, TimeSpan.Zero),
            DtEnd: new DateTimeOffset(2026, 7, 8, 15, 0, 0, TimeSpan.Zero),
            RRule: null);
        var first = await gateway.UpdateAsync(
            UserId, eventId, callerRequest, "instance", null, null, OpId,
            "W/\"original-etag\"", default);
        Assert.Equal("updated", first?.Status);

        var changed = await db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(entity => entity.Id == eventId);
        changed.Title = "Local state changed after the original write";
        changed.Description = "different local description";
        changed.Location = "different room";
        changed.DtStart = changed.DtStart.AddDays(2);
        changed.DtEnd = changed.DtEnd.AddDays(2);
        await db.SaveChangesAsync();

        var replay = await gateway.UpdateAsync(
            UserId, eventId, callerRequest, "instance", null, null, OpId,
            "W/\"original-etag\"", default);

        Assert.Equal("updated", replay?.Status);
        Assert.True(replay!.Replayed);
        Assert.Equal(first!.Event?.Title, replay.Event?.Title);
        Assert.Equal(first.OutlookSyncBatchId, replay.OutlookSyncBatchId);
        Assert.Single(handler.Requests);

        var changedBodyWithReusedHash = await gateway.UpdateAsync(
            UserId, eventId, callerRequest with { Title = "Different caller content" },
            "instance", null, null, OpId, "W/\"original-etag\"", default);
        Assert.Equal("IDEMPOTENCY_CONFLICT", changedBodyWithReusedHash?.ErrorCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Gateway_SparsePatchReplayIgnoresChangedSnapshotAndMcpClientId()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);
        var gateway = new OutlookCalendarWritebackGateway(db, service);
        using var body = JsonDocument.Parse("""{"title":"Caller sparse title"}""");
        using var changedBody = JsonDocument.Parse("""{"title":"Different sparse intent"}""");
        var patch = PatchEventRequest.Parse(body.RootElement);
        var changedPatch = PatchEventRequest.Parse(changedBody.RootElement);
        var originalUpdatedAt = await db.Set<EventEntity>()
            .Where(entity => entity.Id == eventId)
            .Select(entity => entity.UpdatedAt)
            .SingleAsync();
        var firstMcpClientId = Guid.NewGuid();
        var replayMcpClientId = Guid.NewGuid();

        var first = await gateway.PatchAsync(
            UserId, eventId, patch, "instance", null, null, OpId,
            firstMcpClientId, "W/\"caller-etag\"", originalUpdatedAt, default);
        Assert.Equal("updated", first?.Status);

        var changedLocalEvent = await db.Set<EventEntity>().SingleAsync(entity => entity.Id == eventId);
        changedLocalEvent.Title = "Locally changed after the original request";
        changedLocalEvent.UpdatedAt = originalUpdatedAt.AddSeconds(1);
        await db.SaveChangesAsync();

        var replay = await gateway.PatchAsync(
            UserId, eventId, patch, "instance", null, null, OpId,
            replayMcpClientId, "W/\"caller-etag\"", originalUpdatedAt, default);
        Assert.Equal("updated", replay?.Status);
        Assert.True(replay!.Replayed);
        Assert.Equal(first!.OutlookSyncBatchId, replay.OutlookSyncBatchId);
        Assert.Single(handler.Requests);

        var changedRequest = await gateway.PatchAsync(
            UserId, eventId, changedPatch, "instance", null, null, OpId,
            replayMcpClientId, "W/\"caller-etag\"", originalUpdatedAt, default);
        Assert.Equal("IDEMPOTENCY_CONFLICT", changedRequest?.ErrorCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Gateway_PimOnlyPatchFieldsFallBackWithoutSendingEmptyGraphPayload()
    {
        await using var db = CreateDb();
        var (_, _, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);
        var gateway = new OutlookCalendarWritebackGateway(db, service);
        using var body = JsonDocument.Parse("""{"isMuted":true,"attachmentReferences":[]}""");
        var patch = PatchEventRequest.Parse(body.RootElement);

        var result = await gateway.PatchAsync(
            UserId, eventId, patch, "instance", null, null, OpId, Guid.NewGuid(),
            expectedEtag: null, expectedUpdatedAt: null, ct: default);

        Assert.Null(result);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
        Assert.Empty(await db.Set<OutlookWritebackOperationEntity>().ToListAsync());
    }

    [Fact]
    public async Task Create_WritesAuditMetadataWithoutEventBodyOrTokens()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);

        await service.ExecuteAsync(
            UserId,
            new OutlookWriteRequest("create", bindingId, null, MakeDraft(calendarId), "instance", OpId),
            default);

        var audit = await db.AuditLogs.SingleAsync();
        Assert.Equal("outlook.event.create", audit.Action);
        Assert.Contains(OpId.ToString("D"), audit.MetadataJson);
        Assert.Contains(bindingId.ToString("D"), audit.MetadataJson);
        Assert.Contains("\"requiresConfirmation\":\"false\"", audit.MetadataJson);
        Assert.DoesNotContain(DescriptionSecret, audit.MetadataJson);
        Assert.DoesNotContain("test-access-token", audit.MetadataJson);
    }

    [Fact]
    public async Task CreateDb_ReusesEfProviderAcrossRepeatedContexts()
    {
        await using var first = CreateDb();
        var modelCacheKeyFactory = first.GetService<IModelCacheKeyFactory>();
        Assert.NotNull(first.Model);

        for (var index = 0; index < 24; index++)
        {
            await using var db = CreateDb();
            Assert.Same(modelCacheKeyFactory, db.GetService<IModelCacheKeyFactory>());
            Assert.NotNull(db.Model);
        }
    }

    // ---------- Helpers ----------

    // ---------- Fix 6: Timestamps and rollback ----------

    [Fact]
    public async Task Create_Timestamps_SetCorrectly()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var timeProvider = new StubTimeProvider { UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero) };
        var service = CreateService(db, handler, timeProvider: timeProvider);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        await service.ExecuteAsync(UserId, request, default);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.NotNull(stored);
        var expected = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, stored!.CreatedAt);
        Assert.Equal(expected, stored.UpdatedAt);
        Assert.Equal(expected, stored.DtStamp);
    }

    [Fact]
    public async Task ReplayCreate_ClearsDeletionAndSetsTimestamps()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = Guid.NewGuid(),
            CalendarId = calendarId,
            Uid = "ical-1@outlook",
            Title = "Old Title",
            DtStart = DateTimeOffset.UtcNow,
            DtEnd = DateTimeOffset.UtcNow.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-event-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            DeletedAt = DateTimeOffset.UtcNow.AddDays(-1),
            DeletedByOperationId = Guid.NewGuid(),
            DeletedByOperationKind = "outlook-writeback",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-30)
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var timeProvider = new StubTimeProvider { UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero) };
        var service = CreateService(db, handler, timeProvider: timeProvider);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        await service.ExecuteAsync(UserId, request, default);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.NotNull(stored);
        Assert.Null(stored!.DeletedAt);
        Assert.Null(stored.DeletedByOperationId);
        var expected = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, stored.UpdatedAt);
        Assert.Equal(expected, stored.DtStamp);
        Assert.NotEqual(expected, stored.CreatedAt);
    }

    [Fact]
    public async Task Update_TimestampsSet_DeletionMetadataPreserved()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var timeProvider = new StubTimeProvider { UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero) };
        var service = CreateService(db, handler, timeProvider: timeProvider);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        await service.ExecuteAsync(UserId, request, default);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        var expected = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("Updated Subject", stored.Title);
        Assert.Equal(expected, stored.UpdatedAt);
        Assert.Equal(expected, stored.DtStamp);
    }

    [Fact]
    public async Task Update_MappingFailure_RollbackToOriginal_BatchFailed()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var snapshot = await SnapshotEventWriteStateAsync(db, eventId);

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, MalformedEventJsonMissingStart());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        try { await service.ExecuteAsync(UserId, request, default); } catch { }

        db.ChangeTracker.Clear();
        var current = await SnapshotEventWriteStateAsync(db, eventId);
        Assert.Equal(snapshot, current);

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
        Assert.NotNull(batch.FinishedAt);
        Assert.Contains("unknown", batch.ErrorSummary);
        Assert.DoesNotContain("Malformed", batch.ErrorsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("malformed-etag", batch.ErrorsJson);
        Assert.DoesNotContain("Malformed", batch.StepsJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateReplay_MappingFailure_RollbackToOriginal_BatchFailed()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var existingId = Guid.NewGuid();
        var originalStart = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = existingId,
            CalendarId = calendarId,
            Uid = "ical-1",
            Title = "Original Title Before Replay",
            Description = "Original description",
            Location = "Original Room",
            DtStart = originalStart,
            DtEnd = originalStart.AddHours(1),
            IsAllDay = false,
            Source = "outlook",
            OutlookEventId = "graph-event-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "singleInstance",
            OutlookChangeKey = "change-original",
            OutlookEtag = "W/\"original-etag\"",
            DeletedAt = DateTimeOffset.UtcNow.AddDays(-1),
            DeletedByOperationId = Guid.NewGuid(),
            DeletedByOperationKind = "outlook-writeback"
        });
        await db.SaveChangesAsync();

        var snapshot = await SnapshotEventWriteStateAsync(db, existingId);

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, MalformedEventJsonMissingStart());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        try { await service.ExecuteAsync(UserId, request, default); } catch { }

        db.ChangeTracker.Clear();
        var current = await SnapshotEventWriteStateAsync(db, existingId);
        Assert.Equal(snapshot, current);

        var batches = await db.Set<OutlookSyncBatchEntity>().ToListAsync();
        var batch = Assert.Single(batches);
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.FailureCount);
        Assert.NotNull(batch.FinishedAt);
        Assert.Contains("unknown", batch.ErrorSummary);
        Assert.DoesNotContain("Malformed", batch.ErrorsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("malformed-etag", batch.ErrorsJson);
        Assert.DoesNotContain("Malformed", batch.StepsJson, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- Fix 6A: Validation before batch/Graph ----------

    [Fact]
    public async Task SoftDeletedEvent_Update_RejectedBeforeBatch_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().FirstAsync(e => e.Id == eventId);
        evt.DeletedAt = DateTimeOffset.UtcNow;
        evt.DeletedByOperationId = OpId;
        evt.DeletedByOperationKind = "outlook-writeback";
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Equal(02009, ex.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    [Fact]
    public async Task SoftDeletedEvent_Delete_RejectedBeforeBatch_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().FirstAsync(e => e.Id == eventId);
        evt.DeletedAt = DateTimeOffset.UtcNow;
        evt.DeletedByOperationId = OpId;
        evt.DeletedByOperationKind = "outlook-writeback";
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Equal(02009, ex.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    [Fact]
    public async Task DeselectedBinding_RejectedBeforeBatch_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var binding = await db.Set<OutlookCalendarBindingEntity>().FirstAsync(b => b.Id == bindingId);
        binding.IsSelected = false;
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Equal(02009, ex.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    [Fact]
    public async Task Create_ScopeSeries_RejectedBeforeBatch_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "series", OpId);

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Equal(02009, ex.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    // ---------- Fix 6A: Unified field validation ----------

    [Fact]
    public async Task Create_InvalidShowAs_RejectedBeforeBatch_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var draft = MakeDraft(calendarId) with { ShowAs = "not-a-status" };
        var request = new OutlookWriteRequest(
            "create", bindingId, null, draft, "instance", OpId);

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Equal(02009, ex.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    // ---------- Fix 6A: Whitespace RRule ----------

    [Fact]
    public async Task Create_WhitespaceRRule_RejectedBeforeBatch_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var draft = MakeDraft(calendarId) with { RRule = " " };
        var request = new OutlookWriteRequest(
            "create", bindingId, null, draft, "instance", OpId);

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Equal(02009, ex.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    [Fact]
    public async Task Update_WhitespaceRRule_RejectedBeforeBatch_NoGraphCall()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        var service = CreateService(db, handler);

        var draft = MakeDraft(calendarId) with { RRule = " " };
        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, draft, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.Equal(02009, ex.ErrorCode);
        Assert.Empty(handler.Requests);
        Assert.Empty(await db.Set<OutlookSyncBatchEntity>().ToListAsync());
    }

    // ---------- Fix 6A: ETag and conflict metadata ----------

    [Fact]
    public async Task Delete_SendsIfMatchWithWeakETag()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        await service.ExecuteAsync(UserId, request, default);

        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, req.Method);
        Assert.Equal("W/\"expected-etag\"", req.Headers.IfMatch.ToString());
    }

    [Fact]
    public async Task Delete412_BatchHistory_HasDeleteOperationAndSteps()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.PreconditionFailed);
        handler.Enqueue(HttpStatusCode.OK, LatestGraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"stale-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);
        Assert.Equal("conflict", result.Status);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        Assert.Null(stored.DeletedAt);

        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("failed", batch.Status);
        Assert.Equal(1, batch.ConflictCount);

        using var perCal = JsonDocument.Parse(batch.PerCalendarJson);
        var entry = perCal.RootElement[0];
        Assert.Equal("delete", entry.GetProperty("operation").GetString());
        Assert.Equal("failed", entry.GetProperty("status").GetString());
        Assert.Equal(0, entry.GetProperty("deletedCount").GetInt32());

        using var steps = JsonDocument.Parse(batch.StepsJson);
        var firstStep = steps.RootElement[0];
        Assert.Equal("graph-delete", firstStep.GetProperty("step").GetString());
        Assert.Equal("conflict", firstStep.GetProperty("status").GetString());
    }

    // ---------- Fix 6A: Cancellation after remote mutation ----------

    [Fact]
    public async Task Create_CancelAfterRemoteSuccess_PersistsLocalState()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var cts = new CancellationTokenSource();
        var handler = new ScriptedHttpMessageHandler();
        var innerContent = new StringContent(GraphEventJson, Encoding.UTF8, "application/json");
        var cancellingContent = new CancellingDisposeContent(innerContent, () => cts.Cancel());
        handler.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = cancellingContent
        });
        var fakeAudit = new FakeAuditLogService();
        var service = CreateService(db, handler, auditLogService: fakeAudit);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, cts.Token);

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal("created", result.Status);
        Assert.NotNull(result.Event);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.NotNull(stored);

        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("completed", batch.Status);
        Assert.Equal(1, fakeAudit.RecordCallCount);
    }

    // ---------- Fix 6A-1: Deletion state/counts ----------

    [Fact]
    public async Task DeleteInstance_UpdatedCountAndDeletedCountSet()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", result.Status);

        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("completed", batch.Status);
        Assert.Equal(1, batch.UpdatedCount);

        using var perCal = JsonDocument.Parse(batch.PerCalendarJson);
        var entry = perCal.RootElement[0];
        Assert.Equal(1, entry.GetProperty("deletedCount").GetInt32());
    }

    [Fact]
    public async Task DeleteInstance_SoftDeleteSetsUpdatedAt()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var timeProvider = new StubTimeProvider { UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero) };
        var service = CreateService(db, handler, timeProvider: timeProvider);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        await service.ExecuteAsync(UserId, request, default);

        db.ChangeTracker.Clear();
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        var expected = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero);
        Assert.NotNull(stored.DeletedAt);
        Assert.Equal(OpId, stored.DeletedByOperationId);
        Assert.Equal("outlook-writeback", stored.DeletedByOperationKind);
        Assert.Equal(expected, stored.UpdatedAt);
    }

    [Fact]
    public async Task DeleteSeries_UpdatedCountAndDeletedCountSet()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var masterId = Guid.NewGuid();
        var occId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = masterId,
            CalendarId = calendarId,
            Uid = "master",
            Title = "Series Master",
            DtStart = now,
            DtEnd = now.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-series-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "seriesMaster"
        });
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = occId,
            CalendarId = calendarId,
            Uid = "occ",
            Title = "Occurrence",
            DtStart = now.AddDays(1),
            DtEnd = now.AddDays(1).AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "delete", bindingId, masterId, null, "series", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", result.Status);

        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("completed", batch.Status);
        Assert.Equal(2, batch.UpdatedCount);

        using var perCal = JsonDocument.Parse(batch.PerCalendarJson);
        var entry = perCal.RootElement[0];
        Assert.Equal(2, entry.GetProperty("deletedCount").GetInt32());
    }

    [Fact]
    public async Task DeleteSeries_AllRowsHaveCorrectSoftDeleteMetadata()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var masterId = Guid.NewGuid();
        var occId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = masterId,
            CalendarId = calendarId,
            Uid = "master",
            Title = "Series Master",
            DtStart = now,
            DtEnd = now.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-series-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "seriesMaster"
        });
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = occId,
            CalendarId = calendarId,
            Uid = "occ",
            Title = "Occurrence",
            DtStart = now.AddDays(1),
            DtEnd = now.AddDays(1).AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var timeProvider = new StubTimeProvider { UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero) };
        var service = CreateService(db, handler, timeProvider: timeProvider);

        var request = new OutlookWriteRequest(
            "delete", bindingId, masterId, null, "series", OpId,
            ExpectedEtag: "W/\"etag\"");

        await service.ExecuteAsync(UserId, request, default);

        db.ChangeTracker.Clear();
        var expected = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero);

        var master = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == masterId);
        Assert.Equal(expected, master.DeletedAt);
        Assert.Equal(OpId, master.DeletedByOperationId);
        Assert.Equal("outlook-writeback", master.DeletedByOperationKind);
        Assert.Equal(expected, master.UpdatedAt);

        var occ = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == occId);
        Assert.Equal(expected, occ.DeletedAt);
        Assert.Equal(OpId, occ.DeletedByOperationId);
        Assert.Equal("outlook-writeback", occ.DeletedByOperationKind);
        Assert.Equal(expected, occ.UpdatedAt);
    }

    [Fact]
    public async Task DeleteSeries_IncludesRequestedEvent_EvenIfInconsistentMasterId()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var masterId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = masterId,
            CalendarId = calendarId,
            Uid = "master",
            Title = "Series Master",
            DtStart = now,
            DtEnd = now.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-series-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "seriesMaster"
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var timeProvider = new StubTimeProvider { UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero) };
        var service = CreateService(db, handler, timeProvider: timeProvider);

        var request = new OutlookWriteRequest(
            "delete", bindingId, masterId, null, "series", OpId,
            ExpectedEtag: "W/\"etag\"");

        await service.ExecuteAsync(UserId, request, default);

        db.ChangeTracker.Clear();
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == masterId);
        Assert.NotNull(stored.DeletedAt);
        Assert.Equal(OpId, stored.DeletedByOperationId);
        Assert.Equal("outlook-writeback", stored.DeletedByOperationKind);

        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal(1, batch.UpdatedCount);
        using var perCal = JsonDocument.Parse(batch.PerCalendarJson);
        Assert.Equal(1, perCal.RootElement[0].GetProperty("deletedCount").GetInt32());
    }

    // ---------- Fix 6A-4: Series delete ignores previously soft-deleted rows ----------

    [Fact]
    public async Task DeleteSeries_IgnoresPreviouslySoftDeletedRows()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var masterId = Guid.NewGuid();
        var occId = Guid.NewGuid();
        var preDeletedOccId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var oldDeletedAt = now.AddDays(-5);
        var oldOpId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        var oldUpdatedAt = now.AddDays(-5);

        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = masterId,
            CalendarId = calendarId,
            Uid = "master",
            Title = "Series Master",
            DtStart = now,
            DtEnd = now.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-series-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "seriesMaster"
        });
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = occId,
            CalendarId = calendarId,
            Uid = "occ",
            Title = "Occurrence",
            DtStart = now.AddDays(1),
            DtEnd = now.AddDays(1).AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence"
        });
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = preDeletedOccId,
            CalendarId = calendarId,
            Uid = "pre-deleted",
            Title = "Already Deleted Occ",
            DtStart = now.AddDays(2),
            DtEnd = now.AddDays(2).AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-2",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence",
            DeletedAt = oldDeletedAt,
            DeletedByOperationId = oldOpId,
            DeletedByOperationKind = "outlook-writeback",
            UpdatedAt = oldUpdatedAt
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var timeProvider = new StubTimeProvider { UtcNowValue = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero) };
        var service = CreateService(db, handler, timeProvider: timeProvider);

        var request = new OutlookWriteRequest(
            "delete", bindingId, occId, null, "series", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", result.Status);

        db.ChangeTracker.Clear();
        var expected = new DateTimeOffset(2026, 7, 8, 12, 0, 0, TimeSpan.Zero);

        var master = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == masterId);
        Assert.Equal(expected, master.DeletedAt);
        Assert.Equal(OpId, master.DeletedByOperationId);
        Assert.Equal("outlook-writeback", master.DeletedByOperationKind);
        Assert.Equal(expected, master.UpdatedAt);

        var occ = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == occId);
        Assert.Equal(expected, occ.DeletedAt);
        Assert.Equal(OpId, occ.DeletedByOperationId);
        Assert.Equal("outlook-writeback", occ.DeletedByOperationKind);
        Assert.Equal(expected, occ.UpdatedAt);

        var preDeleted = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == preDeletedOccId);
        Assert.Equal(oldDeletedAt, preDeleted.DeletedAt);
        Assert.Equal(oldOpId, preDeleted.DeletedByOperationId);
        Assert.Equal("outlook-writeback", preDeleted.DeletedByOperationKind);
        Assert.Equal(oldUpdatedAt, preDeleted.UpdatedAt);

        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("completed", batch.Status);
        Assert.Equal(2, batch.UpdatedCount);

        using var perCal = JsonDocument.Parse(batch.PerCalendarJson);
        var entry = perCal.RootElement[0];
        Assert.Equal(2, entry.GetProperty("deletedCount").GetInt32());

        var allDeleted = await db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.DeletedAt != null && e.OutlookCalendarBindingId == bindingId)
            .ToListAsync();
        Assert.Equal(3, allDeleted.Count);
        var occDeleted = allDeleted.Single(e => e.Id == occId);
        Assert.Equal(expected, occDeleted.DeletedAt);

        var audits = await db.AuditLogs.ToListAsync();
        var audit = Assert.Single(audits);
        Assert.Equal("calendar_event", audit.ResourceType);
        Assert.Equal("outlook.event.delete", audit.Action);
    }

    // ---------- Fix 6A-2: Persist completed batch before audit ----------

    [Fact]
    public async Task Create_BatchCompletedBeforeAudit_AuditFailureStillShowsCompletedBatch()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var fakeAudit = new FakeAuditLogService
        {
            NextException = new InvalidOperationException("audit-failure-secret-xyz")
        };
        var service = CreateService(db, handler, auditLogService: fakeAudit);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        Assert.NotNull(result.Event);
        Assert.Equal(1, fakeAudit.RecordCallCount);

        db.ChangeTracker.Clear();
        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("completed", batch.Status);
        Assert.Equal(1, batch.CreatedCount);
        Assert.DoesNotContain("audit-failure-secret-xyz", batch.ErrorsJson);
        Assert.DoesNotContain("audit-failure-secret-xyz", batch.PerCalendarJson);
        Assert.DoesNotContain("audit-failure-secret-xyz", batch.StepsJson);
    }

    [Fact]
    public async Task Update_BatchCompletedBeforeAudit_AuditFailureStillShowsCompletedBatch()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var fakeAudit = new FakeAuditLogService
        {
            NextException = new InvalidOperationException("update-audit-failure-abc")
        };
        var service = CreateService(db, handler, auditLogService: fakeAudit);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        Assert.Equal(1, fakeAudit.RecordCallCount);

        db.ChangeTracker.Clear();
        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("completed", batch.Status);
        Assert.Equal(1, batch.UpdatedCount);
        Assert.DoesNotContain("update-audit-failure-abc", batch.ErrorsJson);
    }

    // ---------- Fix 6A-3: Exactly-once best-effort success audit ----------

    [Fact]
    public async Task Create_AuditThrows_ReturnsSuccess_BatchCompleted_NoAuditRow_OneAttempt()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var fakeAudit = new FakeAuditLogService
        {
            NextException = new InvalidOperationException("my-secret-exception-message")
        };
        var service = CreateService(db, handler, auditLogService: fakeAudit);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        Assert.NotNull(result.Event);

        db.ChangeTracker.Clear();
        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("completed", batch.Status);
        Assert.Equal(1, batch.CreatedCount);

        Assert.Equal(1, fakeAudit.RecordCallCount);
        Assert.DoesNotContain("my-secret-exception-message", batch.ErrorsJson);
        Assert.DoesNotContain("my-secret-exception-message", batch.PerCalendarJson);
        Assert.DoesNotContain("my-secret-exception-message", batch.StepsJson);

        Assert.False(await db.AuditLogs.AnyAsync());
    }

    [Fact]
    public async Task Create_AuditFailsOnce_BackgroundRecoveryPersistsPendingSuccessAudit()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var auditLog = new OneShotFailingAuditLogService(new AuditLogService(db));
        var service = CreateService(db, handler, auditLogService: auditLog);
        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var firstResult = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", firstResult.Status);
        Assert.False(firstResult.Replayed);
        Assert.Equal(1, auditLog.EnqueueCallCount);
        db.ChangeTracker.Clear();
        var pendingOperation = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(operation => operation.UserId == UserId
                && operation.ClientOperationId == OpId);
        Assert.Equal("completed", pendingOperation.State);
        Assert.True(pendingOperation.SuccessAuditPending);
        Assert.False(await db.AuditLogs.AnyAsync());

        var repairedCount = await service.RepairPendingSuccessAuditsAsync(default);

        Assert.Equal(1, repairedCount);
        Assert.Equal(2, auditLog.EnqueueCallCount);
        Assert.Single(handler.Requests);
        db.ChangeTracker.Clear();
        var completedOperation = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(operation => operation.UserId == UserId
                && operation.ClientOperationId == OpId);
        Assert.False(completedOperation.SuccessAuditPending);
        Assert.Null(completedOperation.SuccessAuditClaimedAt);
        var audit = await db.AuditLogs.SingleAsync();
        Assert.Equal(completedOperation.Id.ToString("D"), audit.CorrelationId);
        Assert.Equal("outlook.event.create", audit.Action);
    }

    [Fact]
    public async Task Update_AuditFailsOnce_BackgroundRecoveryPersistsPendingSuccessAudit()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var auditLog = new OneShotFailingAuditLogService(new AuditLogService(db));
        var service = CreateService(db, handler, auditLogService: auditLog);
        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var firstResult = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", firstResult.Status);
        Assert.False(firstResult.Replayed);
        Assert.Equal(1, auditLog.EnqueueCallCount);
        db.ChangeTracker.Clear();
        var pendingOperation = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(operation => operation.UserId == UserId
                && operation.ClientOperationId == OpId);
        Assert.Equal("completed", pendingOperation.State);
        Assert.True(pendingOperation.SuccessAuditPending);
        Assert.False(await db.AuditLogs.AnyAsync());

        var repairedCount = await service.RepairPendingSuccessAuditsAsync(default);

        Assert.Equal(1, repairedCount);
        Assert.Equal(2, auditLog.EnqueueCallCount);
        Assert.Single(handler.Requests);
        db.ChangeTracker.Clear();
        var completedOperation = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(operation => operation.UserId == UserId
                && operation.ClientOperationId == OpId);
        Assert.False(completedOperation.SuccessAuditPending);
        Assert.Null(completedOperation.SuccessAuditClaimedAt);
        var audit = await db.AuditLogs.SingleAsync();
        Assert.Equal(completedOperation.Id.ToString("D"), audit.CorrelationId);
        Assert.Equal("outlook.event.update", audit.Action);
    }

    [Fact]
    public async Task Delete_AuditFailsOnce_BackgroundRecoveryPersistsPendingSuccessAudit()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var auditLog = new OneShotFailingAuditLogService(new AuditLogService(db));
        var service = CreateService(db, handler, auditLogService: auditLog);
        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var firstResult = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", firstResult.Status);
        Assert.False(firstResult.Replayed);
        Assert.Equal(1, auditLog.EnqueueCallCount);
        db.ChangeTracker.Clear();
        var pendingOperation = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(operation => operation.UserId == UserId
                && operation.ClientOperationId == OpId);
        Assert.Equal("completed", pendingOperation.State);
        Assert.True(pendingOperation.SuccessAuditPending);
        Assert.False(await db.AuditLogs.AnyAsync());

        var repairedCount = await service.RepairPendingSuccessAuditsAsync(default);

        Assert.Equal(1, repairedCount);
        Assert.Equal(2, auditLog.EnqueueCallCount);
        Assert.Single(handler.Requests);
        db.ChangeTracker.Clear();
        var completedOperation = await db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(operation => operation.UserId == UserId
                && operation.ClientOperationId == OpId);
        Assert.False(completedOperation.SuccessAuditPending);
        Assert.Null(completedOperation.SuccessAuditClaimedAt);
        var audit = await db.AuditLogs.SingleAsync();
        Assert.Equal(completedOperation.Id.ToString("D"), audit.CorrelationId);
        Assert.Equal("outlook.event.delete", audit.Action);
    }

    [Fact]
    public async Task Update_AuditThrows_ReturnsSuccess_BatchCompleted_NoAuditRow_OneAttempt()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var fakeAudit = new FakeAuditLogService
        {
            NextException = new InvalidOperationException("update-secret-exception")
        };
        var service = CreateService(db, handler, auditLogService: fakeAudit);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);

        db.ChangeTracker.Clear();
        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("completed", batch.Status);
        Assert.Equal(1, batch.UpdatedCount);

        Assert.Equal(1, fakeAudit.RecordCallCount);
        Assert.DoesNotContain("update-secret-exception", batch.ErrorsJson);

        Assert.False(await db.AuditLogs.AnyAsync());
    }

    [Fact]
    public async Task Delete_AuditThrows_ReturnsSuccess_BatchCompleted_NoAuditRow_OneAttempt()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NoContent);
        var fakeAudit = new FakeAuditLogService
        {
            NextException = new InvalidOperationException("delete-secret-exception")
        };
        var service = CreateService(db, handler, auditLogService: fakeAudit);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", result.Status);

        db.ChangeTracker.Clear();
        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("completed", batch.Status);
        Assert.Equal(1, batch.UpdatedCount);

        Assert.Equal(1, fakeAudit.RecordCallCount);
        Assert.DoesNotContain("delete-secret-exception", batch.ErrorsJson);

        Assert.False(await db.AuditLogs.AnyAsync());
    }

    [Fact]
    public async Task Create_Success_AuditResourceTypeCalendarEvent()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var fakeAudit = new FakeAuditLogService();
        var service = CreateService(db, handler, auditLogService: fakeAudit);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        Assert.Equal(1, fakeAudit.RecordCallCount);

        var auditRequest = Assert.Single(fakeAudit.Requests);
        Assert.Equal("outlook.event.create", auditRequest.Action);
        Assert.Equal("calendar_event", auditRequest.ResourceType);
    }

    [Fact]
    public async Task Delete404_AuditResourceTypeCalendarEvent()
    {
        await using var db = CreateDb();
        var (_, bindingId, _, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.NotFound);
        var fakeAudit = new FakeAuditLogService();
        var service = CreateService(db, handler, auditLogService: fakeAudit);

        var request = new OutlookWriteRequest(
            "delete", bindingId, eventId, null, "instance", OpId,
            ExpectedEtag: "W/\"etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("deleted", result.Status);
        Assert.Equal(1, fakeAudit.RecordCallCount);

        var auditRequest = Assert.Single(fakeAudit.Requests);
        Assert.Equal("outlook.event.delete", auditRequest.Action);
        Assert.Equal("calendar_event", auditRequest.ResourceType);
    }

    // ---------- Fix 6A-4: Safe failure history ----------

    [Fact]
    public async Task FailBatch_GraphRequestException_UsesSafeMessage()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        var secretMessage = "s3cret-graph-response-payload-leak";
        handler.Enqueue(HttpStatusCode.InternalServerError, $"{{\"error\":{{\"code\":\"ServerError\",\"message\":\"{secretMessage}\"}}}}");
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        try { await service.ExecuteAsync(UserId, request, default); } catch { }

        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("failed", batch.Status);
        Assert.DoesNotContain(secretMessage, batch.ErrorsJson);
        Assert.DoesNotContain(secretMessage, batch.ErrorSummary);
        Assert.Contains("Outlook writeback request failed", batch.ErrorSummary);
        Assert.Contains("PROVIDER_UNAVAILABLE", batch.ErrorSummary);
        Assert.Contains("PROVIDER_UNAVAILABLE", batch.ErrorsJson);
    }

    [Fact]
    public async Task FailBatch_UnknownException_UsesSafeMessage()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueException(new HttpRequestException("top-secret-stack-trace"));
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        try { await service.ExecuteAsync(UserId, request, default); } catch { }

        var batch = await db.Set<OutlookSyncBatchEntity>().FirstAsync();
        Assert.Equal("failed", batch.Status);
        Assert.DoesNotContain("top-secret-stack-trace", batch.ErrorsJson);
        Assert.DoesNotContain("top-secret-stack-trace", batch.ErrorSummary);
        Assert.DoesNotContain("ArgumentException", batch.ErrorSummary);
    }

    // ---------- Task 5 correction: PIM file attachment ownership validation and persistence ----------

    [Fact]
    public async Task Create_ClientOutlookReference_NotPersisted_GraphPayloadHasNoAttachments()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);

        var forgedOutlookRef = new EventAttachmentReferenceDto("outlook", "forged-att-1", "Forged.pdf");
        var request = new OutlookWriteRequest(
            "create", bindingId, null,
            MakeDraft(calendarId) with { AttachmentReferences = new[] { forgedOutlookRef } },
            "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        Assert.NotNull(result.Event);
        Assert.NotNull(result.Event.AttachmentReferences);
        Assert.Empty(result.Event.AttachmentReferences!);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.NotNull(stored);
        Assert.Empty(EventFieldCodec.DeserializeAttachments(stored!.AttachmentReferencesJson));

        var req = Assert.Single(handler.Requests);
        var body = await req.Content!.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.TryGetProperty("attachments", out _));
    }

    [Fact]
    public async Task Update_ClientOutlookReference_NotPersisted_SyncedOutlookReferencesRetained()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        evt.AttachmentReferencesJson = """
            [{"kind":"outlook","id":"att-1","name":"Synced.pdf","contentType":"application/pdf","size":20,"canDownload":true}]
            """;
        await db.SaveChangesAsync();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var forgedOutlookRef = new EventAttachmentReferenceDto("outlook", "forged-att-9", "Forged.pdf");
        var request = new OutlookWriteRequest(
            "update", bindingId, eventId,
            MakeDraft(calendarId) with { AttachmentReferences = new[] { forgedOutlookRef } },
            "instance", OpId, ExpectedEtag: "W/\"expected-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        Assert.NotNull(result.Event);
        var returned = result.Event!.AttachmentReferences!;
        var outlook = Assert.Single(returned);
        Assert.Equal("att-1", outlook.Id);
        Assert.Equal("Synced.pdf", outlook.Name);
        Assert.DoesNotContain(returned, r => r.Id == "forged-att-9");

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        var persisted = EventFieldCodec.DeserializeAttachments(stored.AttachmentReferencesJson);
        Assert.Equal("att-1", Assert.Single(persisted).Id);
        Assert.DoesNotContain(persisted, r => r.Id == "forged-att-9");

        var req = Assert.Single(handler.Requests);
        var body = await req.Content!.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.TryGetProperty("attachments", out _));
    }

    [Fact]
    public async Task Create_WithValidOwnedPimFile_PersistsPimFileReference_AndGraphPayloadHasNoAttachmentField()
    {
        await using var db = CreateDb();
        PimDbContext.RegisterModuleAssembly(typeof(FileItemEntity).Assembly);
        var (_, item) = SeedFileItem(db, UserId);
        await db.SaveChangesAsync();
        var (_, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);

        var pimFileRef = new EventAttachmentReferenceDto("pimFile", item.Id.ToString(), item.Name);
        var request = new OutlookWriteRequest(
            "create", bindingId, null,
            MakeDraft(calendarId) with { AttachmentReferences = new[] { pimFileRef } },
            "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        var returnedRef = Assert.Single(result.Event!.AttachmentReferences!);
        Assert.Equal("pimFile", returnedRef.Kind);
        Assert.Equal(item.Id.ToString(), returnedRef.Id);
        Assert.Equal(item.Name, returnedRef.Name);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.NotNull(stored);
        var persisted = EventFieldCodec.DeserializeAttachments(stored!.AttachmentReferencesJson);
        Assert.Equal(item.Id.ToString(), Assert.Single(persisted).Id);

        var req = Assert.Single(handler.Requests);
        var body = await req.Content!.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.TryGetProperty("attachments", out _));
    }

    [Fact]
    public async Task Update_WithNewValidPimFile_ReplacesLocalPimFileReferences_AndRetainsSyncedOutlookReference()
    {
        await using var db = CreateDb();
        PimDbContext.RegisterModuleAssembly(typeof(FileItemEntity).Assembly);
        var (_, item) = SeedFileItem(db, UserId);
        await db.SaveChangesAsync();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        evt.AttachmentReferencesJson = """
            [
                {"kind":"pimFile","id":"pim-file-old","name":"Old.pdf","contentType":"application/pdf","size":10,"canDownload":true},
                {"kind":"outlook","id":"att-1","name":"Synced.pdf","contentType":"application/pdf","size":20,"canDownload":true}
            ]
            """;
        await db.SaveChangesAsync();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var pimFileRef = new EventAttachmentReferenceDto("pimFile", item.Id.ToString(), item.Name);
        var request = new OutlookWriteRequest(
            "update", bindingId, eventId,
            MakeDraft(calendarId) with { AttachmentReferences = new[] { pimFileRef } },
            "instance", OpId, ExpectedEtag: "W/\"expected-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        var returned = result.Event!.AttachmentReferences!;
        Assert.Equal(2, returned.Count);
        Assert.Equal(item.Id.ToString(), Assert.Single(returned, r => r.Kind == "pimFile").Id);
        var outlook = Assert.Single(returned, r => r.Kind == "outlook");
        Assert.Equal("att-1", outlook.Id);
        Assert.Equal("Synced.pdf", outlook.Name);

        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        var persisted = EventFieldCodec.DeserializeAttachments(stored.AttachmentReferencesJson);
        Assert.Equal(2, persisted.Count);
        Assert.DoesNotContain(persisted, r => r.Id == "pim-file-old");
        Assert.Equal(item.Id.ToString(), Assert.Single(persisted, r => r.Kind == "pimFile").Id);
        Assert.Equal("att-1", Assert.Single(persisted, r => r.Kind == "outlook").Id);
    }

    [Fact]
    public async Task Update_InvalidPimFileReference_FailsBeforeAnyGraphRequest()
    {
        await using var db = CreateDb();
        PimDbContext.RegisterModuleAssembly(typeof(FileItemEntity).Assembly);
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId,
            MakeDraft(calendarId) with
            {
                AttachmentReferences = new[]
                {
                    new EventAttachmentReferenceDto("pimFile", Guid.NewGuid().ToString(), "Missing.pdf")
                }
            },
            "instance", OpId, ExpectedEtag: "W/\"expected-etag\"");

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.True(ex.ErrorCode > 0);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Update_FolderPimFileReference_FailsBeforeAnyGraphRequest()
    {
        await using var db = CreateDb();
        PimDbContext.RegisterModuleAssembly(typeof(FileItemEntity).Assembly);
        var (_, folderItem) = SeedFileItem(db, UserId, itemType: "folder");
        await db.SaveChangesAsync();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId,
            MakeDraft(calendarId) with
            {
                AttachmentReferences = new[]
                {
                    new EventAttachmentReferenceDto("pimFile", folderItem.Id.ToString(), folderItem.Name)
                }
            },
            "instance", OpId, ExpectedEtag: "W/\"expected-etag\"");

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.True(ex.ErrorCode > 0);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Update_NonOwnedPimFileReference_FailsBeforeAnyGraphRequest()
    {
        await using var db = CreateDb();
        PimDbContext.RegisterModuleAssembly(typeof(FileItemEntity).Assembly);
        var (_, item) = SeedFileItem(db, OtherUserId);
        await db.SaveChangesAsync();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId,
            MakeDraft(calendarId) with
            {
                AttachmentReferences = new[]
                {
                    new EventAttachmentReferenceDto("pimFile", item.Id.ToString(), item.Name)
                }
            },
            "instance", OpId, ExpectedEtag: "W/\"expected-etag\"");

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            service.ExecuteAsync(UserId, request, default));
        Assert.True(ex.ErrorCode > 0);
        Assert.Empty(handler.Requests);
    }

    // ---------- Task 5 correction: null/empty attachment reference contract ----------

    private const string ExistingMixedReferencesJson = """
        [
            {"kind":"pimFile","id":"pim-file-old","name":"Old.pdf","contentType":"application/pdf","size":10,"canDownload":true},
            {"kind":"outlook","id":"att-1","name":"Synced.pdf","contentType":"application/pdf","size":20,"canDownload":true}
        ]
        """;

    [Fact]
    public async Task Update_NullAttachmentReferences_PreservesExistingPimFileAndOutlookReferences()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        evt.AttachmentReferencesJson = ExistingMixedReferencesJson;
        await db.SaveChangesAsync();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId, MakeDraft(calendarId), "instance", OpId,
            ExpectedEtag: "W/\"expected-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        var persisted = EventFieldCodec.DeserializeAttachments(stored.AttachmentReferencesJson);
        Assert.Equal(2, persisted.Count);
        Assert.Equal("pim-file-old", Assert.Single(persisted, r => r.Kind == "pimFile").Id);
        Assert.Equal("att-1", Assert.Single(persisted, r => r.Kind == "outlook").Id);
    }

    [Fact]
    public async Task Update_EmptyAttachmentReferences_ClearsPimFileButRetainsOutlookReferences()
    {
        await using var db = CreateDb();
        var (_, bindingId, calendarId, eventId) = await SetupUpdateAsync(db, UserId);
        var evt = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        evt.AttachmentReferencesJson = ExistingMixedReferencesJson;
        await db.SaveChangesAsync();
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.OK, UpdatedEventJson());
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "update", bindingId, eventId,
            MakeDraft(calendarId) with { AttachmentReferences = Array.Empty<EventAttachmentReferenceDto>() },
            "instance", OpId, ExpectedEtag: "W/\"expected-etag\"");

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("updated", result.Status);
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(e => e.Id == eventId);
        var persisted = EventFieldCodec.DeserializeAttachments(stored.AttachmentReferencesJson);
        var outlook = Assert.Single(persisted);
        Assert.Equal("outlook", outlook.Kind);
        Assert.Equal("att-1", outlook.Id);
    }

    [Fact]
    public async Task ReplayCreate_SoftDeletedEntity_NullAttachmentReferences_PreservesExistingReferences()
    {
        await using var db = CreateDb();
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, UserId);
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = Guid.NewGuid(),
            CalendarId = calendarId,
            Uid = "ical-1@outlook",
            Title = "Old Title",
            DtStart = DateTimeOffset.UtcNow,
            DtEnd = DateTimeOffset.UtcNow.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-event-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            DeletedAt = DateTimeOffset.UtcNow.AddDays(-1),
            DeletedByOperationId = Guid.NewGuid(),
            DeletedByOperationKind = "outlook-writeback",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-30),
            AttachmentReferencesJson = ExistingMixedReferencesJson
        });
        await db.SaveChangesAsync();

        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var service = CreateService(db, handler);

        var request = new OutlookWriteRequest(
            "create", bindingId, null, MakeDraft(calendarId), "instance", OpId);

        var result = await service.ExecuteAsync(UserId, request, default);

        Assert.Equal("created", result.Status);
        var stored = await db.Set<EventEntity>().IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.OutlookEventId == "graph-event-1");
        Assert.NotNull(stored);
        var persisted = EventFieldCodec.DeserializeAttachments(stored!.AttachmentReferencesJson);
        Assert.Equal(2, persisted.Count);
        Assert.Equal("pim-file-old", Assert.Single(persisted, r => r.Kind == "pimFile").Id);
        Assert.Equal("att-1", Assert.Single(persisted, r => r.Kind == "outlook").Id);
    }

    // ---------- Helpers ----------

    private static PimDbContext CreateDb()
    {
        return CreateDb($"writeback-{Guid.NewGuid():N}", SharedDatabaseRoot);
    }

    private static PimDbContext CreateDb(string databaseName, InMemoryDatabaseRoot root)
    {
        PimDbContext.RegisterModuleAssembly(typeof(EventEntity).Assembly);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(databaseName, root)
            .UseInternalServiceProvider(SharedEfServiceProvider)
            .Options;
        return new WritebackTestDbContext(options);
    }

    private static async Task AssertWriteStatusWithDiagnosticsAsync(
        PimDbContext db, OutlookWriteResult result, string expectedStatus)
    {
        if (string.Equals(result.Status, expectedStatus, StringComparison.Ordinal))
            return;

        db.ChangeTracker.Clear();
        var operation = result.ClientOperationId is { } operationId
            ? await db.Set<OutlookWritebackOperationEntity>()
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(item => item.UserId == UserId
                    && item.ClientOperationId == operationId)
            : null;
        var batch = result.OutlookSyncBatchId is { } batchId
            ? await db.Set<OutlookSyncBatchEntity>()
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(item => item.Id == batchId)
            : null;

        Assert.True(
            string.Equals(result.Status, expectedStatus, StringComparison.Ordinal),
            $"Expected write status '{expectedStatus}', got '{result.Status}'. "
            + $"resultErrorCode={result.ErrorCode ?? "<none>"}; "
            + $"operationState={operation?.State ?? "<missing>"}; "
            + $"operationErrorCode={operation?.ErrorCode ?? "<none>"}; "
            + $"batchStatus={batch?.Status ?? "<missing>"}; "
            + $"batchErrors={batch?.ErrorsJson ?? "<missing>"}");
    }

    private static ClaimBarrierDbContext CreateClaimBarrierDb(
        string databaseName, InMemoryDatabaseRoot root, ClaimSaveBarrier barrier)
    {
        PimDbContext.RegisterModuleAssembly(typeof(EventEntity).Assembly);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(databaseName, root)
            .UseInternalServiceProvider(SharedEfServiceProvider)
            .Options;
        return new ClaimBarrierDbContext(options, barrier);
    }

    private static (FileProviderEntity Provider, FileItemEntity Item) SeedFileItem(
        PimDbContext db, Guid ownerUserId, bool deleted = false, string itemType = "file")
    {
        var provider = new FileProviderEntity
        {
            Id = Guid.NewGuid(),
            UserId = ownerUserId,
            Provider = "onedrive",
            AccountId = "test-account",
            Status = "connected"
        };
        var item = new FileItemEntity
        {
            Id = Guid.NewGuid(),
            ProviderId = provider.Id,
            Name = "Contract.pdf",
            ItemType = itemType,
            Path = "/Contract.pdf",
            IsDeleted = deleted
        };
        db.Set<FileProviderEntity>().Add(provider);
        db.Set<FileItemEntity>().Add(item);
        return (provider, item);
    }

    private static SaveCountingDbContext CreateCountingDb()
    {
        PimDbContext.RegisterModuleAssembly(typeof(EventEntity).Assembly);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase($"writeback-counting-{Guid.NewGuid()}")
            .Options;
        return new SaveCountingDbContext(options);
    }

    private static async Task<(Guid ConnectionId, Guid BindingId, Guid CalendarId)> SetupStandardAsync(
        PimDbContext db, Guid userId)
    {
        var calendarId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        var bindingId = Guid.NewGuid();

        db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = calendarId,
            UserId = userId,
            Name = "Test Calendar",
            IsDefault = true,
            Source = "outlook"
        });

        db.Set<OutlookConnectionEntity>().Add(new OutlookConnectionEntity
        {
            Id = connectionId,
            UserId = userId,
            Status = "connected",
            TokenHealth = "healthy"
        });

        db.Set<OutlookCalendarBindingEntity>().Add(new OutlookCalendarBindingEntity
        {
            Id = bindingId,
            ConnectionId = connectionId,
            PimCalendarId = calendarId,
            GraphCalendarId = "cal-1",
            CanEdit = true,
            RemoteState = "active",
            Name = "Test Binding"
        });

        await db.SaveChangesAsync();
        return (connectionId, bindingId, calendarId);
    }

    private static async Task<(Guid ConnectionId, Guid BindingId, Guid CalendarId, Guid EventId)> SetupUpdateAsync(
        PimDbContext db, Guid userId)
    {
        var (connectionId, bindingId, calendarId) = await SetupStandardAsync(db, userId);
        var eventId = Guid.NewGuid();
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = eventId,
            CalendarId = calendarId,
            Uid = "original@outlook",
            Title = "Original Title",
            Description = DescriptionSecret,
            Location = "Original Room",
            DtStart = new DateTimeOffset(2026, 7, 8, 9, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 7, 8, 10, 0, 0, TimeSpan.Zero),
            Source = "outlook",
            Status = "CONFIRMED",
            OutlookEventId = "graph-event-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "singleInstance",
            OutlookChangeKey = "change-original",
            OutlookEtag = "W/\"original-etag\""
        });
        await db.SaveChangesAsync();
        return (connectionId, bindingId, calendarId, eventId);
    }

    private static void SeedSeriesMasterAndOccurrence(
        PimDbContext db, Guid connectionId, Guid bindingId, Guid calendarId)
    {
        var now = DateTimeOffset.UtcNow;
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = Guid.NewGuid(),
            CalendarId = calendarId,
            Uid = "master@outlook",
            Title = "Series Master",
            DtStart = now,
            DtEnd = now.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-series-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "seriesMaster",
            OutlookEtag = "W/\"master-etag\""
        });
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = Guid.NewGuid(),
            CalendarId = calendarId,
            Uid = "occ@outlook",
            Title = "Occurrence",
            DtStart = now.AddDays(1),
            DtEnd = now.AddDays(1).AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-occ-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookSeriesMasterId = "graph-series-1",
            OutlookEventType = "occurrence",
            OutlookEtag = "W/\"occ-etag\""
        });
    }

    private static async Task<(Guid MasterId, string RecurrenceId)>
        SeedSyntheticOccurrenceSeriesAsync(
            PimDbContext db, Guid connectionId, Guid bindingId, Guid calendarId)
    {
        var masterId = Guid.NewGuid();
        var seriesStart = new DateTimeOffset(2026, 7, 8, 9, 0, 0, TimeSpan.Zero);
        var recurrenceId = new DateTimeOffset(2026, 7, 9, 9, 0, 0, TimeSpan.Zero)
            .ToUniversalTime()
            .ToString("O");
        db.Set<EventEntity>().Add(new EventEntity
        {
            Id = masterId,
            CalendarId = calendarId,
            Uid = "ical-series",
            Title = "Series Master",
            DtStart = seriesStart,
            DtEnd = seriesStart.AddHours(1),
            Source = "outlook",
            Status = "CONFIRMED",
            RRule = "FREQ=DAILY;COUNT=5",
            IsSeriesMaster = true,
            TimeZoneId = "UTC",
            SourceTimeZoneId = "UTC",
            OriginalStartTimeZone = "UTC",
            OriginalEndTimeZone = "UTC",
            OutlookEventId = "graph-series-1",
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "seriesMaster",
            OutlookEtag = "W/\"master-etag\""
        });
        await db.SaveChangesAsync();
        return (masterId, recurrenceId);
    }

    private static OutlookEventWriteService CreateService(
        PimDbContext db,
        HttpMessageHandler handler,
        FakeOutlookAccessTokenProvider? tokens = null,
        StubTimeProvider? timeProvider = null,
        IAuditLogService? auditLogService = null,
        ILogger<OutlookEventWriteService>? logger = null)
    {
        tokens ??= new FakeOutlookAccessTokenProvider();
        timeProvider ??= new StubTimeProvider();
        logger ??= NullLogger<OutlookEventWriteService>.Instance;
        var factory = new StubHttpClientFactory(handler);
        var graph = new GraphCalendarClient(factory, tokens, timeProvider);
        var audit = auditLogService is not null
            ? new CalendarAuditWriter(auditLogService)
            : new CalendarAuditWriter(new AuditLogService(db));
        return new OutlookEventWriteService(
            db, graph, audit, timeProvider, logger);
    }

    private static Guid SyntheticOccurrenceId(Guid masterId, string recurrenceId)
        => RecurrenceService.DeriveOccurrenceId(
            masterId,
            DateTimeOffset.Parse(
                recurrenceId,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind));

    private static CreateEventRequest MakeDraft(Guid calendarId) => new(
        CalendarId: calendarId,
        Title: "Test Subject",
        Description: DescriptionSecret,
        Location: "Room A",
        DtStart: new DateTimeOffset(2026, 7, 8, 9, 0, 0, TimeSpan.Zero),
        DtEnd: new DateTimeOffset(2026, 7, 8, 10, 0, 0, TimeSpan.Zero),
        RRule: null);

    private static string UpdatedEventJson(string subject = "Updated Subject") => $$"""
    {
        "@odata.etag": "updated-etag",
        "id": "graph-event-1",
        "subject": "{{subject}}",
        "body": {"contentType": "text", "content": "Updated desc"},
        "start": {"dateTime": "2026-07-08T14:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-07-08T15:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Room C"},
        "isAllDay": false,
        "type": "singleInstance",
        "seriesMasterId": null,
        "recurrence": null,
        "iCalUId": "ical-1",
        "changeKey": "change-updated",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC"
    }
    """;

    private static string GraphEventMatchingDraftJson(CreateEventRequest draft)
    {
        static string Format(DateTimeOffset value)
            => value.UtcDateTime.ToString(
                "yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture);

        var bodyContentType = string.Equals(
            draft.DescriptionFormat, "html", StringComparison.OrdinalIgnoreCase)
            ? "html"
            : "text";
        var bodyContent = bodyContentType == "html"
            ? EventDescriptionSanitizer.NormalizeHtml(draft.Description ?? string.Empty)
            : draft.Description ?? string.Empty;
        var json = new
        {
            odataEtag = "reconciled-etag",
            id = "graph-event-1",
            subject = draft.Title,
            body = new { contentType = bodyContentType, content = bodyContent },
            location = new { displayName = draft.Location ?? string.Empty },
            start = new { dateTime = Format(draft.DtStart), timeZone = "UTC" },
            end = new { dateTime = Format(draft.DtEnd), timeZone = "UTC" },
            isAllDay = draft.IsAllDay,
            type = "singleInstance",
            seriesMasterId = (string?)null,
            recurrence = (object?)null,
            iCalUId = "ical-1",
            changeKey = "change-reconciled",
            originalStartTimeZone = "UTC",
            originalEndTimeZone = "UTC"
        };
        var serialized = JsonSerializer.Serialize(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return serialized.Replace("odataEtag", "@odata.etag", StringComparison.Ordinal);
    }

    private static string RestoredOriginalEventJson(string id = "graph-event-1") => $$"""
    {
        "@odata.etag": "restored-etag",
        "id": "{{id}}",
        "subject": "Original Title",
        "body": {"contentType": "text", "content": "{{DescriptionSecret}}"},
        "start": {"dateTime": "2026-07-08T09:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-07-08T10:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Original Room"},
        "isAllDay": false,
        "type": "singleInstance",
        "seriesMasterId": null,
        "recurrence": null,
        "iCalUId": "ical-restored",
        "changeKey": "change-restored",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC"
    }
    """;

    private static string MasterUpdateResponseJson(
        string? id = null, string etag = "master-etag")
    {
        var eid = id ?? "graph-series-1";
        return $@"
{{
    ""@odata.etag"": ""{etag}"",
    ""id"": ""{eid}"",
    ""subject"": ""Updated Master"",
    ""body"": {{""contentType"": ""text"", ""content"": ""Master desc""}},
    ""start"": {{""dateTime"": ""2026-07-08T09:00:00.0000000Z"", ""timeZone"": ""UTC""}},
    ""end"": {{""dateTime"": ""2026-07-08T10:00:00.0000000Z"", ""timeZone"": ""UTC""}},
    ""location"": {{""displayName"": ""Master Room""}},
    ""isAllDay"": false,
    ""type"": ""seriesMaster"",
    ""seriesMasterId"": null,
    ""recurrence"": {{""pattern"": {{""type"": ""weekly""}}, ""range"": {{""type"": ""noEnd""}}}},
    ""iCalUId"": ""ical-series"",
    ""changeKey"": ""change-master"",
    ""originalStartTimeZone"": ""UTC"",
    ""originalEndTimeZone"": ""UTC""
}}
";
    }

    private static string MalformedEventJsonMissingStart() => """
    {
        "@odata.etag": "malformed-etag",
        "id": "graph-event-1",
        "subject": "Malformed Event",
        "body": {"contentType": "text", "content": "Malformed desc"},
        "location": {"displayName": "Room X"},
        "isAllDay": false,
        "type": "singleInstance",
        "seriesMasterId": null,
        "recurrence": null,
        "iCalUId": "ical-1",
        "changeKey": "change-mal",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC"
    }
    """;

    private sealed record EventWriteSnapshot(
        string Title, string? Description, string? Location,
        DateTimeOffset DtStart, DateTimeOffset DtEnd,
        bool IsAllDay, string Uid, string Source,
        string? OutlookEventId, string? OutlookEtag, string? OutlookEventType,
        string? OutlookSeriesMasterId, string? OutlookChangeKey,
        string? OriginalStartTimeZone, string? OriginalEndTimeZone,
        Guid? LastSeenSyncGeneration, string? OutlookSyncState,
        DateTimeOffset? DeletedAt, Guid? DeletedByOperationId, string? DeletedByOperationKind);

    private static async Task<EventWriteSnapshot> SnapshotEventWriteStateAsync(
        PimDbContext db, Guid eventId)
    {
        var e = await db.Set<EventEntity>().IgnoreQueryFilters().FirstAsync(x => x.Id == eventId);
        return new EventWriteSnapshot(
            e.Title, e.Description, e.Location, e.DtStart, e.DtEnd,
            e.IsAllDay, e.Uid, e.Source, e.OutlookEventId, e.OutlookEtag,
            e.OutlookEventType, e.OutlookSeriesMasterId, e.OutlookChangeKey,
            e.OriginalStartTimeZone, e.OriginalEndTimeZone,
            e.LastSeenSyncGeneration, e.OutlookSyncState,
            e.DeletedAt, e.DeletedByOperationId, e.DeletedByOperationKind);
    }

    private class WritebackTestDbContext : PimDbContext
    {
        public WritebackTestDbContext(DbContextOptions<PimDbContext> options) : base(options) { }

        // The shared test provider registers the model-cache factory directly.
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) { }
    }

    private sealed class SaveCountingDbContext : WritebackTestDbContext
    {
        public int SaveCallCount { get; private set; }
        public int? ThrowOnCallNumber { get; set; }

        public SaveCountingDbContext(DbContextOptions<PimDbContext> options) : base(options) { }

        public void ResetSaveCallCount() => SaveCallCount = 0;

        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            SaveCallCount++;
            if (ThrowOnCallNumber.HasValue && SaveCallCount == ThrowOnCallNumber.Value)
                throw new InvalidOperationException($"forced-save-failure-on-call-{SaveCallCount}");
            return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
    }

    private sealed class ClaimSaveBarrier
    {
        private readonly TaskCompletionSource _bothArrived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        public async Task WaitForBothAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _arrivals) == 2)
                _bothArrived.TrySetResult();
            await _bothArrived.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));

        public sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();
            public void Dispose() { }
        }
    }

    private sealed class ClaimBarrierDbContext : WritebackTestDbContext
    {
        private readonly ClaimSaveBarrier _barrier;
        private int _barrierUsed;

        public ClaimBarrierDbContext(
            DbContextOptions<PimDbContext> options, ClaimSaveBarrier barrier) : base(options)
            => _barrier = barrier;

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
            => SaveChangesWithBarrierAsync(true, cancellationToken);

        public override Task<int> SaveChangesAsync(
            bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
            => SaveChangesWithBarrierAsync(acceptAllChangesOnSuccess, cancellationToken);

        private async Task<int> SaveChangesWithBarrierAsync(
            bool acceptAllChangesOnSuccess, CancellationToken cancellationToken)
        {
            var claim = ChangeTracker.Entries<OutlookWritebackOperationEntity>()
                .Any(entry => entry.State == EntityState.Modified
                    && entry.Entity.State == "processing"
                    && entry.Entity.ConcurrencyVersion > 0);
            if (claim && Interlocked.Exchange(ref _barrierUsed, 1) == 0)
                await _barrier.WaitForBothAsync(cancellationToken);
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
    }

    private sealed class ThrowAfterCompletedWritebackSaveDbContext : WritebackTestDbContext
    {
        private int _thrown;

        public ThrowAfterCompletedWritebackSaveDbContext(DbContextOptions<PimDbContext> options)
            : base(options)
        {
        }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
            => SaveChangesAndDropAcknowledgementAsync(true, cancellationToken);

        public override Task<int> SaveChangesAsync(
            bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
            => SaveChangesAndDropAcknowledgementAsync(acceptAllChangesOnSuccess, cancellationToken);

        private async Task<int> SaveChangesAndDropAcknowledgementAsync(
            bool acceptAllChangesOnSuccess, CancellationToken cancellationToken)
        {
            var completingWriteback = ChangeTracker.Entries<OutlookWritebackOperationEntity>()
                .Any(entry => entry.State != EntityState.Unchanged
                    && entry.Entity.State == "completed");
            var savedCount = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            if (completingWriteback && Interlocked.Exchange(ref _thrown, 1) == 0)
                throw new InvalidOperationException("simulated lost database acknowledgement");
            return savedCount;
        }
    }

    private sealed class CountingHttpMessageHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        public void Enqueue(HttpStatusCode statusCode, string? body = null)
        {
            _responses.Enqueue(_ =>
            {
                var response = new HttpResponseMessage(statusCode);
                if (body is not null)
                    response.Content = new StringContent(body, Encoding.UTF8, "application/json");
                return response;
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            if (!_responses.TryDequeue(out var createResponse))
                throw new InvalidOperationException("No scripted HTTP response remains.");
            var response = createResponse(request);
            return Task.FromResult(response);
        }
    }

    private sealed class FakeAuditLogService : IAuditLogService
    {
        /// <summary>
        /// 本桩不参与「业务 + 审计单次提交」流程；为保持与 <see cref="RecordAsync"/> 一致的
        /// 记录/抛异常语义，直接委托给它（这些桩的 RecordAsync 都是同步完成的）。
        /// </summary>
        public AuditLogDto Enqueue(CreateAuditLogRequest request)
            => RecordAsync(request).GetAwaiter().GetResult();
        public int RecordCallCount { get; private set; }
        public Exception? NextException { get; set; }
        public List<CreateAuditLogRequest> Requests { get; } = [];

        public Task<AuditLogDto> RecordAsync(CreateAuditLogRequest request, CancellationToken ct = default)
        {
            RecordCallCount++;
            Requests.Add(request);
            if (NextException is not null)
                throw NextException;
            return Task.FromResult(new AuditLogDto(
                Guid.NewGuid(), request.UserId, request.ActorType, request.Action,
                request.ResourceType, request.ResourceId, request.Source,
                AuditResult.Success, null, DateTimeOffset.UtcNow));
        }
    }

    private sealed class OneShotFailingAuditLogService : IAuditLogService
    {
        private readonly IAuditLogService _inner;
        private int _enqueueCallCount;

        public OneShotFailingAuditLogService(IAuditLogService inner)
            => _inner = inner;

        public int EnqueueCallCount => Volatile.Read(ref _enqueueCallCount);

        public AuditLogDto Enqueue(CreateAuditLogRequest request)
        {
            if (Interlocked.Increment(ref _enqueueCallCount) == 1)
                throw new InvalidOperationException("one-shot audit enqueue failure");
            return _inner.Enqueue(request);
        }

        public Task<AuditLogDto> RecordAsync(
            CreateAuditLogRequest request, CancellationToken ct = default)
            => _inner.RecordAsync(request, ct);
    }

    private sealed class CancellingDisposeContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Action _onDispose;

        public CancellingDisposeContent(HttpContent inner, Action onDispose)
        {
            _inner = inner;
            _onDispose = onDispose;
            foreach (var header in inner.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => _inner.CopyToAsync(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _onDispose();
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
