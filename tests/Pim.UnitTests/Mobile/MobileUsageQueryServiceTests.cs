using System.Text.Json;
using Pim.Module.Mobile.DTOs;
using Pim.Module.Mobile.Entities;
using Pim.Module.Mobile.Services;
using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Data;
using Xunit;

namespace Pim.UnitTests.Mobile;

[Trait("Category", "Integration")]
public sealed class MobileUsageQueryServiceTests
{
    [Fact]
    public async Task GetSummaryAsync_InterpretsVersionedBatchErrorsWithoutMisreportingSuccess()
    {
        var now = DateTimeOffset.Parse("2026-07-06T12:00:00Z");
        await using var db = MobileTestHelpers.CreateDb();
        db.Set<MobileSyncBatchEntity>().AddRange(
            Batch(
                "batch-ok",
                "completed",
                JsonSerializer.Serialize(new MobileSyncBatchEnvelope(1, [], [])),
                now.AddMinutes(-3)),
            Batch(
                "batch-errors",
                "completed-with-errors",
                JsonSerializer.Serialize(new MobileSyncBatchEnvelope(
                    1,
                    [],
                    ["network unavailable", "retry later"])),
                now.AddMinutes(-2)),
            Batch(
                "batch-legacy",
                "failed",
                "{\"message\":\"legacy failure\"}",
                now.AddMinutes(-1)));
        await db.SaveChangesAsync();

        var service = new MobileUsageQueryService(
            db,
            MobileTestHelpers.CurrentUser(),
            MobileTestHelpers.Time(now));

        var summary = await service.GetSummaryAsync(
            new MobileSummaryQuery("android-main", now.AddHours(-3), now),
            CancellationToken.None);
        var batches = summary.SyncBatches.ToDictionary(batch => batch.ClientBatchId);

        Assert.Null(batches["batch-ok"].ErrorMessage);
        Assert.Equal("network unavailable; retry later", batches["batch-errors"].ErrorMessage);
        Assert.Equal("{\"message\":\"legacy failure\"}", batches["batch-legacy"].ErrorMessage);
    }

    [Fact]
    public async Task GetSummaryAsync_ReturnsLocationCountsForBatchWindow()
    {
        var now = DateTimeOffset.Parse("2026-07-06T12:00:00Z");
        await using var db = MobileTestHelpers.CreateDb();
        db.Set<MobileSyncBatchEntity>().Add(new MobileSyncBatchEntity
        {
            UserId = MobileTestHelpers.UserId,
            DeviceId = "android-main",
            BatchId = "batch-location",
            WindowStartUtc = now.AddHours(-2),
            WindowEndUtc = now.AddHours(-1),
            AcceptedCount = 3,
            FailedCount = 0,
            Status = "completed",
            ErrorJson = "{}",
            CreatedAt = now.AddMinutes(-30),
            CompletedAtUtc = now.AddMinutes(-29)
        });
        db.Set<MobileLocationPointEntity>().AddRange(
            Location(now.AddMinutes(-100), "usable", 8),
            Location(now.AddMinutes(-90), "rejected", 75));
        await db.SaveChangesAsync();

        var service = new MobileUsageQueryService(
            db,
            MobileTestHelpers.CurrentUser(),
            MobileTestHelpers.Time(now));

        var summary = await service.GetSummaryAsync(new MobileSummaryQuery(
            "android-main",
            now.AddHours(-3),
            now), CancellationToken.None);

        var batch = Assert.Single(summary.SyncBatches);
        Assert.Equal(3, batch.AcceptedEventCount);
        Assert.Equal(1, batch.AcceptedLocationCount);
        Assert.Equal(1, batch.RejectedLocationCount);
    }

    [Fact]
    public void WhereFallbackSummaries_BuildsRelationalQueryWithoutClientMethod()
    {
        MobileTestHelpers.RegisterMobileModule();
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseNpgsql("Host=localhost;Database=pim_translation_tests")
            .Options;
        using var db = new PimDbContext(options);

        var sql = MobileUsageQueryService
            .WhereFallbackSummaries(db.Set<MobileUsageSummaryEntity>().AsNoTracking())
            .ToQueryString();

        Assert.Contains("fallback", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("summary", sql, StringComparison.OrdinalIgnoreCase);
    }

    // P02 具名读回归档：同版契约下多设备分设备累计 + 筛选读回。
    // 两台设备同一应用事件并存时，不传 DeviceId 应累计两台（范围=全部设备），
    // 传 DeviceId 应只剩单台；传 PackageName/Category 应只剩匹配行；默认排除系统噪声。
    [Fact]
    public async Task P02_FilterReadback_MultiDeviceCumulativeAndDeviceCategoryPackageNoiseFilters()
    {
        var now = DateTimeOffset.Parse("2026-07-08T10:00:00Z");
        await using var db = MobileTestHelpers.CreateDb();
        SeedDeviceSession(db, "phone-main", "com.tencent.mobileqq", DateTimeOffset.Parse("2026-07-06T13:00:00Z"), DateTimeOffset.Parse("2026-07-06T13:30:00Z"));
        SeedDeviceSession(db, "phone-alt", "com.tencent.mobileqq", DateTimeOffset.Parse("2026-07-06T14:00:00Z"), DateTimeOffset.Parse("2026-07-06T14:10:00Z"));
        SeedDeviceSession(db, "phone-main", "com.ss.android.ugc.aweme", DateTimeOffset.Parse("2026-07-06T15:00:00Z"), DateTimeOffset.Parse("2026-07-06T15:20:00Z"));
        SeedDeviceSession(db, "phone-main", "com.android.systemui", DateTimeOffset.Parse("2026-07-06T16:00:00Z"), DateTimeOffset.Parse("2026-07-06T16:02:00Z"));
        await db.SaveChangesAsync();

        var service = CreateAggregationService(db, now);
        var range = new MobileAnalyticsQueryRequest(
            DateTimeOffset.Parse("2026-07-06T00:00:00Z"),
            DateTimeOffset.Parse("2026-07-07T00:00:00Z"),
            "Asia/Shanghai");

        // 不传设备：两台 QQ 累计 1800+600，另有视频 1200，系统噪声默认排除
        var all = await service.GetOverviewAsync(range, CancellationToken.None);
        Assert.Equal(3600, all.TotalForegroundSeconds);
        Assert.Equal(2, all.AppCount);
        Assert.True(all.Quality.SystemNoiseShare > 0);

        // 传单设备：只剩该设备累计（主力手机 QQ 1800 + 视频 1200）
        var mainOnly = await service.GetOverviewAsync(range with { DeviceId = "phone-main" }, CancellationToken.None);
        Assert.Equal(3000, mainOnly.TotalForegroundSeconds);

        // 传包名：两台 QQ 累计
        var qqOnly = await service.GetOverviewAsync(range with { PackageName = "com.tencent.mobileqq" }, CancellationToken.None);
        Assert.Equal(2400, qqOnly.TotalForegroundSeconds);
        Assert.Equal(1, qqOnly.AppCount);

        // 传分类：聊天与视频分开读回（分类经 catalog/override 映射到生活分类）
        var chatOnly = await service.GetOverviewAsync(range with { LifeCategory = MobileLifeCategories.Chat }, CancellationToken.None);
        Assert.Equal(2400, chatOnly.TotalForegroundSeconds);
        var videoOnly = await service.GetOverviewAsync(range with { LifeCategory = MobileLifeCategories.Video }, CancellationToken.None);
        Assert.Equal(1200, videoOnly.TotalForegroundSeconds);

        // 包含系统噪声时总时长增加系统界面 120 秒
        var withNoise = await service.GetOverviewAsync(range with { IncludeSystemNoise = true }, CancellationToken.None);
        Assert.Equal(3720, withNoise.TotalForegroundSeconds);

        // 图表同口径读回：top-apps 只含筛选后应用
        var qqCharts = await service.GetChartsAsync(range with { PackageName = "com.tencent.mobileqq" }, CancellationToken.None);
        var topApps = Assert.Single(qqCharts, c => c.Key == "top-apps");
        Assert.Single(topApps.Points);
        Assert.Equal("com.tencent.mobileqq", topApps.Points[0].PackageName);
    }

    // P02 具名读回归档：只有 fallback 汇总时，概览质量全 fallback、时间线块来源全 fallback，
    // 且汇总窗口不得被当作真实时段会话下钻（块 sourceMix 只有 fallback）。
    [Fact]
    public async Task P02_SummaryOnlyFallback_QualityAndBlockSourceReadback()
    {
        var now = DateTimeOffset.Parse("2026-07-08T10:00:00Z");
        await using var db = MobileTestHelpers.CreateDb();
        db.Set<MobileUsageSummaryEntity>().Add(SeedP02Summary(
            "phone-main", "com.tencent.mobileqq",
            DateTimeOffset.Parse("2026-07-06T13:00:00Z"),
            DateTimeOffset.Parse("2026-07-06T13:30:00Z"), 1800));
        await db.SaveChangesAsync();

        var aggregation = CreateAggregationService(db, now);
        var query = new MobileAnalyticsQueryRequest(
            DateTimeOffset.Parse("2026-07-06T00:00:00Z"),
            DateTimeOffset.Parse("2026-07-07T00:00:00Z"),
            "Asia/Shanghai");

        var overview = await aggregation.GetOverviewAsync(query, CancellationToken.None);
        Assert.Equal(1800, overview.TotalForegroundSeconds);
        Assert.Equal(0, overview.Quality.UsageEventsCoverage);
        Assert.Equal(1, overview.Quality.FallbackShare);

        var blockService = new MobileTimelineBlockService(
            db, MobileTestHelpers.CurrentUser(), MobileTestHelpers.Time(now));
        var page = await blockService.GetBlocksAsync(query, CancellationToken.None);
        var block = Assert.Single(page.Items);
        Assert.Equal(1800, block.ForegroundSeconds);
        Assert.Equal(1800, block.SourceMix!["fallback"]);
        Assert.False(block.SourceMix!.ContainsKey("events"));
    }

    private static MobileUsageAggregationService CreateAggregationService(PimDbContext db, DateTimeOffset now)
    {
        var timeProvider = MobileTestHelpers.Time(now);
        return new MobileUsageAggregationService(
            db,
            MobileTestHelpers.CurrentUser(),
            new MobileAnalyticsQueryService(timeProvider),
            new MobileUsageGoalService(db, MobileTestHelpers.CurrentUser(), timeProvider),
            timeProvider);
    }

    private static void SeedDeviceSession(
        PimDbContext db, string deviceId, string packageName, DateTimeOffset start, DateTimeOffset end)
    {
        db.Set<MobileUsageSessionEntity>().Add(new MobileUsageSessionEntity
        {
            UserId = MobileTestHelpers.UserId,
            DeviceId = deviceId,
            PackageName = packageName,
            StartUtc = start,
            EndUtc = end,
            DurationMs = (long)(end - start).TotalMilliseconds,
            QualityFlagsJson = "[]",
            CreatedAt = start
        });
    }

    private static MobileUsageSummaryEntity SeedP02Summary(
        string deviceId, string packageName, DateTimeOffset start, DateTimeOffset end, int seconds)
        => new()
        {
            UserId = MobileTestHelpers.UserId,
            DeviceId = deviceId,
            PackageName = packageName,
            WindowStartUtc = start,
            WindowEndUtc = end,
            TotalTimeVisibleMs = seconds * 1000L,
            LastTimeUsedUtc = end,
            SourceKind = "fallback",
            QualityFlagsJson = "[]",
            CreatedAt = start,
            UpdatedAt = end
        };

    private static MobileLocationPointEntity Location(DateTimeOffset recordedAt, string quality, decimal accuracy)
        => new()
        {
            UserId = MobileTestHelpers.UserId,
            DeviceId = "android-main",
            RecordedAtUtc = recordedAt,
            Latitude = 31.230416m,
            Longitude = 121.473701m,
            HorizontalAccuracyMeters = accuracy,
            Provider = "gps",
            Source = "manual",
            Quality = quality,
            RawJson = "{}",
            CreatedAt = recordedAt.AddSeconds(3)
        };

    private static MobileSyncBatchEntity Batch(
        string batchId,
        string status,
        string errorJson,
        DateTimeOffset createdAt)
        => new()
        {
            UserId = MobileTestHelpers.UserId,
            DeviceId = "android-main",
            BatchId = batchId,
            WindowStartUtc = createdAt.AddHours(-1),
            WindowEndUtc = createdAt,
            Status = status,
            ErrorJson = errorJson,
            CreatedAt = createdAt,
            CompletedAtUtc = createdAt
        };
}
