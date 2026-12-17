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
/// 复审 6320104027 两轮返修补强：Windows 来源同一事件补列表十字段（区分详情 Map 与
/// 列表 MapExpanded 两条投影路径）；全天补「独立日期与遗留绝对边界相反」的直写
/// 夹具行，双向判别纳入（NextDay 命中）与排除（LegacyMorning 遗留命中而日期规则
/// 不命中须排除），并在详情与列表各核两个绝对边界；DST 补半开端点双排除与真实
/// 相交窄窗。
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

        // Important 1：同一 Windows 来源事件经列表读回逐字段核十字段与两绝对时刻。
        // 列表走 MapExpanded 投影（详情走 Map），两条路径的来源类型不得在展开时丢失。
        var list = await client.GetAsync(
            "/api/v1/calendar/events?start=2026-10-19T00:00:00Z&end=2026-10-20T00:00:00Z&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listed = EnumerateListItems(await ReadDataAsync(list))
            .Single(item => item.GetProperty("id").GetGuid() == eventId);
        AssertResolvedProjection(listed, "China Standard Time", "windows");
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
        Assert.Equal(
            new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.Zero),
            readBack.GetProperty("dtEnd").GetDateTimeOffset());

        // 列表读回同一全天事件：独立日期与两个绝对边界须与详情一致。
        // 窗口 A 的列表项即该证据（MapExpanded 路径不得用遗留边界冒充任一端点）。
        var listedAllDay = inWindowA.Single(item => item.GetProperty("id").GetGuid() == eventId);
        Assert.Equal("2026-07-13", StringOrNull(listedAllDay, "allDayStartDate"));
        Assert.Equal("2026-07-14", StringOrNull(listedAllDay, "allDayEndDateExclusive"));
        Assert.Equal(
            new DateTimeOffset(2026, 7, 12, 10, 0, 0, TimeSpan.Zero),
            listedAllDay.GetProperty("dtStart").GetDateTimeOffset());
        Assert.Equal(
            new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.Zero),
            listedAllDay.GetProperty("dtEnd").GetDateTimeOffset());
    }

    /// <summary>
    /// 全天独立日期双向判别（复审 Important 2 两轮）：直写一行独立日期与遗留绝对
    /// 边界不一致的全天记录，同时证明纳入与排除两方向——正向窗日期规则命中而
    /// 旧边界排除须返回，反向窗旧边界命中而日期规则排除须不返回。
    /// 两套边界：遗留存量 [2026-07-11T16:00Z, 2026-07-12T16:00Z)，独立日期重算
    /// [2026-07-12T10:00Z, 2026-07-13T10:00Z)。
    /// 夹具几何：独立日期 = 2026-07-13（Kiritimati），正确绝对区间为
    /// 2026-07-12T10:00Z ~ 2026-07-13T10:00Z；遗留存量边界故意存为
    /// 2026-07-11T16:00Z ~ 2026-07-12T16:00Z（上海 2026-07-12 一天）。
    /// 两窗判别（真实 SQL 候选窗口含 ±1 天放宽，须逐窗验算）：
    /// 窗口 LegacyOnly（上海 2026-07-12，Jul11 16:00Z ~ Jul12 16:00Z）恰为遗留边界整段：
    /// 旧边界交集判定会命中，日期候选窗（Jul10..Jul14）放宽后含 07-13、
    /// 展开阶段按日期重算区间（Jul12 10:00Z 起）与窗右端真实相交，
    /// 故正确实现同样命中——本窗只做正对照，不作判别。判别窗选 LegacyOnly 的
    /// 次日窗 NextDay（上海 2026-07-13，Jul12 16:00Z ~ Jul13 16:00Z）：
    /// 遗留边界与之仅在 Jul12 16:00Z 相接（半开不相交），旧判定排除；
    /// 正确区间（Jul12 10:00Z ~ Jul13 10:00Z）与之大段相交，必须命中且投影端点
    /// 为日期重算值。反向判别窗 PrevDay（上海 2026-07-11，Jul10 16:00Z ~ Jul11 16:00Z）：
    /// 遗留边界与之仅在 Jul11 16:00Z 相接同样排除，日期候选窗不含 07-13 亦排除，
    /// 两规则同排——只作半开相接对照。详情端点（Map）按存量列投影遗留边界，
    /// 列表端点（MapExpanded）按独立日期重算，两面端点值不同是既有设计事实，
    /// 本用例逐面如实锁定并断言独立日期位两面一致，不倒填为产品缺陷。
    /// </summary>
    [SkippableFact]
    public async Task AllDayIndependentDates_SelectAndRejectAgainstLegacyBounds()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        using var client = Authed(factory, userId);
        var calendarId = await CreateCalendarAsync(client);

        // 直写夹具行：独立日期星期二（07-13），遗留绝对边界存上海星期一（07-12）。
        // 经真实宿主 DbContext 落库，读回仍走真实 HTTP，不绕过查询与投影。
        var fixtureId = await SeedAllDayLegacyBoundsFixtureAsync(factory, userId, calendarId);

        // 纳入判别窗 NextDay：上海 2026-07-13（Jul12 16:00Z ~ Jul13 16:00Z）。
        // 遗留边界终点 Jul12 16:00Z 恰为窗起点，旧边界半开相交排除；
        // 日期重算区间（Jul12 10:00Z ~ Jul13 10:00Z）与本窗大段相交，必须命中。
        // 退化为旧边界判定即在此 RED，退化为按存量端点投影亦在此 RED。
        var nextDay = await client.GetAsync(
            "/api/v1/calendar/events?start=2026-07-12T16:00:00Z&end=2026-07-13T16:00:00Z&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, nextDay.StatusCode);
        var inNextDay = EnumerateListItems(await ReadDataAsync(nextDay));
        var listed = inNextDay.Single(item => item.GetProperty("id").GetGuid() == fixtureId);
        Assert.Equal("2026-07-13", StringOrNull(listed, "allDayStartDate"));
        Assert.Equal("2026-07-14", StringOrNull(listed, "allDayEndDateExclusive"));
        Assert.Equal(
            new DateTimeOffset(2026, 7, 12, 10, 0, 0, TimeSpan.Zero),
            listed.GetProperty("dtStart").GetDateTimeOffset());
        Assert.Equal(
            new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.Zero),
            listed.GetProperty("dtEnd").GetDateTimeOffset());

        // 排除判别窗 LegacyMorning（第二轮 Important）：2026-07-12T00:00Z ~ 09:00Z。
        // 两套边界对照：遗留 [Jul11 16:00Z, Jul12 16:00Z) 与本窗大段相交（旧判定命中）；
        // 重算 [Jul12 10:00Z, Jul13 10:00Z) 自 10:00Z 起，与窗终点 09:00Z 尚差一小时、
        // 完全不交。SQL 候选窗放宽后（Jul10..Jul14）仍含 07-13，行可达展开，
        // 但展开相交为假须排除——按同一事件 ID 断言不返回。
        // 新旧边界并用的退化实现（SQL 按日期放行 + 展开按存量交集，或任一处用遗留端点）
        // 在本窗误命中而 RED，与 NextDay 窗共同封住「只纳不排」退化。
        var legacyMorning = await client.GetAsync(
            "/api/v1/calendar/events?start=2026-07-12T00:00:00Z&end=2026-07-12T09:00:00Z&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, legacyMorning.StatusCode);
        var inLegacyMorning = EnumerateListItems(await ReadDataAsync(legacyMorning));
        Assert.DoesNotContain(inLegacyMorning, item => item.GetProperty("id").GetGuid() == fixtureId);

        // 对照窗 PrevDay：上海 2026-07-11（Jul10 16:00Z ~ Jul11 16:00Z）。
        // 遗留边界起点 Jul11 16:00Z 恰为窗终点，半开相接排除；
        // 日期候选窗（Jul09..Jul13）不含 07-13，正确规则亦排除，两规则同排，
        // 本窗只锁定半开相接面，不作判别（纳入判别面在 NextDay，排除判别面在 LegacyMorning）。
        var prevDay = await client.GetAsync(
            "/api/v1/calendar/events?start=2026-07-10T16:00:00Z&end=2026-07-11T16:00:00Z&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, prevDay.StatusCode);
        var inPrevDay = EnumerateListItems(await ReadDataAsync(prevDay));
        Assert.DoesNotContain(inPrevDay, item => item.GetProperty("id").GetGuid() == fixtureId);

        // 正对照窗 LegacyOnly：上海 2026-07-12（Jul11 16:00Z ~ Jul12 16:00Z）恰为遗留边界整段。
        // 正确区间尾段（Jul12 10:00Z ~ 16:00Z）与本窗相交，须命中；
        // 命中项投影仍为日期重算端点而非遗留端点，锁定展开重算而非存量直传。
        var legacyOnly = await client.GetAsync(
            "/api/v1/calendar/events?start=2026-07-11T16:00:00Z&end=2026-07-12T16:00:00Z&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, legacyOnly.StatusCode);
        var inLegacyOnly = EnumerateListItems(await ReadDataAsync(legacyOnly));
        var listedInLegacy = inLegacyOnly.Single(item => item.GetProperty("id").GetGuid() == fixtureId);
        Assert.Equal(
            new DateTimeOffset(2026, 7, 12, 10, 0, 0, TimeSpan.Zero),
            listedInLegacy.GetProperty("dtStart").GetDateTimeOffset());
        Assert.Equal(
            new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.Zero),
            listedInLegacy.GetProperty("dtEnd").GetDateTimeOffset());

        // 详情读回（Map 路径按存量 DtStart/DtEnd 投影）：独立日期位与列表一致，
        // 绝对边界为夹具遗留存量值（Jul11 16:00Z / Jul12 16:00Z）。
        // 此面差异是既有 Map/MapExpanded 双路径设计事实（详情不重算、列表按日期展开重算），
        // 本用例如实锁定两面各自的绝对边界，不把差异倒填为新断言失败或产品缺陷；
        // 若未来详情路径改为重算，本断言须同步更新（可见的 RED 点而非静默漂移）。
        var detail = await client.GetAsync($"/api/v1/calendar/events/{fixtureId:D}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var readBack = await ReadDataAsync(detail);
        Assert.Equal("2026-07-13", StringOrNull(readBack, "allDayStartDate"));
        Assert.Equal("2026-07-14", StringOrNull(readBack, "allDayEndDateExclusive"));
        Assert.Equal(
            new DateTimeOffset(2026, 7, 11, 16, 0, 0, TimeSpan.Zero),
            readBack.GetProperty("dtStart").GetDateTimeOffset());
        Assert.Equal(
            new DateTimeOffset(2026, 7, 12, 16, 0, 0, TimeSpan.Zero),
            readBack.GetProperty("dtEnd").GetDateTimeOffset());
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

        // Important 3（复审）：同一系列切换前后各取一次发生，补半开端点双排除与窄窗相交。
        // 切换前发生：2026-03-07 09:00 EST = 14:00Z~15:00Z。
        // 切换后发生：2026-03-08 09:00 EDT = 13:00Z~14:00Z。
        // 半开区间 [start, end) 语义：发生终点等于查询起点、发生起点等于查询终点均排除。
        // 只按 title 过滤本系列，逐窗断言该次发生的 localStart 是否出现。
        async Task<bool> ContainsOccurrenceAsync(string start, string end, string expectedLocalStart)
        {
            var response = await client.GetAsync(
                $"/api/v1/calendar/events?start={start}&end={end}&page=1&pageSize=100");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return EnumerateListItems(await ReadDataAsync(response)).Any(item =>
                StringOrNull(item, "title") == "R02 DST nine am"
                && StringOrNull(item, "localStart") == expectedLocalStart);
        }

        // 排除一（终点等于起点）：查询起点恰为切换前发生终点 15:00Z 时，该次不得出现；
        // 窗口内仍含切换后发生（起点 13:00Z 次日），双排除与正对照同窗互证。
        Assert.False(await ContainsOccurrenceAsync(
            "2026-03-07T15:00:00Z", "2026-03-09T00:00:00Z", "2026-03-07T09:00:00"));
        Assert.True(await ContainsOccurrenceAsync(
            "2026-03-07T15:00:00Z", "2026-03-09T00:00:00Z", "2026-03-08T09:00:00"));

        // 排除二（起点等于终点）：查询终点恰为切换后发生起点 13:00Z 时，该次不得出现；
        // 窗口内仍含切换前发生，排除与命中同窗对照。
        Assert.False(await ContainsOccurrenceAsync(
            "2026-03-07T00:00:00Z", "2026-03-08T13:00:00Z", "2026-03-08T09:00:00"));
        Assert.True(await ContainsOccurrenceAsync(
            "2026-03-07T00:00:00Z", "2026-03-08T13:00:00Z", "2026-03-07T09:00:00"));

        // 真实相交窄窗：窗口只切入切换后发生中段（13:30Z ~ 13:45Z，纽约 09:30~09:45 墙钟），
        // 发生虽不在窗内起点出现，半开相交仍须返回该次且投影完整。
        Assert.True(await ContainsOccurrenceAsync(
            "2026-03-08T13:30:00Z", "2026-03-08T13:45:00Z", "2026-03-08T09:00:00"));
        // 切换前真实相交窄窗同理：窗口只切入 14:30Z ~ 14:45Z 中段。
        Assert.True(await ContainsOccurrenceAsync(
            "2026-03-07T14:30:00Z", "2026-03-07T14:45:00Z", "2026-03-07T09:00:00"));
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

    /// <summary>
    /// 直写全天夹具行：独立日期与遗留绝对边界故意相反（复审 Important 2）。
    /// 独立日期 = 2026-07-13（Pacific/Kiritimati），遗留 DtStart/DtEnd 存上海
    /// 2026-07-12 一天边界（Jul11 16:00Z ~ Jul12 16:00Z）。经宿主 DbContext 落库，
    /// 之后全部断言走真实 HTTP 查询与投影，不直接读实体冒充接口证据。
    /// </summary>
    private static async Task<Guid> SeedAllDayLegacyBoundsFixtureAsync(
        WebApplicationFactory<Program> factory, Guid userId, Guid calendarId)
    {
        var fixture = new EventEntity
        {
            Id = Guid.NewGuid(),
            CalendarId = calendarId,
            Uid = $"r02-allday-legacy-{Guid.NewGuid():N}",
            Title = "R02 all-day legacy bounds",
            DtStart = new DateTimeOffset(2026, 7, 11, 16, 0, 0, TimeSpan.Zero),
            DtEnd = new DateTimeOffset(2026, 7, 12, 16, 0, 0, TimeSpan.Zero),
            IsAllDay = true,
            AllDayStartDate = new DateOnly(2026, 7, 13),
            AllDayEndDateExclusive = new DateOnly(2026, 7, 14),
            TimeZoneId = "Pacific/Kiritimati",
            SourceTimeZoneId = "Pacific/Kiritimati",
            Source = "manual",
            Status = "CONFIRMED"
        };
        _ = userId;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        db.Set<EventEntity>().Add(fixture);
        await db.SaveChangesAsync();
        return fixture.Id;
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
