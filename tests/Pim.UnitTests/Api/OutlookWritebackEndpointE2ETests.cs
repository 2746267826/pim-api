using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.Mcp.Services;
using Pim.UnitTests.Harness.RealDb;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Api;

/// <summary>
/// R03 focused evidence: the public event endpoints, the idempotency ledger and the
/// reverse/undo path run against a real PostgreSQL schema and the real HTTP pipeline.
/// Graph itself is a deterministic fake; no Microsoft tenant or token is contacted.
/// </summary>
[Trait("DataSource", "RealDb")]
public sealed class OutlookWritebackEndpointE2ETests
{
    private readonly ITestOutputHelper _output;

    public OutlookWritebackEndpointE2ETests(ITestOutputHelper output)
    {
        _output = output;
    }

    private const string GraphEventJson = """
    {
        "@odata.etag": "W/\"etag-1\"",
        "id": "graph-event-1",
        "subject": "Created Subject",
        "body": {"contentType": "text", "content": "Created description"},
        "start": {"dateTime": "2026-11-30T09:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-11-30T10:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Room A"},
        "isAllDay": false,
        "type": "singleInstance",
        "seriesMasterId": null,
        "recurrence": null,
        "iCalUId": "ical-e2e",
        "changeKey": "change-1",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC"
    }
    """;

    private const string UpdatedEventJson = """
    {
        "@odata.etag": "W/\"updated-etag\"",
        "id": "graph-event-1",
        "subject": "Updated Subject",
        "body": {"contentType": "text", "content": "Updated description"},
        "start": {"dateTime": "2026-11-30T11:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-11-30T12:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Room B"},
        "isAllDay": false,
        "type": "singleInstance",
        "seriesMasterId": null,
        "recurrence": null,
        "iCalUId": "ical-e2e",
        "changeKey": "change-2",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC"
    }
    """;

    private const string LatestEventJson = """
    {
        "@odata.etag": "W/\"latest-etag\"",
        "id": "graph-event-1",
        "subject": "Latest Remote Subject",
        "body": {"contentType": "text", "content": "Latest remote description"},
        "start": {"dateTime": "2026-11-30T13:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-11-30T14:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Room C"},
        "isAllDay": false,
        "type": "singleInstance",
        "seriesMasterId": null,
        "recurrence": null,
        "iCalUId": "ical-e2e",
        "changeKey": "change-3",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC"
    }
    """;

    private const string RestoredEventJson = """
    {
        "@odata.etag": "W/\"restored-etag\"",
        "id": "graph-event-restored",
        "subject": "Updated Subject",
        "body": {"contentType": "text", "content": "Updated description"},
        "start": {"dateTime": "2026-11-30T09:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-11-30T10:00:00.0000000Z", "timeZone": "UTC"},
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

    private const string UndoRestoredEventJson = """
    {
        "@odata.etag": "W/\"undo-etag\"",
        "id": "graph-event-1",
        "subject": "Original Title",
        "body": {"contentType": "text", "content": "Original description"},
        "start": {"dateTime": "2026-11-30T09:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-11-30T10:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Original Room"},
        "isAllDay": false,
        "type": "singleInstance",
        "seriesMasterId": null,
        "recurrence": null,
        "iCalUId": "ical-e2e",
        "changeKey": "change-undo",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC"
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
                "start": {"dateTime": "2026-11-30T09:00:00.0000000Z", "timeZone": "UTC"},
                "end": {"dateTime": "2026-11-30T10:00:00.0000000Z", "timeZone": "UTC"},
                "location": {"displayName": "Room A"},
                "isAllDay": false,
                "type": "occurrence",
                "seriesMasterId": "graph-series-1",
                "originalStart": "2026-11-30T09:00:00.0000000Z",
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
        "start": {"dateTime": "2026-11-30T11:00:00.0000000Z", "timeZone": "UTC"},
        "end": {"dateTime": "2026-11-30T12:00:00.0000000Z", "timeZone": "UTC"},
        "location": {"displayName": "Room A"},
        "isAllDay": false,
        "type": "exception",
        "seriesMasterId": "graph-series-1",
        "originalStart": "2026-11-30T09:00:00.0000000Z",
        "originalStartTimeZone": "UTC",
        "originalEndTimeZone": "UTC",
        "iCalUId": "ical-series",
        "changeKey": "change-occ-updated",
        "recurrence": null
    }
    """;

    [SkippableFact]
    public async Task CreateReplayUpdateConflictDeleteAndUndo_RunOverRealHttpAndPostgres()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var client = Authed(factory, seed.UserId);

        var indexNames = await ReadIndexNamesAsync(temp);
        Assert.Contains("UX_outlook_writeback_operations_user_client_operation", indexNames);
        Assert.Contains("UX_outlook_writeback_operations_user_undo_of", indexNames);

        var operationId = Guid.NewGuid();
        graph.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var createBody = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Created Subject",
          "description": "Created description",
          "dtStart": "2026-11-30T09:00:00Z",
          "dtEnd": "2026-11-30T10:00:00Z"
        }
        """;
        var create = await client.PostAsync(
            $"/api/v1/calendar/events?clientOperationId={operationId:D}", Json(createBody));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await ReadDataAsync(create);
        var eventId = created.GetProperty("id").GetGuid();
        Assert.Equal("W/\"etag-1\"", created.GetProperty("outlookEtag").GetString());
        Assert.Equal(operationId, created.GetProperty("clientOperationId").GetGuid());
        Assert.True(created.GetProperty("undoAvailable").GetBoolean());
        Assert.False(created.GetProperty("requiresConfirmation").GetBoolean());

        var replay = await client.PostAsync(
            $"/api/v1/calendar/events?clientOperationId={operationId:D}", Json(createBody));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayed = await ReadDataAsync(replay);
        Assert.Equal(eventId, replayed.GetProperty("id").GetGuid());
        Assert.Single(graph.Requests);
        Assert.Equal(1, await temp.Db.Set<EventEntity>().CountAsync(e => e.OutlookEventId == "graph-event-1"));

        graph.Enqueue(HttpStatusCode.OK, GraphEventJson);
        graph.Enqueue(HttpStatusCode.OK, UpdatedEventJson);
        var updateBody = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Updated Subject",
          "dtStart": "2026-11-30T11:00:00Z",
          "dtEnd": "2026-11-30T12:00:00Z"
        }
        """;
        var update = await client.PutAsync($"/api/v1/calendar/events/{eventId}", Json(updateBody));
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal("W/\"etag-1\"", graph.Requests[^1].IfMatch);

        graph.Enqueue(HttpStatusCode.PreconditionFailed);
        graph.Enqueue(HttpStatusCode.OK, LatestEventJson);
        var conflict = await client.PutAsync(
            $"/api/v1/calendar/events/{eventId}?expectedEtag=W%2F%22stale-etag%22",
            Json(updateBody));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using (var conflictDoc = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync()))
        {
            var data = conflictDoc.RootElement.GetProperty("data");
            var latest = data.GetProperty("latestEvent");
            Assert.Equal("Latest Remote Subject", latest.GetProperty("title").GetString());
            Assert.True(data.GetProperty("noChangesApplied").GetBoolean());
        }
        temp.Db.ChangeTracker.Clear();
        Assert.Equal("Updated Subject",
            (await temp.Db.Set<EventEntity>().AsNoTracking().SingleAsync(e => e.Id == eventId)).Title);

        var deleteOperationId = Guid.NewGuid();
        graph.Enqueue(HttpStatusCode.OK, GraphEventJson);
        graph.Enqueue(HttpStatusCode.NoContent);
        var delete = await client.DeleteAsync(
            $"/api/v1/calendar/events/{eventId}?clientOperationId={deleteOperationId:D}");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        var deleteReceipt = await ReadDataAsync(delete);
        Assert.Equal("deleted", deleteReceipt.GetProperty("status").GetString());
        Assert.Equal(deleteOperationId, deleteReceipt.GetProperty("clientOperationId").GetGuid());
        Assert.True(deleteReceipt.GetProperty("undoAvailable").GetBoolean());
        Assert.False(deleteReceipt.GetProperty("noChangesApplied").GetBoolean());
        Assert.Contains("撤销", deleteReceipt.GetProperty("userMessage").GetString());
        temp.Db.ChangeTracker.Clear();
        Assert.NotNull(await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.Id == eventId).Select(e => e.DeletedAt).SingleAsync());

        var deleteReplay = await client.DeleteAsync(
            $"/api/v1/calendar/events/{eventId}?clientOperationId={deleteOperationId:D}");
        Assert.Equal(HttpStatusCode.OK, deleteReplay.StatusCode);
        var deleteReplayReceipt = await ReadDataAsync(deleteReplay);
        Assert.Equal("deleted", deleteReplayReceipt.GetProperty("status").GetString());
        Assert.True(deleteReplayReceipt.GetProperty("replayed").GetBoolean());
        Assert.True(deleteReplayReceipt.GetProperty("undoAvailable").GetBoolean());
        Assert.Equal(7, graph.CoreRequests.Count);

        graph.Enqueue(HttpStatusCode.Created, RestoredEventJson);
        var undo = await client.PostAsync(
            $"/api/v1/calendar/outlook/events/{deleteOperationId:D}/undo", null);
        Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
        var undoData = await ReadDataAsync(undo);
        Assert.Equal("created", undoData.GetProperty("status").GetString());
        Assert.Equal("Updated Subject",
            undoData.GetProperty("event").GetProperty("title").GetString());

        var secondUndo = await client.PostAsync(
            $"/api/v1/calendar/outlook/events/{deleteOperationId:D}/undo", null);
        Assert.Equal(HttpStatusCode.BadRequest, secondUndo.StatusCode);

        var coreRequests = graph.CoreRequests;
        Assert.Equal(8, coreRequests.Count);
        Assert.Equal("POST", coreRequests[0].Method);
        Assert.Equal("GET", coreRequests[1].Method);
        Assert.Equal("PATCH", coreRequests[2].Method);
        Assert.Equal("PATCH", coreRequests[3].Method);
        Assert.Equal("GET", coreRequests[4].Method);
        Assert.Equal("GET", coreRequests[5].Method);
        Assert.Equal("DELETE", coreRequests[6].Method);
        Assert.Equal("POST", coreRequests[7].Method);

        _output.WriteLine(
            "Real PostgreSQL migrations/unique indexes + HTTP create/replay/update/conflict/delete/undo passed with a fake Graph.");
    }

    [SkippableFact]
    public async Task ProviderFailure_Returns502ThenSameIdRetrySucceeds()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var client = Authed(factory, seed.UserId);
        var operationId = Guid.NewGuid();
        var body = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Retry Subject",
          "dtStart": "2026-11-30T09:00:00Z",
          "dtEnd": "2026-11-30T10:00:00Z"
        }
        """;

        graph.EnqueueException(new HttpRequestException(
            "token=TOKEN-MUST-NOT-LEAK RAW-GRAPH-BODY"));
        var failed = await client.PostAsync(
            $"/api/v1/calendar/events?clientOperationId={operationId:D}", Json(body));
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        var failedText = await failed.Content.ReadAsStringAsync();
        Assert.DoesNotContain("TOKEN-MUST-NOT-LEAK", failedText);
        Assert.DoesNotContain("RAW-GRAPH-BODY", failedText);
        Assert.Contains("PROVIDER_UNAVAILABLE", failedText);
        using (var failedDoc = JsonDocument.Parse(failedText))
        {
            Assert.False(failedDoc.RootElement
                .GetProperty("data").GetProperty("noChangesApplied").GetBoolean());
        }

        graph.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var retried = await client.PostAsync(
            $"/api/v1/calendar/events?clientOperationId={operationId:D}", Json(body));
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);

        temp.Db.ChangeTracker.Clear();
        var operation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .AsNoTracking().SingleAsync(o => o.ClientOperationId == operationId);
        Assert.Equal("completed", operation.State);
        Assert.Equal(2, operation.AttemptCount);
        Assert.Equal(2, graph.Requests.Count);
        Assert.Equal(1, await temp.Db.Set<EventEntity>().CountAsync(e => e.OutlookEventId == "graph-event-1"));
    }

    [SkippableFact]
    public async Task SyntheticOccurrenceUpdateAndDelete_UseGraphOccurrence_NotSeriesMaster()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var (masterId, recurrenceId) = await SeedSeriesMasterAsync(temp, seed);
        var client = Authed(factory, seed.UserId);
        var syntheticOccurrenceId = SyntheticOccurrenceId(masterId, recurrenceId);
        var updateOperationId = Guid.NewGuid();

        graph.Enqueue(HttpStatusCode.OK, SeriesOccurrenceListJson);
        graph.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        graph.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        var updateBody = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Changed occurrence",
          "dtStart": "2026-11-30T11:00:00Z",
          "dtEnd": "2026-11-30T12:00:00Z"
        }
        """;
        var update = await client.PutAsync(
            $"/api/v1/calendar/events/{syntheticOccurrenceId:D}" +
            $"?scope=instance&originalEventId={masterId:D}" +
            $"&recurrenceId={Uri.EscapeDataString(recurrenceId)}" +
            $"&clientOperationId={updateOperationId:D}",
            Json(updateBody));
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var updated = await ReadDataAsync(update);
        Assert.True(updated.GetProperty("isException").GetBoolean());
        Assert.Equal(masterId, updated.GetProperty("seriesMasterId").GetGuid());
        Assert.NotEqual(masterId, updated.GetProperty("id").GetGuid());

        var deleteOperationId = Guid.NewGuid();
        graph.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        graph.Enqueue(HttpStatusCode.NoContent);
        var delete = await client.DeleteAsync(
            $"/api/v1/calendar/events/{syntheticOccurrenceId:D}" +
            $"?scope=instance&originalEventId={masterId:D}" +
            $"&recurrenceId={Uri.EscapeDataString(recurrenceId)}" +
            $"&clientOperationId={deleteOperationId:D}");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);

        temp.Db.ChangeTracker.Clear();
        var master = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == masterId);
        Assert.Null(master.DeletedAt);
        Assert.Equal("Series Master", master.Title);
        var exception = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.OutlookEventId == "graph-occ-real-1");
        Assert.True(exception.IsException);
        Assert.Equal(masterId, exception.SeriesMasterId);
        Assert.Equal("CANCELLED", exception.Status);
        Assert.Equal(recurrenceId, exception.RecurrenceId);

        var core = graph.CoreRequests;
        Assert.Equal(5, core.Count);
        Assert.Equal("GET", core[0].Method);
        Assert.Contains("/graph-series-1/instances", core[0].Uri);
        Assert.Equal("GET", core[1].Method);
        Assert.Contains("graph-occ-real-1", core[1].Uri);
        Assert.Equal("PATCH", core[2].Method);
        Assert.Contains("graph-occ-real-1", core[2].Uri);
        Assert.DoesNotContain("/graph-series-1", new Uri(core[2].Uri).AbsolutePath);
        Assert.Equal("W/\"occ-updated-etag\"", core[2].IfMatch);
        Assert.Equal("GET", core[3].Method);
        Assert.Contains("graph-occ-real-1", core[3].Uri);
        Assert.Equal("DELETE", core[4].Method);
        Assert.Contains("graph-occ-real-1", core[4].Uri);
        Assert.DoesNotContain("/graph-series-1", new Uri(core[4].Uri).AbsolutePath);
        Assert.Equal("W/\"occ-updated-etag\"", core[4].IfMatch);
    }

    [SkippableFact]
    public async Task SyntheticOccurrenceDelete_ReusesLegacyOccurrenceRow_WithoutUniqueViolation()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var (masterId, recurrenceId) = await SeedSeriesMasterAsync(temp, seed);
        var legacyOccurrenceId = await SeedLegacyOccurrenceAsync(temp, seed, masterId, recurrenceId);
        var client = Authed(factory, seed.UserId);
        var operationId = Guid.NewGuid();

        graph.Enqueue(HttpStatusCode.OK, SeriesOccurrenceListJson);
        graph.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        graph.Enqueue(HttpStatusCode.NoContent);
        var paddedRecurrenceId = $"  {recurrenceId}  ";
        var delete = await client.DeleteAsync(
            $"/api/v1/calendar/events/{SyntheticOccurrenceId(masterId, recurrenceId):D}" +
            $"?scope=instance&originalEventId={masterId:D}" +
            $"&recurrenceId={Uri.EscapeDataString(paddedRecurrenceId)}" +
            $"&clientOperationId={operationId:D}");

        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        var replay = await client.DeleteAsync(
            $"/api/v1/calendar/events/{SyntheticOccurrenceId(masterId, recurrenceId):D}" +
            $"?scope=instance&originalEventId={masterId:D}" +
            $"&recurrenceId={Uri.EscapeDataString(recurrenceId)}" +
            $"&clientOperationId={operationId:D}");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True((await ReadDataAsync(replay)).GetProperty("replayed").GetBoolean());
        var receipt = await ReadDataAsync(delete);
        Assert.Equal(operationId, receipt.GetProperty("clientOperationId").GetGuid());
        Assert.Equal("deleted", receipt.GetProperty("status").GetString());

        temp.Db.ChangeTracker.Clear();
        var rows = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.OutlookEventId == "graph-occ-real-1")
            .ToListAsync();
        var occurrence = Assert.Single(rows);
        Assert.Equal(legacyOccurrenceId, occurrence.Id);
        Assert.True(occurrence.IsException);
        Assert.False(occurrence.IsSeriesMaster);
        Assert.Equal(masterId, occurrence.SeriesMasterId);
        Assert.Equal(recurrenceId, occurrence.RecurrenceId);
        Assert.Equal("CANCELLED", occurrence.Status);
        Assert.Null(occurrence.DeletedAt);

        var operation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .AsNoTracking().SingleAsync(o => o.ClientOperationId == operationId);
        Assert.Equal("completed", operation.State);
        Assert.Single(graph.Requests, r => r.Method == "DELETE");
    }

    [SkippableFact]
    public async Task McpToolsCall_WritebackSuccess409And502_ExposeActionableReceipts()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var rest = Authed(factory, seed.UserId);
        var mcpToken = await CreateMcpWriteClientAsync(rest);
        var mcp = factory.CreateClient();
        mcp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", mcpToken);

        var createOperationId = Guid.NewGuid();
        graph.Enqueue(HttpStatusCode.Created, GraphEventJson);
        var created = await CallMcpToolAsync(mcp, "create_event", new
        {
            calendarId = seed.CalendarId,
            title = "Created Subject",
            dtStart = "2026-11-30T09:00:00Z",
            dtEnd = "2026-11-30T10:00:00Z",
            clientOperationId = createOperationId,
        });
        Assert.False(created.IsError);
        Assert.Equal(0, created.Payload.GetProperty("code").GetInt32());
        var createdData = created.Payload.GetProperty("data");
        var eventId = createdData.GetProperty("id").GetGuid();
        Assert.Equal("W/\"etag-1\"", createdData.GetProperty("outlookEtag").GetString());
        Assert.Equal(createOperationId, createdData.GetProperty("clientOperationId").GetGuid());
        Assert.True(createdData.GetProperty("undoAvailable").GetBoolean());
        Assert.False(createdData.GetProperty("requiresConfirmation").GetBoolean());

        graph.Enqueue(HttpStatusCode.PreconditionFailed);
        graph.Enqueue(HttpStatusCode.OK, LatestEventJson);
        var conflict = await CallMcpToolAsync(mcp, "update_event", new
        {
            eventId,
            calendarId = seed.CalendarId,
            title = "Updated Subject",
            dtStart = "2026-11-30T11:00:00Z",
            dtEnd = "2026-11-30T12:00:00Z",
            scope = "instance",
            expectedEtag = "W/\"stale-etag\"",
        });
        Assert.True(conflict.IsError);
        Assert.Equal(409, conflict.Payload.GetProperty("code").GetInt32());
        Assert.Equal("Latest Remote Subject",
            conflict.Payload.GetProperty("latestEvent").GetProperty("title").GetString());
        Assert.Equal("W/\"latest-etag\"",
            conflict.Payload.GetProperty("latestEtag").GetString());
        Assert.True(conflict.Payload.GetProperty("noChangesApplied").GetBoolean());
        Assert.Equal("CONFLICT", conflict.Payload.GetProperty("errorCode").GetString());

        graph.EnqueueException(new HttpRequestException(
            "token=TOKEN-MUST-NOT-LEAK RAW-GRAPH-BODY"));
        var failed = await CallMcpToolAsync(mcp, "create_event", new
        {
            calendarId = seed.CalendarId,
            title = "Provider failure",
            dtStart = "2026-11-30T09:00:00Z",
            dtEnd = "2026-11-30T10:00:00Z",
            clientOperationId = Guid.NewGuid(),
        });
        Assert.True(failed.IsError);
        Assert.Equal(502, failed.Payload.GetProperty("code").GetInt32());
        Assert.Equal("PROVIDER_UNAVAILABLE",
            failed.Payload.GetProperty("errorCode").GetString());
        Assert.False(failed.Payload.GetProperty("noChangesApplied").GetBoolean());
        Assert.DoesNotContain("TOKEN-MUST-NOT-LEAK", failed.Payload.GetRawText());
        Assert.DoesNotContain("RAW-GRAPH-BODY", failed.Payload.GetRawText());

        _output.WriteLine(
            "MCP /mcp tools/call wrote through the real HTTP/PostgreSQL pipeline: success exposed outlookEtag/clientOperationId/undoAvailable; 409 exposed latestEvent/latestEtag/noChangesApplied directly; 502 exposed PROVIDER_UNAVAILABLE without leaking Graph secrets. Graph remained a deterministic fake.");
    }

    [SkippableFact]
    public async Task McpCreateEvent_OutlookRouteReplayAndPayloadConflict_RunThroughRealHost()
    {
        AssertSensitiveScannerSelfTest();
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var tempScope = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var rest = Authed(factory, seed.UserId);
        var mcpToken = await CreateMcpWriteClientAsync(rest);
        var mcp = factory.CreateClient();
        mcp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", mcpToken);

        var operationId = Guid.NewGuid();
        var createArguments = new
        {
            calendarId = seed.CalendarId,
            title = "Created Subject",
            dtStart = "2026-11-30T09:00:00Z",
            dtEnd = "2026-11-30T10:00:00Z",
            clientOperationId = operationId,
        };

        graph.Enqueue(HttpStatusCode.Created, GraphEventJson);
        graph.ObservationPhase = "create";
        var created = await CallMcpToolRawAsync(mcp, "create_event", createArguments);
        var earlyMarkers = BuildSensitiveMarkers(mcpToken, "", "");
        AssertNoSensitiveMarkersBeforeValueAssertions(created, earlyMarkers, "create-before-value-assertions");
        Assert.False(created.IsError);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(0, created.Payload.GetProperty("code").GetInt32());
        var createdData = created.Payload.GetProperty("data");
        var eventId = createdData.GetProperty("id").GetGuid();
        Assert.NotEqual(Guid.Empty, eventId);
        Assert.Equal(seed.CalendarId, createdData.GetProperty("calendarId").GetGuid());
        Assert.Equal("Created Subject", createdData.GetProperty("title").GetString());
        Assert.False(createdData.TryGetProperty("outlookEventId", out _));
        Assert.False(createdData.TryGetProperty("outlookCalendarBindingId", out _));
        Assert.Equal("W/\"etag-1\"",
            createdData.GetProperty("outlookEtag").GetString());
        Assert.Equal(operationId,
            createdData.GetProperty("clientOperationId").GetGuid());
        Assert.True(createdData.GetProperty("undoAvailable").GetBoolean());
        Assert.False(createdData.GetProperty("requiresConfirmation").GetBoolean());
        Assert.False(createdData.GetProperty("replayed").GetBoolean());

        var createGraphRequests = graph.Requests;
        var graphCreate = Assert.Single(createGraphRequests);
        AssertCreateGraphRequest(graphCreate, "create", "Created Subject", operationId);
        Assert.All(
            createGraphRequests,
            request => Assert.False(
                request.Uri.Contains("/attachments", StringComparison.Ordinal)));
        var createdState = await ReadPersistentSnapshotAsync(temp, seed);
        Assert.Equal(1, createdState.EventCount);
        Assert.Equal(1, createdState.OperationCount);
        AssertSnapshotCoversAllMappedScalars<EventEntity>(
            temp, createdState.Events, "create-events");
        AssertSnapshotCoversAllMappedScalars<OutlookWritebackOperationEntity>(
            temp, createdState.Operations, "create-operations");
        AssertRequiredEventColumns(Assert.Single(createdState.Events));
        AssertPersistentContent(
            createdState, seed, eventId, "Created Subject");
        AssertProviderSuccessResult(
            Assert.Single(createdState.Operations), operationId, eventId);

        graph.ObservationPhase = "replay";
        var replayed = await CallMcpToolRawAsync(mcp, "create_event", createArguments);
        AssertNoSensitiveMarkersBeforeValueAssertions(replayed, earlyMarkers, "replay-before-value-assertions");
        Assert.False(replayed.IsError);
        Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
        Assert.Equal(0, replayed.Payload.GetProperty("code").GetInt32());
        var replayData = replayed.Payload.GetProperty("data");
        Assert.Equal(eventId, replayData.GetProperty("id").GetGuid());
        Assert.False(replayData.TryGetProperty("outlookEventId", out _));
        Assert.False(replayData.TryGetProperty("outlookCalendarBindingId", out _));
        Assert.Equal("W/\"etag-1\"",
            replayData.GetProperty("outlookEtag").GetString());
        Assert.Equal(operationId,
            replayData.GetProperty("clientOperationId").GetGuid());
        Assert.True(replayData.GetProperty("undoAvailable").GetBoolean());
        Assert.True(replayData.GetProperty("replayed").GetBoolean());
        var replayGraphRequests = graph.Requests;
        Assert.Equal<GraphRequest>(createGraphRequests, replayGraphRequests);
        var replayedState = await ReadPersistentSnapshotAsync(temp, seed);
        AssertPersistentUnchanged("replay", createdState, replayedState);

        graph.ObservationPhase = "conflict";
        var conflict = await CallMcpToolRawAsync(mcp, "create_event", new
        {
            calendarId = seed.CalendarId,
            title = "Conflicting Subject",
            dtStart = "2026-11-30T11:00:00Z",
            dtEnd = "2026-11-30T12:00:00Z",
            clientOperationId = operationId,
        });
        AssertNoSensitiveMarkersBeforeValueAssertions(conflict, earlyMarkers, "conflict-before-value-assertions");
        Assert.True(conflict.IsError);
        Assert.Equal(HttpStatusCode.OK, conflict.StatusCode);
        Assert.Equal(409, conflict.Payload.GetProperty("code").GetInt32());
        Assert.Equal("conflict", conflict.Payload.GetProperty("status").GetString());
        Assert.Equal("IDEMPOTENCY_CONFLICT",
            conflict.Payload.GetProperty("errorCode").GetString());
        Assert.True(conflict.Payload.GetProperty("noChangesApplied").GetBoolean());
        Assert.Equal(operationId,
            conflict.Payload.GetProperty("clientOperationId").GetGuid());
        var conflictGraphRequests = graph.Requests;
        Assert.Equal<GraphRequest>(replayGraphRequests, conflictGraphRequests);
        var conflictState = await ReadPersistentSnapshotAsync(temp, seed);
        AssertPersistentUnchanged("conflict", createdState, conflictState);

        var graphFailureBodyMarker = $"R03-GRAPH-HTTP-BODY-{Guid.NewGuid():N}";
        var graphFailureBody = $$"""
        {
          "error": {
            "code": "synthetic_provider_error",
            "message": "{{graphFailureBodyMarker}}",
            "innerError": {
              "@odata.etag": "W/\"http-secret-etag\"",
              "changeKey": "http-secret-change-key",
              "token": "Bearer e2e-access-token"
            }
          }
        }
        """;
        graph.Enqueue(HttpStatusCode.BadGateway, graphFailureBody);
        graph.ObservationPhase = "graph-http-failure";
        var graphFailureOperationId = Guid.NewGuid();
        var graphFailure = await CallMcpToolRawAsync(mcp, "create_event", new
        {
            calendarId = seed.CalendarId,
            title = "Graph HTTP failure",
            dtStart = "2026-11-30T09:00:00Z",
            dtEnd = "2026-11-30T10:00:00Z",
            clientOperationId = graphFailureOperationId,
        });
        AssertNoSensitiveMarkersBeforeValueAssertions(
            graphFailure,
            BuildSensitiveMarkers(mcpToken, graphFailureBodyMarker, ""),
            "graph-http-failure-before-value-assertions");
        Assert.True(graphFailure.IsError);
        Assert.Equal(HttpStatusCode.OK, graphFailure.StatusCode);
        Assert.Equal(502, graphFailure.Payload.GetProperty("code").GetInt32());
        Assert.Equal("PROVIDER_UNAVAILABLE",
            graphFailure.Payload.GetProperty("errorCode").GetString());
        Assert.Equal(graphFailureOperationId,
            graphFailure.Payload.GetProperty("clientOperationId").GetGuid());
        Assert.False(graphFailure.Payload.GetProperty("noChangesApplied").GetBoolean());
        var graphRequestsAfterHttpFailure = graph.Requests;
        Assert.Equal(2, graphRequestsAfterHttpFailure.Count);
        Assert.Equal<GraphRequest>(
            conflictGraphRequests,
            graphRequestsAfterHttpFailure.Take(1).ToList());
        AssertCreateGraphRequest(
            graphRequestsAfterHttpFailure[1], "graph-http-failure",
            "Graph HTTP failure", graphFailureOperationId);
        var afterGraphFailure = await ReadPersistentSnapshotAsync(temp, seed);
        Assert.Equal(1, afterGraphFailure.EventCount);
        Assert.Equal(2, afterGraphFailure.OperationCount);
        AssertRowsEqual(
            "graph-http-failure",
            "events",
            createdState.Events,
            afterGraphFailure.Events);
        AssertAddsSingleOperation(
            "graph-http-failure",
            createdState.Operations,
            afterGraphFailure.Operations,
            expectedCount: 2,
            expectedNewClientOperationId: graphFailureOperationId);
        AssertProviderFailureOperation(
            FindOperation(afterGraphFailure, graphFailureOperationId),
            graphFailureOperationId,
            seed.BindingId);

        var transportBodyMarker = $"R03-TRANSPORT-BODY-{Guid.NewGuid():N}";
        graph.EnqueueException(new HttpRequestException(
            $"Bearer e2e-access-token RAW-GRAPH-BODY {transportBodyMarker}"));
        graph.ObservationPhase = "graph-transport-failure";
        var transportFailureOperationId = Guid.NewGuid();
        var providerFailure = await CallMcpToolRawAsync(mcp, "create_event", new
        {
            calendarId = seed.CalendarId,
            title = "Graph transport failure",
            dtStart = "2026-11-30T09:00:00Z",
            dtEnd = "2026-11-30T10:00:00Z",
            clientOperationId = transportFailureOperationId,
        });
        AssertNoSensitiveMarkersBeforeValueAssertions(
            providerFailure,
            BuildSensitiveMarkers(
                mcpToken, graphFailureBodyMarker, transportBodyMarker),
            "graph-transport-failure-before-value-assertions");
        Assert.True(providerFailure.IsError);
        Assert.Equal(HttpStatusCode.OK, providerFailure.StatusCode);
        Assert.Equal(502, providerFailure.Payload.GetProperty("code").GetInt32());
        Assert.Equal("PROVIDER_UNAVAILABLE",
            providerFailure.Payload.GetProperty("errorCode").GetString());
        Assert.Equal(transportFailureOperationId,
            providerFailure.Payload.GetProperty("clientOperationId").GetGuid());
        Assert.False(providerFailure.Payload.GetProperty("noChangesApplied").GetBoolean());
        var graphRequestsAfterTransportFailure = graph.Requests;
        Assert.Equal(3, graphRequestsAfterTransportFailure.Count);
        Assert.Equal<GraphRequest>(
            graphRequestsAfterHttpFailure,
            graphRequestsAfterTransportFailure.Take(2).ToList());
        AssertCreateGraphRequest(
            graphRequestsAfterTransportFailure[2], "graph-transport-failure",
            "Graph transport failure", transportFailureOperationId);
        var afterTransportFailure = await ReadPersistentSnapshotAsync(temp, seed);
        Assert.Equal(1, afterTransportFailure.EventCount);
        Assert.Equal(3, afterTransportFailure.OperationCount);
        AssertRowsEqual(
            "graph-transport-failure",
            "events",
            createdState.Events,
            afterTransportFailure.Events);
        AssertAddsSingleOperation(
            "graph-transport-failure",
            afterGraphFailure.Operations,
            afterTransportFailure.Operations,
            expectedCount: 3,
            expectedNewClientOperationId: transportFailureOperationId);
        AssertProviderFailureOperation(
            FindOperation(afterTransportFailure, transportFailureOperationId),
            transportFailureOperationId,
            seed.BindingId);

        var markers = BuildSensitiveMarkers(
            mcpToken, graphFailureBodyMarker, transportBodyMarker);
        AssertNoSensitiveMarkers("create", created, markers);
        AssertNoSensitiveMarkers("replay", replayed, markers);
        AssertNoSensitiveMarkers("conflict", conflict, markers);
        AssertNoSensitiveMarkers("graph-http-failure", graphFailure, markers);
        AssertNoSensitiveMarkers("graph-transport-failure", providerFailure, markers);
        Assert.All(
            graph.Requests,
            request => Assert.False(
                request.Uri.Contains("/attachments", StringComparison.Ordinal)));

        _output.WriteLine(
            "MCP create_event ran through the real /mcp, JWT and PostgreSQL pipeline: every stage captured the full event/operation snapshot and complete Graph request list immediately after its call; only one Graph POST targeted graph-cal-1; create returned the local id/outlookEtag/undoAvailable and persisted the full row; replay returned replayed=true with no Graph or persistent change; a changed payload with the same clientOperationId returned 409 IDEMPOTENCY_CONFLICT/noChangesApplied=true with the same full snapshot; Graph HTTP 502 and transport exception both returned sanitized 502 PROVIDER_UNAVAILABLE receipts while the original event and operation stayed unchanged; complete JSON-RPC/SSE response bodies and every parsed content/structuredContent/error value were scanned for secrets.");
    }

    [SkippableFact]
    public async Task OriginalEventIdMismatch_RejectsUpdateAndDeleteWithoutGraphOrLocalChange()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var firstEventId = await SeedSimpleEventAsync(
            temp, seed, "First Event", "graph-first");
        var secondEventId = await SeedSimpleEventAsync(
            temp, seed, "Second Event", "graph-second");
        var client = Authed(factory, seed.UserId);

        var updateBody = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Must not be applied",
          "dtStart": "2026-11-30T09:00:00Z",
          "dtEnd": "2026-11-30T10:00:00Z"
        }
        """;
        var update = await client.PutAsync(
            $"/api/v1/calendar/events/{secondEventId:D}" +
            $"?scope=instance&originalEventId={firstEventId:D}" +
            $"&clientOperationId={Guid.NewGuid():D}",
            Json(updateBody));
        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);

        var delete = await client.DeleteAsync(
            $"/api/v1/calendar/events/{secondEventId:D}" +
            $"?scope=instance&originalEventId={firstEventId:D}" +
            $"&clientOperationId={Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.BadRequest, delete.StatusCode);

        var (masterId, recurrenceId) = await SeedSeriesMasterAsync(temp, seed);
        var unrelatedOccurrence = DateTimeOffset.Parse(
                recurrenceId, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            .AddHours(1)
            .ToString("O");
        var mismatchedOccurrenceId = SyntheticOccurrenceId(masterId, unrelatedOccurrence);
        var syntheticDelete = await client.DeleteAsync(
            $"/api/v1/calendar/events/{mismatchedOccurrenceId:D}" +
            $"?scope=instance&originalEventId={masterId:D}" +
            $"&recurrenceId={Uri.EscapeDataString(recurrenceId)}" +
            $"&clientOperationId={Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.BadRequest, syntheticDelete.StatusCode);

        Assert.Empty(graph.Requests);
        temp.Db.ChangeTracker.Clear();
        var first = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == firstEventId);
        var second = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == secondEventId);
        Assert.Equal("First Event", first.Title);
        Assert.Equal("Second Event", second.Title);
        Assert.Null(first.DeletedAt);
        Assert.Null(second.DeletedAt);

        _output.WriteLine(
            "originalEventId mismatches were rejected with 400 before Graph; neither target event was modified or soft-deleted.");
    }

    [SkippableFact]
    public async Task UpdateProviderFailures_MapGraphStatusesToDocumentedHttpSemantics()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var eventId = await SeedSimpleEventAsync(
            temp, seed, "Provider Status Target", "graph-status");
        var client = Authed(factory, seed.UserId);
        var body = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Attempted update",
          "dtStart": "2026-11-30T09:00:00Z",
          "dtEnd": "2026-11-30T10:00:00Z"
        }
        """;

        var cases = new (Action Enqueue, HttpStatusCode Expected, string ErrorCode, bool NoChangesApplied, bool RetryHint)[]
        {
            (() => graph.Enqueue(HttpStatusCode.BadRequest), HttpStatusCode.BadRequest,
                "GRAPH_BAD_REQUEST", true, false),
            (() => graph.Enqueue(HttpStatusCode.Forbidden), HttpStatusCode.Forbidden,
                "GRAPH_FORBIDDEN", true, false),
            (() => graph.Enqueue(HttpStatusCode.NotFound), HttpStatusCode.NotFound,
                "GRAPH_EVENT_NOT_FOUND", true, false),
            (() => graph.Enqueue(HttpStatusCode.TooManyRequests), HttpStatusCode.BadGateway,
                "PROVIDER_RATE_LIMITED", false, true),
            (() => graph.Enqueue(HttpStatusCode.InternalServerError), HttpStatusCode.BadGateway,
                "PROVIDER_UNAVAILABLE", false, true),
            (() => graph.EnqueueException(new OperationCanceledException("provider timeout")),
                HttpStatusCode.BadGateway, "PROVIDER_TIMEOUT", false, true)
        };

        foreach (var testCase in cases)
        {
            var operationId = Guid.NewGuid();
            testCase.Enqueue();
            var response = await client.PutAsync(
                $"/api/v1/calendar/events/{eventId:D}" +
                $"?expectedEtag=W%2F%22etag%22&clientOperationId={operationId:D}",
                Json(body));
            Assert.Equal(testCase.Expected, response.StatusCode);
            var receipt = await ReadDataAsync(response);
            Assert.Equal(testCase.ErrorCode, receipt.GetProperty("errorCode").GetString());
            Assert.Equal(operationId, receipt.GetProperty("clientOperationId").GetGuid());
            Assert.Equal(testCase.NoChangesApplied,
                receipt.GetProperty("noChangesApplied").GetBoolean());
            var message = receipt.GetProperty("userMessage").GetString()!;
            if (testCase.RetryHint)
                Assert.Contains("clientOperationId", message);
            else
                Assert.DoesNotContain("同一 clientOperationId", message);
        }

        temp.Db.ChangeTracker.Clear();
        var stored = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId);
        Assert.Equal("Provider Status Target", stored.Title);
        Assert.Null(stored.DeletedAt);

        _output.WriteLine(
            "Graph 400/403/404 mapped to 400/403/404 with noChangesApplied=true and no same-id retry hint; 429/5xx/timeout mapped to structured 502 retry receipts with clientOperationId and noChangesApplied=false.");
    }

    [SkippableFact]
    public async Task WritebackValidation400_ReturnsOutlookWriteResultEnvelope()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var eventId = await SeedSimpleEventAsync(
            temp, seed, "Validation Target", "graph-validation");
        var client = Authed(factory, seed.UserId);
        var body = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Must not be applied",
          "dtStart": "2026-11-30T09:00:00Z",
          "dtEnd": "2026-11-30T10:00:00Z"
        }
        """;

        var updateOperationId = Guid.NewGuid();
        var eventValidation = await client.PutAsync(
            $"/api/v1/calendar/events/{eventId:D}" +
            $"?recurrenceId=not-a-date&clientOperationId={updateOperationId:D}",
            Json(body));
        Assert.Equal(HttpStatusCode.BadRequest, eventValidation.StatusCode);
        var eventValidationData = await ReadDataAsync(eventValidation);
        Assert.Equal("INVALID_REQUEST",
            eventValidationData.GetProperty("errorCode").GetString());
        Assert.Equal(updateOperationId,
            eventValidationData.GetProperty("clientOperationId").GetGuid());
        Assert.True(eventValidationData.GetProperty("noChangesApplied").GetBoolean());

        var legacyOperationId = Guid.NewGuid();
        var legacyValidation = await client.PostAsync(
            "/api/v1/calendar/outlook/events/writeback",
            Json($$"""
            {
              "operation": "bogus",
              "calendarBindingId": "{{seed.BindingId}}",
              "scope": "instance",
              "clientOperationId": "{{legacyOperationId:D}}"
            }
            """));
        Assert.Equal(HttpStatusCode.BadRequest, legacyValidation.StatusCode);
        var legacyValidationData = await ReadDataAsync(legacyValidation);
        Assert.Equal("INVALID_REQUEST",
            legacyValidationData.GetProperty("errorCode").GetString());
        Assert.Equal(legacyOperationId,
            legacyValidationData.GetProperty("clientOperationId").GetGuid());
        Assert.True(legacyValidationData.GetProperty("noChangesApplied").GetBoolean());

        var unknownUndoId = Guid.NewGuid();
        var undoValidation = await client.PostAsync(
            $"/api/v1/calendar/outlook/events/{unknownUndoId:D}/undo", null);
        Assert.Equal(HttpStatusCode.BadRequest, undoValidation.StatusCode);
        var undoValidationData = await ReadDataAsync(undoValidation);
        Assert.Equal("INVALID_REQUEST",
            undoValidationData.GetProperty("errorCode").GetString());
        Assert.Equal(unknownUndoId,
            undoValidationData.GetProperty("clientOperationId").GetGuid());
        Assert.True(undoValidationData.GetProperty("noChangesApplied").GetBoolean());

        Assert.Empty(graph.Requests);
        temp.Db.ChangeTracker.Clear();
        var stored = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId);
        Assert.Equal("Validation Target", stored.Title);
        Assert.Null(stored.DeletedAt);

        _output.WriteLine(
            "Event PUT, legacy writeback and undo validation all returned 400 with the documented ApiResponse<OutlookWriteResult> envelope and no Graph request.");
    }

    [SkippableFact]
    public async Task SyntheticOccurrenceTargetResolutionFailures_ReturnStructuredReceipts()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var (masterId, recurrenceId) = await SeedSeriesMasterAsync(temp, seed);
        var client = Authed(factory, seed.UserId);
        var syntheticOccurrenceId = SyntheticOccurrenceId(masterId, recurrenceId);
        var operationIds = new List<Guid>();

        var cases = new (string Name, Action Enqueue, HttpStatusCode Expected, string ErrorCode)[]
        {
            ("not-found", () => graph.Enqueue(
                HttpStatusCode.OK, """{"value":[]}"""),
                HttpStatusCode.NotFound, "GRAPH_EVENT_NOT_FOUND"),
            ("forbidden", () => graph.Enqueue(HttpStatusCode.Forbidden),
                HttpStatusCode.Forbidden, "GRAPH_FORBIDDEN"),
            ("rate-limited", () =>
            {
                for (var attempt = 0; attempt < 3; attempt++)
                    graph.Enqueue(HttpStatusCode.TooManyRequests, retryAfter: "0");
            }, HttpStatusCode.TooManyRequests, "PROVIDER_RATE_LIMITED"),
            ("server-error", () =>
            {
                for (var attempt = 0; attempt < 3; attempt++)
                    graph.Enqueue(HttpStatusCode.InternalServerError, retryAfter: "0");
            }, HttpStatusCode.BadGateway, "PROVIDER_UNAVAILABLE"),
            ("timeout", () =>
            {
                for (var attempt = 0; attempt < 3; attempt++)
                    graph.EnqueueException(new OperationCanceledException("fake graph timeout"));
            }, HttpStatusCode.GatewayTimeout, "PROVIDER_TIMEOUT")
        };

        foreach (var testCase in cases)
        {
            var operationId = Guid.NewGuid();
            operationIds.Add(operationId);
            testCase.Enqueue();
            var response = await client.DeleteAsync(
                $"/api/v1/calendar/events/{syntheticOccurrenceId:D}" +
                $"?scope=instance&originalEventId={masterId:D}" +
                $"&recurrenceId={Uri.EscapeDataString(recurrenceId)}" +
                $"&clientOperationId={operationId:D}");

            Assert.True(testCase.Expected == response.StatusCode,
                $"{testCase.Name}: expected {(int)testCase.Expected}, got " +
                $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            var receipt = await ReadDataAsync(response);
            Assert.Equal(testCase.ErrorCode,
                receipt.GetProperty("errorCode").GetString());
            Assert.Equal(operationId,
                receipt.GetProperty("clientOperationId").GetGuid());
            Assert.True(receipt.GetProperty("noChangesApplied").GetBoolean());
            Assert.All(graph.Requests, request => Assert.Equal("GET", request.Method));
        }

        Assert.Equal(11, graph.Requests.Count);
        temp.Db.ChangeTracker.Clear();
        var operations = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .Where(o => operationIds.Contains(o.ClientOperationId))
            .ToListAsync();
        Assert.Equal(cases.Length, operations.Count);
        Assert.All(operations, operation => Assert.Equal("failed", operation.State));

        var batches = await temp.Db.Set<OutlookSyncBatchEntity>().ToListAsync();
        Assert.Equal(cases.Length, batches.Count);
        Assert.All(batches, batch => Assert.Equal("failed", batch.Status));

        var master = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == masterId);
        Assert.Equal("Series Master", master.Title);
        Assert.Null(master.DeletedAt);
        Assert.Empty(await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.SeriesMasterId == masterId && e.IsException)
            .ToListAsync());

        _output.WriteLine(
            "Synthetic occurrence lookup 404/403/429/5xx/timeout all produced structured receipts and failed ledger rows without touching the series master or escaping as 500.");
    }

    [SkippableTheory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task SyntheticOccurrenceMalformedPreflightResponse_CreatesFailedLedgerWithoutMasterWrite(
        string operation)
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var (masterId, recurrenceId) = await SeedSeriesMasterAsync(temp, seed);
        var client = Authed(factory, seed.UserId);
        var syntheticOccurrenceId = SyntheticOccurrenceId(masterId, recurrenceId);
        var operationIds = new List<Guid>();

        var malformedResponses = new (string Name, string Body)[]
        {
            ("invalid-json", """{"value":["""),
            ("missing-fields", """
            {
                "value": [{
                    "id": "graph-occ-real-1",
                    "seriesMasterId": "graph-series-1",
                    "originalStart": "2026-11-30T09:00:00Z"
                }]
            }
            """),
            ("bad-date", """
            {
                "value": [{
                    "@odata.etag": "W/\"occ-etag\"",
                    "id": "graph-occ-real-1",
                    "subject": "Series Master",
                    "body": {"contentType": "text", "content": "Occurrence description"},
                    "start": {"dateTime": "not-a-date", "timeZone": "UTC"},
                    "end": {"dateTime": "2026-11-30T10:00:00Z", "timeZone": "UTC"},
                    "location": {"displayName": "Room A"},
                    "isAllDay": false,
                    "type": "occurrence",
                    "seriesMasterId": "graph-series-1",
                    "originalStart": "2026-11-30T09:00:00Z",
                    "originalStartTimeZone": "UTC",
                    "originalEndTimeZone": "UTC",
                    "iCalUId": "ical-series",
                    "changeKey": "change-occ",
                    "recurrence": null
                }]
            }
            """)
        };

        var updateBody = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Changed occurrence",
          "dtStart": "2026-11-30T09:00:00Z",
          "dtEnd": "2026-11-30T10:00:00Z"
        }
        """;

        foreach (var malformed in malformedResponses)
        {
            var operationId = Guid.NewGuid();
            operationIds.Add(operationId);
            graph.Enqueue(HttpStatusCode.OK, malformed.Body);
            var url =
                $"/api/v1/calendar/events/{syntheticOccurrenceId:D}" +
                $"?scope=instance&originalEventId={masterId:D}" +
                $"&recurrenceId={Uri.EscapeDataString(recurrenceId)}" +
                $"&clientOperationId={operationId:D}";
            var response = operation == "update"
                ? await client.PutAsync(url, Json(updateBody))
                : await client.DeleteAsync(url);

            Assert.True(
                response.StatusCode == HttpStatusCode.BadGateway,
                $"{malformed.Name}: expected 502, got {(int)response.StatusCode} " +
                await response.Content.ReadAsStringAsync());
            var receipt = await ReadDataAsync(response);
            Assert.Equal("GRAPH_INVALID_RESPONSE",
                receipt.GetProperty("errorCode").GetString());
            Assert.Equal(operationId,
                receipt.GetProperty("clientOperationId").GetGuid());
            Assert.True(receipt.GetProperty("noChangesApplied").GetBoolean());
            Assert.Contains("clientOperationId",
                receipt.GetProperty("userMessage").GetString());
        }

        Assert.Equal(malformedResponses.Length, graph.Requests.Count);
        Assert.All(graph.Requests, request => Assert.Equal("GET", request.Method));

        temp.Db.ChangeTracker.Clear();
        var operations = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .Where(o => operationIds.Contains(o.ClientOperationId))
            .ToListAsync();
        Assert.Equal(malformedResponses.Length, operations.Count);
        Assert.All(operations, stored =>
        {
            Assert.Equal("failed", stored.State);
            Assert.Equal("GRAPH_INVALID_RESPONSE", stored.ErrorCode);
        });
        var batches = await temp.Db.Set<OutlookSyncBatchEntity>()
            .Where(b => b.UserId == seed.UserId)
            .ToListAsync();
        Assert.Equal(malformedResponses.Length, batches.Count);
        Assert.All(batches, batch =>
        {
            Assert.Equal("failed", batch.Status);
            Assert.Contains("GRAPH_INVALID_RESPONSE", batch.ErrorsJson);
        });

        var master = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == masterId);
        Assert.Equal("Series Master", master.Title);
        Assert.Null(master.DeletedAt);
        Assert.Equal("W/\"master-etag\"", master.OutlookEtag);
        Assert.Empty(await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.SeriesMasterId == masterId && e.IsException)
            .ToListAsync());

        _output.WriteLine(
            "Malformed/partial 2xx occurrence preflight bodies (invalid JSON, missing fields, bad date) returned GRAPH_INVALID_RESPONSE, created failed operation+batch rows and left the series master untouched without any write request.");
    }

    [SkippableFact]
    public async Task DeleteLocalCommitFailure_RetryCompletesWithoutSecondGraphDelete()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var eventId = await SeedSimpleEventAsync(
            temp, seed, "Local Commit Target", "graph-delete-local");
        var client = Authed(factory, seed.UserId);
        var operationId = Guid.NewGuid();
        var url =
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}";

        await temp.ExecuteAsync("""
            CREATE OR REPLACE FUNCTION r03_fail_event_update() RETURNS trigger AS $$
            BEGIN
                IF NEW.deleted_at IS NOT NULL AND OLD.deleted_at IS NULL THEN
                    RAISE EXCEPTION 'r03 forced local state failure';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            """);
        await temp.ExecuteAsync("""
            CREATE TRIGGER r03_fail_event_update
            BEFORE UPDATE ON events
            FOR EACH ROW EXECUTE FUNCTION r03_fail_event_update();
            """);

        graph.Enqueue(HttpStatusCode.OK, GraphEventJson);
        graph.Enqueue(HttpStatusCode.NoContent);
        var failed = await client.DeleteAsync(url);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        var failedReceipt = await ReadDataAsync(failed);
        Assert.Equal("LOCAL_STATE_PENDING",
            failedReceipt.GetProperty("errorCode").GetString());
        Assert.False(failedReceipt.GetProperty("noChangesApplied").GetBoolean());

        temp.Db.ChangeTracker.Clear();
        var failedOperation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == operationId);
        Assert.Equal("failed", failedOperation.State);
        Assert.Equal("LOCAL_STATE_PENDING", failedOperation.ErrorCode);
        Assert.Contains("graphTargetId", failedOperation.ResultJson);
        var failedBatch = await temp.Db.Set<OutlookSyncBatchEntity>()
            .SingleAsync(b => b.UserId == seed.UserId);
        Assert.Equal("failed", failedBatch.Status);
        Assert.Contains("local-state-pending", failedBatch.ErrorsJson);
        Assert.Null((await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId)).DeletedAt);
        Assert.Equal(2, graph.Requests.Count);
        Assert.Equal(new[] { "GET", "DELETE" },
            graph.Requests.Select(request => request.Method).ToArray());

        await temp.ExecuteAsync("DROP TRIGGER r03_fail_event_update ON events");
        await temp.ExecuteAsync("DROP FUNCTION r03_fail_event_update()");

        var retried = await client.DeleteAsync(url);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        var retriedReceipt = await ReadDataAsync(retried);
        Assert.Equal("deleted", retriedReceipt.GetProperty("status").GetString());
        Assert.Equal(operationId,
            retriedReceipt.GetProperty("clientOperationId").GetGuid());

        Assert.Equal(2, graph.Requests.Count);
        Assert.Equal(new[] { "GET", "DELETE" },
            graph.Requests.Select(request => request.Method).ToArray());

        temp.Db.ChangeTracker.Clear();
        var completedOperation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == operationId);
        Assert.Equal("completed", completedOperation.State);
        Assert.Equal(2, completedOperation.AttemptCount);
        Assert.Equal("completed",
            (await temp.Db.Set<OutlookSyncBatchEntity>()
                .SingleAsync(b => b.UserId == seed.UserId)).Status);
        Assert.NotNull((await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId)).DeletedAt);

        _output.WriteLine(
            "Graph DELETE succeeded once; the forced local save failure persisted LOCAL_STATE_PENDING, and the same clientOperationId retry completed local state with the Graph DELETE count still at 1.");
    }

    [SkippableFact]
    public async Task SyntheticOccurrenceDeleteLocalInsertFailure_RetryUsesStoredTargetWithoutGraphWrite()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var (masterId, recurrenceId) = await SeedSeriesMasterAsync(temp, seed);
        var client = Authed(factory, seed.UserId);
        var operationId = Guid.NewGuid();
        var url =
            $"/api/v1/calendar/events/{SyntheticOccurrenceId(masterId, recurrenceId):D}" +
            $"?scope=instance&originalEventId={masterId:D}" +
            $"&recurrenceId={Uri.EscapeDataString(recurrenceId)}" +
            $"&clientOperationId={operationId:D}";

        await temp.ExecuteAsync("""
            CREATE OR REPLACE FUNCTION r03_fail_event_insert() RETURNS trigger AS $$
            BEGIN
                RAISE EXCEPTION 'r03 forced local occurrence insert failure';
            END;
            $$ LANGUAGE plpgsql;
            """);
        await temp.ExecuteAsync("""
            CREATE TRIGGER r03_fail_event_insert
            BEFORE INSERT ON events
            FOR EACH ROW EXECUTE FUNCTION r03_fail_event_insert();
            """);

        graph.Enqueue(HttpStatusCode.OK, SeriesOccurrenceListJson);
        graph.Enqueue(HttpStatusCode.OK, SeriesOccurrenceExceptionJson);
        graph.Enqueue(HttpStatusCode.NoContent);
        var failed = await client.DeleteAsync(url);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        var failedReceipt = await ReadDataAsync(failed);
        Assert.Equal("LOCAL_STATE_PENDING",
            failedReceipt.GetProperty("errorCode").GetString());

        temp.Db.ChangeTracker.Clear();
        var failedOperation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == operationId);
        Assert.Equal("failed", failedOperation.State);
        Assert.Equal("LOCAL_STATE_PENDING", failedOperation.ErrorCode);
        Assert.Contains("graphTargetId", failedOperation.ResultJson);
        Assert.Equal(3, graph.Requests.Count);
        Assert.Equal(new[] { "GET", "GET", "DELETE" },
            graph.Requests.Select(request => request.Method).ToList());

        var masterBeforeRetry = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == masterId);
        Assert.Equal("Series Master", masterBeforeRetry.Title);
        Assert.Null(masterBeforeRetry.DeletedAt);
        Assert.Empty(await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(e => e.SeriesMasterId == masterId && e.IsException)
            .ToListAsync());

        await temp.ExecuteAsync("DROP TRIGGER r03_fail_event_insert ON events");
        await temp.ExecuteAsync("DROP FUNCTION r03_fail_event_insert()");

        var retried = await client.DeleteAsync(url);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        var retriedReceipt = await ReadDataAsync(retried);
        Assert.Equal("deleted", retriedReceipt.GetProperty("status").GetString());

        Assert.Equal(3, graph.Requests.Count);
        Assert.Equal(new[] { "GET", "GET", "DELETE" },
            graph.Requests.Select(request => request.Method).ToList());

        temp.Db.ChangeTracker.Clear();
        var master = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == masterId);
        Assert.Equal("Series Master", master.Title);
        Assert.Null(master.DeletedAt);
        var cancelled = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.OutlookEventId == "graph-occ-real-1");
        Assert.Equal("CANCELLED", cancelled.Status);
        Assert.True(cancelled.IsException);
        Assert.Equal(masterId, cancelled.SeriesMasterId);
        Assert.Equal(recurrenceId, cancelled.RecurrenceId);

        var completedOperation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == operationId);
        Assert.Equal("completed", completedOperation.State);
        Assert.Equal(2, completedOperation.AttemptCount);
        Assert.Equal(cancelled.Id, completedOperation.ResultEventId);

        _output.WriteLine(
            "Synthetic occurrence DELETE completed remotely once; the forced local insert failure persisted the pending target, and the same clientOperationId retry converged the local CANCELLED exception without another Graph request.");
    }

    [SkippableTheory]
    [InlineData("series")]
    [InlineData("instance")]
    public async Task DeleteLocalReadFailure_RetryCompletesWithoutSecondGraphDelete(
        string scope)
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var (masterId, recurrenceId) = await SeedSeriesMasterAsync(temp, seed);
        var client = Authed(factory, seed.UserId);
        var operationId = Guid.NewGuid();
        var url = scope == "series"
            ? $"/api/v1/calendar/events/{masterId:D}" +
              $"?scope=series&clientOperationId={operationId:D}"
            : $"/api/v1/calendar/events/{SyntheticOccurrenceId(masterId, recurrenceId):D}" +
              $"?scope=instance&originalEventId={masterId:D}" +
              $"&recurrenceId={Uri.EscapeDataString(recurrenceId)}" +
              $"&clientOperationId={operationId:D}";
        var expectedGraphCalls = scope == "instance" ? 3 : 2;

        if (scope == "instance")
            graph.Enqueue(HttpStatusCode.OK, SeriesOccurrenceListJson);
        graph.AfterResponse = async request =>
        {
            if (request.Method == "DELETE")
            {
                await temp.ExecuteAsync(
                    "ALTER TABLE events RENAME TO events_r03_read_failure");
            }
        };
        graph.Enqueue(HttpStatusCode.OK, GraphEventJson);
        graph.Enqueue(HttpStatusCode.NoContent);

        var failed = await client.DeleteAsync(url);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        var failedReceipt = await ReadDataAsync(failed);
        Assert.Equal("LOCAL_STATE_PENDING",
            failedReceipt.GetProperty("errorCode").GetString());
        Assert.False(failedReceipt.GetProperty("noChangesApplied").GetBoolean());

        Assert.Equal(expectedGraphCalls, graph.Requests.Count);
        Assert.Equal("DELETE", graph.Requests[^1].Method);

        temp.Db.ChangeTracker.Clear();
        var failedOperation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == operationId);
        Assert.Equal("failed", failedOperation.State);
        Assert.Equal("LOCAL_STATE_PENDING", failedOperation.ErrorCode);
        Assert.Contains("graphTargetId", failedOperation.ResultJson);
        Assert.Equal("failed",
            (await temp.Db.Set<OutlookSyncBatchEntity>()
                .SingleAsync(b => b.UserId == seed.UserId)).Status);

        await temp.ExecuteAsync(
            "ALTER TABLE events_r03_read_failure RENAME TO events");

        var masterBeforeRetry = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == masterId);
        Assert.Equal("Series Master", masterBeforeRetry.Title);
        Assert.Null(masterBeforeRetry.DeletedAt);

        var retried = await client.DeleteAsync(url);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        var retriedReceipt = await ReadDataAsync(retried);
        Assert.Equal("deleted", retriedReceipt.GetProperty("status").GetString());

        Assert.Equal(expectedGraphCalls, graph.Requests.Count);
        Assert.Equal("DELETE", graph.Requests[^1].Method);

        temp.Db.ChangeTracker.Clear();
        var completedOperation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == operationId);
        Assert.Equal("completed", completedOperation.State);
        Assert.Equal(2, completedOperation.AttemptCount);
        Assert.Equal("completed",
            (await temp.Db.Set<OutlookSyncBatchEntity>()
                .SingleAsync(b => b.UserId == seed.UserId)).Status);

        var master = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == masterId);
        if (scope == "series")
        {
            Assert.NotNull(master.DeletedAt);
        }
        else
        {
            Assert.Null(master.DeletedAt);
            var cancelled = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
                .SingleAsync(e => e.OutlookEventId == "graph-occ-real-1");
            Assert.Equal("CANCELLED", cancelled.Status);
            Assert.Equal(masterId, cancelled.SeriesMasterId);
        }

        var localRead = scope == "series" ? "Series list" : "Occurrence lookup";
        _output.WriteLine(
            $"{localRead} failure after Graph DELETE persisted LOCAL_STATE_PENDING; " +
            "the same clientOperationId retry completed local state with the Graph DELETE count unchanged at 1.");
    }

    [SkippableFact]
    public async Task PendingDeleteRetry_WhenEventWasHardDeleted_CompletesWithoutGraphDelete()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var eventId = await SeedSimpleEventAsync(
            temp, seed, "Hard Deleted Pending Target", "graph-hard-deleted-pending");
        var client = Authed(factory, seed.UserId);
        var operationId = Guid.NewGuid();
        var url =
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}";

        await temp.ExecuteAsync("""
            CREATE OR REPLACE FUNCTION r03_fail_pending_event_update() RETURNS trigger AS $$
            BEGIN
                IF NEW.deleted_at IS NOT NULL AND OLD.deleted_at IS NULL THEN
                    RAISE EXCEPTION 'r03 forced pending update failure';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            """);
        await temp.ExecuteAsync("""
            CREATE TRIGGER r03_fail_pending_event_update
            BEFORE UPDATE ON events
            FOR EACH ROW EXECUTE FUNCTION r03_fail_pending_event_update();
            """);

        graph.Enqueue(HttpStatusCode.OK, GraphEventJson);
        graph.Enqueue(HttpStatusCode.NoContent);
        var failed = await client.DeleteAsync(url);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        var failedReceipt = await ReadDataAsync(failed);
        Assert.Equal("LOCAL_STATE_PENDING",
            failedReceipt.GetProperty("errorCode").GetString());

        temp.Db.ChangeTracker.Clear();
        var pendingOperation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == operationId);
        Assert.Equal("failed", pendingOperation.State);
        Assert.Equal("LOCAL_STATE_PENDING", pendingOperation.ErrorCode);
        Assert.Equal(2, graph.Requests.Count);
        Assert.Equal(new[] { "GET", "DELETE" },
            graph.Requests.Select(request => request.Method).ToArray());

        await temp.ExecuteAsync("DROP TRIGGER r03_fail_pending_event_update ON events");
        await temp.ExecuteAsync("DROP FUNCTION r03_fail_pending_event_update()");
        await temp.Db.Database.ExecuteSqlRawAsync(
            "DELETE FROM events WHERE id = {0}", eventId);

        var retried = await client.DeleteAsync(url);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        var retriedReceipt = await ReadDataAsync(retried);
        Assert.Equal("deleted", retriedReceipt.GetProperty("status").GetString());
        Assert.Equal(operationId,
            retriedReceipt.GetProperty("clientOperationId").GetGuid());

        Assert.Equal(2, graph.Requests.Count);
        Assert.Equal(new[] { "GET", "DELETE" },
            graph.Requests.Select(request => request.Method).ToArray());

        temp.Db.ChangeTracker.Clear();
        var completedOperation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == operationId);
        Assert.Equal("completed", completedOperation.State);
        Assert.Equal(2, completedOperation.AttemptCount);
        Assert.Equal("completed",
            (await temp.Db.Set<OutlookSyncBatchEntity>()
                .SingleAsync(b => b.UserId == seed.UserId)).Status);

        _output.WriteLine(
            "A pending delete retry after the event row disappeared completed through the stored target and did not issue another Graph DELETE.");
    }

    [SkippableFact]
    public async Task MissingOrSoftDeletedUpdateReplay_ComparesTheFullRequestPayload()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var eventId = await SeedSimpleEventAsync(
            temp, seed, "Replay Target", "graph-event-1");
        var client = Authed(factory, seed.UserId);
        var operationId = Guid.NewGuid();
        var updateBody = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Updated Subject",
          "dtStart": "2026-11-30T11:00:00Z",
          "dtEnd": "2026-11-30T12:00:00Z"
        }
        """;

        graph.Enqueue(HttpStatusCode.OK, GraphEventJson);
        graph.Enqueue(HttpStatusCode.OK, UpdatedEventJson);
        var update = await client.PutAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}",
            Json(updateBody));
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        await temp.Db.Database.ExecuteSqlRawAsync(
            "UPDATE events SET deleted_at = now() WHERE id = {0}", eventId);

        var softDeletedReplay = await client.PutAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}",
            Json(updateBody));
        Assert.Equal(HttpStatusCode.OK, softDeletedReplay.StatusCode);
        var softDeletedData = await ReadDataAsync(softDeletedReplay);
        Assert.Equal(operationId,
            softDeletedData.GetProperty("clientOperationId").GetGuid());
        Assert.True(softDeletedData.GetProperty("replayed").GetBoolean());

        await temp.Db.Database.ExecuteSqlRawAsync(
            "DELETE FROM events WHERE id = {0}", eventId);

        var missingReplay = await client.PutAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}",
            Json(updateBody));
        Assert.Equal(HttpStatusCode.OK, missingReplay.StatusCode);
        Assert.True((await ReadDataAsync(missingReplay))
            .GetProperty("replayed").GetBoolean());

        var differentBody = updateBody.Replace(
            "Updated Subject", "Different Payload", StringComparison.Ordinal);
        var conflict = await client.PutAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}",
            Json(differentBody));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var conflictData = await ReadDataAsync(conflict);
        Assert.Equal("IDEMPOTENCY_CONFLICT",
            conflictData.GetProperty("errorCode").GetString());
        Assert.True(conflictData.GetProperty("noChangesApplied").GetBoolean());
        Assert.Equal(operationId,
            conflictData.GetProperty("clientOperationId").GetGuid());

        Assert.Equal(new[] { "GET", "PATCH" },
            graph.Requests.Select(request => request.Method).ToArray());

        _output.WriteLine(
            "Soft-deleted and hard-deleted event update replays matched the original full payload; a changed payload returned IDEMPOTENCY_CONFLICT without returning the old success or calling Graph.");
    }

    [SkippableFact]
    public async Task UndoConflict_RetryWithSameDeterministicOperationIdSucceeds()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var eventId = await SeedSimpleEventAsync(
            temp, seed, "Undo Conflict Target", "graph-event-1");
        var client = Authed(factory, seed.UserId);
        var operationId = Guid.NewGuid();
        var updateBody = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Updated Subject",
          "dtStart": "2026-11-30T11:00:00Z",
          "dtEnd": "2026-11-30T12:00:00Z"
        }
        """;

        graph.Enqueue(HttpStatusCode.OK, UpdatedEventJson);
        var updated = await client.PutAsync(
            $"/api/v1/calendar/events/{eventId:D}" +
            $"?expectedEtag=W%2F%22etag%22&clientOperationId={operationId:D}",
            Json(updateBody));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        graph.EnforceIfMatch = true;
        graph.CurrentEtag = "W/\"latest-etag\"";
        graph.Enqueue(HttpStatusCode.OK, LatestEventJson);
        var conflict = await client.PostAsync(
            $"/api/v1/calendar/outlook/events/{operationId:D}/undo", null);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var conflictData = await ReadDataAsync(conflict);
        Assert.Equal("CONFLICT", conflictData.GetProperty("errorCode").GetString());

        temp.Db.ChangeTracker.Clear();
        var original = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.ClientOperationId == operationId);
        var undoOperation = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.UndoOfOperationId == original.Id);
        Assert.Equal("conflict", undoOperation.State);
        var deterministicUndoId = undoOperation.ClientOperationId;

        graph.Enqueue(HttpStatusCode.OK, UndoRestoredEventJson);
        var retried = await client.PostAsync(
            $"/api/v1/calendar/outlook/events/{operationId:D}/undo", null);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        var retriedText = await retried.Content.ReadAsStringAsync();
        Assert.DoesNotContain("IDEMPOTENCY_CONFLICT", retriedText);
        using (var retriedDoc = JsonDocument.Parse(retriedText))
        {
            var data = retriedDoc.RootElement.GetProperty("data");
            Assert.Equal("updated", data.GetProperty("status").GetString());
            Assert.Equal(deterministicUndoId,
                data.GetProperty("clientOperationId").GetGuid());
        }

        temp.Db.ChangeTracker.Clear();
        var completedUndo = await temp.Db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(o => o.UndoOfOperationId == original.Id);
        Assert.Equal(deterministicUndoId, completedUndo.ClientOperationId);
        Assert.Equal("completed", completedUndo.State);
        Assert.Equal(2, completedUndo.AttemptCount);
        Assert.Equal(
            new[] { "PATCH", "PATCH", "GET", "PATCH" },
            graph.CoreRequests.Select(request => request.Method).ToList());
        Assert.Equal("W/\"updated-etag\"", graph.CoreRequests[1].IfMatch);
        Assert.Equal("W/\"latest-etag\"", graph.CoreRequests[^1].IfMatch);

        var stored = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == eventId);
        Assert.Equal("Original Title", stored.Title);

        _output.WriteLine(
            "Undo 412 retried with the same deterministic undo clientOperationId, reached Graph again, completed, and did not return a forged IDEMPOTENCY_CONFLICT.");
    }

    [SkippableFact]
    public async Task PreWriteGet404AndReadTimeout_DifferFromPostWriteUnknown()
    {
        var graph = new GraphQueueHandler();
        var (temp, factory) = await NewIsolatedHostAsync(graph);
        await using var _ = temp;
        using var factoryScope = factory;
        var seed = await SeedAsync(temp);
        var client = Authed(factory, seed.UserId);
        var body = $$"""
        {
          "calendarId": "{{seed.CalendarId}}",
          "title": "Must not be applied",
          "dtStart": "2026-11-30T09:00:00Z",
          "dtEnd": "2026-11-30T10:00:00Z"
        }
        """;

        var notFoundEventId = await SeedSimpleEventAsync(
            temp, seed, "Pre-read 404", "graph-pre-read-404");
        var notFoundEntity = await temp.Db.Set<EventEntity>()
            .SingleAsync(e => e.Id == notFoundEventId);
        notFoundEntity.OutlookEtag = null;
        await temp.Db.SaveChangesAsync();
        temp.Db.ChangeTracker.Clear();

        graph.Enqueue(HttpStatusCode.NotFound);
        var notFoundOperationId = Guid.NewGuid();
        var notFound = await client.PutAsync(
            $"/api/v1/calendar/events/{notFoundEventId:D}" +
            $"?clientOperationId={notFoundOperationId:D}",
            Json(body));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        var notFoundData = await ReadDataAsync(notFound);
        Assert.Equal("GRAPH_EVENT_NOT_FOUND",
            notFoundData.GetProperty("errorCode").GetString());
        Assert.Equal(notFoundOperationId,
            notFoundData.GetProperty("clientOperationId").GetGuid());
        Assert.True(notFoundData.GetProperty("noChangesApplied").GetBoolean());
        Assert.Equal("GET", graph.CoreRequests[^1].Method);

        temp.Db.ChangeTracker.Clear();
        var stillNotFound = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == notFoundEventId);
        Assert.Equal("Pre-read 404", stillNotFound.Title);
        Assert.DoesNotContain(
            graph.CoreRequests, request => request.Method == "PATCH");

        var readTimeoutEventId = await SeedSimpleEventAsync(
            temp, seed, "Pre-read timeout", "graph-pre-read-timeout");
        var readTimeoutEntity = await temp.Db.Set<EventEntity>()
            .SingleAsync(e => e.Id == readTimeoutEventId);
        readTimeoutEntity.OutlookEtag = null;
        await temp.Db.SaveChangesAsync();
        temp.Db.ChangeTracker.Clear();

        var coreRequestsBeforeReadTimeout = graph.CoreRequests.Count;
        for (var attempt = 0; attempt < 3; attempt++)
            graph.EnqueueException(new OperationCanceledException("fake pre-read timeout"));
        var readTimeoutOperationId = Guid.NewGuid();
        var readTimeout = await client.PutAsync(
            $"/api/v1/calendar/events/{readTimeoutEventId:D}" +
            $"?clientOperationId={readTimeoutOperationId:D}",
            Json(body));
        Assert.Equal(HttpStatusCode.GatewayTimeout, readTimeout.StatusCode);
        var readTimeoutData = await ReadDataAsync(readTimeout);
        Assert.Equal("PROVIDER_TIMEOUT",
            readTimeoutData.GetProperty("errorCode").GetString());
        Assert.True(readTimeoutData.GetProperty("noChangesApplied").GetBoolean());
        Assert.Contains("尚未写入任何内容",
            readTimeoutData.GetProperty("userMessage").GetString());
        Assert.Equal(
            coreRequestsBeforeReadTimeout + 3, graph.CoreRequests.Count);
        Assert.All(
            graph.CoreRequests.Skip(coreRequestsBeforeReadTimeout),
            request => Assert.Equal("GET", request.Method));

        temp.Db.ChangeTracker.Clear();
        var stillReadTimeout = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == readTimeoutEventId);
        Assert.Equal("Pre-read timeout", stillReadTimeout.Title);

        var writeTimeoutEventId = await SeedSimpleEventAsync(
            temp, seed, "Write timeout", "graph-write-timeout");
        graph.Enqueue(HttpStatusCode.OK, GraphEventJson);
        graph.EnqueueException(new OperationCanceledException("fake post-write timeout"));
        var writeTimeoutOperationId = Guid.NewGuid();
        var writeTimeout = await client.PutAsync(
            $"/api/v1/calendar/events/{writeTimeoutEventId:D}" +
            $"?clientOperationId={writeTimeoutOperationId:D}",
            Json(body));
        Assert.Equal(HttpStatusCode.BadGateway, writeTimeout.StatusCode);
        var writeTimeoutData = await ReadDataAsync(writeTimeout);
        Assert.Equal("PROVIDER_TIMEOUT",
            writeTimeoutData.GetProperty("errorCode").GetString());
        Assert.False(writeTimeoutData.GetProperty("noChangesApplied").GetBoolean());
        Assert.Equal("PATCH", graph.CoreRequests[^1].Method);

        temp.Db.ChangeTracker.Clear();
        var stillWriteTimeout = await temp.Db.Set<EventEntity>().IgnoreQueryFilters()
            .SingleAsync(e => e.Id == writeTimeoutEventId);
        Assert.Equal("Write timeout", stillWriteTimeout.Title);

        _output.WriteLine(
            "Pre-write GET 404 returned not-found/noChangesApplied=true; pre-read timeout returned error/PROVIDER_TIMEOUT with no remote write; post-write timeout remained unknown with noChangesApplied=false.");
    }

    private static async Task<(TempMigrationDatabase Db, WebApplicationFactory<Program> Factory)>
        NewIsolatedHostAsync(GraphQueueHandler graph)
    {
        PimDbContext.RegisterModuleAssembly(typeof(EventEntity).Assembly);
        var temp = await TempMigrationDatabase.CreateAsync("test_outlook_writeback");
        await temp.MigrateAsync();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("DisableHangfire", "true");
            builder.UseSetting("Database:Migrations:FailFast", "false");
            builder.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            builder.UseSetting("ConnectionStrings:DefaultConnection", temp.ConnectionString);
            builder.UseSetting(
                "DataProtection:KeysPath",
                Path.Combine(Path.GetTempPath(), $"pim-r03-dp-{Guid.NewGuid():N}"));
            builder.ConfigureTestServices(services =>
            {
                services.AddScoped<IOutlookAccessTokenProvider>(_ => new E2ETokenProvider());
                services.AddHttpClient("outlook")
                    .ConfigurePrimaryHttpMessageHandler(() => graph);
            });
        });
        return (temp, factory);
    }

    private static HttpClient Authed(WebApplicationFactory<Program> factory, Guid userId)
    {
        var jwt = factory.Services.GetRequiredService<JwtService>();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", jwt.GenerateAccessToken(userId, $"r03-{userId:N}", "user"));
        return client;
    }

    private static async Task<string> CreateMcpWriteClientAsync(HttpClient rest)
    {
        var created = await rest.PostAsJsonAsync(
            "/api/v1/mcp/clients", new { name = $"r03-mcp-{Guid.NewGuid():N}" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var document = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        var clientId = data.GetProperty("client").GetProperty("id").GetGuid();
        var token = data.GetProperty("token").GetString()!;

        var permissions = McpToolCatalog.DefaultPermissions();
        permissions["write"] = permissions["write"].ToDictionary(
            entry => entry.Key, _ => true);
        var updated = await rest.PutAsJsonAsync(
            $"/api/v1/mcp/clients/{clientId:D}", new { permissions });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        return token;
    }

    private static async Task<(bool IsError, JsonElement Payload)> CallMcpToolAsync(
        HttpClient mcp, string name, object arguments)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "tools/call",
                    @params = new { name, arguments }
                }),
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");

        var response = await mcp.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {raw}");
        var dataLine = raw.Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(
            dataLine is null ? raw : dataLine["data:".Length..].Trim());
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("error", out _), root.GetRawText());
        var result = root.GetProperty("result");
        var isError = result.TryGetProperty("isError", out var flag) && flag.GetBoolean();
        var text = result.GetProperty("content").EnumerateArray()
            .First(block => block.GetProperty("type").GetString() == "text")
            .GetProperty("text")
            .GetString();
        using var payload = JsonDocument.Parse(text!);
        return (isError, payload.RootElement.Clone());
    }

    private sealed record McpToolResponse(
        HttpStatusCode StatusCode,
        string RawBody,
        IReadOnlyList<JsonElement> JsonRpcBodies,
        JsonElement Payload,
        bool IsError)
    {
        public override string ToString()
            => $"McpToolResponse {{ StatusCode = {StatusCode}, RawBodyLength = {RawBody.Length}, JsonRpcBodies = {JsonRpcBodies.Count}, IsError = {IsError} }}";
    }

    private static async Task<McpToolResponse> CallMcpToolRawAsync(
        HttpClient mcp, string name, object arguments)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "tools/call",
                    @params = new { name, arguments }
                }),
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");

        using var response = await mcp.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.IsSuccessStatusCode,
            $"MCP tools/call returned HTTP {(int)response.StatusCode}.");

        var jsonRpcBodies = ParseMcpResponseBodies(raw);
        Assert.True(jsonRpcBodies.Count > 0,
            "MCP response did not contain any JSON-RPC body.");
        var responseRoot = jsonRpcBodies.FirstOrDefault(
            body => body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("result", out _));
        Assert.True(responseRoot.ValueKind == JsonValueKind.Object,
            "MCP response did not contain a JSON-RPC result.");
        Assert.False(responseRoot.TryGetProperty("error", out _),
            "MCP response contained a JSON-RPC error.");

        var result = responseRoot.GetProperty("result");
        var isError = result.TryGetProperty("isError", out var flag)
            && flag.GetBoolean();
        var text = result.GetProperty("content").EnumerateArray()
            .Where(block => block.TryGetProperty("type", out var type)
                && type.GetString() == "text")
            .Select(block => block.GetProperty("text").GetString())
            .FirstOrDefault(value => value is not null
                && (value.TrimStart().StartsWith('{')
                    || value.TrimStart().StartsWith('[')));
        Assert.False(string.IsNullOrWhiteSpace(text),
            "MCP response contained no JSON business payload.");

        using var payloadDocument = JsonDocument.Parse(text!);
        return new McpToolResponse(
            response.StatusCode,
            raw,
            jsonRpcBodies,
            payloadDocument.RootElement.Clone(),
            isError);
    }

    private static IReadOnlyList<JsonElement> ParseMcpResponseBodies(string raw)
    {
        var bodies = new List<JsonElement>();
        var trimmed = raw.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            bodies.Add(ParseJsonElement(trimmed));
            return bodies;
        }

        var data = new StringBuilder();
        void Flush()
        {
            if (data.Length == 0)
                return;
            var payload = data.ToString().Trim();
            data.Clear();
            if (payload.Length > 0)
                bodies.Add(ParseJsonElement(payload));
        }

        foreach (var line in raw
                     .Replace("\r\n", "\n", StringComparison.Ordinal)
                     .Replace('\r', '\n')
                     .Split('\n'))
        {
            if (line.Length == 0)
            {
                Flush();
                continue;
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var value = line["data:".Length..];
            if (value.StartsWith(' '))
                value = value[1..];
            if (data.Length > 0)
                data.Append('\n');
            data.Append(value);
        }
        Flush();
        return bodies;
    }

    private static JsonElement ParseJsonElement(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed record SensitiveMarker(string Name, string Value)
    {
        public override string ToString() => $"SensitiveMarker {{ Name = {Name} }}";
    }

    private static void AssertSensitiveScannerSelfTest()
    {
        var valueMarker = $"SELFTEST-VALUE-{Guid.NewGuid():N}";
        AssertNestedObjectScannerSelfTest(valueMarker);
        AssertStringValueScannerSelfTest(valueMarker);
    }

    private static void AssertNestedObjectScannerSelfTest(string valueMarker)
    {
        var nameMarker = $"SELFTEST-NAME-{Guid.NewGuid():N}";
        var escapedValue = EscapeAsJsonUnicode(valueMarker);
        var escapedName = EscapeAsJsonUnicode(nameMarker);
        var escapedEtagName = EscapeAsJsonUnicode("@odata.etag");
        var nestedJson = "{\"nested\":{\""
            + escapedName + "\":\"" + escapedValue + "\",\""
            + escapedEtagName + "\":\"nested-value\"}}";
        var jsonRpcRaw = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            result = new
            {
                content = new[]
                {
                    new { type = "text", text = nestedJson },
                },
                structuredContent = new { wrapper = nestedJson },
            },
            error = new { detail = nestedJson },
        });
        var payloadRaw = JsonSerializer.Serialize(
            new { wrapper = nestedJson });
        AssertEscapedFormAbsent(jsonRpcRaw, valueMarker, "selftest-object-json-rpc-value");
        AssertEscapedFormAbsent(jsonRpcRaw, nameMarker, "selftest-object-json-rpc-name");
        AssertEscapedFormAbsent(jsonRpcRaw, "@odata.etag", "selftest-object-json-rpc-etag-name");
        AssertEscapedFormAbsent(payloadRaw, valueMarker, "selftest-object-payload-value");
        AssertEscapedFormAbsent(payloadRaw, nameMarker, "selftest-object-payload-name");
        AssertEscapedFormAbsent(payloadRaw, "@odata.etag", "selftest-object-payload-etag-name");

        var response = NewSelfTestResponse(jsonRpcRaw, payloadRaw);
        var markers = new[]
        {
            new SensitiveMarker("selftest-value", valueMarker),
            new SensitiveMarker("selftest-name", nameMarker),
            new SensitiveMarker("odata-etag-field", "@odata.etag"),
        };
        AssertSelfTestHits(
            "selftest-object",
            response,
            markers,
            new[] { "selftest-value", "selftest-name", "odata-etag-field" },
            new[] { valueMarker, nameMarker, "@odata.etag", escapedValue, escapedName, escapedEtagName });
    }

    private static void AssertStringValueScannerSelfTest(string valueMarker)
    {
        var escapedValue = EscapeAsJsonUnicode(valueMarker);
        var stringJson = "\"" + escapedValue + "\"";
        var jsonRpcRaw = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            result = new
            {
                content = new[]
                {
                    new { type = "text", text = stringJson },
                },
                structuredContent = new { wrapper = stringJson },
            },
        });
        var payloadRaw = JsonSerializer.Serialize(
            new { wrapper = stringJson });
        AssertEscapedFormAbsent(jsonRpcRaw, valueMarker, "selftest-string-json-rpc-value");
        AssertEscapedFormAbsent(payloadRaw, valueMarker, "selftest-string-payload-value");
        var parsedText = ParseJsonElement(jsonRpcRaw)
            .GetProperty("result")
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString();
        Assert.Equal(stringJson, parsedText);
        Assert.True(
            parsedText!.Contains(escapedValue, StringComparison.Ordinal),
            "selftest-string: decoded text did not contain the escaped marker form.");
        Assert.False(
            parsedText.Contains(valueMarker, StringComparison.Ordinal),
            "selftest-string: decoded text unexpectedly contained the literal marker.");
        var parsedWrapper = ParseJsonElement(payloadRaw)
            .GetProperty("wrapper")
            .GetString();
        Assert.Equal(stringJson, parsedWrapper);

        var response = NewSelfTestResponse(jsonRpcRaw, payloadRaw);
        var markers = new[]
        {
            new SensitiveMarker("selftest-value", valueMarker),
        };
        AssertSelfTestHits(
            "selftest-string",
            response,
            markers,
            new[] { "selftest-value" },
            new[] { valueMarker, escapedValue });
    }

    private static McpToolResponse NewSelfTestResponse(
        string jsonRpcRaw, string payloadRaw)
        => new(
            HttpStatusCode.OK,
            jsonRpcRaw,
            new[] { ParseJsonElement(jsonRpcRaw) },
            ParseJsonElement(payloadRaw),
            false);

    private static void AssertEscapedFormAbsent(
        string raw, string marker, string label)
    {
        Assert.False(
            raw.Contains(marker, StringComparison.Ordinal),
            $"{label}: raw self-test unexpectedly contained the literal marker.");
    }

    private static void AssertSelfTestHits(
        string phase,
        McpToolResponse response,
        IReadOnlyList<SensitiveMarker> markers,
        IReadOnlyList<string> expectedMarkerNames,
        IReadOnlyList<string> forbiddenFragments)
    {
        var hits = FindSensitiveMarkerHits(response, markers);
        foreach (var expected in expectedMarkerNames)
        {
            Assert.Contains(expected, FormatSensitiveHitMessage(phase, hits));
        }
        var message = FormatSensitiveHitMessage(phase, hits);
        foreach (var fragment in forbiddenFragments)
        {
            Assert.False(
                message.Contains(fragment, StringComparison.Ordinal),
                $"{phase}: diagnostic leaked a classified fragment.");
        }
    }

    private static string EscapeAsJsonUnicode(string value)
        => string.Concat(value.Select(character
            => "\\u" + ((int)character).ToString(
                "X4", CultureInfo.InvariantCulture)));

    private static IReadOnlyList<string> FindSensitiveMarkerHits(
        McpToolResponse response,
        IReadOnlyList<SensitiveMarker> markers)
    {
        var hits = new List<string>();
        foreach (var marker in markers)
        {
            if (ContainsMarkerForm(response.RawBody, marker.Value)
                || ContainsMarkerForm(response.RawBody,
                    JsonSerializer.Serialize(marker.Value)))
            {
                hits.Add(FormatSensitiveHit(marker.Name, "$raw"));
            }
            for (var index = 0;
                 index < response.JsonRpcBodies.Count;
                 index++)
            {
                ScanJsonForMarker(
                    response.JsonRpcBodies[index],
                    $"$jsonrpc[{index}]",
                    marker,
                    hits,
                    depth: 0);
            }
            ScanJsonForMarker(
                response.Payload,
                "$payload",
                marker,
                hits,
                depth: 0);
        }
        return hits
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static bool ContainsMarkerForm(
        string haystack, string marker)
        => !string.IsNullOrEmpty(marker)
            && haystack.Contains(marker, StringComparison.Ordinal);

    private static IReadOnlyList<SensitiveMarker> BuildSensitiveMarkers(
        string mcpToken,
        string graphFailureBodyMarker,
        string transportBodyMarker)
        => new[]
        {
            new SensitiveMarker("graph-token", "e2e-access-token"),
            new SensitiveMarker("mcp-token", mcpToken),
            new SensitiveMarker("graph-http-body", graphFailureBodyMarker),
            new SensitiveMarker("graph-transport-body", transportBodyMarker),
            new SensitiveMarker("raw-graph-body", "RAW-GRAPH-BODY"),
            new SensitiveMarker("odata-etag-field", "@odata.etag"),
            new SensitiveMarker("change-key-field", "changeKey"),
            new SensitiveMarker(
                "success-change-key", "change-1"),
            new SensitiveMarker(
                "provider-http-etag", "W/\"http-secret-etag\""),
            new SensitiveMarker(
                "provider-http-change-key", "http-secret-change-key"),
            new SensitiveMarker("bearer-prefix", "Bearer "),
        }
        .Where(marker => !string.IsNullOrEmpty(marker.Value))
        .ToArray();

    private static void AssertNoSensitiveMarkersBeforeValueAssertions(
        McpToolResponse response,
        IReadOnlyList<SensitiveMarker> markers,
        string phase)
    {
        AssertNoSensitiveMarkers(phase, response, markers);
    }

    private static void AssertNoSensitiveMarkers(
        string phase,
        McpToolResponse response,
        IReadOnlyList<SensitiveMarker> markers)
    {
        Assert.False(
            string.IsNullOrWhiteSpace(response.RawBody),
            $"{phase}: raw HTTP response body was empty.");
        Assert.True(
            response.JsonRpcBodies.Count > 0,
            $"{phase}: no JSON-RPC/SSE bodies were parsed.");
        var hits = FindSensitiveMarkerHits(response, markers);
        Assert.True(
            hits.Count == 0,
            FormatSensitiveHitMessage(phase, hits));
    }

    private static string FormatSensitiveHitMessage(
        string phase, IReadOnlyList<string> hits)
        => $"{phase}: classified sensitive hits [{string.Join(", ", hits)}].";

    private static string FormatSensitiveHit(string markerName, string path)
        => $"{markerName}@{path}";

    private static void ScanJsonForMarker(
        JsonElement element,
        string path,
        SensitiveMarker marker,
        ICollection<string> hits,
        int depth)
    {
        if (depth > 64)
            return;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var memberIndex = 0;
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name.Contains(
                            marker.Value, StringComparison.Ordinal))
                    {
                        hits.Add(FormatSensitiveHit(
                            marker.Name,
                            $"{path}.object[{memberIndex}].name"));
                    }
                    ScanJsonForMarker(
                        property.Value,
                        $"{path}.object[{memberIndex}].value",
                        marker,
                        hits,
                        depth);
                    memberIndex++;
                }
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    ScanJsonForMarker(
                        item,
                        $"{path}.array[{index}]",
                        marker,
                        hits,
                        depth);
                    index++;
                }
                break;
            case JsonValueKind.String:
                var value = element.GetString();
                if (value is null)
                    return;
                if (ContainsMarkerForm(value, marker.Value)
                    || ContainsMarkerForm(value,
                        JsonSerializer.Serialize(marker.Value)))
                {
                    hits.Add(FormatSensitiveHit(
                        marker.Name, $"{path}.string"));
                }
                if (TryParseJsonString(value, out var nested))
                {
                    ScanJsonForMarker(
                        nested,
                        $"{path}.string-json",
                        marker,
                        hits,
                        depth + 1);
                }
                if (TryParseJsonStringValue(value, out var decodedValue))
                {
                    ScanJsonStringValue(
                        decodedValue,
                        $"{path}.string-json-value",
                        marker,
                        hits,
                        depth + 1);
                }
                break;
        }
    }

    private static void ScanJsonStringValue(
        string value,
        string path,
        SensitiveMarker marker,
        ICollection<string> hits,
        int depth)
    {
        if (depth > 64)
            return;
        if (value.Contains(marker.Value, StringComparison.Ordinal))
        {
            hits.Add(FormatSensitiveHit(marker.Name, $"{path}.string"));
        }
        if (TryParseJsonString(value, out var nested))
        {
            ScanJsonForMarker(
                nested,
                $"{path}.object",
                marker,
                hits,
                depth + 1);
        }
        if (TryParseJsonStringValue(value, out var decodedValue))
        {
            ScanJsonStringValue(
                decodedValue,
                $"{path}.string-json-value",
                marker,
                hits,
                depth + 1);
        }
    }

    private static bool TryParseJsonString(
        string value, out JsonElement parsed)
    {
        parsed = default;
        var trimmed = value.Trim();
        if (trimmed.Length == 0
            || (trimmed[0] != '{' && trimmed[0] != '['))
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            parsed = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseJsonStringValue(
        string value, out string decodedValue)
    {
        decodedValue = string.Empty;
        var trimmed = value.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '"')
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }
            decodedValue = document.RootElement.GetString() ?? string.Empty;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record PersistentCell(string Name, object? Value)
    {
        public override string ToString() => Name;
    }

    private sealed record PersistentRowSnapshot(
        string EntityName,
        IReadOnlyList<PersistentCell> Cells)
    {
        public object? Value(string name)
            => Cells.Single(cell => cell.Name == name).Value;

        public T Get<T>(string name) => (T)Value(name)!;

        public override string ToString() => EntityName;
    }

    private sealed record PersistentSnapshot(
        IReadOnlyList<PersistentRowSnapshot> Events,
        IReadOnlyList<PersistentRowSnapshot> Operations)
    {
        public int EventCount => Events.Count;

        public int OperationCount => Operations.Count;
    }

    private static async Task<PersistentSnapshot> ReadPersistentSnapshotAsync(
        TempMigrationDatabase temp, Seed seed)
    {
        var events = await ReadPersistentRowsAsync<EventEntity>(
            temp,
            query => query
                .IgnoreQueryFilters()
                .Where(entity => entity.CalendarId == seed.CalendarId)
                .OrderBy(entity => entity.Id));
        var operations = await ReadPersistentRowsAsync<
            OutlookWritebackOperationEntity>(
            temp,
            query => query
                .Where(entity => entity.UserId == seed.UserId)
                .OrderBy(entity => entity.Id));
        return new PersistentSnapshot(events, operations);
    }

    private static async Task<IReadOnlyList<PersistentRowSnapshot>>
        ReadPersistentRowsAsync<TEntity>(
            TempMigrationDatabase temp,
            Func<IQueryable<TEntity>, IQueryable<TEntity>> filter)
        where TEntity : class
    {
        temp.Db.ChangeTracker.Clear();
        var rows = await filter(temp.Db.Set<TEntity>().AsNoTracking())
            .ToListAsync();
        var entityType = temp.Db.Model.FindEntityType(typeof(TEntity));
        Assert.True(entityType is not null,
            $"EF metadata missing for {typeof(TEntity).Name}.");
        var properties = entityType!.GetProperties()
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .ToList();
        var snapshots = new List<PersistentRowSnapshot>(rows.Count);
        foreach (var row in rows)
        {
            var cells = new List<PersistentCell>(properties.Count);
            foreach (var property in properties)
            {
                var getter = property.PropertyInfo?.GetMethod;
                Assert.True(getter is not null,
                    $"Mapped scalar {typeof(TEntity).Name}.{property.Name} "
                    + "has no readable CLR property.");
                cells.Add(new PersistentCell(
                    property.Name, getter!.Invoke(row, null)));
            }
            snapshots.Add(new PersistentRowSnapshot(
                typeof(TEntity).Name, cells));
        }
        return snapshots;
    }

    private static void AssertSnapshotCoversAllMappedScalars<TEntity>(
        TempMigrationDatabase temp,
        IReadOnlyList<PersistentRowSnapshot> rows,
        string phase)
    {
        var entityType = temp.Db.Model.FindEntityType(typeof(TEntity));
        Assert.True(entityType is not null,
            $"{phase}: EF metadata missing for {typeof(TEntity).Name}.");
        var mapped = entityType!.GetProperties()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(rows);
        var captured = rows[0].Cells
            .Select(cell => cell.Name)
            .ToList();
        Assert.Equal(mapped, captured);
    }

    private static void AssertRequiredEventColumns(PersistentRowSnapshot row)
    {
        var names = row.Cells
            .Select(cell => cell.Name)
            .ToHashSet(StringComparer.Ordinal);
        string[] required =
        [
            "OutlookChangeKey",
            "IsAllDay",
            "TimeZoneId",
            "SourceTimeZoneId",
            "OriginalStartTimeZone",
            "OriginalEndTimeZone",
            "AllDayStartDate",
            "AllDayEndDateExclusive",
            "AttachmentReferencesJson",
            "RRule",
            "DtStamp",
            "LastSeenSyncGeneration",
            "OutlookSyncState",
            "Source",
            "DeletedByOperationId",
            "DeletedByOperationKind",
        ];
        foreach (var name in required)
        {
            Assert.True(names.Contains(name),
                $"Event snapshot missing required column {name}.");
        }
    }

    private static PersistentRowSnapshot FindOperation(
        PersistentSnapshot snapshot, Guid clientOperationId)
        => Assert.Single(snapshot.Operations.Where(
            operation => operation.Get<Guid>("ClientOperationId")
                == clientOperationId));

    private static void AssertPersistentUnchanged(
        string phase,
        PersistentSnapshot baseline,
        PersistentSnapshot current)
    {
        Assert.Equal(baseline.EventCount, current.EventCount);
        Assert.Equal(baseline.OperationCount, current.OperationCount);
        AssertRowsEqual(
            phase, "events", baseline.Events, current.Events);
        AssertRowsEqual(
            phase, "operations", baseline.Operations, current.Operations);
    }

    private static void AssertAddsSingleOperation(
        string phase,
        IReadOnlyList<PersistentRowSnapshot> baseline,
        IReadOnlyList<PersistentRowSnapshot> current,
        int expectedCount,
        Guid expectedNewClientOperationId)
    {
        Assert.Equal(expectedCount, current.Count);
        Assert.Equal(baseline.Count + 1, current.Count);
        var baselineIds = baseline
            .Select(operation => operation.Get<Guid>("Id"))
            .ToHashSet();
        Assert.Equal(baseline.Count, baselineIds.Count);
        var currentIds = current
            .Select(operation => operation.Get<Guid>("Id"))
            .ToList();
        Assert.Equal(current.Count, currentIds.Distinct().Count());
        var currentById = current.ToDictionary(
            operation => operation.Get<Guid>("Id"));
        foreach (var expected in baseline)
        {
            var id = expected.Get<Guid>("Id");
            Assert.True(
                currentById.TryGetValue(id, out var actual),
                $"{phase}: baseline operation {id} disappeared.");
            AssertRowsEqual(
                phase,
                $"operations[{id}]",
                new[] { expected },
                new[] { actual! });
        }
        var added = current
            .Where(operation
                => !baselineIds.Contains(operation.Get<Guid>("Id")))
            .ToList();
        var newOperation = Assert.Single(added);
        Assert.Equal(
            expectedNewClientOperationId,
            newOperation.Get<Guid>("ClientOperationId"));
    }

    private static void AssertRowsEqual(
        string phase,
        string label,
        IReadOnlyList<PersistentRowSnapshot> baseline,
        IReadOnlyList<PersistentRowSnapshot> current)
    {
        Assert.Equal(baseline.Count, current.Count);
        for (var rowIndex = 0; rowIndex < baseline.Count; rowIndex++)
        {
            var expected = baseline[rowIndex];
            var actual = current[rowIndex];
            Assert.Equal(expected.EntityName, actual.EntityName);
            Assert.Equal(expected.Cells.Count, actual.Cells.Count);
            var differences = new List<string>();
            for (var cellIndex = 0;
                 cellIndex < expected.Cells.Count;
                 cellIndex++)
            {
                var expectedCell = expected.Cells[cellIndex];
                var actualCell = actual.Cells[cellIndex];
                Assert.Equal(expectedCell.Name, actualCell.Name);
                if (!Equals(expectedCell.Value, actualCell.Value))
                {
                    differences.Add(
                        $"{label}[{rowIndex}].{expectedCell.Name}");
                }
            }
            Assert.True(
                differences.Count == 0,
                $"{phase}: persistent differences at "
                + string.Join(", ", differences));
        }
    }

    private static void AssertPersistentContent(
        PersistentSnapshot snapshot,
        Seed seed,
        Guid eventId,
        string expectedTitle)
    {
        var storedEvent = Assert.Single(snapshot.Events);
        Assert.Equal(eventId, storedEvent.Get<Guid>("Id"));
        Assert.Equal(seed.CalendarId, storedEvent.Get<Guid>("CalendarId"));
        Assert.Equal("ical-e2e", storedEvent.Get<string>("Uid"));
        Assert.Equal(seed.BindingId,
            storedEvent.Get<Guid?>("OutlookCalendarBindingId"));
        Assert.NotNull(storedEvent.Get<Guid?>("OutlookConnectionId"));
        Assert.Equal("graph-event-1",
            storedEvent.Get<string?>("OutlookEventId"));
        Assert.Equal("W/\"etag-1\"", storedEvent.Get<string?>("OutlookEtag"));
        Assert.Equal(expectedTitle, storedEvent.Get<string>("Title"));
        Assert.Equal("outlook", storedEvent.Get<string>("Source"));
        Assert.Equal("CONFIRMED", storedEvent.Get<string>("Status"));
        Assert.Equal("Created description",
            storedEvent.Get<string?>("Description"));
        Assert.Equal("Room A", storedEvent.Get<string?>("Location"));
        Assert.Equal(
            new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero),
            storedEvent.Get<DateTimeOffset>("DtStart"));
        Assert.Equal(
            new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero),
            storedEvent.Get<DateTimeOffset>("DtEnd"));
        Assert.Null(storedEvent.Get<DateTimeOffset?>("DeletedAt"));

        var operation = Assert.Single(snapshot.Operations);
        Assert.Equal(seed.UserId, operation.Get<Guid>("UserId"));
        Assert.Equal(seed.BindingId,
            operation.Get<Guid>("CalendarBindingId"));
        Assert.Equal("create", operation.Get<string>("Operation"));
        Assert.Equal("instance", operation.Get<string>("Scope"));
        Assert.Null(operation.Get<Guid?>("RequestEventId"));
        Assert.Equal(eventId, operation.Get<Guid?>("EventId"));
        Assert.False(string.IsNullOrWhiteSpace(
            operation.Get<string>("PayloadHash")));
        Assert.False(string.IsNullOrWhiteSpace(
            operation.Get<string?>("RequestHash")));
        Assert.Null(operation.Get<Guid?>("UndoOfOperationId"));
        Assert.Null(operation.Get<string?>("ErrorCode"));
        Assert.Null(operation.Get<string?>("ErrorMessage"));
        Assert.NotNull(operation.Get<DateTimeOffset?>("CompletedAt"));
        Assert.False(string.IsNullOrWhiteSpace(
            operation.Get<string?>("ResultJson")));
    }

    private static void AssertProviderSuccessResult(
        PersistentRowSnapshot operation,
        Guid clientOperationId,
        Guid eventId)
    {
        Assert.Equal(clientOperationId,
            operation.Get<Guid>("ClientOperationId"));
        Assert.Equal("completed", operation.Get<string>("State"));
        Assert.Equal("created", operation.Get<string?>("ResultStatus"));
        Assert.Equal("available", operation.Get<string>("UndoState"));
        Assert.Equal(1, operation.Get<int>("AttemptCount"));
        Assert.Equal(eventId, operation.Get<Guid?>("EventId"));
        Assert.Equal(eventId, operation.Get<Guid?>("ResultEventId"));
        Assert.Null(operation.Get<Guid?>("RequestEventId"));
        Assert.Null(operation.Get<string?>("ErrorCode"));
        Assert.Null(operation.Get<string?>("ErrorMessage"));
        Assert.NotNull(operation.Get<DateTimeOffset?>("CompletedAt"));
        var resultJson = operation.Get<string?>("ResultJson");
        Assert.False(string.IsNullOrWhiteSpace(resultJson));
        using var result = JsonDocument.Parse(resultJson!);
        var root = result.RootElement;
        Assert.Equal("created", root.GetProperty("status").GetString());
        Assert.Equal(clientOperationId,
            root.GetProperty("clientOperationId").GetGuid());
        Assert.True(root.GetProperty("undoAvailable").GetBoolean());
        Assert.False(root.GetProperty("replayed").GetBoolean());
        var resultEvent = root.GetProperty("event");
        Assert.Equal(eventId, resultEvent.GetProperty("id").GetGuid());
        Assert.Equal(clientOperationId,
            resultEvent.GetProperty("clientOperationId").GetGuid());
        Assert.Equal("graph-event-1",
            resultEvent.GetProperty("outlookEventId").GetString());
        Assert.Equal("W/\"etag-1\"",
            resultEvent.GetProperty("outlookEtag").GetString());
    }

    private static void AssertProviderFailureOperation(
        PersistentRowSnapshot operation,
        Guid clientOperationId,
        Guid bindingId)
    {
        Assert.Equal(clientOperationId,
            operation.Get<Guid>("ClientOperationId"));
        Assert.Equal("create", operation.Get<string>("Operation"));
        Assert.Equal(bindingId, operation.Get<Guid>("CalendarBindingId"));
        Assert.Equal("instance", operation.Get<string>("Scope"));
        Assert.Equal("unknown", operation.Get<string>("State"));
        Assert.Equal("PROVIDER_UNAVAILABLE",
            operation.Get<string?>("ErrorCode"));
        Assert.False(string.IsNullOrWhiteSpace(
            operation.Get<string?>("ErrorMessage")));
        Assert.Equal(1, operation.Get<int>("AttemptCount"));
        Assert.Equal("available", operation.Get<string>("UndoState"));
        Assert.Null(operation.Get<Guid?>("UndoOfOperationId"));
        Assert.Null(operation.Get<Guid?>("RequestEventId"));
        Assert.Null(operation.Get<Guid?>("EventId"));
        Assert.Null(operation.Get<Guid?>("ResultEventId"));
        Assert.Null(operation.Get<string?>("ResultStatus"));
        Assert.Null(operation.Get<DateTimeOffset?>("CompletedAt"));
        Assert.False(string.IsNullOrWhiteSpace(
            operation.Get<string>("PayloadHash")));
        Assert.False(string.IsNullOrWhiteSpace(
            operation.Get<string?>("RequestHash")));
        var resultJson = operation.Get<string?>("ResultJson");
        Assert.False(string.IsNullOrWhiteSpace(resultJson));
        using var result = JsonDocument.Parse(resultJson!);
        var root = result.RootElement;
        Assert.Equal("unknown", root.GetProperty("status").GetString());
        Assert.Equal("PROVIDER_UNAVAILABLE",
            root.GetProperty("errorCode").GetString());
        Assert.False(root.GetProperty("noChangesApplied").GetBoolean());
        Assert.Equal(clientOperationId,
            root.GetProperty("clientOperationId").GetGuid());
    }

    private static async Task<Seed> SeedAsync(TempMigrationDatabase temp)
    {
        var userId = Guid.NewGuid();
        var calendarId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        var bindingId = Guid.NewGuid();
        temp.Db.Add(new UserEntity
        {
            Id = userId,
            Username = $"r03-{userId:N}",
            Email = $"r03-{userId:N}@example.test",
            PasswordHash = "test-only",
            Role = "user",
            IsActive = true
        });
        temp.Db.Add(new CalendarEntity
        {
            Id = calendarId,
            UserId = userId,
            Name = "Outlook Calendar",
            Source = "outlook",
            IsDefault = true
        });
        temp.Db.Add(new OutlookConnectionEntity
        {
            Id = connectionId,
            UserId = userId,
            Status = "connected",
            TokenHealth = "healthy"
        });
        temp.Db.Add(new OutlookCalendarBindingEntity
        {
            Id = bindingId,
            ConnectionId = connectionId,
            PimCalendarId = calendarId,
            GraphCalendarId = "graph-cal-1",
            Name = "Outlook Calendar",
            CanEdit = true,
            IsSelected = true,
            RemoteState = "active"
        });
        await temp.Db.SaveChangesAsync();
        return new Seed(userId, calendarId, bindingId);
    }

    private static async Task<(Guid MasterId, string RecurrenceId)> SeedSeriesMasterAsync(
        TempMigrationDatabase temp, Seed seed)
    {
        var masterId = Guid.NewGuid();
        var seriesStart = new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);
        var recurrenceId = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero)
            .ToUniversalTime()
            .ToString("O");
        temp.Db.Add(new EventEntity
        {
            Id = masterId,
            CalendarId = seed.CalendarId,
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
            OutlookCalendarBindingId = seed.BindingId,
            OutlookConnectionId = await temp.Db.Set<OutlookCalendarBindingEntity>()
                .Where(b => b.Id == seed.BindingId)
                .Select(b => b.ConnectionId)
                .SingleAsync(),
            OutlookEventType = "seriesMaster",
            OutlookEtag = "W/\"master-etag\""
        });
        await temp.Db.SaveChangesAsync();
        return (masterId, recurrenceId);
    }

    private static async Task<Guid> SeedSimpleEventAsync(
        TempMigrationDatabase temp, Seed seed, string title, string graphEventId)
    {
        var connectionId = await temp.Db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.Id == seed.BindingId)
            .Select(b => b.ConnectionId)
            .SingleAsync();
        var eventId = Guid.NewGuid();
        temp.Db.Add(new EventEntity
        {
            Id = eventId,
            CalendarId = seed.CalendarId,
            Uid = $"{graphEventId}@outlook",
            Title = title,
            DtStart = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero),
            Source = "outlook",
            Status = "CONFIRMED",
            OutlookEventId = graphEventId,
            OutlookCalendarBindingId = seed.BindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "singleInstance",
            OutlookEtag = "W/\"etag\""
        });
        await temp.Db.SaveChangesAsync();
        return eventId;
    }

    private static Guid SyntheticOccurrenceId(Guid masterId, string recurrenceId)
        => RecurrenceService.DeriveOccurrenceId(
            masterId,
            DateTimeOffset.Parse(
                recurrenceId,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind));

    private static async Task<Guid> SeedLegacyOccurrenceAsync(
        TempMigrationDatabase temp, Seed seed, Guid masterId, string recurrenceId)
    {
        var connectionId = await temp.Db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.Id == seed.BindingId)
            .Select(b => b.ConnectionId)
            .SingleAsync();
        var occurrenceId = Guid.NewGuid();
        temp.Db.Add(new EventEntity
        {
            Id = occurrenceId,
            CalendarId = seed.CalendarId,
            Uid = "ical-series",
            Title = "Legacy occurrence",
            DtStart = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero),
            Source = "outlook",
            Status = "CONFIRMED",
            IsException = false,
            IsSeriesMaster = false,
            SeriesMasterId = masterId,
            RecurrenceId = recurrenceId,
            OutlookEventId = "graph-occ-real-1",
            OutlookCalendarBindingId = seed.BindingId,
            OutlookConnectionId = connectionId,
            OutlookEventType = "occurrence",
            OutlookSeriesMasterId = "graph-series-1"
        });
        await temp.Db.SaveChangesAsync();
        return occurrenceId;
    }

    private static async Task<HashSet<string>> ReadIndexNamesAsync(TempMigrationDatabase temp)
    {
        await using var command = temp.Db.Database.GetDbConnection().CreateCommand();
        command.CommandText =
            "SELECT indexname FROM pg_indexes WHERE tablename = 'outlook_writeback_operations'";
        if (command.Connection!.State != System.Data.ConnectionState.Open)
            await command.Connection.OpenAsync();
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));
        return names;
    }

    private static StringContent Json(string body)
        => new(body, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").Clone();
    }

    private sealed record Seed(Guid UserId, Guid CalendarId, Guid BindingId);

    private sealed class E2ETokenProvider : IOutlookAccessTokenProvider
    {
        public Task<string> AcquireAccessTokenAsync(
            Guid connectionId, bool forceRefresh, CancellationToken ct)
            => Task.FromResult("e2e-access-token");
    }

    private static void AssertCreateGraphRequest(
        GraphRequest request,
        string expectedPhase,
        string expectedTitle,
        Guid clientOperationId)
    {
        Assert.Equal(expectedPhase, request.Phase);
        Assert.Equal("POST", request.Method);
        Assert.Equal(
            "https://graph.microsoft.com/v1.0/me/calendars/graph-cal-1/events",
            request.Uri);
        Assert.True(
            string.Equals(
                request.Authorization,
                "Bearer e2e-access-token",
                StringComparison.Ordinal),
            "Graph request Authorization did not match the synthetic token.");
        Assert.True(string.IsNullOrEmpty(request.IfMatch));
        Assert.False(string.IsNullOrWhiteSpace(request.Body));

        using var body = JsonDocument.Parse(request.Body!);
        var root = body.RootElement;
        Assert.Equal(expectedTitle, root.GetProperty("subject").GetString());
        Assert.Equal(clientOperationId.ToString("D"),
            root.GetProperty("transactionId").GetString());
        Assert.Equal("UTC",
            root.GetProperty("start").GetProperty("timeZone").GetString());
        Assert.Equal("UTC",
            root.GetProperty("end").GetProperty("timeZone").GetString());
        AssertGraphDateTime(
            root.GetProperty("start").GetProperty("dateTime").GetString(),
            new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));
        AssertGraphDateTime(
            root.GetProperty("end").GetProperty("dateTime").GetString(),
            new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero));
    }

    private static void AssertGraphDateTime(
        string? value, DateTimeOffset expected)
    {
        Assert.False(string.IsNullOrWhiteSpace(value));
        Assert.Equal(
            expected,
            DateTimeOffset.Parse(
                value!,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal
                | DateTimeStyles.AdjustToUniversal));
    }

    private sealed record GraphRequest(
        string Method,
        string Uri,
        string? IfMatch,
        string? Authorization,
        string? Body,
        string? Phase)
    {
        public override string ToString()
            => $"GraphRequest {{ Method = {Method}, Uri = {Uri}, IfMatch = {IfMatch}, HasAuthorization = {Authorization is not null}, HasBody = {Body is not null}, Phase = {Phase} }}";
    }

    private sealed class GraphQueueHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _queue = new();
        private readonly List<GraphRequest> _requests = [];

        public bool EnforceIfMatch { get; set; }
        public string? CurrentEtag { get; set; }
        public string? ObservationPhase { get; set; }
        public Func<GraphRequest, Task>? AfterResponse { get; set; }

        public IReadOnlyList<GraphRequest> Requests
        {
            get
            {
                lock (_requests)
                    return _requests.ToList();
            }
        }

        public IReadOnlyList<GraphRequest> CoreRequests =>
            Requests.Where(r => !r.Uri.Contains("/attachments", StringComparison.Ordinal)).ToList();

        public void Enqueue(
            HttpStatusCode status, string? body = null, string? retryAfter = null)
        {
            lock (_queue)
            {
                _queue.Enqueue(request =>
                {
                    var response = new HttpResponseMessage(status);
                    if (body is not null)
                        response.Content = new StringContent(body, Encoding.UTF8, "application/json");
                    if (retryAfter is not null)
                        response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
                    return response;
                });
            }
        }

        public void EnqueueException(Exception exception)
        {
            lock (_queue)
                _queue.Enqueue(_ => throw exception);
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var snapshot = new GraphRequest(
                request.Method.Method,
                request.RequestUri!.ToString(),
                request.Headers.IfMatch.ToString(),
                request.Headers.Authorization?.ToString(),
                body,
                ObservationPhase);
            lock (_requests)
                _requests.Add(snapshot);

            if (EnforceIfMatch
                && CurrentEtag is not null
                && request.Method != HttpMethod.Get
                && !string.Equals(
                    request.Headers.IfMatch.ToString(),
                    CurrentEtag,
                    StringComparison.Ordinal))
            {
                var precondition = new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                if (AfterResponse is not null)
                    await AfterResponse(snapshot);
                return precondition;
            }

            Func<HttpRequestMessage, HttpResponseMessage>? script;
            lock (_queue)
                script = _queue.Count > 0 ? _queue.Dequeue() : null;
            if (script is null)
            {
                if (request.RequestUri!.AbsolutePath.Contains("/attachments", StringComparison.Ordinal))
                {
                    var attachments = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"value":[]}""", Encoding.UTF8, "application/json")
                    };
                    if (AfterResponse is not null)
                        await AfterResponse(snapshot);
                    return attachments;
                }
                throw new InvalidOperationException(
                    $"No fake Graph response queued for {request.Method} {request.RequestUri}");
            }
            try
            {
                var response = script(request);
                if (AfterResponse is not null)
                    await AfterResponse(snapshot);
                return response;
            }
            catch
            {
                throw;
            }
        }
    }
}
