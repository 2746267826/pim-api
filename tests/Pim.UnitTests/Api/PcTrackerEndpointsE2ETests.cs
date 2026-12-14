using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Module.PcTracker.Entities;
using Pim.Module.PcTracker.Services;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// WO-PC-BACKEND-20260930 · PC 记录接口的 HTTP 级验证（真实宿主装配 + 真实路由 + 隔离内存库）。
/// 覆盖 REQ-3（字段名/量纲）、REQ-4（day 桶边界）、REQ-5（建议归日与空闲）、REQ-6（hour 跨日 400）、
/// REQ-7（键鼠范围聚合）。
/// </summary>
public sealed class PcTrackerEndpointsE2ETests
{
    private static readonly DateTime Day = new(2026, 9, 27);

    [Fact]
    public async Task ActivityAnalysis_DifferentBlockMinutesDoNotShareTheAggregateCacheEntry()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);

        // 聚合结果缓存的键包含除 force 外的全部查询参数；本用例从 HTTP 层证明
        // blockMinutes 不同不会命中同一份缓存（review 提出后补的回归）。
        var hour = await GetJsonAsync(client, "/api/v1/pc/activity-analysis?date=2026-09-27&blockMinutes=60");
        var fourHours = await GetJsonAsync(client, "/api/v1/pc/activity-analysis?date=2026-09-27&blockMinutes=240");
        var quarter = await GetJsonAsync(client, "/api/v1/pc/activity-analysis?date=2026-09-27&blockMinutes=15");

        Assert.Equal(60, hour.GetProperty("data").GetProperty("blockMinutes").GetInt32());
        Assert.Equal(24, hour.GetProperty("data").GetProperty("blocks").GetArrayLength());
        Assert.Equal(240, fourHours.GetProperty("data").GetProperty("blockMinutes").GetInt32());
        Assert.Equal(6, fourHours.GetProperty("data").GetProperty("blocks").GetArrayLength());
        Assert.Equal(15, quarter.GetProperty("data").GetProperty("blockMinutes").GetInt32());
        Assert.Equal(96, quarter.GetProperty("data").GetProperty("blocks").GetArrayLength());
    }

    [Fact]
    public async Task HeatmapGrid_HourAcrossDays_Returns400WithExplicitMessage()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);

        // AC-6.1（P-4 方案 a）：跨日 + hour = 400 + 明确文案，不再静默返回起始日单行。
        var response = await client.GetAsync(
            "/api/v1/pc/heatmap/grid?start=2026-09-26&end=2026-09-28&dimension=hour");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        Assert.Equal(400, document.RootElement.GetProperty("code").GetInt32());
        var message = document.RootElement.GetProperty("message").GetString() ?? string.Empty;
        Assert.Contains("hour", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("单日", message);
        Assert.Contains("2026-09-26", message);
        Assert.Contains("2026-09-28", message);
    }

    [Fact]
    public async Task HeatmapGrid_SingleDayHour_StillReturns24BusinessDayBuckets()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);

        var response = await client.GetAsync(
            "/api/v1/pc/heatmap/grid?start=2026-09-27&end=2026-09-27&dimension=hour");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var grid = document.RootElement.GetProperty("data").GetProperty("grid");
        Assert.Equal(1, grid.GetArrayLength());
        var row = grid[0];
        Assert.Equal(24, row.GetArrayLength());
        // AC-6.2：单日 hour 自业务日起点起算。
        Assert.Equal(
            PcTrackerService.GetBusinessDayStartForQuery(Day).ToString("O"),
            row[0].GetProperty("start").GetString());
    }

    [Fact]
    public async Task IntensityFields_AreConsistentAndQuantitativelyUnifiedAcrossEndpoints()
    {
        using var factory = CreateFactory();
        await SeedAsync(factory, db =>
        {
            var dayStart = PcTrackerService.GetBusinessDayStartForQuery(Day);
            db.Set<AwEventEntity>().Add(WindowEvent(dayStart.AddHours(1), 3600, "Code.exe"));
            db.Set<AwEventEntity>().Add(WindowEvent(dayStart.AddHours(2), 900, "Code.exe"));
        });
        var client = await CreateAuthedClientAsync(factory);

        var analysis = await GetJsonAsync(client, "/api/v1/pc/activity-analysis?date=2026-09-27&blockMinutes=60");
        var summary = await GetJsonAsync(client, "/api/v1/pc/summary?date=2026-09-27");
        var grid = await GetJsonAsync(client, "/api/v1/pc/heatmap/grid?start=2026-09-27&end=2026-09-27&dimension=day");
        var hourGrid = await GetJsonAsync(client, "/api/v1/pc/heatmap/grid?start=2026-09-27&end=2026-09-27&dimension=hour");

        // AC-3.1：三个接口强度字段名一致，且都带 intensityMax；旧名 intensityScore 已消失。
        var blocks = analysis.GetProperty("data").GetProperty("blocks");
        var heatmap = summary.GetProperty("data").GetProperty("heatmap");
        var cells = grid.GetProperty("data").GetProperty("grid")[0];
        Assert.Equal(24, blocks.GetArrayLength());
        Assert.Equal(24, heatmap.GetArrayLength());
        Assert.All(blocks.EnumerateArray(), block =>
        {
            Assert.InRange(block.GetProperty("intensityLevel").GetInt32(), 0, 5);
            Assert.Equal(5, block.GetProperty("intensityMax").GetInt32());
            Assert.False(block.TryGetProperty("intensityScore", out _));
        });
        Assert.All(heatmap.EnumerateArray(), bucket =>
        {
            Assert.InRange(bucket.GetProperty("intensityLevel").GetInt32(), 0, 5);
            Assert.Equal(5, bucket.GetProperty("intensityMax").GetInt32());
            Assert.False(bucket.TryGetProperty("intensityScore", out _));
        });
        Assert.All(cells.EnumerateArray(), cell =>
        {
            Assert.InRange(cell.GetProperty("intensityLevel").GetInt32(), 0, 5);
            Assert.Equal(5, cell.GetProperty("intensityMax").GetInt32());
            Assert.True(cell.TryGetProperty("keyPressCount", out _));
            Assert.False(cell.TryGetProperty("intensityScore", out _));
        });
        Assert.All(hourGrid.GetProperty("data").GetProperty("grid")[0].EnumerateArray(), cell =>
        {
            Assert.InRange(cell.GetProperty("intensityLevel").GetInt32(), 0, 5);
            Assert.Equal(5, cell.GetProperty("intensityMax").GetInt32());
            Assert.True(cell.TryGetProperty("keyPressCount", out _));
        });

        // AC-3.2：同一业务日逐小时，activity-analysis 与 summary.heatmap 的档位逐条相同（全量对照）。
        for (var hour = 0; hour < 24; hour++)
        {
            Assert.Equal(
                heatmap[hour].GetProperty("intensityLevel").GetInt32(),
                blocks[hour].GetProperty("intensityLevel").GetInt32());
        }
    }

    [Fact]
    public async Task HeatmapGrid_DayBucketsUseBusinessDayWindowThatFrontendSeesAs0400()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);

        var grid = await GetJsonAsync(client, "/api/v1/pc/heatmap/grid?start=2026-09-21&end=2026-09-23&dimension=day");
        var buckets = grid.GetProperty("data").GetProperty("grid")[0];

        // AC-4.1 / AC-4.3：桶起点 = 业务日起点，前端转 +08:00 后落点为 04:00。
        Assert.Equal(
            PcTrackerService.GetBusinessDayStartForQuery(new DateTime(2026, 9, 21)).ToString("O"),
            buckets[0].GetProperty("start").GetString());
        for (var i = 0; i < buckets.GetArrayLength(); i++)
        {
            var start = DateTimeOffset.Parse(buckets[i].GetProperty("start").GetString()!);
            var end = DateTimeOffset.Parse(buckets[i].GetProperty("end").GetString()!);
            Assert.Equal(4, start.ToOffset(TimeSpan.FromHours(8)).Hour);
            Assert.Equal(TimeSpan.FromHours(24), end - start);
        }
    }

    /// <summary>
    /// WO-PC-BACKEND-20261001 · AC-2.2：内部取数路径（<c>QueryAllDetailRecordsAsync</c>）的调用方
    /// 在参数被拒绝时必须返回 400 + 可读文案，而不是 500。
    /// <para>
    /// 走 <c>/pc/classification/suggestions</c>：该端点的 date 语义是「扫描该业务日」，
    /// 无法从 HTTP 构造出超限跨度（跨度守卫本身由
    /// <c>PcInternalQuerySpanLimitTests</c> 在服务层断言），因此这里验证的是同一段
    /// <c>ArgumentException</c>/<c>FormatException</c> → 400 映射在真实宿主上生效 ——
    /// 修复前该请求是 500（内部服务器错误），修复后是 400 + 具体原因。
    /// </para>
    /// </summary>
    /// <summary>
    /// WO-PC-BACKEND-20261001 · AC-7.1 / AC-7.2：hour 桶的 JSON 里必须带 <c>businessDay</c>，
    /// 且业务日末尾四个桶（本地 00:00–03:59、Start 落在次日 UTC）标的是**本业务日**而不是次日。
    /// <para>用 JSON 断言而不是强类型断言：这样在字段尚未加入响应时用例仍能编译，失败原因是缺字段。</para>
    /// </summary>
    /// <summary>
    /// WO-PC-BACKEND-20261001 · AC-6.1 / AC-6.2：遗留端点 <c>pc/aw/heatmap</c> 已下线（404），
    /// 不再有「仍在服务但 activeMinutes 全 0」的中间态；热力图能力由 <c>heatmap/grid</c> 与
    /// <c>summary.heatmap</c> 承担。
    /// </summary>
    [Fact]
    public async Task AwHeatmapEndpoint_IsRetiredAndReturns404()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);

        var retired = await client.GetAsync("/api/v1/pc/aw/heatmap?start=2026-09-27&end=2026-09-27");
        Assert.Equal(HttpStatusCode.NotFound, retired.StatusCode);

        // 替代端点照常工作（同一业务日的活跃分钟不再全 0）。
        var replacement = await GetJsonAsync(
            client, "/api/v1/pc/heatmap/grid?start=2026-09-27&end=2026-09-27&dimension=hour");
        Assert.Equal(24, replacement.GetProperty("data").GetProperty("grid")[0].GetArrayLength());
    }

    /// <summary>
    /// WO-PC-BACKEND-20261001 · AC-5.1 / AC-5.4：<c>pc/quality</c> 的 <c>tracker-events</c> 组件
    /// 必须把缺数时段以**数组**形式放进 <c>details.missingSegments</c>（每项 <c>startUtc</c>/<c>endUtc</c>），
    /// 消费方不再需要正则解析本地化文案。既有 <c>missingHours</c>/<c>missingHourCount</c> 保留。
    /// </summary>
    [Fact]
    public async Task QualityEndpoint_ExposesMissingSegmentsAsStructuredArray()
    {
        using var factory = CreateFactory();
        var dayStart = PcTrackerService.GetBusinessDayStartForQuery(Day);
        await SeedAsync(factory, db =>
        {
            // 本地 06:00–07:00 与 13:00–17:00 有数据 → 内部空洞 07:00–13:00 + 尾部空白 17:00–次日 04:00。
            db.Set<TrackerEventEntity>().Add(TrackerWindowEvent(dayStart.AddHours(2), 3600, "Code.exe"));
            for (var hour = 9; hour <= 12; hour++)
                db.Set<TrackerEventEntity>().Add(TrackerWindowEvent(dayStart.AddHours(hour), 3600, "Code.exe"));
            db.Set<DaemonHeartbeatEntity>().Add(new DaemonHeartbeatEntity
            {
                DeviceId = "device-1",
                DaemonKind = "windows",
                Version = "1.0.0",
                ServerUrl = "http://127.0.0.1:5858",
                LastSuccessfulUploadAt = new DateTimeOffset(2026, 9, 27, 18, 0, 0, TimeSpan.Zero),
                LastAttemptedUploadAt = new DateTimeOffset(2026, 9, 27, 18, 0, 0, TimeSpan.Zero),
                UploadQueueCount = 0,
                ActivityWatchState = "Available",
                KeyStatsState = "Available",
                StatusJson = "{}",
                ReceivedAt = new DateTimeOffset(2026, 9, 27, 18, 0, 0, TimeSpan.Zero)
            });
        });

        var quality = await GetJsonAsync(await CreateAuthedClientAsync(factory), "/api/v1/pc/quality?date=2026-09-27&force=true");
        var tracker = quality.GetProperty("data").GetProperty("components")
            .EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == "tracker-events");
        var details = tracker.GetProperty("details");

        Assert.True(details.TryGetProperty("missingSegments", out var segments), "details 缺少 missingSegments");
        Assert.Equal(JsonValueKind.Array, segments.ValueKind);
        Assert.Equal(2, segments.GetArrayLength());

        var expected = new[]
        {
            PcTrackerService.GetBusinessDayStartForQuery(Day).AddHours(3),
            PcTrackerService.GetBusinessDayStartForQuery(Day).AddHours(9),
        };
        Assert.Equal(expected[0].ToString("O"), segments[0].GetProperty("startUtc").GetString());
        Assert.Equal(expected[1].ToString("O"), segments[0].GetProperty("endUtc").GetString());
        Assert.All(segments.EnumerateArray(), segment =>
        {
            Assert.EndsWith("+00:00", segment.GetProperty("startUtc").GetString()!);
            Assert.EndsWith("+00:00", segment.GetProperty("endUtc").GetString()!);
        });

        // AC-5.3：既有键保持返回（形状未变，仍是字符串）。
        Assert.Equal(JsonValueKind.String, details.GetProperty("missingHours").ValueKind);
        Assert.Equal(JsonValueKind.String, details.GetProperty("missingHourCount").ValueKind);

        // AC-4.1：issue 文案不再把最早一段说成「最近一次中断」。
        var issue = quality.GetProperty("data").GetProperty("issues")
            .EnumerateArray()
            .Single(i => i.GetProperty("code").GetString() == "tracker-events-missing-hours");
        var issueMessage = issue.GetProperty("message").GetString()!;
        Assert.Contains("最早一段", issueMessage);
        Assert.Contains("最近一段", issueMessage);
        Assert.DoesNotContain("最近一次中断", issueMessage);
    }

    [Fact]
    public async Task HeatmapGridHourBuckets_CarryBusinessDayInJson()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);

        var hour = await GetJsonAsync(client, "/api/v1/pc/heatmap/grid?start=2026-09-27&end=2026-09-27&dimension=hour");
        var cells = hour.GetProperty("data").GetProperty("grid")[0];

        Assert.Equal(24, cells.GetArrayLength());
        Assert.All(cells.EnumerateArray(), cell =>
        {
            Assert.True(cell.TryGetProperty("businessDay", out var businessDay), "hour 桶缺少 businessDay 字段");
            Assert.Equal("2026-09-27", businessDay.GetString());
        });

        // 本地 2026-09-28 00:00–03:59 = UTC 2026-09-27T16:00Z ~ 19:00Z —— 消费方按日历日会算成 9/28。
        var afterLocalMidnight = cells.EnumerateArray()
            .Where(cell =>
            {
                var startUtc = DateTimeOffset.Parse(cell.GetProperty("start").GetString()!).UtcDateTime;
                return startUtc.Date == new DateTime(2026, 9, 27) && startUtc.TimeOfDay >= TimeSpan.FromHours(16);
            })
            .ToList();
        Assert.Equal(4, afterLocalMidnight.Count);
        Assert.All(afterLocalMidnight, cell => Assert.Equal("2026-09-27", cell.GetProperty("businessDay").GetString()));

        // AC-7.3：day 维度同一天的桶给出同一个业务日。
        var day = await GetJsonAsync(client, "/api/v1/pc/heatmap/grid?start=2026-09-27&end=2026-09-27&dimension=day");
        Assert.Equal("2026-09-27", day.GetProperty("data").GetProperty("grid")[0][0].GetProperty("businessDay").GetString());
    }

    [Fact]
    public async Task ClassificationSuggestions_RejectedInputReturns400InsteadOf500()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);

        var response = await client.GetAsync("/api/v1/pc/classification/suggestions?date=not-a-date");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(400, document.RootElement.GetProperty("code").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task ClassificationSuggestions_ScanWholeBusinessDayAndCarryGeneratedForDate()
    {
        using var factory = CreateFactory();
        var dayStart = PcTrackerService.GetBusinessDayStartForQuery(Day);
        await SeedAsync(factory, db =>
        {
            // 前 210 条（升序第一页 = 200 条）都是已知形态的早期记录；
            // 只有最后一条「Mystery.exe」需要建议 —— 旧实现只扫第 1 页时它根本不会出现。
            for (var i = 0; i < 210; i++)
                db.Set<AwEventEntity>().Add(WindowEvent(dayStart.AddMinutes(i * 4), 60, "Code.exe"));
            db.Set<AwEventEntity>().Add(WindowEvent(dayStart.AddHours(20), 1200, "Mystery.exe"));
        });
        var client = await CreateAuthedClientAsync(factory);
        var detail = await GetJsonAsync(
            client, "/api/v1/pc/detail?dateFrom=2026-09-27&dateTo=2026-09-27&view=interpreted&pageSize=1&page=1");
        var totalCount = detail.GetProperty("data").GetProperty("totalCount").GetInt32();
        Assert.True(totalCount > 200, $"扫描输入必须超过旧的 200 条分页上限，实际 totalCount={totalCount}。");

        var suggestions = await GetJsonAsync(client, "/api/v1/pc/classification/suggestions?date=2026-09-27");
        var items = suggestions.GetProperty("data");
        Assert.True(items.GetArrayLength() > 0);
        // AC-5.1：每条建议都带业务日。
        Assert.All(items.EnumerateArray(), item =>
        {
            Assert.True(item.TryGetProperty("generatedForDate", out var date));
            Assert.False(string.IsNullOrWhiteSpace(date.GetString()));
        });
        // AC-5.3（同 AC-1.3）：第一页之外的建议也能被扫到。
        Assert.Contains(items.EnumerateArray(), item =>
            string.Equals(item.GetProperty("clusterKey").GetString(), "app:mystery", StringComparison.OrdinalIgnoreCase));
        // AC-5.2：空闲哨兵不再成为建议簇。
        Assert.DoesNotContain(items.EnumerateArray(), item =>
            (item.GetProperty("clusterKey").GetString() ?? string.Empty).Contains("__idle__", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task KeystatsRangeEndpoint_IsShapedLikeTheSingleDayKeystatsAndMatchesPerDayAggregate()
    {
        using var factory = CreateFactory();
        await SeedAsync(factory, db =>
        {
            for (var i = 0; i < 30; i++)
            {
                var day = new DateTime(2026, 8, 1).AddDays(i);
                var row = new KeystatsDailyEntity
                {
                    DeviceId = "device-1",
                    SnapshotDate = day,
                    KeyPresses = 1000 + i,
                    LeftClicks = 10 + i,
                    RightClicks = 4,
                    MiddleClicks = 2,
                    SideBackClicks = 1,
                    SideForwardClicks = 1,
                    ScrollDistance = 50 + i,
                    PeakKps = 3 + (i % 5),
                    PeakCps = 2 + (i % 3),
                    CreatedAt = new DateTimeOffset(day, TimeSpan.Zero).AddHours(12)
                };
                row.KeyCounts.Add(new KeystatsKeyCountEntity { KeyName = "A", Count = 600 + i });
                row.KeyCounts.Add(new KeystatsKeyCountEntity { KeyName = "B", Count = 400 });
                db.Set<KeystatsDailyEntity>().Add(row);
            }
        });
        var client = await CreateAuthedClientAsync(factory);

        var range = await GetJsonAsync(client, "/api/v1/pc/aggregation/keystats?start=2026-08-01&end=2026-08-30");
        var data = range.GetProperty("data");

        // AC-7.3：字段与单日版 summary.keystats 同构（同名同量纲）。
        foreach (var field in new[]
                 {
                     "keyPressCounts", "topKeys", "leftClicks", "middleClicks", "rightClicks",
                     "scrollDistance", "peakKps", "peakCps", "totalKeyPresses", "totalClicks"
                 })
        {
            Assert.True(data.TryGetProperty(field, out _), $"范围响应缺少字段 {field}");
        }

        var summary = await GetJsonAsync(client, "/api/v1/pc/summary?date=2026-08-01");
        var single = summary.GetProperty("data").GetProperty("keystats");
        // AC-7.3：范围响应是单日版的超集，前端可直接复用同一组件（含 keyPresses / 侧键 / mouseDistance）。
        Assert.All(new[]
            {
                "keyPressCounts", "topKeys", "leftClicks", "middleClicks", "rightClicks", "scrollDistance",
                "peakKps", "peakCps", "keyPresses", "sideBackClicks", "sideForwardClicks", "mouseDistance"
            },
            field => Assert.True(single.TryGetProperty(field, out _), $"单日响应缺少字段 {field}"));
        Assert.All(new[]
            {
                "keyPresses", "sideBackClicks", "sideForwardClicks", "mouseDistance"
            },
            field => Assert.True(data.TryGetProperty(field, out _), $"范围响应缺少字段 {field}"));
        Assert.Equal(data.GetProperty("totalKeyPresses").GetInt32(), data.GetProperty("keyPresses").GetInt32());

        // AC-7.1：范围结果 = 逐日单日 summary.keystats 的聚合（逐键 + 各计数）。
        var expectedKeys = 0;
        var expectedLeft = 0;
        var expectedMiddle = 0;
        var expectedRight = 0;
        var expectedClicks = 0;
        var expectedA = 0;
        var expectedB = 0;
        for (var i = 0; i < 30; i++)
        {
            var day = new DateTime(2026, 8, 1).AddDays(i);
            var perDay = await GetJsonAsync(client, $"/api/v1/pc/summary?date={day:yyyy-MM-dd}");
            var keystats = perDay.GetProperty("data").GetProperty("keystats");
            expectedKeys += keystats.GetProperty("keyPresses").GetInt32();
            expectedLeft += keystats.GetProperty("leftClicks").GetInt32();
            expectedMiddle += keystats.GetProperty("middleClicks").GetInt32();
            expectedRight += keystats.GetProperty("rightClicks").GetInt32();
            expectedClicks += keystats.GetProperty("totalClicks").GetInt32();
            expectedA += keystats.GetProperty("keyPressCounts").GetProperty("A").GetInt32();
            expectedB += keystats.GetProperty("keyPressCounts").GetProperty("B").GetInt32();
        }

        Assert.Equal(expectedKeys, data.GetProperty("totalKeyPresses").GetInt32());
        Assert.Equal(expectedLeft, data.GetProperty("leftClicks").GetInt32());
        Assert.Equal(expectedMiddle, data.GetProperty("middleClicks").GetInt32());
        Assert.Equal(expectedRight, data.GetProperty("rightClicks").GetInt32());
        Assert.Equal(expectedClicks, data.GetProperty("totalClicks").GetInt32());
        Assert.Equal(expectedA, data.GetProperty("keyPressCounts").GetProperty("A").GetInt32());
        Assert.Equal(expectedB, data.GetProperty("keyPressCounts").GetProperty("B").GetInt32());
    }

    [Fact]
    public async Task KeystatsRangeEndpoint_EmptyRangeReturnsZerosNotAnError()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);

        var range = await GetJsonAsync(client, "/api/v1/pc/aggregation/keystats?start=2026-08-01&end=2026-08-05");
        var data = range.GetProperty("data");
        Assert.Equal(0, data.GetProperty("totalKeyPresses").GetInt32());
        Assert.Equal(0, data.GetProperty("totalClicks").GetInt32());
        Assert.Empty(data.GetProperty("keyPressCounts").EnumerateObject());
    }

    /// <summary>
    /// 创建带 Bearer 的客户端：/api/v1/pc 的读组自 2026-10 起要求鉴权（修复匿名可读），
    /// 测试用隔离夹具落用户后走真实登录拿 token。
    /// </summary>
    private static async Task<HttpClient> CreateAuthedClientAsync(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        var username = $"pc-e2e-{Guid.NewGuid():N}"[..24];
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, username);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return client;
    }

    // ===== P03 电脑与浏览器活动验收接线首片（同版隔离读回）=====
    // 本组用例锁定前端接线依赖的服务端语义（契约 blob
    // 0bfb40659b2701da00391fb0931a715ae415b226 不变）：
    // 1) 默认多设备累计：两台设备的窗口事件与浏览器站点数据在同一业务日汇总到同一结果；
    // 2) 业务日窗口：日历日凌晨 00:00–03:59（上海）归前一业务日，summary 按业务日读回；
    // 3) 浏览器断开读回：tracker/health/latest 与按设备健康查询返回 browserConnected /
    //    browserHeartbeatAgeSeconds，供页面展示「最后心跳」。
    // 单设备筛选（summary/aggr/browser 端点尚无 deviceId 参数）不在本组断言内：
    // 该能力待最小契约变更获授权后另行验证，本组只钉住当前累计口径不被误读为单机结果。

    [Fact]
    public async Task P03_Summary_BusinessDayWindowIncludesNextCalendarEarlyMorning()
    {
        using var factory = CreateFactory();
        var dayStart = PcTrackerService.GetBusinessDayStartForQuery(Day);
        await SeedAsync(factory, db =>
        {
            // 业务日 2026-09-27 = 上海 [09-27 04:00, 09-28 04:00)。
            db.Set<TrackerEventEntity>().Add(TrackerWindowEvent(dayStart.AddHours(1), 3600, "Early.exe"));
            // 上海 09-28 02:00（日历日已翻页，业务日仍属 09-27）
            db.Set<TrackerEventEntity>().Add(TrackerWindowEvent(dayStart.AddHours(22), 3600, "LateNight.exe"));
        });
        var client = await CreateAuthedClientAsync(factory);

        var inWindow = await GetJsonAsync(client, "/api/v1/pc/summary?date=2026-09-27");
        var apps = inWindow.GetProperty("data").GetProperty("timeline").EnumerateArray()
            .Select(t => t.GetProperty("appName").GetString())
            .ToList();
        Assert.Contains("Early.exe", apps);
        Assert.Contains("LateNight.exe", apps);

        // 归到次一业务日查询时两条都不出现（窗口左闭右开，不重复计入）。
        var nextDay = await GetJsonAsync(client, "/api/v1/pc/summary?date=2026-09-28");
        var nextApps = nextDay.GetProperty("data").GetProperty("timeline").EnumerateArray()
            .Select(t => t.GetProperty("appName").GetString())
            .ToList();
        Assert.DoesNotContain("Early.exe", nextApps);
        Assert.DoesNotContain("LateNight.exe", nextApps);
    }

    [Fact]
    public async Task P03_Summary_DefaultsToCumulativeAcrossDevices()
    {
        using var factory = CreateFactory();
        var dayStart = PcTrackerService.GetBusinessDayStartForQuery(Day);
        await SeedAsync(factory, db =>
        {
            db.Set<TrackerEventEntity>().Add(TrackerWindowEvent(dayStart.AddHours(2), 3600, "DeviceOneApp.exe"));
            db.Set<TrackerEventEntity>().Add(TrackerWindowEventForDevice(dayStart.AddHours(5), 3600, "DeviceTwoApp.exe", "device-2"));
        });
        var client = await CreateAuthedClientAsync(factory);

        // 无筛选参数即多设备累计：两台设备的应用同属 09-27 的时间线（钉住「默认累计」口径，
        // 避免页面把该结果误标成单台设备读数）。
        var summary = await GetJsonAsync(client, "/api/v1/pc/summary?date=2026-09-27");
        var apps = summary.GetProperty("data").GetProperty("timeline").EnumerateArray()
            .Select(t => t.GetProperty("appName").GetString())
            .ToList();
        Assert.Contains("DeviceOneApp.exe", apps);
        Assert.Contains("DeviceTwoApp.exe", apps);
    }

    [Fact]
    public async Task P03_BrowserUploadTwoDevices_SummaryTimelineDailyReadBackCumulative()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);
        var startMs = new DateTimeOffset(2026, 9, 27, 2, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        // 两台设备分别经真实上传通道写入不同站点（真实路由 + 写入读回）。
        var first = await PostJsonAsync(client, "/api/v1/pc/browser-tt/upload", new
        {
            deviceId = "device-a",
            events = new object[]
            {
                new { kind = "focus", host = "a.example.com", startMs, endMs = startMs + 3_600_000L, date = "2026-09-27" },
                new { kind = "tick", host = "a.example.com", startMs, durationMs = 1_800_000L, date = "2026-09-27" },
            }
        });
        Assert.Equal(2, first.GetProperty("data").GetInt32());
        var second = await PostJsonAsync(client, "/api/v1/pc/browser-tt/upload", new
        {
            deviceId = "device-b",
            events = new object[]
            {
                new { kind = "focus", host = "b.example.com", startMs = startMs + 7_200_000L, endMs = startMs + 14_400_000L, date = "2026-09-27" },
                new { kind = "tick", host = "b.example.com", startMs = startMs + 7_200_000L, durationMs = 3_600_000L, date = "2026-09-27" },
            }
        });
        Assert.Equal(2, second.GetProperty("data").GetInt32());

        var summary = await GetJsonAsync(client, "/api/v1/pc/browser-tt/summary?date=2026-09-27");
        var data = summary.GetProperty("data");
        Assert.Equal(3_600_000L + 7_200_000L, data.GetProperty("totalFocusMs").GetInt64());
        Assert.Equal(2, data.GetProperty("siteCount").GetInt32());
        var hosts = data.GetProperty("topHosts").EnumerateArray()
            .Select(h => h.GetProperty("host").GetString())
            .ToList();
        Assert.Contains("a.example.com", hosts);
        Assert.Contains("b.example.com", hosts);

        var timeline = await GetJsonAsync(client, "/api/v1/pc/browser-tt/timeline?date=2026-09-27");
        var timelineHosts = timeline.GetProperty("data").EnumerateArray()
            .Select(t => t.GetProperty("host").GetString())
            .ToList();
        Assert.Contains("a.example.com", timelineHosts);
        Assert.Contains("b.example.com", timelineHosts);

        var daily = await GetJsonAsync(client, "/api/v1/pc/browser-tt/daily?from=2026-09-27&to=2026-09-27");
        var dailyRows = daily.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(2, dailyRows.Count);
        Assert.Equal(10_800_000L, dailyRows.Sum(r => r.GetProperty("focusMs").GetInt64()));
    }

    [Fact]
    public async Task P03_TrackerHealthLatestAndByDevice_ReadBackBrowserDisconnect()
    {
        using var factory = CreateFactory();
        var reportedAt = new DateTimeOffset(2026, 9, 27, 10, 0, 0, TimeSpan.Zero);
        await SeedAsync(factory, db =>
        {
            db.Set<TrackerHealthEntity>().Add(new TrackerHealthEntity
            {
                DeviceId = "device-a",
                BrowserConnected = true,
                BrowserHeartbeatAgeSeconds = 30,
                ReportedAt = reportedAt.AddMinutes(-10),
                CreatedAt = reportedAt.AddMinutes(-10),
                UpdatedAt = reportedAt.AddMinutes(-10),
            });
            db.Set<TrackerHealthEntity>().Add(new TrackerHealthEntity
            {
                DeviceId = "device-b",
                BrowserConnected = false,
                BrowserHeartbeatAgeSeconds = 3600,
                ReportedAt = reportedAt,
                CreatedAt = reportedAt,
                UpdatedAt = reportedAt,
            });
        });
        var client = await CreateAuthedClientAsync(factory);

        // latest 取最近上报的一台：断开状态与心跳年龄须原样读回，
        // 页面据此算「最后心跳 = reportedAt − browserHeartbeatAgeSeconds」。
        var latest = await GetJsonAsync(client, "/api/v1/pc/tracker/health/latest");
        var latestData = latest.GetProperty("data");
        Assert.Equal("device-b", latestData.GetProperty("deviceId").GetString());
        Assert.False(latestData.GetProperty("browserConnected").GetBoolean());
        Assert.Equal(3600, latestData.GetProperty("browserHeartbeatAgeSeconds").GetDouble());

        var byDevice = await GetJsonAsync(client, "/api/v1/pc/tracker/health?deviceId=device-a");
        var deviceData = byDevice.GetProperty("data");
        Assert.Equal("device-a", deviceData.GetProperty("deviceId").GetString());
        Assert.True(deviceData.GetProperty("browserConnected").GetBoolean());
    }

    /// <summary>每个 factory 绑定一个固定的内存库名（名字必须在所有 scope 间稳定，否则各 scope 各建一个库）。</summary>
    private static WebApplicationFactory<Program> CreateFactory()
    {
        var databaseName = $"pc-e2e-{Guid.NewGuid():N}";
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("DisableHangfire", "true").UseSetting("Database:Migrations:FailFast", "false");
            b.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            // Q01 / e377：公开注册已移除；本文件用隔离夹具落用户后走真实登录。
            b.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<PimDbContext>));
                if (descriptor is not null) services.Remove(descriptor);
                services.AddDbContext<PimDbContext>(o => o.UseInMemoryDatabase(databaseName));
            });
        });
    }

    private static async Task SeedAsync(WebApplicationFactory<Program> factory, Action<PimDbContext> seed)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> PostJsonAsync(HttpClient client, string url, object body)
    {
        var response = await client.PostAsJsonAsync(url, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    // ===== /api/v1/pc/categories 路由歧义修复回归（2026-10）=====
    // 历史：readGroup 与 catRead/catWrite 把 GET/POST /categories 各注册了两遍
    //（裸路径 vs 组根 "/"），运行时路由匹配抛 AmbiguousMatchException → 一律 500。
    // 修复：GET 保留扁平规则列表，冗余树形 GET 删除（/tree 是唯一树读入口）；
    // POST 归树形保存（web 分类页），扁平规则保存迁移到 /app-category-rules。
    // 以下用例锁住：裸路径与尾斜杠两种形态都必须正常工作且数据一致。

    [Fact]
    public async Task Categories_Get_BareAndTrailingSlash_ReturnIdenticalFlatRules()
    {
        using var factory = CreateFactory();
        await SeedAsync(factory, db => db.Set<AppCategoryEntity>().Add(new AppCategoryEntity
        {
            Id = Guid.NewGuid(),
            AppPattern = "code.exe",
            CategoryName = "开发",
            Color = "#2563eb",
            Priority = 10
        }));

        var bare = await GetJsonAsync(await CreateAuthedClientAsync(factory), "/api/v1/pc/categories");
        var slash = await GetJsonAsync(await CreateAuthedClientAsync(factory), "/api/v1/pc/categories/");

        // 两种形态必须等价（修复前两者都 500 AmbiguousMatchException）。
        // 只比 data：包络里的 timestamp 是每次请求生成的，本就不应相同。
        Assert.Equal(bare.GetProperty("data").GetRawText(), slash.GetProperty("data").GetRawText());
        var rule = Assert.Single(bare.GetProperty("data").EnumerateArray());
        Assert.Equal("code.exe", rule.GetProperty("appPattern").GetString());
        Assert.Equal("开发", rule.GetProperty("categoryName").GetString());
        Assert.Equal("#2563eb", rule.GetProperty("color").GetString());
        Assert.Equal(10, rule.GetProperty("priority").GetInt32());
    }

    [Fact]
    public async Task Categories_Post_TreeSave_BareAndTrailingSlash_RoundTrip()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);

        // 裸路径：新建根分类（web「新建分类」语义）
        var created = await PostJsonAsync(client, "/api/v1/pc/categories", new
        {
            name = "开发",
            color = "#3b82f6",
            productivity = "productive",
            sortOrder = 1
        });
        var parentId = created.GetProperty("data").GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(parentId));
        Assert.Equal("开发", created.GetProperty("data").GetProperty("name").GetString());
        Assert.Equal("productive", created.GetProperty("data").GetProperty("productivity").GetString());

        // 尾斜杠：添加子分类（web「添加子分类」语义）
        var child = await PostJsonAsync(await CreateAuthedClientAsync(factory), "/api/v1/pc/categories/", new
        {
            name = "子分类",
            parentId = parentId,
            color = "#111827",
            productivity = "neutral",
            sortOrder = 2
        });
        Assert.Equal(parentId, child.GetProperty("data").GetProperty("parentId").GetString());
        Assert.Equal("子分类", child.GetProperty("data").GetProperty("name").GetString());

        // 树上可见：根节点带子节点
        var tree = await GetJsonAsync(client, "/api/v1/pc/categories/tree");
        var root = tree.GetProperty("data").EnumerateArray()
            .Single(n => n.GetProperty("id").GetString() == parentId);
        Assert.Equal("开发", root.GetProperty("name").GetString());
        Assert.Equal("子分类", root.GetProperty("children")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task AppCategoryRules_Post_SavesFlatRuleAndShowsInCategories()
    {
        using var factory = CreateFactory();
        var client = await CreateAuthedClientAsync(factory);

        // 扁平规则保存（原 POST /categories 语义，迁移后的新路径；MCP create_category 走这里）
        var created = await PostJsonAsync(client, "/api/v1/pc/app-category-rules", new
        {
            appPattern = "idea64.exe",
            categoryName = "开发",
            color = "#2563eb",
            priority = 5
        });
        var rule = created.GetProperty("data");
        Assert.False(rule.GetProperty("id").GetString() is null);
        Assert.Equal("idea64.exe", rule.GetProperty("appPattern").GetString());
        Assert.Equal(5, rule.GetProperty("priority").GetInt32());

        // 往返：扁平列表可见
        var list = await GetJsonAsync(client, "/api/v1/pc/categories");
        var saved = list.GetProperty("data").EnumerateArray()
            .Single(r => r.GetProperty("appPattern").GetString() == "idea64.exe");
        Assert.Equal("开发", saved.GetProperty("categoryName").GetString());
    }

    private static TrackerEventEntity TrackerWindowEvent(DateTimeOffset timestamp, double duration, string appName) => new()
    {
        Id = Random.Shared.NextInt64(1, long.MaxValue),
        DeviceId = "device-1",
        Timestamp = timestamp,
        Duration = duration,
        EventType = "window",
        AppName = appName,
        RawJson = "{}",
        Date = timestamp.UtcDateTime.Date
    };

    private static TrackerEventEntity TrackerWindowEventForDevice(DateTimeOffset timestamp, double duration, string appName, string deviceId) => new()
    {
        Id = Random.Shared.NextInt64(1, long.MaxValue),
        DeviceId = deviceId,
        Timestamp = timestamp,
        Duration = duration,
        EventType = "window",
        AppName = appName,
        RawJson = "{}",
        Date = timestamp.UtcDateTime.Date
    };

    private static AwEventEntity WindowEvent(DateTimeOffset timestamp, double duration, string appName) => new()
    {
        Id = Random.Shared.NextInt64(1, long.MaxValue),
        DeviceId = "device-1",
        Timestamp = timestamp,
        Duration = duration,
        EventType = "window",
        AppName = appName,
        AppNameNormalized = AppNameNormalizer.Normalize(appName),
        WindowTitle = "A",
        DataJson = "{}"
    };
}
