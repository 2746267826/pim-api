using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pim.Core.Audit;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Operations;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Secrets;
using Pim.Module.Calendar;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Xunit;

namespace Pim.UnitTests.Calendar;

public sealed class OutlookCalendarApiContractTests : IAsyncLifetime
{
    private static readonly Guid UserId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string ClientIdStr = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private static readonly Guid ClientId = Guid.Parse(ClientIdStr);

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private PimDbContext _db = null!;
    private string _dbName = null!;

    public async Task InitializeAsync()
    {
        _dbName = "contract-" + Guid.NewGuid();
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();

        builder.Services.AddAuthentication().AddCookie("TestScheme", o => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        builder.Services.AddScoped<ICurrentUserService>(_ => new FakeCurrentUser(UserId));

        builder.Services.AddDbContext<PimDbContext>(opts =>
            opts.UseInMemoryDatabase(_dbName));

        // Register stub TimeProvider BEFORE module so TryAddSingleton keeps it
        builder.Services.AddSingleton<TimeProvider>(new StubContractTimeProvider());

        var graphHandler = new ContractGraphHandler();
        builder.Services.AddSingleton(graphHandler);

        var module = new CalendarModule();
        module.RegisterServices(builder.Services, builder.Configuration);

        // Override fakes AFTER module (last registration wins)
        builder.Services.AddScoped<IOutlookAccessTokenProvider>(_ => new FakeContractTokenProvider());
        builder.Services.AddScoped<IMsalPublicClientAdapter>(_ => new StubMsalClient());
        builder.Services.AddHttpClient("outlook").ConfigurePrimaryHttpMessageHandler(() => graphHandler);
        builder.Services.AddScoped<GraphCalendarClient>();
        builder.Services.AddScoped<OutlookCalendarSyncService>();
        builder.Services.AddScoped<OutlookEventWriteService>();
        builder.Services.AddScoped<OutlookCalendarSyncJob>();

        builder.Services.AddSingleton<ISecretProtector, FakeSecretProtector>();
        builder.Services.AddScoped<OutlookTokenCacheStore>();
        builder.Services.AddSingleton<OutlookAuthorizationSessionRunner>();
        builder.Services.AddScoped<CalendarAuditWriter>();
        builder.Services.AddScoped<IAuditLogService>(_ => new FakeAuditLogService());

        builder.Services.AddLogging(l => l.ClearProviders());

        var app = builder.Build();

        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (DomainException ex)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(ApiResponse<string>.Error(ex.ErrorCode, ex.Message));
            }
            catch (GraphRequestException ex)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(ApiResponse<string>.Error(02099, ex.Message));
            }
        });

        app.Use(async (ctx, next) =>
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, UserId.ToString())
            };
            if (ctx.Request.Headers.TryGetValue("X-Test-Mcp-Tool", out var mcpTool))
                claims.Add(new Claim("mcp_tool", mcpTool.ToString()));
            if (ctx.Request.Headers.TryGetValue("X-Test-Mcp-Client-Id", out var mcpClientId))
                claims.Add(new Claim("mcp_client_id", mcpClientId.ToString()));
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestScheme"));
            await next();
        });

        app.UseAuthentication();
        app.UseAuthorization();

        module.MapEndpoints(app);

        await app.StartAsync();
        _app = app;
        _client = app.GetTestClient();
        _db = new PimDbContext(new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(_dbName).Options);
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _client.Dispose();
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task EventPatch_RequiresUpdateEventScopedClaimsAndOperationId()
    {
        var eventId = Guid.NewGuid();
        var body = new StringContent(
            "{\"title\":\"Patch\"}", System.Text.Encoding.UTF8, "application/json");

        var noClaims = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={Guid.NewGuid():D}", body);
        Assert.Equal(HttpStatusCode.Forbidden, noClaims.StatusCode);

        SetTestMcpClaims("create_event", ClientIdStr);
        var wrongTool = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={Guid.NewGuid():D}",
            new StringContent("{\"title\":\"Patch\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, wrongTool.StatusCode);

        SetTestMcpClaims("update_event", "not-a-guid");
        var invalidClient = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={Guid.NewGuid():D}",
            new StringContent("{\"title\":\"Patch\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, invalidClient.StatusCode);

        SetTestMcpClaims("update_event", ClientIdStr);
        var missingOperation = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}",
            new StringContent("{\"title\":\"Patch\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, missingOperation.StatusCode);
    }

    [Fact]
    public async Task EventPatch_LocalSparseIdentityCanonicalizesAndReplaysBeforeSnapshotRead()
    {
        SetTestMcpClaims("update_event", ClientIdStr);
        var calendarId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        _db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = calendarId,
            UserId = UserId,
            Name = "Local calendar",
            Kind = "calendar"
        });
        _db.Set<EventEntity>().Add(new EventEntity
        {
            Id = eventId,
            CalendarId = calendarId,
            Uid = "local-patch-event",
            Title = "Before",
            Description = "clear me",
            DtStart = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero),
            Source = "manual",
            Status = "CONFIRMED"
        });
        await _db.SaveChangesAsync();

        var operationId = Guid.NewGuid();
        var snapshotUpdatedAt = await _db.Set<EventEntity>()
            .Where(item => item.Id == eventId)
            .Select(item => item.UpdatedAt)
            .SingleAsync();
        var concurrencyQuery = $"expectedEtag=caller-etag&expectedUpdatedAt={Uri.EscapeDataString(snapshotUpdatedAt.ToString("O"))}";
        var first = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}&{concurrencyQuery}",
            new StringContent(
                "{\"title\":\"Sparse title\",\"description\":null}",
                System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var firstData = firstJson.RootElement.GetProperty("data");
        Assert.Equal("Sparse title", firstData.GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, firstData.GetProperty("description").ValueKind);
        Assert.False(firstData.GetProperty("replayed").GetBoolean());

        _db.ChangeTracker.Clear();
        var operation = await _db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(item => item.UserId == UserId && item.ClientOperationId == operationId);
        Assert.Equal("completed", operation.State);
        Assert.Equal("update", operation.Operation);
        var requestHash = operation.RequestHash;
        var changedEvent = await _db.Set<EventEntity>().SingleAsync(item => item.Id == eventId);
        changedEvent.Title = "External change after patch";
        changedEvent.UpdatedAt = changedEvent.UpdatedAt.AddSeconds(1);
        await _db.SaveChangesAsync();

        SetTestMcpClaims("update_event", "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        var replay = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}&{concurrencyQuery}",
            new StringContent(
                "{\"description\":null,\"title\":\"Sparse title\"}",
                System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        using var replayJson = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
        var replayData = replayJson.RootElement.GetProperty("data");
        Assert.Equal("Sparse title", replayData.GetProperty("title").GetString());
        Assert.True(replayData.GetProperty("replayed").GetBoolean());
        Assert.Equal(requestHash, operation.RequestHash);

        _db.ChangeTracker.Clear();
        var storedEvent = await _db.Set<EventEntity>().SingleAsync(item => item.Id == eventId);
        Assert.Equal("External change after patch", storedEvent.Title);
        var differentRequest = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}&{concurrencyQuery}",
            new StringContent(
                "{\"title\":\"Different sparse request\"}",
                System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Conflict, differentRequest.StatusCode);
        using var conflictJson = JsonDocument.Parse(await differentRequest.Content.ReadAsStringAsync());
        Assert.Equal(
            "IDEMPOTENCY_CONFLICT",
            conflictJson.RootElement.GetProperty("data").GetProperty("errorCode").GetString());

        var changedEtag = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}&expectedEtag=another-etag&expectedUpdatedAt={Uri.EscapeDataString(snapshotUpdatedAt.ToString("O"))}",
            new StringContent(
                "{\"description\":null,\"title\":\"Sparse title\"}",
                System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Conflict, changedEtag.StatusCode);

        var changedUpdatedAt = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}&expectedEtag=caller-etag&expectedUpdatedAt={Uri.EscapeDataString(snapshotUpdatedAt.AddSeconds(1).ToString("O"))}",
            new StringContent(
                "{\"description\":null,\"title\":\"Sparse title\"}",
                System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Conflict, changedUpdatedAt.StatusCode);
    }

    [Fact]
    public async Task EventPatch_StoredOccurrenceExceptionMatchesMasterOnlyForItsRecurrence()
    {
        SetTestMcpClaims("update_event", ClientIdStr);
        var calendarId = Guid.NewGuid();
        var masterId = Guid.NewGuid();
        var exceptionId = Guid.NewGuid();
        const string recurrenceId = "2026-09-08T09:00:00.0000000+00:00";
        var start = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero);
        _db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = calendarId,
            UserId = UserId,
            Name = "Local calendar",
            Kind = "calendar"
        });
        _db.Set<EventEntity>().AddRange(
            new EventEntity
            {
                Id = masterId,
                CalendarId = calendarId,
                Uid = "local-series",
                Title = "Weekly",
                DtStart = start,
                DtEnd = start.AddHours(1),
                RRule = "FREQ=WEEKLY;COUNT=4",
                IsSeriesMaster = true
            },
            new EventEntity
            {
                Id = exceptionId,
                CalendarId = calendarId,
                Uid = "local-series",
                Title = "Occurrence before",
                DtStart = new DateTimeOffset(2026, 9, 8, 11, 0, 0, TimeSpan.Zero),
                DtEnd = new DateTimeOffset(2026, 9, 8, 12, 0, 0, TimeSpan.Zero),
                IsException = true,
                SeriesMasterId = masterId,
                RecurrenceId = recurrenceId
            });
        await _db.SaveChangesAsync();

        var operationId = Guid.NewGuid();
        var updated = await _client.PatchAsync(
            $"/api/v1/calendar/events/{exceptionId:D}?scope=this&originalEventId={masterId:D}&recurrenceId={Uri.EscapeDataString(recurrenceId)}&clientOperationId={operationId:D}",
            new StringContent("{\"title\":\"Occurrence after\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        using var updatedJson = JsonDocument.Parse(await updated.Content.ReadAsStringAsync());
        Assert.Equal("Occurrence after", updatedJson.RootElement.GetProperty("data").GetProperty("title").GetString());

        var seriesOperationId = Guid.NewGuid();
        var seriesUpdated = await _client.PatchAsync(
            $"/api/v1/calendar/events/{exceptionId:D}?scope=series&clientOperationId={seriesOperationId:D}",
            new StringContent("{\"title\":\"Series after\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, seriesUpdated.StatusCode);
        _db.ChangeTracker.Clear();
        var updatedMaster = await _db.Set<EventEntity>().SingleAsync(item => item.Id == masterId);
        Assert.Equal("Series after", updatedMaster.Title);
        Assert.True(updatedMaster.IsSeriesMaster);
        Assert.Equal("FREQ=WEEKLY;COUNT=4", updatedMaster.RRule);
        Assert.Equal(start, updatedMaster.DtStart);
        Assert.Equal(start.AddHours(1), updatedMaster.DtEnd);

        var mismatch = await _client.PatchAsync(
            $"/api/v1/calendar/events/{exceptionId:D}?scope=this&originalEventId={masterId:D}&recurrenceId=2026-09-15T09%3A00%3A00Z&clientOperationId={Guid.NewGuid():D}",
            new StringContent("{\"title\":\"Must not apply\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        _db.ChangeTracker.Clear();
        Assert.Equal("Occurrence after", (await _db.Set<EventEntity>().SingleAsync(item => item.Id == exceptionId)).Title);
    }

    [Fact]
    public async Task EventPatch_OutlookSameCalendarIdWithPimOnlyPatchPersistsAndCrossCalendarMoveIsRejected()
    {
        SetTestMcpClaims("update_event", ClientIdStr);
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "calendar-id-patch");
        var otherCalendarId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        _db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = otherCalendarId,
            UserId = UserId,
            Name = "Other calendar",
            Kind = "calendar"
        });
        _db.Set<EventEntity>().Add(new EventEntity
        {
            Id = eventId,
            CalendarId = calendarId,
            OutlookCalendarBindingId = bindingId,
            OutlookEventId = "graph-event-calendar-id-patch",
            Uid = "outlook-calendar-id-patch",
            Title = "Outlook event",
            DtStart = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero),
            IsMuted = true,
            Source = "outlook",
            Status = "CONFIRMED"
        });
        await _db.SaveChangesAsync();

        var graphHandler = _app.Services.GetRequiredService<ContractGraphHandler>();
        var requestsBefore = graphHandler.Requests.Count;
        var isMutedOnlyOperationId = Guid.NewGuid();
        var isMutedOnly = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={isMutedOnlyOperationId:D}",
            new StringContent(
                """{"isMuted":false}""",
                System.Text.Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.OK, isMutedOnly.StatusCode);
        using var isMutedOnlyJson = JsonDocument.Parse(await isMutedOnly.Content.ReadAsStringAsync());
        Assert.Equal(
            calendarId.ToString(),
            isMutedOnlyJson.RootElement.GetProperty("data").GetProperty("calendarId").GetString());
        Assert.False(isMutedOnlyJson.RootElement.GetProperty("data").GetProperty("isMuted").GetBoolean());
        Assert.Equal(requestsBefore, graphHandler.Requests.Count);
        _db.ChangeTracker.Clear();
        Assert.False((await _db.Set<EventEntity>().SingleAsync(item => item.Id == eventId)).IsMuted);
        Assert.Equal("completed", (await _db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(item => item.ClientOperationId == isMutedOnlyOperationId)).State);

        var operationId = Guid.NewGuid();
        var sameCalendar = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={operationId:D}",
            new StringContent(
                JsonSerializer.Serialize(new { calendarId, isMuted = true }),
                System.Text.Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.OK, sameCalendar.StatusCode);
        using var sameCalendarJson = JsonDocument.Parse(await sameCalendar.Content.ReadAsStringAsync());
        Assert.Equal(
            calendarId.ToString(),
            sameCalendarJson.RootElement.GetProperty("data").GetProperty("calendarId").GetString());
        Assert.True(sameCalendarJson.RootElement.GetProperty("data").GetProperty("isMuted").GetBoolean());
        Assert.Equal(requestsBefore, graphHandler.Requests.Count);
        _db.ChangeTracker.Clear();
        Assert.True((await _db.Set<EventEntity>().SingleAsync(item => item.Id == eventId)).IsMuted);
        Assert.Equal("completed", (await _db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(item => item.ClientOperationId == operationId)).State);

        var crossCalendar = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={Guid.NewGuid():D}",
            new StringContent(
                JsonSerializer.Serialize(new { calendarId = otherCalendarId }),
                System.Text.Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, crossCalendar.StatusCode);
        Assert.Equal(requestsBefore, graphHandler.Requests.Count);
        Assert.Equal(calendarId, (await _db.Set<EventEntity>().SingleAsync(item => item.Id == eventId)).CalendarId);
    }

    [Fact]
    public async Task EventPatch_SyntheticThisTitleOnlyKeepsOccurrenceBoundsAndRejectsRecurrenceOnlyBody()
    {
        SetTestMcpClaims("update_event", ClientIdStr);
        var calendarId = Guid.NewGuid();
        var masterId = Guid.NewGuid();
        var seriesStart = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero);
        var occurrenceStart = seriesStart.AddDays(7);
        var recurrenceId = occurrenceStart.ToString("O");
        _db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = calendarId,
            UserId = UserId,
            Name = "Local calendar",
            Kind = "calendar"
        });
        _db.Set<EventEntity>().Add(new EventEntity
        {
            Id = masterId,
            CalendarId = calendarId,
            Uid = "synthetic-local-series",
            Title = "Weekly",
            DtStart = seriesStart,
            DtEnd = seriesStart.AddHours(1),
            RRule = "FREQ=WEEKLY;COUNT=4",
            IsSeriesMaster = true
        });
        await _db.SaveChangesAsync();
        var occurrenceId = RecurrenceService.DeriveOccurrenceId(masterId, occurrenceStart);

        var updated = await _client.PatchAsync(
            $"/api/v1/calendar/events/{occurrenceId:D}?scope=this&originalEventId={masterId:D}&recurrenceId={Uri.EscapeDataString(recurrenceId)}&clientOperationId={Guid.NewGuid():D}",
            new StringContent("{\"title\":\"Occurrence title\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var exception = await _db.Set<EventEntity>().SingleAsync(item => item.IsException);
        Assert.Equal(occurrenceStart, exception.DtStart);
        Assert.Equal(occurrenceStart.AddHours(1), exception.DtEnd);
        Assert.Equal(recurrenceId, exception.RecurrenceId);

        var recurrenceOnly = await _client.PatchAsync(
            $"/api/v1/calendar/events/{occurrenceId:D}?scope=this&originalEventId={masterId:D}&recurrenceId={Uri.EscapeDataString(recurrenceId)}&clientOperationId={Guid.NewGuid():D}",
            new StringContent(
                JsonSerializer.Serialize(new { recurrenceId }),
                System.Text.Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, recurrenceOnly.StatusCode);
        Assert.Single(await _db.Set<EventEntity>().Where(item => item.IsException).ToListAsync());
    }

    [Fact]
    public async Task EventPatch_MasterAddressedThisTitleOnlyKeepsOccurrenceBounds()
    {
        SetTestMcpClaims("update_event", ClientIdStr);
        var calendarId = Guid.NewGuid();
        var masterId = Guid.NewGuid();
        var seriesStart = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero);
        var occurrenceStart = seriesStart.AddDays(7);
        var recurrenceId = occurrenceStart.ToString("O");
        _db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = calendarId,
            UserId = UserId,
            Name = "Local calendar",
            Kind = "calendar"
        });
        _db.Set<EventEntity>().Add(new EventEntity
        {
            Id = masterId,
            CalendarId = calendarId,
            Uid = "master-addressed-series",
            Title = "Weekly",
            DtStart = seriesStart,
            DtEnd = seriesStart.AddHours(1),
            RRule = "FREQ=WEEKLY;COUNT=4",
            IsSeriesMaster = true
        });
        await _db.SaveChangesAsync();

        var response = await _client.PatchAsync(
            $"/api/v1/calendar/events/{masterId:D}?scope=this&originalEventId={masterId:D}&recurrenceId={Uri.EscapeDataString(recurrenceId)}&clientOperationId={Guid.NewGuid():D}",
            new StringContent("{\"title\":\"Occurrence title\"}", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var responseJson = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = responseJson.RootElement.GetProperty("data");
        Assert.Equal("Occurrence title", data.GetProperty("title").GetString());
        Assert.Equal(occurrenceStart, DateTimeOffset.Parse(data.GetProperty("dtStart").GetString()!));
        Assert.Equal(occurrenceStart.AddHours(1), DateTimeOffset.Parse(data.GetProperty("dtEnd").GetString()!));

        _db.ChangeTracker.Clear();
        var master = await _db.Set<EventEntity>().SingleAsync(item => item.Id == masterId);
        var exception = await _db.Set<EventEntity>().SingleAsync(item => item.IsException);
        Assert.Equal("Weekly", master.Title);
        Assert.Equal(seriesStart, master.DtStart);
        Assert.Equal(seriesStart.AddHours(1), master.DtEnd);
        Assert.Equal(occurrenceStart, exception.DtStart);
        Assert.Equal(occurrenceStart.AddHours(1), exception.DtEnd);
        Assert.Equal("Occurrence title", exception.Title);
        Assert.Equal(masterId, exception.SeriesMasterId);
        Assert.Equal(recurrenceId, exception.RecurrenceId);
    }

    [Fact]
    public async Task EventPatch_ExplicitNullClearsFieldsWithOutlookDefaults()
    {
        SetTestMcpClaims("update_event", ClientIdStr);
        var calendarId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        _db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = calendarId,
            UserId = UserId,
            Name = "Local calendar",
            Kind = "calendar"
        });
        var entity = new EventEntity
        {
            Id = eventId,
            CalendarId = calendarId,
            Uid = "local-null-patch",
            Title = "Before",
            DtStart = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero),
            Source = "manual",
            Status = "CONFIRMED",
            TimeZoneId = "America/New_York",
            SourceTimeZoneId = "Eastern Standard Time",
            ShowAs = "busy",
            Importance = "high",
            Sensitivity = "private",
            CategoriesJson = "[\"Focus\"]",
            AttendeesJson = "[{\"email\":\"person@example.com\",\"type\":\"required\"}]",
            IsReminderOn = true,
            ReminderMinutesBeforeStart = 15,
            IsOnlineMeeting = true
        };
        _db.Set<EventEntity>().Add(entity);
        await _db.SaveChangesAsync();

        var omittedFields = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={Guid.NewGuid():D}",
            new StringContent("{\"title\":\"Still configured\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, omittedFields.StatusCode);
        Assert.Equal("America/New_York", entity.TimeZoneId);
        Assert.Equal("busy", entity.ShowAs);
        Assert.Equal("high", entity.Importance);
        Assert.True(entity.IsReminderOn);

        _db.ChangeTracker.Clear();
        entity = await _db.Set<EventEntity>().SingleAsync(item => item.Id == eventId);

        var updated = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={Guid.NewGuid():D}",
            new StringContent(
                "{\"timeZoneId\":null,\"showAs\":null,\"importance\":null,\"sensitivity\":null,\"categories\":null,\"attendees\":null,\"isReminderOn\":null,\"isOnlineMeeting\":null}",
                System.Text.Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        _db.ChangeTracker.Clear();
        entity = await _db.Set<EventEntity>().SingleAsync(item => item.Id == eventId);
        Assert.Null(entity.TimeZoneId);
        Assert.Null(entity.SourceTimeZoneId);
        Assert.Equal("free", entity.ShowAs);
        Assert.Equal("normal", entity.Importance);
        Assert.Equal("normal", entity.Sensitivity);
        Assert.Empty(EventFieldCodec.DeserializeCategories(entity.CategoriesJson));
        Assert.Empty(EventFieldCodec.DeserializeAttendees(entity.AttendeesJson));
        Assert.False(entity.IsReminderOn);
        Assert.False(entity.IsOnlineMeeting);
    }

    [Fact]
    public async Task EventPatch_StaleExpectedUpdatedAtReturnsStructuredConflictReceipt()
    {
        SetTestMcpClaims("update_event", ClientIdStr);
        var calendarId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var currentVersion = DateTimeOffset.UtcNow;
        _db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = calendarId,
            UserId = UserId,
            Name = "Local calendar",
            Kind = "calendar"
        });
        _db.Set<EventEntity>().Add(new EventEntity
        {
            Id = eventId,
            CalendarId = calendarId,
            Uid = "local-stale-patch",
            Title = "Current title",
            DtStart = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero),
            UpdatedAt = currentVersion,
            Source = "manual",
            Status = "CONFIRMED"
        });
        await _db.SaveChangesAsync();

        var response = await _client.PatchAsync(
            $"/api/v1/calendar/events/{eventId:D}?clientOperationId={Guid.NewGuid():D}&expectedUpdatedAt={Uri.EscapeDataString(currentVersion.AddSeconds(-1).ToString("O"))}",
            new StringContent("{\"title\":\"Must not apply\"}", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var receipt = json.RootElement.GetProperty("data");
        Assert.Equal("conflict", receipt.GetProperty("status").GetString());
        Assert.Equal("CONFLICT", receipt.GetProperty("errorCode").GetString());
        Assert.True(receipt.GetProperty("noChangesApplied").GetBoolean());
        Assert.Equal("Current title", receipt.GetProperty("latestEvent").GetProperty("title").GetString());
        Assert.Equal("Current title", (await _db.Set<EventEntity>().SingleAsync(item => item.Id == eventId)).Title);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("instance")]
    public async Task EventPatch_StaleExpectedUpdatedAtOnOccurrenceReturnsOccurrenceSnapshot(string? scope)
    {
        SetTestMcpClaims("update_event", ClientIdStr);
        var calendarId = Guid.NewGuid();
        var masterId = Guid.NewGuid();
        var exceptionId = Guid.NewGuid();
        var seriesStart = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero);
        var occurrenceStart = seriesStart.AddDays(7);
        var recurrenceId = occurrenceStart.ToString("O");
        _db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = calendarId,
            UserId = UserId,
            Name = "Local calendar",
            Kind = "calendar"
        });
        _db.Set<EventEntity>().AddRange(
            new EventEntity
            {
                Id = masterId,
                CalendarId = calendarId,
                Uid = "stale-occurrence-series",
                Title = "Series title",
                DtStart = seriesStart,
                DtEnd = seriesStart.AddHours(1),
                RRule = "FREQ=WEEKLY;COUNT=4",
                IsSeriesMaster = true
            },
            new EventEntity
            {
                Id = exceptionId,
                CalendarId = calendarId,
                Uid = "stale-occurrence-series",
                Title = "Moved occurrence",
                DtStart = occurrenceStart.AddHours(2),
                DtEnd = occurrenceStart.AddHours(3),
                IsException = true,
                SeriesMasterId = masterId,
                RecurrenceId = recurrenceId
            });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var currentVersion = await _db.Set<EventEntity>()
            .Where(item => item.Id == masterId)
            .Select(item => item.UpdatedAt)
            .SingleAsync();
        var scopeQuery = scope is null ? string.Empty : $"scope={scope}&";
        var response = await _client.PatchAsync(
            $"/api/v1/calendar/events/{exceptionId:D}?{scopeQuery}originalEventId={masterId:D}&recurrenceId={Uri.EscapeDataString(recurrenceId)}&clientOperationId={Guid.NewGuid():D}&expectedUpdatedAt={Uri.EscapeDataString(currentVersion.AddSeconds(-1).ToString("O"))}",
            new StringContent("{\"title\":\"Must not apply\"}", System.Text.Encoding.UTF8, "application/json"));

        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.Conflict,
            $"Expected a conflict response, got {(int)response.StatusCode}. Body: {responseBody}");
        using var responseJson = JsonDocument.Parse(responseBody);
        var receipt = responseJson.RootElement.GetProperty("data");
        var latestEvent = receipt.GetProperty("latestEvent");
        Assert.Equal("Moved occurrence", latestEvent.GetProperty("title").GetString());
        Assert.Equal(occurrenceStart.AddHours(2), DateTimeOffset.Parse(latestEvent.GetProperty("dtStart").GetString()!));
        Assert.Equal(occurrenceStart.AddHours(3), DateTimeOffset.Parse(latestEvent.GetProperty("dtEnd").GetString()!));
        Assert.Equal(masterId, latestEvent.GetProperty("seriesMasterId").GetGuid());
        Assert.Equal(recurrenceId, latestEvent.GetProperty("recurrenceId").GetString());

        _db.ChangeTracker.Clear();
        Assert.Equal("Moved occurrence",
            (await _db.Set<EventEntity>().SingleAsync(item => item.Id == exceptionId)).Title);
    }

    [Fact]
    public async Task EventDelete_StoredOccurrenceExceptionAcceptsItsMasterAndRejectsAnotherRecurrence()
    {
        var calendarId = Guid.NewGuid();
        var masterId = Guid.NewGuid();
        var exceptionId = Guid.NewGuid();
        const string recurrenceId = "2026-09-08T09:00:00.0000000+00:00";
        var start = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero);
        _db.Set<CalendarEntity>().Add(new CalendarEntity
        {
            Id = calendarId,
            UserId = UserId,
            Name = "Local calendar",
            Kind = "calendar"
        });
        _db.Set<EventEntity>().AddRange(
            new EventEntity
            {
                Id = masterId,
                CalendarId = calendarId,
                Uid = "local-series",
                Title = "Weekly",
                DtStart = start,
                DtEnd = start.AddHours(1),
                RRule = "FREQ=WEEKLY;COUNT=4",
                IsSeriesMaster = true
            },
            new EventEntity
            {
                Id = exceptionId,
                CalendarId = calendarId,
                Uid = "local-series",
                Title = "Occurrence before",
                DtStart = new DateTimeOffset(2026, 9, 8, 11, 0, 0, TimeSpan.Zero),
                DtEnd = new DateTimeOffset(2026, 9, 8, 12, 0, 0, TimeSpan.Zero),
                IsException = true,
                SeriesMasterId = masterId,
                RecurrenceId = recurrenceId
            });
        await _db.SaveChangesAsync();

        var deleted = await _client.DeleteAsync(
            $"/api/v1/calendar/events/{exceptionId:D}?scope=this&originalEventId={masterId:D}&recurrenceId={Uri.EscapeDataString(recurrenceId)}&clientOperationId={Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        _db.ChangeTracker.Clear();
        Assert.Equal("CANCELLED", (await _db.Set<EventEntity>().SingleAsync(item => item.Id == exceptionId)).Status);

        var mismatch = await _client.DeleteAsync(
            $"/api/v1/calendar/events/{exceptionId:D}?scope=this&originalEventId={masterId:D}&recurrenceId=2026-09-15T09%3A00%3A00Z&clientOperationId={Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        _db.ChangeTracker.Clear();
        Assert.Equal("CANCELLED", (await _db.Set<EventEntity>().SingleAsync(item => item.Id == exceptionId)).Status);
    }

    private void SetTestMcpClaims(string tool, string clientId)
    {
        _client.DefaultRequestHeaders.Remove("X-Test-Mcp-Tool");
        _client.DefaultRequestHeaders.Remove("X-Test-Mcp-Client-Id");
        _client.DefaultRequestHeaders.Add("X-Test-Mcp-Tool", tool);
        _client.DefaultRequestHeaders.Add("X-Test-Mcp-Client-Id", clientId);
    }

    [Fact]
    public async Task Settings_Get_ReturnsNotConfigured_WhenNoClientId()
    {
        var resp = await _client.GetAsync("/api/v1/calendar/outlook/settings");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var api = await resp.Content.ReadFromJsonAsync<ApiResponse<OutlookSettingsResponse>>();
        Assert.NotNull(api?.Data);
        Assert.Equal("not-configured", api.Data.UiStatus);
        Assert.Null(api.Data.ClientId);
    }

    [Fact]
    public async Task Settings_Put_AcceptsOnlyClientId_ValidatesAsUuid()
    {
        var resp = await _client.PutAsJsonAsync("/api/v1/calendar/outlook/settings",
            new UpdateOutlookClientIdRequest(ClientId));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var getResp = await _client.GetAsync("/api/v1/calendar/outlook/settings");
        var api = await getResp.Content.ReadFromJsonAsync<ApiResponse<OutlookSettingsResponse>>();
        Assert.NotNull(api?.Data);
        Assert.Equal(ClientIdStr, api.Data.ClientId);
        Assert.Equal("common", api.Data.TenantId);
        Assert.Contains("Calendars.ReadWrite", api.Data.Scopes);
        Assert.Equal("not-connected", api.Data.Status);
    }

    [Fact]
    public async Task Settings_Put_RejectsInvalidClientId()
    {
        var resp = await _client.PutAsJsonAsync("/api/v1/calendar/outlook/settings",
            new { ClientId = "not-a-uuid" });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Theory]
    [InlineData(false, null, "not-configured")]
    [InlineData(true, "not-connected", "failed")]
    [InlineData(true, "waiting-for-user", "waiting-auth")]
    [InlineData(true, "connected", "connected")]
    [InlineData(true, "reauth-required", "reauth-required")]
    [InlineData(true, "failed", "failed")]
    public async Task Settings_DerivesUiStatus(bool hasClientId, string? state, string expected)
    {
        if (hasClientId)
        {
            await _client.PutAsJsonAsync("/api/v1/calendar/outlook/settings",
                new UpdateOutlookClientIdRequest(ClientId));
            if (state is not null)
            {
                var connection = await _db.Set<OutlookConnectionEntity>().FirstAsync(c => c.UserId == UserId);
                connection.Status = state;
                await _db.SaveChangesAsync();
            }
        }

        var resp = await _client.GetAsync("/api/v1/calendar/outlook/settings");
        var api = await resp.Content.ReadFromJsonAsync<ApiResponse<OutlookSettingsResponse>>();
        Assert.Equal(expected, api!.Data!.UiStatus);

        if (hasClientId)
        {
            _db.ChangeTracker.Clear();
            var connection = await _db.Set<OutlookConnectionEntity>().AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == UserId);
            Assert.NotNull(connection);
            Assert.Equal(state, connection.Status);
        }
    }

    [Fact]
    public async Task DeviceCode_StartAndPoll_CreatesSessionAndReturnsStatus()
    {
        await _client.PutAsJsonAsync("/api/v1/calendar/outlook/settings",
            new UpdateOutlookClientIdRequest(ClientId));

        var resp = await _client.PostAsync("/api/v1/calendar/outlook/device-code", null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var api = await resp.Content.ReadFromJsonAsync<ApiResponse<OutlookAuthorizationSessionResponse>>();
        Assert.NotNull(api?.Data);
        Assert.NotEqual(Guid.Empty, api.Data.Id);
        Assert.Equal("waiting-for-user", api.Data.Status);
        Assert.NotNull(api.Data.VerificationUri);
        Assert.NotNull(api.Data.UserCode);
        Assert.NotNull(api.Data.ExpiresAt);

        var pollResp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/device-code/poll",
            new OutlookAuthorizationSessionRequest(api.Data.Id));
        Assert.Equal(HttpStatusCode.OK, pollResp.StatusCode);

        using var otherClient = CreateClientForUser(OtherUserId);
        var otherPollResp = await otherClient.PostAsJsonAsync("/api/v1/calendar/outlook/device-code/poll",
            new OutlookAuthorizationSessionRequest(api.Data.Id));
        Assert.Equal(HttpStatusCode.NotFound, otherPollResp.StatusCode);
    }

    [Fact]
    public async Task DeviceCode_Cancel_CancelsSession()
    {
        await _client.PutAsJsonAsync("/api/v1/calendar/outlook/settings",
            new UpdateOutlookClientIdRequest(ClientId));
        var startResp = await _client.PostAsync("/api/v1/calendar/outlook/device-code", null);
        var startApi = await startResp.Content.ReadFromJsonAsync<ApiResponse<OutlookAuthorizationSessionResponse>>();
        var sessionId = startApi!.Data!.Id;

        var cancelResp = await _client.PostAsync(
            $"/api/v1/calendar/outlook/device-code/{sessionId}/cancel", null);
        Assert.True(cancelResp.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound);

        using var otherClient = CreateClientForUser(OtherUserId);
        var otherCancel = await otherClient.PostAsync(
            $"/api/v1/calendar/outlook/device-code/{sessionId}/cancel", null);
        Assert.Equal(HttpStatusCode.NotFound, otherCancel.StatusCode);
    }

    [Fact]
    public async Task Discover_RequiresConnection()
    {
        var resp = await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Discover_ReturnsBindings_WhenConnected()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();

        var resp = await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var api = await resp.Content.ReadFromJsonAsync<ApiResponse<List<OutlookCalendarBindingResponse>>>();
        Assert.NotNull(api?.Data);
        Assert.NotEmpty(api.Data);
    }

    [Fact]
    public async Task Selection_UpdatesBindings()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();

        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);
        var bindings = await _db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.ConnectionId == _db.Set<OutlookConnectionEntity>()
                .Where(c => c.UserId == UserId).Select(c => c.Id).First())
            .ToListAsync();
        Assert.NotEmpty(bindings);

        var selResp = await _client.PutAsJsonAsync("/api/v1/calendar/outlook/calendars/selection",
            new { SelectedBindingIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.OK, selResp.StatusCode);

        var api = await selResp.Content.ReadFromJsonAsync<ApiResponse<List<OutlookCalendarBindingResponse>>>();
        Assert.NotNull(api?.Data);
        Assert.All(api.Data, b => Assert.False(b.IsSelected));

        _db.ChangeTracker.Clear();
        foreach (var b in bindings)
        {
            var refreshed = await _db.Set<OutlookCalendarBindingEntity>().AsNoTracking().FirstAsync(x => x.Id == b.Id);
            Assert.False(refreshed.IsSelected);
        }
    }

    [Fact]
    public async Task Sync_NormalMode_ReturnsBatch()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var syncResp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/sync",
            new OutlookSyncRequest(Mode: "normal"));
        Assert.Equal(HttpStatusCode.OK, syncResp.StatusCode);
        var api = await syncResp.Content.ReadFromJsonAsync<ApiResponse<OutlookSyncBatchResponse>>();
        Assert.NotNull(api?.Data);
        Assert.NotNull(api.Data.Status);
    }

    [Fact]
    public async Task Sync_InvalidMode_ReturnsError()
    {
        await SeedConnectedAsync();
        var syncResp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/sync",
            new OutlookSyncRequest(Mode: "invalid-mode"));
        Assert.Equal(HttpStatusCode.BadRequest, syncResp.StatusCode);
    }

    /// <summary>
    /// The sync page refreshes the binding list after a sync without triggering discovery, so the
    /// 缺失 tag is visible without a manual 发现日历. This endpoint must be a read-only GET that
    /// does not call Graph and must not leak another user's bindings.
    /// </summary>
    [Fact]
    public async Task GetCalendars_ReturnsStoredBindingsWithoutCallingGraph()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        var requestsBefore = handler.Requests.Count;

        var resp = await _client.GetAsync("/api/v1/calendar/outlook/calendars");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var api = await resp.Content.ReadFromJsonAsync<ApiResponse<OutlookCalendarBindingResponse[]>>();
        var binding = Assert.Single(api!.Data!);
        Assert.Equal("cal-1", binding.GraphCalendarId);
        Assert.Equal("active", binding.RemoteState);

        // Read-only: no Graph traffic.
        Assert.Equal(requestsBefore, handler.Requests.Count);

        // The stored state is what the page renders; flip it and re-read.
        var stored = await _db.Set<OutlookCalendarBindingEntity>().FirstAsync(b => b.GraphCalendarId == "cal-1");
        stored.RemoteState = "remote-missing";
        await _db.SaveChangesAsync();

        var after = await _client.GetAsync("/api/v1/calendar/outlook/calendars");
        var afterApi = await after.Content.ReadFromJsonAsync<ApiResponse<OutlookCalendarBindingResponse[]>>();
        Assert.Equal("remote-missing", Assert.Single(afterApi!.Data!).RemoteState);
    }

    /// <summary>
    /// End-to-end (#309): a calendar deleted on the Outlook side must, once confirmed missing, be
    /// mirror-deleted over the public API — the calendar and all of its events move to the recycle
    /// bin, the 「日历选择」entry disappears (no lingering 缺失 item), and the sync history records
    /// what happened. Restoring it from the recycle bin yields a plain local calendar (requirement 6).
    /// </summary>
    [Fact]
    public async Task Sync_RemoteDeletedCalendar_IsMirrorDeletedIntoRecycleBinOverHttp()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var binding = await _db.Set<OutlookCalendarBindingEntity>()
            .FirstAsync(b => b.GraphCalendarId == "cal-1");
        var pimCalendarId = binding.PimCalendarId;
        var graphCalendarId = binding.GraphCalendarId;

        var localEvent = new EventEntity
        {
            CalendarId = binding.PimCalendarId,
            Title = "幽灵日程",
            Source = "outlook",
            DtStart = DateTimeOffset.UtcNow.AddDays(1),
            DtEnd = DateTimeOffset.UtcNow.AddDays(1).AddHours(1),
            OutlookCalendarBindingId = binding.Id
        };
        _db.Set<EventEntity>().Add(localEvent);
        await _db.SaveChangesAsync();

        // Calendar is gone on the Graph side: the event page 404s and the confirmation GET agrees.
        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        QueueNotFound(handler);
        QueueNotFound(handler);

        var syncResp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/sync",
            new OutlookSyncRequest(Mode: "normal"));
        Assert.Equal(HttpStatusCode.OK, syncResp.StatusCode);
        var api = await syncResp.Content.ReadFromJsonAsync<ApiResponse<OutlookSyncBatchResponse>>();
        // The user's desired end state (calendar gone from PIM) was reached, so this is not a failure.
        Assert.Equal("completed", api!.Data!.Status);
        Assert.Equal(0, api.Data.FailureCount);

        // 留痕：同步历史记录了跟随删除。
        Assert.Contains(api.Data.Steps, s => s.Status == "mirror-deleted");

        // 条目从「日历选择」列表消失：绑定行已删除，列表里不再有任何「缺失」条目。
        var remaining = await _db.Set<OutlookCalendarBindingEntity>().AsNoTracking()
            .Where(b => b.ConnectionId == binding.ConnectionId)
            .ToListAsync();
        Assert.DoesNotContain(remaining, b => b.GraphCalendarId == graphCalendarId);
        Assert.DoesNotContain(remaining, b => b.RemoteState == "remote-missing");

        var listResp = await _client.GetAsync("/api/v1/calendar/outlook/calendars");
        var listApi = await listResp.Content.ReadFromJsonAsync<ApiResponse<OutlookCalendarBindingResponse[]>>();
        Assert.DoesNotContain(listApi!.Data!, b => b.GraphCalendarId == graphCalendarId);

        // 日历与其下日程一并进入回收站（软删，可恢复）。
        var deletedCalendar = await _db.Set<CalendarEntity>().IgnoreQueryFilters().AsNoTracking()
            .FirstAsync(c => c.Id == pimCalendarId);
        Assert.NotNull(deletedCalendar.DeletedAt);
        Assert.Equal("outlook-remote-missing", deletedCalendar.DeletedByOperationKind);

        var deletedEvent = await _db.Set<EventEntity>().IgnoreQueryFilters().AsNoTracking()
            .FirstAsync(e => e.Id == localEvent.Id);
        Assert.NotNull(deletedEvent.DeletedAt);
        Assert.Equal(deletedCalendar.DeletedByOperationId, deletedEvent.DeletedByOperationId);

        // 未删除的查询（默认过滤器）看不到它了。
        Assert.False(await _db.Set<CalendarEntity>().AnyAsync(c => c.Id == pimCalendarId));

        // 需求 6：从回收站恢复后转为本地日历，与 Outlook 脱钩。
        var restoreResp = await _client.PostAsync(
            $"/api/v1/calendar/recycle-bin/calendar/{pimCalendarId}/restore", null);
        Assert.Equal(HttpStatusCode.OK, restoreResp.StatusCode);
        Assert.True(restoreResp.IsSuccessStatusCode);

        var restored = await _db.Set<CalendarEntity>().AsNoTracking().FirstAsync(c => c.Id == pimCalendarId);
        Assert.Null(restored.DeletedAt);
        Assert.Equal("manual", restored.Source);

        var restoredEvent = await _db.Set<EventEntity>().AsNoTracking().FirstAsync(e => e.Id == localEvent.Id);
        Assert.Null(restoredEvent.DeletedAt);
        // 脱钩后不再持有 Outlook 标识，重建同名日历也不会回链到这批旧数据。
        Assert.Null(restoredEvent.OutlookEventId);
        Assert.Null(restoredEvent.OutlookCalendarBindingId);
    }

    /// <summary>
    /// #309 需求 5：修复上线后，旧策略遗留的 <c>remote-missing</c> 存量也必须按新规则清除。
    /// 它们不会被常规同步选中，因此校验走「同步一次即清空」这条路径。
    /// </summary>
    [Fact]
    public async Task Sync_LegacyRemoteMissingStock_IsClearedIntoRecycleBin()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var binding = await _db.Set<OutlookCalendarBindingEntity>()
            .FirstAsync(b => b.GraphCalendarId == "cal-1");
        var pimCalendarId = binding.PimCalendarId;

        // 模拟存量：旧版本留下的 remote-missing 状态。
        binding.RemoteState = "remote-missing";
        binding.LastErrorCode = "404";
        binding.LastErrorMessage = "Graph 404";
        _db.Set<EventEntity>().Add(new EventEntity
        {
            CalendarId = pimCalendarId,
            Title = "存量日程",
            Source = "outlook",
            DtStart = DateTimeOffset.UtcNow.AddDays(1),
            DtEnd = DateTimeOffset.UtcNow.AddDays(1).AddHours(1),
            OutlookCalendarBindingId = binding.Id
        });
        await _db.SaveChangesAsync();

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        var requestsBefore = handler.Requests.Count;

        var syncResp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/sync",
            new OutlookSyncRequest(Mode: "normal"));
        Assert.Equal(HttpStatusCode.OK, syncResp.StatusCode);
        var api = await syncResp.Content.ReadFromJsonAsync<ApiResponse<OutlookSyncBatchResponse>>();
        Assert.Equal("completed", api!.Data!.Status);

        // 存量早已确认缺失，清理不需要任何 Graph 往返。
        Assert.Equal(requestsBefore, handler.Requests.Count);

        Assert.False(await _db.Set<OutlookCalendarBindingEntity>().AnyAsync(b => b.Id == binding.Id));
        var deletedCalendar = await _db.Set<CalendarEntity>().IgnoreQueryFilters().AsNoTracking()
            .FirstAsync(c => c.Id == pimCalendarId);
        Assert.NotNull(deletedCalendar.DeletedAt);
    }

    private static void QueueNotFound(ContractGraphHandler handler)
        => handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{"error":{"code":"ErrorItemNotFound"}}""",
                System.Text.Encoding.UTF8, "application/json")
        });

    private static void QueueCalendarView(ContractGraphHandler handler)
        => handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[]}""",
                System.Text.Encoding.UTF8, "application/json")
        });

    [Fact]
    public async Task Sync_CancelBatch_SetsCancelRequested()
    {
        await SeedConnectedAsync();
        var connection = await _db.Set<OutlookConnectionEntity>().FirstAsync(c => c.UserId == UserId);
        var batch = new OutlookSyncBatchEntity
        {
            UserId = UserId,
            ConnectionId = connection.Id,
            Mode = "normal",
            Status = "running",
            StartedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.Set<OutlookSyncBatchEntity>().Add(batch);
        await _db.SaveChangesAsync();

        var cancelResp = await _client.PostAsync(
            $"/api/v1/calendar/outlook/sync/{batch.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);

        _db.ChangeTracker.Clear();
        var cancelledBatch = await _db.Set<OutlookSyncBatchEntity>().AsNoTracking().FirstAsync(b => b.Id == batch.Id);
        Assert.True(cancelledBatch.CancelRequested);
    }

    [Fact]
    public async Task Writeback_Conflict_Returns409()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var binding = await _db.Set<OutlookCalendarBindingEntity>()
            .FirstAsync(b => b.ConnectionId == _db.Set<OutlookConnectionEntity>()
                .Where(c => c.UserId == UserId).Select(c => c.Id).First());

        var evt = new EventEntity
        {
            CalendarId = binding.PimCalendarId,
            Title = "Test Event",
            DtStart = DateTimeOffset.UtcNow,
            DtEnd = DateTimeOffset.UtcNow.AddHours(1),
            Uid = Guid.NewGuid().ToString(),
            Source = "outlook",
            OutlookEventId = "graph-event-1",
            OutlookCalendarBindingId = binding.Id,
            OutlookConnectionId = binding.ConnectionId
        };
        _db.Set<EventEntity>().Add(evt);
        await _db.SaveChangesAsync();

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {"id":"graph-event-1","subject":"Latest Subject",
                 "body":{"contentType":"html","content":"<p>Latest Description</p><script>window.alert('graph-xss')</script>"},
                 "internalDebugNote":"INTERNAL-DEBUG-LEAK",
                 "start":{"dateTime":"2026-07-13T12:00:00Z","timeZone":"UTC"},
                 "end":{"dateTime":"2026-07-13T13:00:00Z","timeZone":"UTC"}}
                """,
                System.Text.Encoding.UTF8, "application/json")
        });

        var writeResp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/events/writeback",
            new OutlookWriteRequest(
                Operation: "update",
                CalendarBindingId: binding.Id,
                EventId: evt.Id,
                Draft: new CreateEventRequest(
                    CalendarId: binding.PimCalendarId,
                    Title: "Updated Event",
                    Description: null,
                    Location: null,
                    DtStart: DateTimeOffset.UtcNow,
                    DtEnd: DateTimeOffset.UtcNow.AddHours(1),
                    RRule: null),
                Scope: "instance",
                ClientOperationId: Guid.NewGuid(),
                ExpectedEtag: "old-etag"));
        Assert.Equal(HttpStatusCode.Conflict, writeResp.StatusCode);
        var operation = await _db.Set<OutlookWritebackOperationEntity>().SingleAsync();
        Assert.Equal(
            operation.OutlookSyncBatchId?.ToString("D"),
            Assert.Single(writeResp.Headers.GetValues("X-Pim-Outlook-Sync-Batch-Id")));

        var body = await writeResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("graph-xss", body);
        Assert.DoesNotContain("INTERNAL-DEBUG-LEAK", body);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("data", out var data));
        Assert.Equal("conflict", GetPropertyStringIgnoreCase(data, "status"));
        Assert.True(TryGetPropertyIgnoreCase(data, "latestEvent", out var latestEvent));
        Assert.Equal(JsonValueKind.Object, latestEvent.ValueKind);

        // The writeback command shares the unified EventResponse shape: the
        // typed conflict payload must expose the same common fields as the
        // draft (CreateEventRequest) and successful write responses.
        Assert.NotEmpty(GetPropertyStringIgnoreCase(latestEvent, "title"));
        Assert.Equal("<p>Latest Description</p>", GetPropertyStringIgnoreCase(latestEvent, "description"));
        Assert.NotEqual(string.Empty, GetPropertyStringIgnoreCase(latestEvent, "dtStart"));
        Assert.NotEqual(string.Empty, GetPropertyStringIgnoreCase(latestEvent, "dtEnd"));
        Assert.Equal("outlook", GetPropertyStringIgnoreCase(latestEvent, "source"));
        Assert.NotEqual(string.Empty, GetPropertyStringIgnoreCase(latestEvent, "outlookEventId"));
        Assert.True(TryGetPropertyIgnoreCase(latestEvent, "isAllDay", out _));
        Assert.True(TryGetPropertyIgnoreCase(latestEvent, "categories", out _));
        Assert.True(TryGetPropertyIgnoreCase(latestEvent, "attendees", out _));
        Assert.True(TryGetPropertyIgnoreCase(latestEvent, "isReminderOn", out _));
        Assert.False(TryGetPropertyIgnoreCase(data, "latestOutlookJson", out _));
        Assert.False(TryGetPropertyIgnoreCase(data, "externalMetadataJson", out _));
        Assert.DoesNotContain("externalMetadataJson", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("latestOutlookJson", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EventCreate_OutlookSuccess_ReturnsBatchCorrelationHeader()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var binding = await _db.Set<OutlookCalendarBindingEntity>().SingleAsync();
        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(
                """{"@odata.etag":"etag-1","id":"graph-created-1","subject":"Created Event","start":{"dateTime":"2026-07-13T12:00:00Z","timeZone":"UTC"},"end":{"dateTime":"2026-07-13T13:00:00Z","timeZone":"UTC"}}""",
                System.Text.Encoding.UTF8, "application/json")
        });

        var operationId = Guid.NewGuid();
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/calendar/events?clientOperationId={operationId:D}",
            new CreateEventRequest(
                CalendarId: binding.PimCalendarId,
                Title: "Created Event",
                Description: null,
                Location: null,
                DtStart: new DateTimeOffset(2026, 7, 13, 12, 0, 0, TimeSpan.Zero),
                DtEnd: new DateTimeOffset(2026, 7, 13, 13, 0, 0, TimeSpan.Zero),
                RRule: null));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var operation = await _db.Set<OutlookWritebackOperationEntity>()
            .SingleAsync(item => item.ClientOperationId == operationId);
        Assert.NotNull(operation.OutlookSyncBatchId);
        Assert.Equal(
            operation.OutlookSyncBatchId?.ToString("D"),
            Assert.Single(response.Headers.GetValues("X-Pim-Outlook-Sync-Batch-Id")));
    }

    [Fact]
    public async Task Check_WhenConnected_ReturnsStatus()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        handler.NextResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"id":"u1","displayName":"Test","userPrincipalName":"test@example.com"}""",
                System.Text.Encoding.UTF8, "application/json")
        };

        var resp = await _client.PostAsync("/api/v1/calendar/outlook/check", null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Disconnect_ClearsState_ButPreservesCalendars()
    {
        await SeedConnectedAsync();
        var connection = await _db.Set<OutlookConnectionEntity>().FirstAsync(c => c.UserId == UserId);
        connection.AccessTokenEncrypted = [1, 2, 3];
        connection.MsalCacheEncrypted = [4, 5, 6];
        await _db.SaveChangesAsync();

        var resp = await _client.PostAsync("/api/v1/calendar/outlook/disconnect", null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        _db.ChangeTracker.Clear();
        var reloaded = await _db.Set<OutlookConnectionEntity>().AsNoTracking().FirstAsync(c => c.UserId == UserId);
        Assert.Equal("not-connected", reloaded.Status);
        Assert.Equal("missing", reloaded.TokenHealth);
        Assert.Empty(reloaded.AccessTokenEncrypted);
    }

    [Fact]
    public async Task LocalData_Preview_ReturnsCounts()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var resp = await _client.GetAsync("/api/v1/calendar/outlook/local-data/preview");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var api = await resp.Content.ReadFromJsonAsync<ApiResponse<OutlookLocalDataPreview>>();
        Assert.NotNull(api?.Data);
    }

    [Fact]
    public async Task LocalData_Delete_RemovesOutlookData_WithoutGraphCalls()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        var graphRequestCountBefore = handler.Requests.Count;

        var resp = await _client.DeleteAsync("/api/v1/calendar/outlook/local-data");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        Assert.Equal(graphRequestCountBefore, handler.Requests.Count);

        _db.ChangeTracker.Clear();
        var connection = await _db.Set<OutlookConnectionEntity>().AsNoTracking().FirstAsync(c => c.UserId == UserId);
        Assert.Equal("not-connected", connection.Status);
        Assert.Empty(connection.AccessTokenEncrypted);

        var bindings = await _db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.ConnectionId == connection.Id).AsNoTracking().ToListAsync();
        Assert.Empty(bindings);
    }

    [Fact]
    public async Task Disconnect_SetsCancelRequestedOnRunningNonWritebackBatches()
    {
        await SeedConnectedAsync();
        var connection = await _db.Set<OutlookConnectionEntity>().FirstAsync(c => c.UserId == UserId);
        connection.AccessTokenEncrypted = [1, 2, 3];
        connection.MsalCacheEncrypted = [4, 5, 6];
        var now = _app.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var runningBatch = new OutlookSyncBatchEntity
        {
            UserId = UserId,
            ConnectionId = connection.Id,
            Mode = "normal",
            Status = "running",
            StartedAt = now.AddMinutes(-5),
            UpdatedAt = now.AddMinutes(-5)
        };
        var writebackBatch = new OutlookSyncBatchEntity
        {
            UserId = UserId,
            ConnectionId = connection.Id,
            Mode = "writeback",
            Status = "running",
            StartedAt = now.AddMinutes(-4),
            UpdatedAt = now.AddMinutes(-4)
        };
        _db.Set<OutlookSyncBatchEntity>().AddRange(runningBatch, writebackBatch);
        await _db.SaveChangesAsync();
        var oldUpdatedAt = runningBatch.UpdatedAt;

        var resp = await _client.PostAsync("/api/v1/calendar/outlook/disconnect", null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        _db.ChangeTracker.Clear();
        var reloaded = await _db.Set<OutlookConnectionEntity>().AsNoTracking().FirstAsync(c => c.UserId == UserId);
        Assert.Equal("not-connected", reloaded.Status);
        Assert.Equal("missing", reloaded.TokenHealth);
        Assert.Empty(reloaded.AccessTokenEncrypted);

        var cancelledBatch = await _db.Set<OutlookSyncBatchEntity>().AsNoTracking()
            .FirstAsync(b => b.Id == runningBatch.Id);
        Assert.Equal("running", cancelledBatch.Status);
        Assert.True(cancelledBatch.CancelRequested);
        Assert.True(cancelledBatch.UpdatedAt > oldUpdatedAt);

        var preservedWriteback = await _db.Set<OutlookSyncBatchEntity>().AsNoTracking()
            .FirstAsync(b => b.Id == writebackBatch.Id);
        Assert.False(preservedWriteback.CancelRequested);
        Assert.Equal("running", preservedWriteback.Status);
    }

    [Fact]
    public async Task Sync_AfterDisconnect_ReturnsDomainError()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var disconnectResp = await _client.PostAsync("/api/v1/calendar/outlook/disconnect", null);
        Assert.Equal(HttpStatusCode.OK, disconnectResp.StatusCode);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        var requestCountBefore = handler.Requests.Count;

        var syncResp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/sync",
            new OutlookSyncRequest(Mode: "normal"));
        Assert.Equal(HttpStatusCode.BadRequest, syncResp.StatusCode);

        Assert.Equal(requestCountBefore, handler.Requests.Count);

        var body = await syncResp.Content.ReadFromJsonAsync<ApiResponse<string>>();
        Assert.NotNull(body);
        Assert.Equal(02005, body.Code);
        Assert.Contains("未连接", body.Message);
    }

    [Fact]
    public async Task Sync_Cancel_TerminalBatch_Returns404()
    {
        await SeedConnectedAsync();
        var connection = await _db.Set<OutlookConnectionEntity>().FirstAsync(c => c.UserId == UserId);
        var batch = new OutlookSyncBatchEntity
        {
            UserId = UserId,
            ConnectionId = connection.Id,
            Mode = "normal",
            Status = "completed",
            StartedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            FinishedAt = DateTimeOffset.UtcNow
        };
        _db.Set<OutlookSyncBatchEntity>().Add(batch);
        await _db.SaveChangesAsync();

        var cancelResp = await _client.PostAsync(
            $"/api/v1/calendar/outlook/sync/{batch.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.NotFound, cancelResp.StatusCode);
    }

    [Fact]
    public async Task Sync_Cancel_OtherUserBatch_Returns404()
    {
        await SeedConnectedAsync();
        var connection = await _db.Set<OutlookConnectionEntity>().FirstAsync(c => c.UserId == UserId);
        var batch = new OutlookSyncBatchEntity
        {
            UserId = OtherUserId,
            ConnectionId = connection.Id,
            Mode = "normal",
            Status = "running",
            StartedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.Set<OutlookSyncBatchEntity>().Add(batch);
        await _db.SaveChangesAsync();

        var cancelResp = await _client.PostAsync(
            $"/api/v1/calendar/outlook/sync/{batch.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.NotFound, cancelResp.StatusCode);
    }

    [Fact]
    public async Task Selection_RequestAndResponse_Contract()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var bindings = await _db.Set<OutlookCalendarBindingEntity>()
            .Where(b => b.ConnectionId == _db.Set<OutlookConnectionEntity>()
                .Where(c => c.UserId == UserId).Select(c => c.Id).First())
            .ToListAsync();
        var selectedIds = bindings.Select(b => b.Id).Take(1).ToList();

        var resp = await _client.PutAsJsonAsync("/api/v1/calendar/outlook/calendars/selection",
            new { SelectedBindingIds = selectedIds });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("isSelected", body);
        Assert.DoesNotContain("bindingIds", body);

        var api = await resp.Content.ReadFromJsonAsync<ApiResponse<List<OutlookCalendarBindingResponse>>>();
        Assert.NotNull(api?.Data);
        Assert.NotEmpty(api.Data);
        var selected = api.Data.Where(b => b.IsSelected).ToList();
        Assert.Single(selected);
        Assert.Equal(selectedIds[0], selected[0].Id);
    }

    // ===== C1: Sync mode endpoints via HTTP =====

    [Fact]
    public async Task Sync_FullResourcesMode_ReturnsBatch()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[]}""",
                System.Text.Encoding.UTF8, "application/json")
        });

        var syncResp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/sync",
            new OutlookSyncRequest(Mode: "full-resources"));
        Assert.Equal(HttpStatusCode.OK, syncResp.StatusCode);
        var api = await syncResp.Content.ReadFromJsonAsync<ApiResponse<OutlookSyncBatchResponse>>();
        Assert.NotNull(api?.Data);
        Assert.Equal("full-resources", api.Data.Mode);
        Assert.NotNull(api.Data.Status);
    }

    [Fact]
    public async Task Sync_RangeInstancesMode_WithValidRange_ReturnsBatch()
    {
        await SeedConnectedAsync();
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[]}""",
                System.Text.Encoding.UTF8, "application/json")
        });

        var rangeStart = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var rangeEnd = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var syncResp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/sync",
            new OutlookSyncRequest("range-instances", RangeStart: rangeStart, RangeEnd: rangeEnd));
        Assert.Equal(HttpStatusCode.OK, syncResp.StatusCode);
        var api = await syncResp.Content.ReadFromJsonAsync<ApiResponse<OutlookSyncBatchResponse>>();
        Assert.NotNull(api?.Data);
        Assert.Equal("range-instances", api.Data.Mode);
        Assert.Equal(rangeStart, api.Data.RequestedWindowStart);
        Assert.Equal(rangeEnd, api.Data.RequestedWindowEnd);
    }

    [Fact]
    public async Task Sync_RangeInstancesMode_WithoutRange_ReturnsError()
    {
        await SeedConnectedAsync();
        var resp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/sync",
            new OutlookSyncRequest(Mode: "range-instances"));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    // ===== C2: One-calendar retry through HTTP =====

    [Fact]
    public async Task Sync_RetryOfBatch_ProcessesFailedBindingAndLinksBatch()
    {
        await SeedConnectedAsync();
        var connection = await _db.Set<OutlookConnectionEntity>().FirstAsync(c => c.UserId == UserId);
        SeedGraphCalendars();
        await _client.PostAsync("/api/v1/calendar/outlook/calendars/discover", null);

        var binding = await _db.Set<OutlookCalendarBindingEntity>()
            .FirstAsync(b => b.ConnectionId == connection.Id);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        handler.Requests.Clear();

        var originalBatch = new OutlookSyncBatchEntity
        {
            UserId = UserId,
            ConnectionId = connection.Id,
            Mode = "normal",
            Status = "partial",
            StartedAt = DateTimeOffset.UtcNow.AddDays(-1),
            PerCalendarJson = System.Text.Json.JsonSerializer.Serialize(new object[]
            {
                new { bindingId = binding.Id.ToString(), status = "failed", readCount = 0, createdCount = 0, updatedCount = 0, deletedCount = 0, failureCount = 1, changes = Array.Empty<object>(), failures = Array.Empty<object>() }
            })
        };
        _db.Set<OutlookSyncBatchEntity>().Add(originalBatch);
        await _db.SaveChangesAsync();

        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[]}""",
                System.Text.Encoding.UTF8, "application/json")
        });

        var retryResp = await _client.PostAsJsonAsync("/api/v1/calendar/outlook/sync",
            new OutlookSyncRequest("normal", RetryOfBatchId: originalBatch.Id));
        Assert.Equal(HttpStatusCode.OK, retryResp.StatusCode);
        var retryApi = await retryResp.Content.ReadFromJsonAsync<ApiResponse<OutlookSyncBatchResponse>>();
        Assert.NotNull(retryApi?.Data);
        Assert.NotEqual(originalBatch.Id, retryApi.Data.Id);

        Assert.NotEmpty(handler.Requests);
        var calRequest = handler.Requests[0].RequestUri!.ToString();
        Assert.Contains(binding.GraphCalendarId, calRequest);

        Assert.NotNull(retryApi.Data.PerCalendarJson);
        Assert.Contains(binding.Id.ToString(), retryApi.Data.PerCalendarJson);
        Assert.Contains("retryOfBatchId", retryApi.Data.PerCalendarJson);
    }

    // ===== C3: Paged history =====

    [Fact]
    public async Task Sync_Batches_PagedHistory_ReturnsCorrectPage()
    {
        await SeedConnectedAsync();
        var connection = await _db.Set<OutlookConnectionEntity>().FirstAsync(c => c.UserId == UserId);
        var now = DateTimeOffset.UtcNow;

        for (int i = 0; i < 3; i++)
        {
            _db.Set<OutlookSyncBatchEntity>().Add(new OutlookSyncBatchEntity
            {
                UserId = UserId,
                ConnectionId = connection.Id,
                Mode = "normal",
                Status = "completed",
                StartedAt = now.AddHours(-i),
                FinishedAt = now.AddHours(-i).AddMinutes(5),
                UpdatedAt = now.AddHours(-i)
            });
        }

        _db.Set<OutlookSyncBatchEntity>().Add(new OutlookSyncBatchEntity
        {
            UserId = OtherUserId,
            ConnectionId = Guid.NewGuid(),
            Mode = "normal",
            Status = "completed",
            StartedAt = now.AddHours(-1),
            FinishedAt = now.AddHours(-1).AddMinutes(5),
            UpdatedAt = now.AddHours(-1)
        });
        await _db.SaveChangesAsync();

        var resp = await _client.GetAsync("/api/v1/calendar/outlook/sync/batches?page=2&pageSize=1");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("data", out var data));
        Assert.Equal(3, data.GetProperty("total").GetInt32());
        Assert.Equal(2, data.GetProperty("page").GetInt32());
        Assert.Equal(1, data.GetProperty("pageSize").GetInt32());

        var items = data.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(items);
        Assert.True(items[0].TryGetProperty("id", out _));
        Assert.True(items[0].TryGetProperty("status", out _));
    }

    // ===== C4: Check repeated 401 =====

    [Fact]
    public async Task Check_Repeated401_SetsReauthRequired()
    {
        await SeedConnectedAsync();

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var resp = await _client.PostAsync("/api/v1/calendar/outlook/check", null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        _db.ChangeTracker.Clear();
        var connection = await _db.Set<OutlookConnectionEntity>().AsNoTracking()
            .FirstAsync(c => c.UserId == UserId);
        Assert.Equal("reauth-required", connection.Status);
        Assert.Equal("interaction-required", connection.TokenHealth);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("access_token", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("device_code", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("deviceCode", body, StringComparison.OrdinalIgnoreCase);
    }

    // ===== D: ListRunnableUsersAsync query coverage =====

    [Fact]
    public async Task ListRunnableUsersAsync_IncludesConnectedSelectedActive()
    {
        var dbName = "runnable-" + Guid.NewGuid();
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        var dbOptions = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(dbName).Options;
        var now = new DateTimeOffset(2026, 7, 13, 12, 0, 0, TimeSpan.Zero);

        using var db = new PimDbContext(dbOptions);

        var connA = new OutlookConnectionEntity
        {
            UserId = Guid.NewGuid(), ClientId = ClientIdStr, Status = "connected", TokenHealth = "healthy"
        };
        db.Set<OutlookConnectionEntity>().Add(connA);
        var calA = new CalendarEntity { UserId = connA.UserId, Name = "A", Source = "outlook" };
        db.Set<CalendarEntity>().Add(calA);
        await db.SaveChangesAsync();
        db.Set<OutlookCalendarBindingEntity>().Add(new OutlookCalendarBindingEntity
        {
            ConnectionId = connA.Id, PimCalendarId = calA.Id,
            GraphCalendarId = "cal-a", Name = "A", IsSelected = true, RemoteState = "active"
        });
        await db.SaveChangesAsync();

        var svc = new OutlookCalendarSyncService(
            db, null!, new StubContractTimeProvider(), NullLogger<OutlookCalendarSyncService>.Instance);
        var users = await svc.ListRunnableUsersAsync(CancellationToken.None);

        Assert.Single(users);
        Assert.Equal(connA.UserId, users[0]);
    }

    [Fact]
    public async Task ListRunnableUsersAsync_ExcludesDisconnectedUnselectedMissing()
    {
        var dbName = "runnable-exclude-" + Guid.NewGuid();
        PimDbContext.RegisterModuleAssembly(typeof(CalendarEntity).Assembly);
        var dbOptions = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(dbName).Options;

        using var db = new PimDbContext(dbOptions);

        var disconnectedUser = Guid.NewGuid();
        var connDc = new OutlookConnectionEntity
        {
            UserId = disconnectedUser, ClientId = ClientIdStr, Status = "not-connected", TokenHealth = "missing"
        };
        db.Set<OutlookConnectionEntity>().Add(connDc);
        var calDc = new CalendarEntity { UserId = disconnectedUser, Name = "DC", Source = "outlook" };
        db.Set<CalendarEntity>().Add(calDc);
        await db.SaveChangesAsync();
        db.Set<OutlookCalendarBindingEntity>().Add(new OutlookCalendarBindingEntity
        {
            ConnectionId = connDc.Id, PimCalendarId = calDc.Id,
            GraphCalendarId = "cal-dc", Name = "DC", IsSelected = true, RemoteState = "active"
        });
        await db.SaveChangesAsync();

        var unselectedUser = Guid.NewGuid();
        var connUs = new OutlookConnectionEntity
        {
            UserId = unselectedUser, ClientId = ClientIdStr, Status = "connected", TokenHealth = "healthy"
        };
        db.Set<OutlookConnectionEntity>().Add(connUs);
        var calUs = new CalendarEntity { UserId = unselectedUser, Name = "US", Source = "outlook" };
        db.Set<CalendarEntity>().Add(calUs);
        await db.SaveChangesAsync();
        db.Set<OutlookCalendarBindingEntity>().Add(new OutlookCalendarBindingEntity
        {
            ConnectionId = connUs.Id, PimCalendarId = calUs.Id,
            GraphCalendarId = "cal-us", Name = "US", IsSelected = false, RemoteState = "active"
        });
        await db.SaveChangesAsync();

        var missingUser = Guid.NewGuid();
        var connRm = new OutlookConnectionEntity
        {
            UserId = missingUser, ClientId = ClientIdStr, Status = "connected", TokenHealth = "healthy"
        };
        db.Set<OutlookConnectionEntity>().Add(connRm);
        var calRm = new CalendarEntity { UserId = missingUser, Name = "RM", Source = "outlook" };
        db.Set<CalendarEntity>().Add(calRm);
        await db.SaveChangesAsync();
        db.Set<OutlookCalendarBindingEntity>().Add(new OutlookCalendarBindingEntity
        {
            ConnectionId = connRm.Id, PimCalendarId = calRm.Id,
            GraphCalendarId = "cal-rm", Name = "RM", IsSelected = true, RemoteState = "remote-missing"
        });
        await db.SaveChangesAsync();

        var svc = new OutlookCalendarSyncService(
            db, null!, new StubContractTimeProvider(), NullLogger<OutlookCalendarSyncService>.Instance);
        var users = await svc.ListRunnableUsersAsync(CancellationToken.None);

        Assert.Empty(users);
    }

    private HttpClient CreateClientForUser(Guid userId)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication().AddCookie("T", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        builder.Services.AddScoped<ICurrentUserService>(_ => new FakeCurrentUser(userId));
        builder.Services.AddDbContext<PimDbContext>(opts =>
            opts.UseInMemoryDatabase(_dbName));
        builder.Services.AddSingleton<TimeProvider>(new StubContractTimeProvider());
        var h = new ContractGraphHandler();
        builder.Services.AddSingleton(h);
        var m = new CalendarModule();
        m.RegisterServices(builder.Services, builder.Configuration);
        builder.Services.AddScoped<IOutlookAccessTokenProvider>(_ => new FakeContractTokenProvider());
        builder.Services.AddScoped<IMsalPublicClientAdapter>(_ => new StubMsalClient());
        builder.Services.AddHttpClient("outlook").ConfigurePrimaryHttpMessageHandler(() => h);
        builder.Services.AddScoped<GraphCalendarClient>();
        builder.Services.AddScoped<OutlookCalendarSyncService>();
        builder.Services.AddScoped<OutlookEventWriteService>();
        builder.Services.AddScoped<OutlookCalendarSyncJob>();
        builder.Services.AddSingleton<ISecretProtector, FakeSecretProtector>();
        builder.Services.AddScoped<OutlookTokenCacheStore>();
        builder.Services.AddSingleton<OutlookAuthorizationSessionRunner>();
        builder.Services.AddScoped<CalendarAuditWriter>();
        builder.Services.AddScoped<IAuditLogService>(_ => new FakeAuditLogService());
        builder.Services.AddLogging(l => l.ClearProviders());
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (DomainException ex)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(ApiResponse<string>.Error(ex.ErrorCode, ex.Message));
            }
        });
        app.Use(async (ctx, next) =>
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString())
            }, "T"));
            await next();
        });
        app.UseAuthentication();
        app.UseAuthorization();
        m.MapEndpoints(app);
        app.StartAsync().GetAwaiter().GetResult();
        return app.GetTestClient();
    }

    private async Task SeedConnectedAsync()
    {
        _db.Set<OutlookConnectionEntity>().Add(new OutlookConnectionEntity
        {
            UserId = UserId,
            ClientId = ClientIdStr,
            Status = "connected",
            TokenHealth = "healthy"
        });
        await _db.SaveChangesAsync();
    }

    private void SeedGraphCalendars()
    {
        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":[]}""",
                System.Text.Encoding.UTF8, "application/json")
        });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"value":[{"id":"cal-1","name":"Calendar 1","color":"auto","owner":{"name":"U","address":"u@t"},"isDefaultCalendar":true,"canEdit":true,"canViewPrivateItems":true}]}""",
                System.Text.Encoding.UTF8, "application/json")
        });
    }

    // ===== Task 5: Attachment download proxy =====

    private const string OutlookDownloadRefJson = """
        [{"kind":"outlook","id":"att-1","name":"report final.pdf","contentType":"application/pdf","size":1024,"canDownload":true}]
        """;

    private async Task<Guid> SeedUserConnectionAsync(Guid userId, string status)
    {
        var connection = new OutlookConnectionEntity
        {
            UserId = userId,
            ClientId = ClientIdStr,
            Status = status,
            TokenHealth = status == "connected" ? "healthy" : "missing"
        };
        _db.Set<OutlookConnectionEntity>().Add(connection);
        await _db.SaveChangesAsync();
        return connection.Id;
    }

    private async Task<(Guid CalendarId, Guid BindingId)> SeedCalendarBindingAsync(
        Guid userId, Guid connectionId, string graphCalendarId)
    {
        var calendar = new CalendarEntity { UserId = userId, Name = "Cal " + graphCalendarId, Source = "outlook" };
        _db.Set<CalendarEntity>().Add(calendar);
        await _db.SaveChangesAsync();
        var binding = new OutlookCalendarBindingEntity
        {
            ConnectionId = connectionId,
            PimCalendarId = calendar.Id,
            GraphCalendarId = graphCalendarId,
            Name = "Cal " + graphCalendarId,
            IsSelected = true,
            RemoteState = "active"
        };
        _db.Set<OutlookCalendarBindingEntity>().Add(binding);
        await _db.SaveChangesAsync();
        return (calendar.Id, binding.Id);
    }

    private async Task<Guid> SeedDownloadEventAsync(
        Guid calendarId, Guid bindingId, Guid connectionId, string refsJson)
    {
        var evt = new EventEntity
        {
            CalendarId = calendarId,
            Uid = Guid.NewGuid().ToString(),
            Title = "Download Event",
            DtStart = DateTimeOffset.UtcNow,
            DtEnd = DateTimeOffset.UtcNow.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-event-" + Guid.NewGuid().ToString("N")[..8],
            OutlookCalendarBindingId = bindingId,
            OutlookConnectionId = connectionId,
            AttachmentReferencesJson = refsJson
        };
        _db.Set<EventEntity>().Add(evt);
        await _db.SaveChangesAsync();
        return evt.Id;
    }

    private async Task AssertAttachmentDownloadRejectedAsync(Guid eventId, string attachmentId)
    {
        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        var requestCountBefore = handler.Requests.Count;

        var resp = await _client.GetAsync(
            $"/api/v1/calendar/events/{eventId}/attachments/{attachmentId}/download");

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        Assert.Equal(requestCountBefore, handler.Requests.Count);
    }

    [Fact]
    public async Task AttachmentDownload_ReturnsStreamedContent_WithContentTypeAndFileName()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, OutlookDownloadRefJson);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        var requestCountBefore = handler.Requests.Count;
        var pdfBytes = new byte[] { 37, 80, 68, 70, 45, 49, 46, 52 };
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(pdfBytes)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") }
            }
        });

        var resp = await _client.GetAsync($"/api/v1/calendar/events/{eventId}/attachments/att-1/download");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("application/pdf", resp.Content.Headers.ContentType?.MediaType);
        Assert.Equal(pdfBytes, await resp.Content.ReadAsByteArrayAsync());
        Assert.NotNull(resp.Content.Headers.ContentDisposition);
        Assert.Equal("report final.pdf", resp.Content.Headers.ContentDisposition.FileName?.Trim('"'));

        var newRequests = handler.Requests.Skip(requestCountBefore).ToList();
        var valueRequest = Assert.Single(newRequests);
        Assert.Contains("/attachments/att-1/$value", valueRequest.RequestUri!.ToString());
        Assert.DoesNotContain("$select", valueRequest.RequestUri!.ToString());

        // Binary content is streamed, never persisted: stored references stay untouched.
        _db.ChangeTracker.Clear();
        var stored = await _db.Set<EventEntity>().AsNoTracking().SingleAsync(e => e.Id == eventId);
        Assert.Equal(OutlookDownloadRefJson, stored.AttachmentReferencesJson);
    }

    [Fact]
    public async Task AttachmentDownload_SanitizesFileNameHeader()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var refsJson = """
            [{"kind":"outlook","id":"att-1","name":"report\r\nfinal.pdf","contentType":"application/pdf","size":1024,"canDownload":true}]
            """;
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, refsJson);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([])
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") }
            }
        });

        var resp = await _client.GetAsync($"/api/v1/calendar/events/{eventId}/attachments/att-1/download");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.True(resp.Content.Headers.TryGetValues("Content-Disposition", out var values));
        var header = string.Join(";", values);
        Assert.DoesNotContain("\r", header);
        Assert.DoesNotContain("\n", header);
    }

    [Fact]
    public async Task AttachmentDownload_RejectsEventOwnedByAnotherUser_NoGraphCall()
    {
        var connectionId = await SeedUserConnectionAsync(OtherUserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(OtherUserId, connectionId, "cal-other");
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, OutlookDownloadRefJson);

        await AssertAttachmentDownloadRejectedAsync(eventId, "att-1");
    }

    [Fact]
    public async Task AttachmentDownload_RejectsCrossBindingEvent_NoGraphCall()
    {
        var userConnectionId = await SeedUserConnectionAsync(UserId, "connected");
        var otherConnectionId = await SeedUserConnectionAsync(OtherUserId, "connected");
        var calendar = new CalendarEntity { UserId = UserId, Name = "Cal", Source = "outlook" };
        _db.Set<CalendarEntity>().Add(calendar);
        await _db.SaveChangesAsync();
        var binding = new OutlookCalendarBindingEntity
        {
            ConnectionId = otherConnectionId,
            PimCalendarId = calendar.Id,
            GraphCalendarId = "cal-cross",
            Name = "Cal",
            IsSelected = true,
            RemoteState = "active"
        };
        _db.Set<OutlookCalendarBindingEntity>().Add(binding);
        await _db.SaveChangesAsync();
        var evt = new EventEntity
        {
            CalendarId = calendar.Id,
            Uid = Guid.NewGuid().ToString(),
            Title = "Cross Binding",
            DtStart = DateTimeOffset.UtcNow,
            DtEnd = DateTimeOffset.UtcNow.AddHours(1),
            Source = "outlook",
            OutlookEventId = "graph-cross",
            OutlookCalendarBindingId = binding.Id,
            OutlookConnectionId = userConnectionId,
            AttachmentReferencesJson = OutlookDownloadRefJson
        };
        _db.Set<EventEntity>().Add(evt);
        await _db.SaveChangesAsync();

        await AssertAttachmentDownloadRejectedAsync(evt.Id, "att-1");
    }

    [Fact]
    public async Task AttachmentDownload_RejectsUnknownAttachmentId_NoGraphCall()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, OutlookDownloadRefJson);

        await AssertAttachmentDownloadRejectedAsync(eventId, "att-unknown");
    }

    [Fact]
    public async Task AttachmentDownload_RejectsAttachmentNotPresentOnThisEvent_NoGraphCall()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var eventA = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, OutlookDownloadRefJson);
        var otherRefsJson = """
            [{"kind":"outlook","id":"att-2","name":"Other.pdf","contentType":"application/pdf","size":512,"canDownload":true}]
            """;
        var eventB = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, otherRefsJson);

        await AssertAttachmentDownloadRejectedAsync(eventA, "att-2");
        Assert.NotEqual(eventA, eventB);
    }

    [Fact]
    public async Task AttachmentDownload_RejectsInactiveConnection_NoGraphCall()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "not-connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, OutlookDownloadRefJson);

        await AssertAttachmentDownloadRejectedAsync(eventId, "att-1");
    }

    [Fact]
    public async Task AttachmentDownload_RejectsPimFileReference_EvenWhenCanDownloadTrue_NoGraphCall()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var pimFileRefsJson = """
            [{"kind":"pimFile","id":"att-1","name":"Doc.pdf","contentType":"application/pdf","size":1024,"canDownload":true}]
            """;
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, pimFileRefsJson);

        await AssertAttachmentDownloadRejectedAsync(eventId, "att-1");
    }

    [Fact]
    public async Task AttachmentDownload_GraphNotFound_Returns404()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, OutlookDownloadRefJson);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        var requestCountBefore = handler.Requests.Count;
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent(
                """{"error":{"code":"ErrorItemNotFound","message":"Item not found"}}""",
                System.Text.Encoding.UTF8, "application/json")
        });

        var resp = await _client.GetAsync($"/api/v1/calendar/events/{eventId}/attachments/att-1/download");

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        Assert.Equal(requestCountBefore + 1, handler.Requests.Count);
    }

    [Fact]
    public async Task AttachmentDownload_RejectsCanDownloadFalseReference_NoGraphCall()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var readOnlyRefsJson = """
            [{"kind":"outlook","id":"att-1","name":"Report.pdf","contentType":"application/pdf","size":1024,"canDownload":false}]
            """;
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, readOnlyRefsJson);

        await AssertAttachmentDownloadRejectedAsync(eventId, "att-1");
    }

    [Fact]
    public async Task AttachmentDownload_RejectsSoftDeletedEvent_NoGraphCall()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, OutlookDownloadRefJson);
        var evt = await _db.Set<EventEntity>().FirstAsync(e => e.Id == eventId);
        evt.DeletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync();

        await AssertAttachmentDownloadRejectedAsync(eventId, "att-1");
    }

    [Fact]
    public async Task AttachmentDownload_SecondUnauthorized_Returns409Conflict_PersistsReauth_NoTokenLeak()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, OutlookDownloadRefJson);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        var requestCountBefore = handler.Requests.Count;
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                """{"error":{"code":"InvalidAuthenticationToken","message":"token expired"}}""",
                System.Text.Encoding.UTF8, "application/json")
        });
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                """{"error":{"code":"InvalidAuthenticationToken","message":"token expired"}}""",
                System.Text.Encoding.UTF8, "application/json")
        });

        var resp = await _client.GetAsync($"/api/v1/calendar/events/{eventId}/attachments/att-1/download");

        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Equal(requestCountBefore + 2, handler.Requests.Count);

        var api = await resp.Content.ReadFromJsonAsync<ApiResponse<string>>();
        Assert.NotNull(api);
        Assert.Equal(02009, api.Code);
        Assert.Equal("Outlook 连接需要重新授权。", api.Message);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("contract-test-token", body);

        _db.ChangeTracker.Clear();
        var connection = await _db.Set<OutlookConnectionEntity>().AsNoTracking()
            .FirstAsync(c => c.Id == connectionId);
        Assert.Equal("reauth-required", connection.Status);
        Assert.Equal("interaction-required", connection.TokenHealth);
        Assert.NotNull(connection.LastError);
        Assert.DoesNotContain("contract-test-token", connection.LastError);
    }

    [Fact]
    public async Task AttachmentDownload_TransientFailuresThenFinalUnauthorized_Returns409Conflict_PersistsReauth()
    {
        var connectionId = await SeedUserConnectionAsync(UserId, "connected");
        var (calendarId, bindingId) = await SeedCalendarBindingAsync(UserId, connectionId, "cal-1");
        var eventId = await SeedDownloadEventAsync(calendarId, bindingId, connectionId, OutlookDownloadRefJson);

        var handler = _app.Services.GetRequiredService<ContractGraphHandler>();
        var requestCountBefore = handler.Requests.Count;

        void QueueServiceUnavailable()
        {
            var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(
                    """{"error":{"code":"ServiceUnavailable","message":"transient failure"}}""",
                    System.Text.Encoding.UTF8, "application/json")
            };
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            handler.QueueResponse(resp);
        }

        QueueServiceUnavailable();
        QueueServiceUnavailable();
        handler.QueueResponse(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                """{"error":{"code":"InvalidAuthenticationToken","message":"token expired"}}""",
                System.Text.Encoding.UTF8, "application/json")
        });

        var resp = await _client.GetAsync($"/api/v1/calendar/events/{eventId}/attachments/att-1/download");

        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Equal(requestCountBefore + 3, handler.Requests.Count);

        var api = await resp.Content.ReadFromJsonAsync<ApiResponse<string>>();
        Assert.NotNull(api);
        Assert.Equal(02009, api.Code);
        Assert.Equal("Outlook 连接需要重新授权。", api.Message);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("contract-test-token", body);
        Assert.DoesNotContain("InvalidAuthenticationToken", body);
        Assert.DoesNotContain("ServiceUnavailable", body);

        _db.ChangeTracker.Clear();
        var connection = await _db.Set<OutlookConnectionEntity>().AsNoTracking()
            .FirstAsync(c => c.Id == connectionId);
        Assert.Equal("reauth-required", connection.Status);
        Assert.Equal("interaction-required", connection.TokenHealth);
        Assert.NotNull(connection.LastError);
        Assert.DoesNotContain("contract-test-token", connection.LastError);
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string GetPropertyStringIgnoreCase(JsonElement element, string propertyName)
    {
        if (TryGetPropertyIgnoreCase(element, propertyName, out var value)
            && value.ValueKind is JsonValueKind.String)
            return value.GetString() ?? string.Empty;
        return string.Empty;
    }
}

internal sealed class StubMsalClient : IMsalPublicClientAdapter
{
    private bool _firstCall = true;

    public Task<MsalAuthenticationResult> AcquireTokenWithDeviceCodeAsync(
        OutlookAuthContext context,
        Func<OutlookDeviceCodePrompt, Task> handlePrompt,
        CancellationToken ct)
    {
        handlePrompt(new OutlookDeviceCodePrompt("TEST-CODE", "https://example.com",
            DateTimeOffset.UtcNow.AddMinutes(15), "Test prompt"));
        return Task.FromResult(new MsalAuthenticationResult(
            "test-token", "home-id", "test@example.com", "Test User",
            DateTimeOffset.UtcNow.AddHours(1), ["Calendars.ReadWrite"]));
    }

    public Task<MsalAuthenticationResult> AcquireTokenSilentAsync(
        OutlookAuthContext context, bool forceRefresh, CancellationToken ct)
        => Task.FromResult(new MsalAuthenticationResult(
            "silent-token", "home-id", "test@example.com", "Test",
            DateTimeOffset.UtcNow.AddHours(1), ["Calendars.ReadWrite"]));
}

internal sealed class FakeCurrentUser : ICurrentUserService
{
    public FakeCurrentUser(Guid userId) => UserId = userId;
    public Guid? UserId { get; }
    public string? Role => null;
}

internal sealed class StubContractTimeProvider : TimeProvider
{
    public override DateTimeOffset GetUtcNow() =>
        new DateTimeOffset(2026, 7, 13, 12, 0, 0, TimeSpan.Zero);
}

internal sealed class FakeContractTokenProvider : IOutlookAccessTokenProvider
{
    public Task<string> AcquireAccessTokenAsync(Guid connectionId, bool forceRefresh, CancellationToken ct)
        => Task.FromResult("contract-test-token");
}

internal sealed class FakeAuditLogService : IAuditLogService
{
        /// <summary>
        /// 本桩不参与「业务 + 审计单次提交」流程；为保持与 <see cref="RecordAsync"/> 一致的
        /// 记录/抛异常语义，直接委托给它（这些桩的 RecordAsync 都是同步完成的）。
        /// </summary>
        public AuditLogDto Enqueue(CreateAuditLogRequest request)
            => RecordAsync(request).GetAwaiter().GetResult();
    public Task<AuditLogDto> RecordAsync(CreateAuditLogRequest request, CancellationToken ct = default)
        => Task.FromResult(new AuditLogDto(
            Guid.NewGuid(), Guid.NewGuid(), AuditActorType.Daemon,
            "test", "calendar", null, "calendar-sync",
            AuditResult.Success, null, DateTimeOffset.UtcNow));
}

internal sealed class ContractGraphHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _queue = new();
    public List<HttpRequestMessage> Requests { get; } = [];
    public HttpResponseMessage? NextResponse { get; set; }

    public void QueueResponse(HttpResponseMessage resp) => _queue.Enqueue(resp);

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        if (_queue.TryDequeue(out var queued))
            return Task.FromResult(queued);
        if (NextResponse is not null)
        {
            var resp = NextResponse;
            NextResponse = null;
            return Task.FromResult(resp);
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
        });
    }
}
