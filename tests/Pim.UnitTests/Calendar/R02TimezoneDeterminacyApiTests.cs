using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Module.Calendar.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Calendar;

/// <summary>
/// R02 API 专测：只封 HTTP 信封一层。纯映射层口径已由 R02EventTimezoneTests 覆盖，
/// 本类不重复映射层断言，只验证经真实 HTTP 写入后、再经真实 HTTP 读回时：
/// 事件时区十个字段可判定、绝对时刻不被墙钟改写、未知时区不猜测、
/// 全天日期独立于 UTC 日期、DST 墙钟语义在窗口读回中保持。
/// </summary>
/// <remarks>
/// 宿主选择：与 R03 同构走真实 PostgreSQL 隔离库加 WebApplicationFactory，
/// 因为本片要证落库再读回投影的真实链路；InMemory 测不出落库偏移归一化。
/// CI 的 build-api 已提供 PIM_TEST_CONN 指向一次性 postgres:16，
/// 本地无真库时本类显式 Skip。
/// </remarks>
[Trait("DataSource", "RealDb")]
public sealed class R02TimezoneDeterminacyApiTests
{
    [SkippableFact]
    public async Task ResolvedTimezone_RoundTripsThroughDetailAndListEnvelope()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var client = Authed(factory, await SeedUserAsync(factory));
        var calendarId = await CreateCalendarAsync(client);

        var create = await PostJsonAsync(client, "/api/v1/calendar/events", $$"""
        {
          "calendarId": "{{calendarId}}",
          "title": "R02 resolved Shanghai",
          "dtStart": "2026-10-19T02:00:00Z",
          "dtEnd": "2026-10-19T03:00:00Z",
          "timeZoneId": "Asia/Shanghai"
        }
        """);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await ReadDataAsync(create);
        var eventId = created.GetProperty("id").GetGuid();
        AssertResolvedProjection(created, "Asia/Shanghai", "iana");

        var detail = await client.GetAsync($"/api/v1/calendar/events/{eventId:D}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        AssertResolvedProjection(await ReadDataAsync(detail), "Asia/Shanghai", "iana");

        var list = await client.GetAsync(
            "/api/v1/calendar/events?start=2026-10-19T00:00:00Z&end=2026-10-20T00:00:00Z&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listed = EnumerateListItems(await ReadDataAsync(list))
            .Single(item => item.GetProperty("id").GetGuid() == eventId);
        AssertResolvedProjection(listed, "Asia/Shanghai", "iana");
    }

    [SkippableFact]
    public async Task WindowsSourceTimezone_NormalizesToIanaOnHttpReadBack()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var client = Authed(factory, await SeedUserAsync(factory));
        var calendarId = await CreateCalendarAsync(client);

        var create = await PostJsonAsync(client, "/api/v1/calendar/events", $$"""
        {
          "calendarId": "{{calendarId}}",
          "title": "R02 windows source",
          "dtStart": "2026-10-19T02:00:00Z",
          "dtEnd": "2026-10-19T03:00:00Z",
          "timeZoneId": "China Standard Time"
        }
        """);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await ReadDataAsync(create);
        AssertResolvedProjection(created, "China Standard Time", "windows");

        var eventId = created.GetProperty("id").GetGuid();
        var detail = await client.GetAsync($"/api/v1/calendar/events/{eventId:D}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        AssertResolvedProjection(await ReadDataAsync(detail), "China Standard Time", "windows");
    }

    [SkippableFact]
    public async Task UnknownTimezone_StaysUnresolvedOnHttpReadBack()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var client = Authed(factory, await SeedUserAsync(factory));
        var calendarId = await CreateCalendarAsync(client);

        var create = await PostJsonAsync(client, "/api/v1/calendar/events", $$"""
        {
          "calendarId": "{{calendarId}}",
          "title": "R02 unknown zone",
          "dtStart": "2026-10-19T02:00:00Z",
          "dtEnd": "2026-10-19T03:00:00Z",
          "timeZoneId": "Outlook Custom Zone"
        }
        """);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await ReadDataAsync(create);
        AssertUnknownProjection(created);

        var eventId = created.GetProperty("id").GetGuid();
        var detail = await client.GetAsync($"/api/v1/calendar/events/{eventId:D}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        AssertUnknownProjection(await ReadDataAsync(detail));

        var list = await client.GetAsync(
            "/api/v1/calendar/events?start=2026-10-19T00:00:00Z&end=2026-10-20T00:00:00Z&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listed = EnumerateListItems(await ReadDataAsync(list))
            .Single(item => item.GetProperty("id").GetGuid() == eventId);
        AssertUnknownProjection(listed);
    }

    [SkippableFact]
    public async Task AllDayUtcPlusFourteen_UsesIndependentDatesOnHttpReadBack()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var client = Authed(factory, await SeedUserAsync(factory));
        var calendarId = await CreateCalendarAsync(client);

        var create = await PostJsonAsync(client, "/api/v1/calendar/events", $$"""
        {
          "calendarId": "{{calendarId}}",
          "title": "R02 all-day Kiritimati",
          "dtStart": "2026-07-13T00:00:00Z",
          "dtEnd": "2026-07-14T00:00:00Z",
          "timeZoneId": "Pacific/Kiritimati",
          "isAllDay": true,
          "allDayStartDate": "2026-07-13",
          "allDayEndDateExclusive": "2026-07-14"
        }
        """);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await ReadDataAsync(create);
        Assert.Equal("2026-07-13", StringOrNull(created, "allDayStartDate"));
        Assert.Equal("2026-07-14", StringOrNull(created, "allDayEndDateExclusive"));

        var eventId = created.GetProperty("id").GetGuid();

        var windowA = await client.GetAsync(
            "/api/v1/calendar/events?start=2026-07-11T16:00:00Z&end=2026-07-12T16:00:00Z&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, windowA.StatusCode);
        var inWindowA = EnumerateListItems(await ReadDataAsync(windowA));
        Assert.Contains(inWindowA, item => item.GetProperty("id").GetGuid() == eventId);

        var windowB = await client.GetAsync(
            "/api/v1/calendar/events?start=2026-07-10T16:00:00Z&end=2026-07-11T16:00:00Z&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, windowB.StatusCode);
        var inWindowB = EnumerateListItems(await ReadDataAsync(windowB));
        Assert.DoesNotContain(inWindowB, item => item.GetProperty("id").GetGuid() == eventId);

        var detail = await client.GetAsync($"/api/v1/calendar/events/{eventId:D}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var readBack = await ReadDataAsync(detail);
        Assert.True(readBack.GetProperty("isAllDay").GetBoolean());
        Assert.Equal("2026-07-13", StringOrNull(readBack, "allDayStartDate"));
        Assert.Equal("2026-07-14", StringOrNull(readBack, "allDayEndDateExclusive"));
        Assert.Null(StringOrNull(readBack, "localStart"));
        Assert.Null(StringOrNull(readBack, "localEnd"));
        Assert.Null(StringOrNull(readBack, "displayLocalStart"));
        Assert.Null(StringOrNull(readBack, "displayLocalEnd"));
        Assert.Equal("Pacific/Kiritimati", StringOrNull(readBack, "timeZoneId"));
        Assert.Equal("resolved", StringOrNull(readBack, "timeZoneResolution"));
        Assert.Equal(
            new DateTimeOffset(2026, 7, 12, 10, 0, 0, TimeSpan.Zero),
            readBack.GetProperty("dtStart").GetDateTimeOffset());
    }

    [SkippableFact]
    public async Task DstRecurringEvent_KeepsNineAmWallClockAcrossTransition()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var client = Authed(factory, await SeedUserAsync(factory));
        var calendarId = await CreateCalendarAsync(client);

        var create = await PostJsonAsync(client, "/api/v1/calendar/events", $$"""
        {
          "calendarId": "{{calendarId}}",
          "title": "R02 DST nine am",
          "dtStart": "2026-03-01T14:00:00Z",
          "dtEnd": "2026-03-01T15:00:00Z",
          "timeZoneId": "America/New_York",
          "rRule": "FREQ=DAILY;COUNT=10"
        }
        """);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await ReadDataAsync(create);
        Assert.Equal("America/New_York", StringOrNull(created, "timeZoneId"));
        Assert.Equal("resolved", StringOrNull(created, "timeZoneResolution"));
        Assert.Equal("2026-03-01T09:00:00", StringOrNull(created, "localStart"));
        Assert.Equal("2026-03-01T10:00:00", StringOrNull(created, "localEnd"));

        var list = await client.GetAsync(
            "/api/v1/calendar/events?start=2026-03-01T00:00:00Z&end=2026-03-11T00:00:00Z&page=1&pageSize=100");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var occurrences = EnumerateListItems(await ReadDataAsync(list))
            .Where(item => StringOrNull(item, "title") == "R02 DST nine am")
            .OrderBy(item => item.GetProperty("dtStart").GetDateTimeOffset())
            .ToList();

        Assert.Equal(10, occurrences.Count);
        Assert.All(occurrences, occurrence =>
        {
            Assert.Equal("America/New_York", StringOrNull(occurrence, "timeZoneId"));
            Assert.Equal("resolved", StringOrNull(occurrence, "timeZoneResolution"));
            Assert.EndsWith("T09:00:00", StringOrNull(occurrence, "localStart"), StringComparison.Ordinal);
            Assert.EndsWith("T10:00:00", StringOrNull(occurrence, "localEnd"), StringComparison.Ordinal);
        });
        Assert.Equal("2026-03-08T09:00:00", StringOrNull(occurrences[7], "localStart"));
        Assert.Equal(
            new DateTimeOffset(2026, 3, 1, 14, 0, 0, TimeSpan.Zero),
            occurrences[0].GetProperty("dtStart").GetDateTimeOffset());
        Assert.Equal(
            new DateTimeOffset(2026, 3, 8, 13, 0, 0, TimeSpan.Zero),
            occurrences[7].GetProperty("dtStart").GetDateTimeOffset());
        Assert.Equal(
            new DateTimeOffset(2026, 3, 10, 13, 0, 0, TimeSpan.Zero),
            occurrences[9].GetProperty("dtStart").GetDateTimeOffset());
        Assert.Equal(
            TimeSpan.FromHours(23),
            occurrences[7].GetProperty("dtStart").GetDateTimeOffset()
            - occurrences[6].GetProperty("dtStart").GetDateTimeOffset());
    }

    private static void AssertResolvedProjection(JsonElement item, string expectedSourceId, string expectedSourceType)
    {
        Assert.Equal("Asia/Shanghai", StringOrNull(item, "timeZoneId"));
        Assert.Equal(expectedSourceId, StringOrNull(item, "sourceTimeZoneId"));
        Assert.Equal("iana", StringOrNull(item, "timeZoneIdType"));
        Assert.Equal(expectedSourceType, StringOrNull(item, "timeZoneSourceType"));
        Assert.Equal("resolved", StringOrNull(item, "timeZoneResolution"));
        Assert.Equal("2026-10-19T10:00:00", StringOrNull(item, "localStart"));
        Assert.Equal("2026-10-19T11:00:00", StringOrNull(item, "localEnd"));
        Assert.Equal("Asia/Shanghai", StringOrNull(item, "displayTimeZoneId"));
        Assert.Equal("2026-10-19T10:00:00", StringOrNull(item, "displayLocalStart"));
        Assert.Equal("2026-10-19T11:00:00", StringOrNull(item, "displayLocalEnd"));
        Assert.Equal(
            new DateTimeOffset(2026, 10, 19, 2, 0, 0, TimeSpan.Zero),
            item.GetProperty("dtStart").GetDateTimeOffset());
        Assert.Equal(
            new DateTimeOffset(2026, 10, 19, 3, 0, 0, TimeSpan.Zero),
            item.GetProperty("dtEnd").GetDateTimeOffset());
    }

    private static void AssertUnknownProjection(JsonElement item)
    {
        Assert.Null(StringOrNull(item, "timeZoneId"));
        Assert.Equal("Outlook Custom Zone", StringOrNull(item, "sourceTimeZoneId"));
        Assert.Null(StringOrNull(item, "timeZoneIdType"));
        Assert.Equal("unknown", StringOrNull(item, "timeZoneSourceType"));
        Assert.Equal("sourceOnly", StringOrNull(item, "timeZoneResolution"));
        Assert.Null(StringOrNull(item, "localStart"));
        Assert.Null(StringOrNull(item, "localEnd"));
        Assert.Equal("Asia/Shanghai", StringOrNull(item, "displayTimeZoneId"));
        Assert.Equal("2026-10-19T10:00:00", StringOrNull(item, "displayLocalStart"));
        Assert.Equal("2026-10-19T11:00:00", StringOrNull(item, "displayLocalEnd"));
        Assert.Equal(
            new DateTimeOffset(2026, 10, 19, 2, 0, 0, TimeSpan.Zero),
            item.GetProperty("dtStart").GetDateTimeOffset());
        Assert.Equal(
            new DateTimeOffset(2026, 10, 19, 3, 0, 0, TimeSpan.Zero),
            item.GetProperty("dtEnd").GetDateTimeOffset());
    }

    private static async Task<(TempMigrationDatabase Db, WebApplicationFactory<Program> Factory)>
        NewIsolatedHostAsync()
    {
        PimDbContext.RegisterModuleAssembly(typeof(EventEntity).Assembly);
        var temp = await TempMigrationDatabase.CreateAsync("test_r02_timezone");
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
                Path.Combine(Path.GetTempPath(), $"pim-r02-dp-{Guid.NewGuid():N}"));
        });
        return (temp, factory);
    }

    private static HttpClient Authed(WebApplicationFactory<Program> factory, Guid userId)
    {
        var jwt = factory.Services.GetRequiredService<JwtService>();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", jwt.GenerateAccessToken(userId, $"r02-{userId:N}", "user"));
        return client;
    }

    private static async Task<Guid> SeedUserAsync(WebApplicationFactory<Program> factory)
    {
        var userId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        db.Users.Add(new UserEntity
        {
            Id = userId,
            Username = $"r02-{userId:N}"[..24],
            Email = $"r02-{userId:N}@example.com",
            PasswordHash = PasswordHasher.Hash("r02-password"),
            DisplayName = "R02 tester",
            Role = "user",
            IsActive = true
        });
        await db.SaveChangesAsync();
        return userId;
    }

    private static async Task<Guid> CreateCalendarAsync(HttpClient client)
    {
        var response = await PostJsonAsync(client, "/api/v1/calendar/calendars", """
        { "name": "R02 calendar", "color": "#3B82F6" }
        """);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var data = await ReadDataAsync(response);
        return data.GetProperty("id").GetGuid();
    }

    private static Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string url, string body)
        => client.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));

    private static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(raw), $"Empty response body for {(int)response.StatusCode}");
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.GetProperty("data").Clone();
    }

    private static List<JsonElement> EnumerateListItems(JsonElement data)
    {
        Assert.Equal(JsonValueKind.Object, data.ValueKind);
        var items = data.GetProperty("items");
        Assert.Equal(JsonValueKind.Array, items.ValueKind);
        return items.EnumerateArray().Select(item => item.Clone()).ToList();
    }

    private static string? StringOrNull(JsonElement element, string property)
    {
        var value = element.GetProperty(property);
        return value.ValueKind == JsonValueKind.Null ? null : value.GetString();
    }
}
