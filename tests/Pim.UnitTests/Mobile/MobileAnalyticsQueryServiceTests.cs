using Pim.Module.Mobile.DTOs;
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
}
