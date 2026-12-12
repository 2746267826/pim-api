using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Data;
using Pim.Module.Mobile.DTOs;
using Pim.Module.Mobile.Entities;
using Pim.Module.Mobile.Services;
using Xunit;

namespace Pim.UnitTests.Mobile;

public sealed class MobileAnalyticsQueryServiceTests
{
    [Fact]
    public void Normalize_DefaultsToLastSevenBeijingDays()
    {
        var now = DateTimeOffset.Parse("2026-07-08T10:00:00Z");
        var service = new MobileAnalyticsQueryService(MobileTestHelpers.Time(now));

        var query = service.Normalize(new MobileAnalyticsQueryRequest());

        Assert.Equal("Asia/Shanghai", query.Range.Timezone);
        Assert.Equal("2026-07-02", query.Range.LocalStartDate);
        Assert.Equal("2026-07-08", query.Range.LocalEndDate);
        // Important 5：默认窗业务日边界为 04:00 本地时刻（UTC 前一日 20:00），不再是本地零点
        Assert.Equal(DateTimeOffset.Parse("2026-07-01T20:00:00Z"), query.Range.RangeStartUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-07-08T20:00:00Z"), query.Range.RangeEndUtc);
        Assert.False(query.IncludeSystemNoise);
        Assert.Equal(1, query.MinDurationSeconds);
        Assert.Equal(1, query.Page);
        Assert.Equal(50, query.PageSize);
    }

    [Fact]
    public void Normalize_ClampsPageSizeAndKeepsFilters()
    {
        var now = DateTimeOffset.Parse("2026-07-08T10:00:00Z");
        var service = new MobileAnalyticsQueryService(MobileTestHelpers.Time(now));

        var query = service.Normalize(new MobileAnalyticsQueryRequest(
            RangeStartUtc: DateTimeOffset.Parse("2026-07-01T00:00:00Z"),
            RangeEndUtc: DateTimeOffset.Parse("2026-07-02T00:00:00Z"),
            Timezone: "Asia/Shanghai",
            DeviceId: "phone-main",
            LifeCategory: MobileLifeCategories.Chat,
            PackageName: "com.tencent.mobileqq",
            Source: "events",
            IncludeSystemNoise: true,
            MinDurationSeconds: 0,
            Granularity: "15m",
            Cursor: "cursor",
            Page: 2,
            PageSize: 999));

        Assert.Equal(DateTimeOffset.Parse("2026-07-01T00:00:00Z"), query.Range.RangeStartUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-07-02T00:00:00Z"), query.Range.RangeEndUtc);
        Assert.True(query.IncludeSystemNoise);
        Assert.Equal(0, query.MinDurationSeconds);
        Assert.Equal(2, query.Page);
        Assert.Equal(200, query.PageSize);
        Assert.Equal("15m", query.Granularity);
        Assert.Equal("cursor", query.Cursor);
        Assert.Equal("phone-main", query.DeviceId);
        Assert.Equal("聊天", query.LifeCategory);
    }

    // P02 具名读回归档：上海 04:00 业务日窗必须与 Web businessDay 逐刻一致（[D 04:00, D+1 04:00)）。
    // Web 以 RangeStartUtc/RangeEndUtc 传入时服务端不得再按自然日改窗；Local 日期标签按业务日窗回读。
    [Fact]
    public void Normalize_BusinessDayWindowFromWeb_Keeps04ShanghaiCut()
    {
        // 业务日 2026-12-12 = [2026-12-11T20:00:00Z, 2026-12-12T20:00:00Z)（04:00 CST 起算）
        var now = DateTimeOffset.Parse("2026-12-12T08:00:00Z");
        var service = new MobileAnalyticsQueryService(MobileTestHelpers.Time(now));

        var query = service.Normalize(new MobileAnalyticsQueryRequest(
            RangeStartUtc: DateTimeOffset.Parse("2026-12-11T20:00:00Z"),
            RangeEndUtc: DateTimeOffset.Parse("2026-12-12T20:00:00Z"),
            Timezone: "Asia/Shanghai"));

        Assert.Equal(DateTimeOffset.Parse("2026-12-11T20:00:00Z"), query.Range.RangeStartUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-12-12T20:00:00Z"), query.Range.RangeEndUtc);
        Assert.Equal("Asia/Shanghai", query.Range.Timezone);
        // Important 5：04:00 业务日标签须按业务日归属（窗口起点上海 12-12 04:00 归业务日 12-12，
        // 窗口末端前一刻上海 12-13 03:59 仍归业务日 12-12），不得按自然日拆成两天。
        Assert.Equal("2026-12-12", query.Range.LocalStartDate);
        Assert.Equal("2026-12-12", query.Range.LocalEndDate);
    }

    [Fact]
    public void Normalize_FilterParamsDefaultToNoDeviceAllCategoryExcludeNoise()
    {
        var now = DateTimeOffset.Parse("2026-12-12T08:00:00Z");
        var service = new MobileAnalyticsQueryService(MobileTestHelpers.Time(now));

        var query = service.Normalize(new MobileAnalyticsQueryRequest(
            RangeStartUtc: DateTimeOffset.Parse("2026-12-11T20:00:00Z"),
            RangeEndUtc: DateTimeOffset.Parse("2026-12-12T20:00:00Z"),
            Timezone: "Asia/Shanghai"));

        // 未传筛选 = 全部设备累计、分类不限、默认排除系统噪声（与 Web 默认开关一致）
        Assert.Null(query.DeviceId);
        Assert.Null(query.LifeCategory);
        Assert.Null(query.PackageName);
        Assert.False(query.IncludeSystemNoise);
    }

    // 评审 6314214257 Important 2 具名回归：默认七天窗必须按 BusinessDayOf(now) 锚定，
    // 上海 03:59 仍属于前一业务日（12-12），而不是本地自然日 12-13。
    // 同时用真实样本读回最早一天，证明窗起点 12-06 04:00 的样本确实进入默认范围。
    [Fact]
    public async Task Normalize_DefaultWindowAtShanghai0359_AnchorsCurrentBusinessDay_AndReadsEarliestSample()
    {
        var now = DateTimeOffset.Parse("2026-12-12T19:59:00Z"); // Asia/Shanghai 2026-12-13 03:59
        await using var db = MobileTestHelpers.CreateDb();
        SeedUsageSession(
            db,
            "com.example.earliest",
            DateTimeOffset.Parse("2026-12-05T20:00:00Z"), // 业务日 12-06 04:00
            DateTimeOffset.Parse("2026-12-05T20:30:00Z"));
        SeedUsageSession(
            db,
            "com.example.before-window",
            DateTimeOffset.Parse("2026-12-05T19:30:00Z"),
            DateTimeOffset.Parse("2026-12-05T19:59:00Z"));
        await db.SaveChangesAsync();

        var service = new MobileAnalyticsQueryService(MobileTestHelpers.Time(now));
        var query = service.Normalize(new MobileAnalyticsQueryRequest());

        Assert.Equal("Asia/Shanghai", query.Range.Timezone);
        Assert.Equal(DateTimeOffset.Parse("2026-12-05T20:00:00Z"), query.Range.RangeStartUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-12-12T20:00:00Z"), query.Range.RangeEndUtc);
        Assert.Equal("2026-12-06", query.Range.LocalStartDate);
        Assert.Equal("2026-12-12", query.Range.LocalEndDate);

        var aggregation = CreateAggregation(db, service, now);
        var request = new MobileAnalyticsQueryRequest(
            query.Range.RangeStartUtc,
            query.Range.RangeEndUtc,
            query.Range.Timezone);
        var overview = await aggregation.GetOverviewAsync(request, CancellationToken.None);
        var heatmap = await aggregation.GetHeatmapAsync(request, CancellationToken.None);

        Assert.Equal(1800, overview.TotalForegroundSeconds);
        Assert.Equal("2026-12-06", overview.HighestUseLocalDate);
        Assert.Contains(
            heatmap,
            bucket => bucket.LocalDate == "2026-12-06"
                && bucket.LocalHour == 4
                && bucket.ForegroundSeconds == 1800);
    }

    // 评审 6314214257 Important 2 另一侧：上海 04:00 起默认窗前移一日（12-07..12-13），
    // 12-07 04:00 的真实样本可读回，04:00 前一刻的样本不属于新窗。
    [Fact]
    public async Task Normalize_DefaultWindowAtShanghai0400_MovesToNextBusinessDay_AndReadsEarliestSample()
    {
        var now = DateTimeOffset.Parse("2026-12-12T20:00:00Z"); // Asia/Shanghai 2026-12-13 04:00
        await using var db = MobileTestHelpers.CreateDb();
        SeedUsageSession(
            db,
            "com.example.earliest",
            DateTimeOffset.Parse("2026-12-06T20:00:00Z"), // 业务日 12-07 04:00
            DateTimeOffset.Parse("2026-12-06T20:30:00Z"));
        SeedUsageSession(
            db,
            "com.example.before-window",
            DateTimeOffset.Parse("2026-12-06T19:30:00Z"),
            DateTimeOffset.Parse("2026-12-06T19:59:00Z"));
        await db.SaveChangesAsync();

        var service = new MobileAnalyticsQueryService(MobileTestHelpers.Time(now));
        var query = service.Normalize(new MobileAnalyticsQueryRequest());

        Assert.Equal("Asia/Shanghai", query.Range.Timezone);
        Assert.Equal(DateTimeOffset.Parse("2026-12-06T20:00:00Z"), query.Range.RangeStartUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-12-13T20:00:00Z"), query.Range.RangeEndUtc);
        Assert.Equal("2026-12-07", query.Range.LocalStartDate);
        Assert.Equal("2026-12-13", query.Range.LocalEndDate);

        var aggregation = CreateAggregation(db, service, now);
        var request = new MobileAnalyticsQueryRequest(
            query.Range.RangeStartUtc,
            query.Range.RangeEndUtc,
            query.Range.Timezone);
        var overview = await aggregation.GetOverviewAsync(request, CancellationToken.None);
        var heatmap = await aggregation.GetHeatmapAsync(request, CancellationToken.None);

        Assert.Equal(1800, overview.TotalForegroundSeconds);
        Assert.Equal("2026-12-07", overview.HighestUseLocalDate);
        Assert.Contains(
            heatmap,
            bucket => bucket.LocalDate == "2026-12-07"
                && bucket.LocalHour == 4
                && bucket.ForegroundSeconds == 1800);
    }

    // 评审 6314214257 Minor 2 具名回归：同设备、同应用但起始本地小时不同的两条 fallback 汇总。
    // 当前读路径按 (DeviceId, Package, 本地小时起点) 去重，因此两条都保留；总时长用设备窗口
    // 并集封顶（20:50–22:10 = 4800 秒），小时桶 21 点被 3600 秒上限裁剪并带 hour_overflow。
    // NOT-VERIFIED：现有数据没有隔离证据能证明两条跨小时汇总是否来自同一次原始上报；
    // 若其实是一次上报，正确总额应为 3600 秒。语义未验证前不得自行“去重”猜测产品行为。
    [Fact]
    public async Task FallbackSummaries_SameDeviceAppDifferentStartHoursOverlap_CurrentUnionCapPinned_CrossHourIdentityNotVerified()
    {
        var now = DateTimeOffset.Parse("2026-12-08T10:00:00Z");
        await using var db = MobileTestHelpers.CreateDb();
        SeedFallbackSummary(
            db,
            "com.example.overlap",
            DateTimeOffset.Parse("2026-12-06T12:50:00Z"), // Asia/Shanghai 20:50
            DateTimeOffset.Parse("2026-12-06T13:50:00Z"),
            3600);
        SeedFallbackSummary(
            db,
            "com.example.overlap",
            DateTimeOffset.Parse("2026-12-06T13:10:00Z"), // Asia/Shanghai 21:10
            DateTimeOffset.Parse("2026-12-06T14:10:00Z"),
            3600);
        await db.SaveChangesAsync();

        var timeProvider = MobileTestHelpers.Time(now);
        var queryService = new MobileAnalyticsQueryService(timeProvider);
        var aggregation = new MobileUsageAggregationService(
            db,
            MobileTestHelpers.CurrentUser(),
            queryService,
            new MobileUsageGoalService(db, MobileTestHelpers.CurrentUser(), timeProvider),
            timeProvider);
        var request = new MobileAnalyticsQueryRequest(
            DateTimeOffset.Parse("2026-12-06T12:00:00Z"),
            DateTimeOffset.Parse("2026-12-06T15:00:00Z"),
            "Asia/Shanghai");

        var overview = await aggregation.GetOverviewAsync(request, CancellationToken.None);
        var heatmap = await aggregation.GetHeatmapAsync(request, CancellationToken.None);

        Assert.Equal(4800, overview.TotalForegroundSeconds);
        var hour21 = Assert.Single(heatmap.Where(bucket => bucket.LocalDate == "2026-12-06" && bucket.LocalHour == 21));
        Assert.Equal(3600, hour21.ForegroundSeconds);
        Assert.Contains("hour_overflow", hour21.QualityFlags);
        Assert.Equal(4800, heatmap.Sum(bucket => bucket.ForegroundSeconds));
    }

    private static MobileUsageAggregationService CreateAggregation(
        PimDbContext db,
        MobileAnalyticsQueryService queryService,
        DateTimeOffset now)
    {
        var timeProvider = MobileTestHelpers.Time(now);
        return new MobileUsageAggregationService(
            db,
            MobileTestHelpers.CurrentUser(),
            queryService,
            new MobileUsageGoalService(db, MobileTestHelpers.CurrentUser(), timeProvider),
            timeProvider);
    }

    private static void SeedUsageSession(
        PimDbContext db,
        string packageName,
        DateTimeOffset start,
        DateTimeOffset end)
    {
        db.Set<MobileUsageSessionEntity>().Add(new MobileUsageSessionEntity
        {
            UserId = MobileTestHelpers.UserId,
            DeviceId = "phone-main",
            PackageName = packageName,
            StartUtc = start,
            EndUtc = end,
            DurationMs = (long)(end - start).TotalMilliseconds,
            QualityFlagsJson = "[]",
            CreatedAt = start
        });
    }

    private static void SeedFallbackSummary(
        PimDbContext db,
        string packageName,
        DateTimeOffset start,
        DateTimeOffset end,
        int seconds)
    {
        db.Set<MobileUsageSummaryEntity>().Add(new MobileUsageSummaryEntity
        {
            UserId = MobileTestHelpers.UserId,
            DeviceId = "phone-main",
            PackageName = packageName,
            WindowStartUtc = start,
            WindowEndUtc = end,
            TotalTimeVisibleMs = seconds * 1000L,
            LastTimeUsedUtc = end,
            SourceKind = "fallback",
            QualityFlagsJson = "[]",
            CreatedAt = start,
            UpdatedAt = end
        });
    }
}
