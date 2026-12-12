using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Common;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Mobile.DTOs;
using Pim.Module.Mobile.Entities;

namespace Pim.Module.Mobile.Services;

public sealed class MobileUsageAggregationService
{
    private readonly PimDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly MobileAnalyticsQueryService _queryService;
    private readonly MobileUsageGoalService _goalService;
    private readonly TimeProvider _timeProvider;
    private readonly MobileAppClassificationService? _classificationService;

    public MobileUsageAggregationService(
        PimDbContext db,
        ICurrentUserService currentUser,
        MobileAnalyticsQueryService queryService,
        MobileUsageGoalService goalService,
        TimeProvider timeProvider,
        MobileAppClassificationService? classificationService = null)
    {
        _db = db;
        _currentUser = currentUser;
        _queryService = queryService;
        _goalService = goalService;
        _timeProvider = timeProvider;
        _classificationService = classificationService;
    }

    public async Task<MobileAnalyticsOverviewResponse> GetOverviewAsync(
        MobileAnalyticsQueryRequest request,
        CancellationToken ct = default)
    {
        var context = _queryService.Normalize(request);
        var timeZoneInfo = _queryService.ResolveTimezone(context.Range.Timezone);
        var rows = await LoadRowsAsync(context, ct);
        var qualityRows = context.IncludeSystemNoise
            ? rows
            : await LoadRowsAsync(context with { IncludeSystemNoise = true }, ct);
        var totalSeconds = ComputeUnionSeconds(rows);
        var qualityTotalSeconds = ComputeUnionSeconds(qualityRows);
        var localDayCount = Math.Max(1, CountLocalDays(context.Range));
        var dayBuckets = SplitRowsIntoBuckets(rows, timeZoneInfo, TimeSpan.FromDays(1), "day");
        var hourBuckets = SplitRowsIntoBuckets(rows, timeZoneInfo, TimeSpan.FromHours(1), "hour");
        var byLocalDay = dayBuckets
            .GroupBy(row => row.LocalDate)
            .Select(group => new { Date = group.Key, Seconds = group.Sum(row => row.BucketSeconds) })
            .OrderByDescending(item => item.Seconds)
            .ThenBy(item => item.Date, StringComparer.Ordinal)
            .ToList();
        var byHour = hourBuckets
            .GroupBy(row => row.LocalHour)
            .Select(group => new { Hour = group.Key, Seconds = group.Sum(row => row.BucketSeconds) })
            .OrderByDescending(item => item.Seconds)
            .ThenBy(item => item.Hour)
            .ToList();

        var goal = await FirstGoalProgressAsync(totalSeconds, ct);
        var anomalies = BuildAnomalies(rows, totalSeconds);
        var suggestions = BuildSuggestions(rows, timeZoneInfo);
        var fallbackSeconds = rows.Where(row => row.Source == "fallback").Sum(row => row.ForegroundSeconds);
        var qualityFallbackSeconds = qualityRows.Where(row => row.Source == "fallback").Sum(row => row.ForegroundSeconds);
        var systemNoiseSeconds = qualityRows.Where(row => row.IsSystemNoise).Sum(row => row.ForegroundSeconds);
        var qualityFlags = qualityRows
            .SelectMany(row => row.QualityFlags)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (!context.IncludeSystemNoise && systemNoiseSeconds > 0)
            qualityFlags.Add("hidden-system-noise");

        return new MobileAnalyticsOverviewResponse(
            context.Range,
            _timeProvider.GetUtcNow(),
            rows.Any(row => row.IsStale),
            totalSeconds,
            totalSeconds / localDayCount,
            0,
            byLocalDay.FirstOrDefault()?.Date,
            byHour.FirstOrDefault()?.Hour,
            rows.Select(row => row.PackageName).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            rows.Count,
            totalSeconds <= 0 ? 0 : Math.Round(1 - fallbackSeconds / (double)totalSeconds, 2),
            new MobileAnalyticsQualitySummaryDto(
                qualityTotalSeconds <= 0 ? 0 : Math.Round(1 - qualityFallbackSeconds / (double)qualityTotalSeconds, 2),
                qualityTotalSeconds <= 0 ? 0 : Math.Round(qualityFallbackSeconds / (double)qualityTotalSeconds, 2),
                qualityRows.Where(row => row.QualityFlags.Contains("missing-metadata"))
                    .Select(row => row.PackageName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count(),
                qualityTotalSeconds <= 0 ? 0 : Math.Round(systemNoiseSeconds / (double)qualityTotalSeconds, 2),
                qualityTotalSeconds <= 0 ? 0 : Math.Round(qualityRows.Where(row => row.QualityFlags.Contains("short-event-noise")).Sum(row => row.ForegroundSeconds) / (double)qualityTotalSeconds, 2),
                await FailedBatchCountAsync(context, ct),
                await LastSyncAtAsync(context, ct),
                qualityFlags),
            goal,
            anomalies,
            suggestions);
    }

    public async Task<IReadOnlyList<MobileHeatmapBucketDto>> GetHeatmapAsync(
        MobileAnalyticsQueryRequest request,
        CancellationToken ct = default)
    {
        var context = _queryService.Normalize(request);
        var timeZoneInfo = _queryService.ResolveTimezone(context.Range.Timezone);
        var bucketSize = context.Granularity switch
        {
            "15m" => TimeSpan.FromMinutes(15),
            "30m" => TimeSpan.FromMinutes(30),
            "day" => TimeSpan.FromDays(1),
            _ => TimeSpan.FromHours(1)
        };

        var buckets = await ResolveHourBucketsAsync(context, timeZoneInfo, bucketSize, ct);
        // Cap by bucket total (not per LifeCategory) and use real DST-aware cap
        var totalsByBucket = buckets
            .GroupBy(row => new { row.BucketStartUtc, row.BucketEndUtc, row.LocalDate, row.LocalHour })
            .ToDictionary(
                g => (g.Key.BucketStartUtc, g.Key.BucketEndUtc, g.Key.LocalDate, g.Key.LocalHour),
                g => new { Total = g.Sum(row => row.BucketSeconds), Flags = g.SelectMany(r => r.QualityFlags).Distinct(StringComparer.Ordinal).ToList(), RealCap = (int)(g.Key.BucketEndUtc - g.Key.BucketStartUtc).TotalSeconds, BucketSizeFallback = (int)bucketSize.TotalSeconds });

        // Proportional allocation when bucket total exceeds real cap
        var perCategoryGroups = buckets
            .GroupBy(row => new { row.BucketStartUtc, row.BucketEndUtc, row.LocalDate, row.LocalHour, row.LifeCategory })
            .Select(g => new { Key = g.Key, Raw = g.Sum(r => r.BucketSeconds), Flags = g.SelectMany(r => r.QualityFlags).Distinct(StringComparer.Ordinal).ToList() })
            .GroupBy(x => new { x.Key.BucketStartUtc, x.Key.BucketEndUtc, x.Key.LocalDate, x.Key.LocalHour })
            .SelectMany(bucketGroup =>
            {
                var bucketKey = (bucketGroup.Key.BucketStartUtc, bucketGroup.Key.BucketEndUtc, bucketGroup.Key.LocalDate, bucketGroup.Key.LocalHour);
                var totalInfo = totalsByBucket[bucketKey];
                var realCap = totalInfo.RealCap > 0 ? totalInfo.RealCap : totalInfo.BucketSizeFallback;
                // Only cap hour/day buckets (>=3600s); keep 15m/30m uncapped per design
                var shouldCap = bucketSize.TotalSeconds >= 3600;
                if (!shouldCap) realCap = int.MaxValue;
                var total = totalInfo.Total;
                var needsCap = shouldCap && total > realCap;

                // proportional capped values
                var entries = bucketGroup.ToList();
                var cappedValues = new Dictionary<string, long>(StringComparer.Ordinal);
                if (needsCap && total > 0)
                {
                    var exact = entries.Select(e => e.Raw * (realCap / (double)total)).ToArray();
                    var floors = exact.Select(v => (long)Math.Floor(v)).ToArray();
                    var sumFloors = floors.Sum();
                    var remainder = realCap - sumFloors;
                    var fractions = exact.Select((v, idx) => new { idx, frac = v - Math.Floor(v) }).OrderByDescending(x => x.frac).ThenBy(x => x.idx).ToList();
                    for (var k = 0; k < remainder && k < fractions.Count; k++) floors[fractions[k].idx] += 1;
                    for (var i = 0; i < entries.Count; i++) cappedValues[entries[i].Key.LifeCategory] = floors[i];
                }
                else
                {
                    foreach (var e in entries) cappedValues[e.Key.LifeCategory] = Math.Min(e.Raw, realCap);
                }

                return bucketGroup.Select(entry =>
                {
                    var capped = cappedValues[entry.Key.LifeCategory];
                    var flags = new List<string>(entry.Flags);
                    if (needsCap)
                    {
                        var overflowFlag = bucketSize == TimeSpan.FromDays(1) ? "day_overflow" : "hour_overflow";
                        flags.Add(overflowFlag);
                    }
                    flags = flags.Distinct(StringComparer.Ordinal).ToList();
                    return new MobileHeatmapBucketDto(
                        entry.Key.BucketStartUtc,
                        entry.Key.BucketEndUtc,
                        entry.Key.LocalDate,
                        entry.Key.LocalHour,
                        entry.Key.LifeCategory,
                        capped,
                        flags);
                });
            })
            .OrderBy(bucket => bucket.BucketStartUtc)
            .ThenBy(bucket => bucket.LifeCategory, StringComparer.Ordinal)
            .ToList();
        return perCategoryGroups;
    }

    public async Task<IReadOnlyList<MobileAnalyticsChartDto>> GetChartsAsync(
        MobileAnalyticsQueryRequest request,
        CancellationToken ct = default)
    {
        var context = _queryService.Normalize(request);
        var timeZoneInfo = _queryService.ResolveTimezone(context.Range.Timezone);
        var rows = await LoadRowsAsync(context, ct);
        var totalSeconds = rows.Sum(row => row.ForegroundSeconds);
        var dayBuckets = SplitRowsIntoBuckets(rows, timeZoneInfo, TimeSpan.FromDays(1), "day");
        var hourBuckets = SplitRowsIntoBuckets(rows, timeZoneInfo, TimeSpan.FromHours(1), "hour");

        var categoryShare = rows
            .GroupBy(row => row.LifeCategory)
            .Select(group => ChartPoint(
                group.Key,
                group.Key,
                group.Sum(row => row.ForegroundSeconds),
                totalSeconds,
                group.Key,
                null,
                null,
                null))
            .OrderByDescending(point => point.Value)
            .ThenBy(point => point.Label, StringComparer.Ordinal)
            .ToList();
        var topApps = rows
            .GroupBy(row => new { row.PackageName, row.DisplayName, row.LifeCategory })
            .Select(group => ChartPoint(
                group.Key.PackageName,
                group.Key.DisplayName,
                group.Sum(row => row.ForegroundSeconds),
                totalSeconds,
                group.Key.LifeCategory,
                group.Key.PackageName,
                null,
                null))
            .OrderByDescending(point => point.Value)
            .ThenBy(point => point.Label, StringComparer.Ordinal)
            .Take(10)
            .ToList();
        var dailyTrend = dayBuckets
            .GroupBy(row => row.LocalDate)
            .Select(group => ChartPoint(group.Key, group.Key, group.Sum(row => row.BucketSeconds), totalSeconds, null, null, group.Key, null))
            .OrderBy(point => point.Key, StringComparer.Ordinal)
            .ToList();
        var dayCount = Math.Max(1, CountLocalDays(context.Range));
        // 小时分布：跨日求和后取日均并封顶 3600，避免 “单小时 5h+” 违反时钟上限（Issue 155）
        var hourDistribution = hourBuckets
            .GroupBy(row => row.LocalHour)
            .Select(group =>
            {
                var total = group.Sum(row => row.BucketSeconds);
                var avg = (long)Math.Round(total / (double)dayCount);
                var capped = Math.Min(avg, 3600);
                return ChartPoint(group.Key.ToString("00", CultureInfo.InvariantCulture), $"{group.Key:00}:00", capped, totalSeconds, null, null, null, group.Key);
            })
            .OrderBy(point => point.LocalHour)
            .ToList();
        var categoryTrend = dayBuckets
            .GroupBy(row => new { Date = row.LocalDate, row.LifeCategory })
            .Select(group => ChartPoint($"{group.Key.Date}:{group.Key.LifeCategory}", group.Key.LifeCategory, group.Sum(row => row.BucketSeconds), totalSeconds, group.Key.LifeCategory, null, group.Key.Date, null))
            .OrderBy(point => point.LocalDate, StringComparer.Ordinal)
            .ThenBy(point => point.Label, StringComparer.Ordinal)
            .ToList();
        var switchTrend = rows
            .GroupBy(row => MobileAnalyticsQueryService.BusinessDayString(row.StartUtc, timeZoneInfo))
            .Select(group => new MobileAnalyticsChartPointDto(group.Key, group.Key, group.Count(), null, null, null, group.Key, null))
            .OrderBy(point => point.Key, StringComparer.Ordinal)
            .ToList();

        return
        [
            new MobileAnalyticsChartDto("category-share", "分类占比", "category-share", "seconds", categoryShare),
            new MobileAnalyticsChartDto("top-apps", "Top App", "top-apps", "seconds", topApps),
            new MobileAnalyticsChartDto("daily-total", "每日趋势", "daily-total", "seconds", dailyTrend),
            new MobileAnalyticsChartDto("hour-distribution", "小时分布", "hour-distribution", "seconds", hourDistribution),
            new MobileAnalyticsChartDto("category-trend", "分类趋势", "category-trend", "seconds", categoryTrend),
            new MobileAnalyticsChartDto("switch-trend", "切换趋势", "switch-trend", "count", switchTrend),
            new MobileAnalyticsChartDto("comparison", "周期对比", "comparison", "ratio", []),
            new MobileAnalyticsChartDto("goal-marker", "目标进度", "goal-marker", "seconds", [])
        ];
    }

    private async Task<IReadOnlyList<UsageRow>> LoadRowsAsync(
        MobileAnalyticsQueryContext context,
        CancellationToken ct)
    {
        var userId = MobileUserContext.RequireUserId(_currentUser);
        var sessionsQuery = _db.Set<MobileUsageSessionEntity>()
            .AsNoTracking()
            .Where(session => session.UserId == userId
                && session.StartUtc < context.Range.RangeEndUtc
                && (session.EndUtc == null || session.EndUtc > context.Range.RangeStartUtc));
        if (!string.IsNullOrWhiteSpace(context.DeviceId))
            sessionsQuery = sessionsQuery.Where(session => session.DeviceId == context.DeviceId);
        if (!string.IsNullOrWhiteSpace(context.PackageName))
            sessionsQuery = sessionsQuery.Where(session => session.PackageName == context.PackageName);

        var sessions = await sessionsQuery.ToListAsync(ct);
        var summariesQuery = MobileUsageQueryService
            .WhereFallbackSummaries(_db.Set<MobileUsageSummaryEntity>().AsNoTracking())
            .Where(summary => summary.UserId == userId
                && summary.WindowStartUtc < context.Range.RangeEndUtc
                && summary.WindowEndUtc > context.Range.RangeStartUtc);
        if (!string.IsNullOrWhiteSpace(context.DeviceId))
            summariesQuery = summariesQuery.Where(summary => summary.DeviceId == context.DeviceId);
        if (!string.IsNullOrWhiteSpace(context.PackageName))
            summariesQuery = summariesQuery.Where(summary => summary.PackageName == context.PackageName);
        var summaries = await DeduplicateFallbackSummariesAsync(summariesQuery, ct);

        var packages = sessions.Select(session => session.PackageName)
            .Concat(summaries.Select(summary => summary.PackageName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var classifications = await LoadClassificationsAsync(userId, packages, ct);
        var rows = new List<UsageRow>();

        foreach (var session in sessions)
        {
            // dirty data: skip anomalous sessions
            if (session.QualityFlagsJson.Contains("anomalous_duration", StringComparison.OrdinalIgnoreCase)
                || session.QualityFlagsJson.Contains("day_overflow", StringComparison.OrdinalIgnoreCase)
                || (session.DurationMs ?? 0) > 8L * 60 * 60 * 1000)
                continue;
            var classification = classifications.GetValueOrDefault(session.PackageName, Classification.Default(session.PackageName));
            if (!MatchesClassification(context, classification))
                continue;
            var isOpenSession = session.EndUtc is null && (session.DurationMs is null || session.DurationMs == 0);
            var computedEnd = session.EndUtc ?? (session.DurationMs is > 0 ? session.StartUtc.AddMilliseconds(session.DurationMs.Value) : context.Range.RangeEndUtc);
            var end = Min(computedEnd, context.Range.RangeEndUtc);
            var start = Max(session.StartUtc, context.Range.RangeStartUtc);
            var seconds = Math.Max(0, (long)(end - start).TotalSeconds);
            if (seconds <= context.MinDurationSeconds)
                continue;
            var sessionFlags = isOpenSession
                ? QualityFlags(session.QualityFlagsJson, classification.HasMetadata, "open_session")
                : QualityFlags(session.QualityFlagsJson, classification.HasMetadata);
            rows.Add(new UsageRow(
                session.DeviceId,
                session.PackageName,
                classification.DisplayName,
                classification.LifeCategory ?? MobileLifeCategories.Uncategorized,
                start,
                end,
                seconds,
                "events",
                classification.IsSystemNoise,
                session.QualityFlagsJson.Contains("stale", StringComparison.OrdinalIgnoreCase),
                sessionFlags));
        }

        foreach (var summary in summaries)
        {
            if (summary.QualityFlagsJson.Contains("duplicate_summary", StringComparison.OrdinalIgnoreCase))
                continue;
            var hasOverlappingSession = rows.Any(row => row.Source == "events"
                && string.Equals(row.PackageName, summary.PackageName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(row.DeviceId, summary.DeviceId, StringComparison.Ordinal)
                && summary.WindowStartUtc < row.EndUtc
                && summary.WindowEndUtc > row.StartUtc);
            if (hasOverlappingSession)
                continue;
            var classification = classifications.GetValueOrDefault(summary.PackageName, Classification.Default(summary.PackageName));
            if (!MatchesClassification(context, classification))
                continue;
            var start = Max(summary.WindowStartUtc, context.Range.RangeStartUtc);
            var end = Min(summary.WindowEndUtc, context.Range.RangeEndUtc);
            var seconds = ProratedSeconds(
                summary.WindowStartUtc,
                summary.WindowEndUtc,
                start,
                end,
                summary.TotalTimeVisibleMs);
            if (seconds <= context.MinDurationSeconds)
                continue;
            rows.Add(new UsageRow(
                summary.DeviceId,
                summary.PackageName,
                classification.DisplayName,
                classification.LifeCategory ?? MobileLifeCategories.Uncategorized,
                start,
                end,
                seconds,
                "fallback",
                classification.IsSystemNoise,
                summary.QualityFlagsJson.Contains("stale", StringComparison.OrdinalIgnoreCase),
                QualityFlags(summary.QualityFlagsJson, classification.HasMetadata, "fallback-only")));
        }

        return rows;
    }

    private static IReadOnlyList<UsageBucketRow> SplitRowsIntoBuckets(
        IReadOnlyList<UsageRow> rows,
        TimeZoneInfo timeZoneInfo,
        TimeSpan bucketSize,
        string granularity)
        => rows
            .SelectMany((row, index) => SplitRowIntoBuckets(row, index, timeZoneInfo, bucketSize, granularity))
            .ToList();

    private static IEnumerable<UsageBucketRow> SplitRowIntoBuckets(
        UsageRow row,
        int sourceRowIndex,
        TimeZoneInfo timeZoneInfo,
        TimeSpan bucketSize,
        string granularity)
    {
        if (row.ForegroundSeconds <= 0 || row.EndUtc <= row.StartUtc)
            yield break;

        var localStart = TimeZoneInfo.ConvertTime(row.StartUtc, timeZoneInfo);
        var localBucket = FloorLocalBucket(localStart, bucketSize, granularity);
        var segments = new List<(DateTimeOffset StartUtc, DateTimeOffset EndUtc, string LocalDate, int LocalHour, double OverlapMs)>();
        var seenBuckets = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            var bucketStartUtc = LocalBucketUtc(localBucket, timeZoneInfo);
            if (bucketStartUtc >= row.EndUtc)
                break;

            var nextLocalBucket = NextLocalBucket(localBucket, bucketSize, granularity);
            var bucketEndUtc = LocalBucketUtc(nextLocalBucket, timeZoneInfo);
            // DST safety: ensure bucket maps to a unique business date via DateOnly.FromDateTime.
            // Important 5 recheck: LocalDate is the business-day label, not the natural calendar
            // date. Day buckets start at 04:00 (label = that day); hour buckets in 00:00-03:59
            // belong to the previous business day. LocalHour stays the actual wall-clock hour.
            var localBucketDate = DateOnly.FromDateTime(BusinessDayOfLocal(localBucket)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var bucketKey = $"{localBucketDate}:{localBucket:HH:mm}";
            if (!seenBuckets.Add(bucketKey) && granularity == "day")
            {
                localBucket = nextLocalBucket;
                continue;
            }
            if (bucketEndUtc > row.StartUtc)
            {
                var overlapStart = Max(row.StartUtc, bucketStartUtc);
                var overlapEnd = Min(row.EndUtc, bucketEndUtc);
                if (overlapEnd > overlapStart)
                {
                    segments.Add((
                        bucketStartUtc,
                        bucketEndUtc,
                        localBucketDate,
                        granularity == "day" ? 0 : localBucket.Hour,
                        (overlapEnd - overlapStart).TotalMilliseconds));
                }
            }

            localBucket = nextLocalBucket;
        }

        if (segments.Count == 0)
            yield break;

        var totalOverlapMs = segments.Sum(segment => segment.OverlapMs);
        if (totalOverlapMs <= 0)
            yield break;

        var exact = segments.Select(s => row.ForegroundSeconds * (s.OverlapMs / totalOverlapMs)).ToArray();
        var floors = exact.Select(v => (long)Math.Floor(v)).ToArray();
        var allocatedFloors = floors.Sum();
        var remainder = row.ForegroundSeconds - allocatedFloors;
        var fractions = exact.Select((v, idx) => new { idx, frac = v - Math.Floor(v) })
            .OrderByDescending(x => x.frac)
            .ThenBy(x => x.idx)
            .ToList();
        for (var k = 0; k < remainder && k < fractions.Count; k++)
            floors[fractions[k].idx] += 1;

        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var seconds = floors[i];
            if (seconds <= 0)
                continue;

            yield return new UsageBucketRow(
                row.DeviceId,
                row.PackageName,
                row.DisplayName,
                row.LifeCategory,
                segment.StartUtc,
                segment.EndUtc,
                segment.LocalDate,
                segment.LocalHour,
                seconds,
                row.Source,
                row.IsSystemNoise,
                row.IsStale,
                row.QualityFlags,
                sourceRowIndex);
        }
    }

    private static DateTime FloorLocalBucket(DateTimeOffset local, TimeSpan bucketSize, string granularity)
    {
        if (granularity == "day")
            // Important 5：日桶按 04:00 业务日起点切分（业务日 D = [D 04:00, D+1 04:00) 本地时刻），
            // 凌晨 0-4 点归前一业务日，与标准化日期标签同口径。
            return new DateTime(local.Year, local.Month, local.Day, 4, 0, 0).AddDays(local.Hour < 4 ? -1 : 0);

        var bucketMinutes = bucketSize.TotalMinutes >= 60 ? 60 : (int)bucketSize.TotalMinutes;
        var minute = bucketMinutes >= 60 ? 0 : (local.Minute / bucketMinutes) * bucketMinutes;
        return new DateTime(local.Year, local.Month, local.Day, local.Hour, minute, 0);
    }

    // Business day (04:00 cut) of a local wall-clock bucket start; mirrors BusinessDayOf(DateTimeOffset).
    private static DateTime BusinessDayOfLocal(DateTime localBucket)
        => localBucket.Hour < 4 ? localBucket.Date.AddDays(-1) : localBucket.Date;

    private static DateTime NextLocalBucket(DateTime localBucket, TimeSpan bucketSize, string granularity)
        => granularity == "day" ? localBucket.AddDays(1) : localBucket.Add(bucketSize);

    private static DateTimeOffset LocalBucketUtc(DateTime localBucket, TimeZoneInfo timeZoneInfo)
    {
        var unspecified = DateTime.SpecifyKind(localBucket, DateTimeKind.Unspecified);
        // Spring-forward gap may be 30min in some zones, loop until valid
        while (timeZoneInfo.IsInvalidTime(unspecified))
            unspecified = unspecified.AddMinutes(30);
        // Fall-back ambiguous hour
        if (timeZoneInfo.IsAmbiguousTime(unspecified))
        {
            var offsets = timeZoneInfo.GetAmbiguousTimeOffsets(unspecified);
            var chosenOffset = offsets.Max();
            var dto = new DateTimeOffset(unspecified, chosenOffset);
            return dto.ToUniversalTime();
        }
        var utc = TimeZoneInfo.ConvertTimeToUtc(unspecified, timeZoneInfo);
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    /// <summary>
    /// 小时桶的来源（#247②）：能命中物化表就直接读表，否则按老路径在线计算。
    /// 物化数据只在与请求区间逐刻相等、时区一致、且没有失效标记时才使用。
    /// </summary>
    private async Task<IReadOnlyList<UsageBucketRow>> ResolveHourBucketsAsync(
        MobileAnalyticsQueryContext context,
        TimeZoneInfo timeZoneInfo,
        TimeSpan bucketSize,
        CancellationToken ct)
    {
        if (MobileAnalyticsMaterializationGate.CanServeHeatmap(context, bucketSize))
        {
            var materialized = await TryLoadMaterializedBucketsAsync(context, ct);
            if (materialized is not null)
                return materialized;
        }

        return SplitRowsIntoBuckets(await LoadRowsAsync(context, ct), timeZoneInfo, bucketSize, context.Granularity);
    }

    private async Task<IReadOnlyList<UsageBucketRow>?> TryLoadMaterializedBucketsAsync(
        MobileAnalyticsQueryContext context,
        CancellationToken ct)
    {
        var userId = MobileUserContext.RequireUserId(_currentUser);
        var deviceId = context.DeviceId!;
        var timezone = context.Range.Timezone;

        if (!await MobileAnalyticsMaterializationGate.IsCoveredAsync(
                _db,
                userId,
                deviceId,
                timezone,
                context.Range.RangeStartUtc,
                context.Range.RangeEndUtc,
                MobileAnalyticsSurface.Aggregates,
                ct))
            return null;

        var query = _db.Set<MobileUsageAggregateEntity>()
            .AsNoTracking()
            .Where(row => row.UserId == userId
                && row.DeviceId == deviceId
                && row.Granularity == MobileAnalyticsDefaults.HourGranularity
                && row.Timezone == timezone
                && row.BucketStartUtc < context.Range.RangeEndUtc
                && row.BucketEndUtc > context.Range.RangeStartUtc);

        if (!context.IncludeSystemNoise)
            query = query.Where(row => !row.IsSystemNoise);
        if (!string.IsNullOrWhiteSpace(context.LifeCategory))
            query = query.Where(row => row.LifeCategory == context.LifeCategory);
        if (!string.IsNullOrWhiteSpace(context.PackageName))
            query = query.Where(row => row.PackageName == context.PackageName);

        var rows = await query.ToListAsync(ct);
        var timeZoneInfo = _queryService.ResolveTimezone(timezone);

        return rows
            .Select(row => new UsageBucketRow(
                row.DeviceId,
                row.PackageName,
                row.DisplayName,
                row.LifeCategory,
                row.BucketStartUtc,
                row.BucketEndUtc,
                MobileAnalyticsQueryService.BusinessDayString(row.BucketStartUtc, timeZoneInfo),
                MobileAnalyticsBucketLocal.LocalHour(row.BucketStartUtc, timeZoneInfo, context.Granularity),
                row.ForegroundSeconds,
                row.Source,
                row.IsSystemNoise,
                row.IsStale,
                MobileAnalyticsJson.DeserializeFlags(row.QualityFlagsJson),
                0))
            .ToList();
    }

    /// <summary>
    /// 物化服务复用同一套桶计算（#247②），避免"线上计算"与"落库"两套口径漂移。
    /// 使用最大化口径：包含系统噪音、最短时长取默认阈值、不按分类/包过滤、
    /// 因此端点带着分类/包过滤请求时仍可复用（这些过滤是逐行的）。
    /// </summary>
    internal async Task<IReadOnlyList<UsageBucketRow>> BuildHourBucketsAsync(
        string deviceId,
        DateTimeOffset rangeStartUtc,
        DateTimeOffset rangeEndUtc,
        CancellationToken ct = default)
    {
        var context = _queryService.Normalize(new MobileAnalyticsQueryRequest(
            rangeStartUtc,
            rangeEndUtc,
            MobileAnalyticsDefaults.DefaultTimezone,
            deviceId,
            LifeCategory: null,
            PackageName: null,
            Source: null,
            IncludeSystemNoise: true,
            MinDurationSeconds: MobileAnalyticsDefaults.DefaultShortEventThresholdSeconds,
            Granularity: MobileAnalyticsDefaults.HourGranularity));
        var timeZoneInfo = _queryService.ResolveTimezone(context.Range.Timezone);
        return SplitRowsIntoBuckets(
            await LoadRowsAsync(context, ct),
            timeZoneInfo,
            TimeSpan.FromHours(1),
            MobileAnalyticsDefaults.HourGranularity);
    }

    private async Task<IReadOnlyDictionary<string, Classification>> LoadClassificationsAsync(
        Guid userId,
        IReadOnlyCollection<string> packageNames,
        CancellationToken ct)
    {
        var result = new Dictionary<string, Classification>(StringComparer.OrdinalIgnoreCase);
        if (packageNames.Count == 0)
            return result;

        // #247：一次批量分类（3 条查询）替代原来的每包 2~3 次查询。
        // 修复前单次 /analytics/charts 会打出 686 条 DbCommand，其中绝大多数来自这里。
        if (_classificationService is not null)
        {
            var classified = await _classificationService.ClassifyManyAsync(packageNames, ct);
            foreach (var packageName in packageNames)
            {
                var classification = classified.GetValueOrDefault(packageName)
                    ?? new MobileAppClassificationResult(
                        packageName,
                        packageName,
                        MobileLifeCategories.Uncategorized,
                        false,
                        false,
                        "fallback");
                result[packageName] = new Classification(
                    classification.DisplayName,
                    classification.LifeCategory,
                    classification.IsSystemNoise,
                    classification.HasMetadata);
            }

            return result;
        }

        // 没有分类服务时的兜底（部分测试/最小宿主）：同样按批读取，避免 N+1。
        var names = packageNames.Distinct(StringComparer.Ordinal).ToList();
        var overrides = await _db.Set<MobileAppCatalogOverrideEntity>()
            .AsNoTracking()
            .Where(item => item.UserId == userId && names.Contains(item.PackageName))
            .ToListAsync(ct);
        var apps = await _db.Set<MobileAppCatalogEntity>()
            .AsNoTracking()
            .Where(item => item.UserId == userId && names.Contains(item.PackageName))
            .OrderByDescending(item => item.UpdatedAt)
            .ToListAsync(ct);
        var overrideByPackage = overrides.ToDictionary(item => item.PackageName, StringComparer.OrdinalIgnoreCase);
        var appByPackage = new Dictionary<string, MobileAppCatalogEntity>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            if (!appByPackage.ContainsKey(app.PackageName))
                appByPackage[app.PackageName] = app;
        }

        foreach (var packageName in packageNames)
        {
            overrideByPackage.TryGetValue(packageName, out var appOverride);
            appByPackage.TryGetValue(packageName, out var app);
            var builtIn = BuiltIn(packageName);
            var displayName = FirstNonBlank(appOverride?.DisplayNameOverride, app?.DisplayName, builtIn.DisplayName, packageName);
            var lifeCategory = FirstNonBlank(appOverride?.LifeCategory, builtIn.LifeCategory, MapAndroidCategory(app?.Category), MobileLifeCategories.Uncategorized);
            var isSystemNoise = appOverride?.IsSystemNoise ?? builtIn.IsSystemNoise || app?.IsSystemApp == true;
            result[packageName] = new Classification(displayName, lifeCategory, isSystemNoise, app is not null);
        }

        return result;
    }

    private async Task<MobileGoalProgressDto?> FirstGoalProgressAsync(long usedSeconds, CancellationToken ct)
    {
        var goal = (await _goalService.ListAsync(ct))
            .Where(item => item.IsEnabled)
            .OrderBy(item => item.Scope == "total-daily" ? 0 : 1)
            .FirstOrDefault();
        if (goal is null)
            return null;

        return new MobileGoalProgressDto(
            goal.Scope,
            goal.Label,
            goal.LimitSeconds,
            usedSeconds,
            usedSeconds > goal.LimitSeconds,
            Math.Max(0, goal.LimitSeconds - usedSeconds));
    }

    private async Task<int> FailedBatchCountAsync(MobileAnalyticsQueryContext context, CancellationToken ct)
    {
        var userId = MobileUserContext.RequireUserId(_currentUser);
        return await _db.Set<MobileSyncBatchEntity>()
            .AsNoTracking()
            .CountAsync(batch => batch.UserId == userId
                && (context.DeviceId == null || batch.DeviceId == context.DeviceId)
                && batch.WindowStartUtc < context.Range.RangeEndUtc
                && batch.WindowEndUtc > context.Range.RangeStartUtc
                && (batch.FailedCount > 0 || batch.Status == MobileSyncBatchStatus.Failed), ct);
    }

    private async Task<DateTimeOffset?> LastSyncAtAsync(MobileAnalyticsQueryContext context, CancellationToken ct)
    {
        var userId = MobileUserContext.RequireUserId(_currentUser);
        return await _db.Set<MobileSyncBatchEntity>()
            .AsNoTracking()
            .Where(batch => batch.UserId == userId
                && (context.DeviceId == null || batch.DeviceId == context.DeviceId)
                && batch.WindowStartUtc < context.Range.RangeEndUtc
                && batch.WindowEndUtc > context.Range.RangeStartUtc)
            .Select(batch => batch.CompletedAtUtc ?? batch.CreatedAt)
            .OrderByDescending(value => value)
            .FirstOrDefaultAsync(ct);
    }

    private static bool MatchesClassification(MobileAnalyticsQueryContext context, Classification classification)
        => (context.IncludeSystemNoise || !classification.IsSystemNoise)
            && (string.IsNullOrWhiteSpace(context.LifeCategory)
                || string.Equals(context.LifeCategory, classification.LifeCategory, StringComparison.Ordinal));

    private static IReadOnlyList<MobileAnomalyDto> BuildAnomalies(IReadOnlyList<UsageRow> rows, long totalSeconds)
    {
        var anomalies = new List<MobileAnomalyDto>();
        if (rows.Any(row => TimeZoneInfo.ConvertTime(row.StartUtc, ChinaTimeZone()).Hour >= 22))
        {
            anomalies.Add(new MobileAnomalyDto(
                "night-use",
                "Warning",
                "夜间使用偏高",
                "22:00 后仍有明显使用记录",
                "heatmap:night"));
        }
        if (totalSeconds > 6 * 60 * 60)
        {
            anomalies.Add(new MobileAnomalyDto(
                "long-total",
                "Warning",
                "总使用时长偏高",
                "所选时间段总使用时长超过 6 小时",
                "overview:total"));
        }

        return anomalies;
    }

    private static IReadOnlyList<MobileSuggestionDto> BuildSuggestions(
        IReadOnlyList<UsageRow> rows,
        TimeZoneInfo timeZoneInfo)
    {
        var topCategory = rows
            .GroupBy(row => row.LifeCategory)
            .Select(group => new { LifeCategory = group.Key, Seconds = group.Sum(row => row.ForegroundSeconds) })
            .OrderByDescending(item => item.Seconds)
            .FirstOrDefault();

        var suggestions = new List<MobileSuggestionDto>();
        if (topCategory is not null)
        {
            suggestions.Add(new MobileSuggestionDto(
                "top-category-review",
                $"{topCategory.LifeCategory} 是当前主要使用分类，可点击分类图表继续查看",
                $"category:{topCategory.LifeCategory}"));
        }

        var deviceBreakdowns = rows
            .GroupBy(row => row.DeviceId, StringComparer.Ordinal)
            .Select(group => new
            {
                DeviceId = group.Key,
                Seconds = ComputeDeviceCumulativeSeconds(group.ToList()),
                WindowStartUtc = group.Min(row => row.StartUtc),
                WindowEndUtc = group.Max(row => row.EndUtc),
            })
            .OrderBy(item => item.DeviceId, StringComparer.Ordinal)
            .ToList();
        if (deviceBreakdowns.Count > 1)
        {
            var detail = string.Join("；", deviceBreakdowns.Select(item =>
            {
                var localStart = TimeZoneInfo.ConvertTime(item.WindowStartUtc, timeZoneInfo);
                var localEnd = TimeZoneInfo.ConvertTime(item.WindowEndUtc, timeZoneInfo);
                return $"{item.DeviceId} {item.Seconds} 秒 [{localStart:yyyy-MM-dd HH:mm}–{localEnd:HH:mm}]";
            }));
            suggestions.Add(new MobileSuggestionDto(
                "device-cumulative-unduplicated",
                $"全部设备为“设备累计·未去重”：{detail}",
                "overview:total"));
        }
        return suggestions;
    }

    private static MobileAnalyticsChartPointDto ChartPoint(
        string key,
        string label,
        long seconds,
        long totalSeconds,
        string? lifeCategory,
        string? packageName,
        string? localDate,
        int? localHour)
        => new(key, label, seconds, seconds, lifeCategory, packageName, localDate, localHour);

    private static IReadOnlyList<string> QualityFlags(string json, bool hasMetadata, params string[] extra)
    {
        var flags = extra.Where(flag => !string.IsNullOrWhiteSpace(flag)).ToList();
        if (!hasMetadata)
            flags.Add("missing-metadata");
        if (json.Contains("partial", StringComparison.OrdinalIgnoreCase))
            flags.Add("partial-sync");
        if (json.Contains("stale", StringComparison.OrdinalIgnoreCase))
            flags.Add("stale-aggregate");
        return flags.Distinct(StringComparer.Ordinal).ToList();
    }

    private static int CountLocalDays(MobileAnalyticsRangeDto range)
    {
        var start = DateOnly.Parse(range.LocalStartDate, CultureInfo.InvariantCulture);
        var end = DateOnly.Parse(range.LocalEndDate, CultureInfo.InvariantCulture);
        return end.DayNumber - start.DayNumber + 1;
    }

    // Important 4（R44 裁定）：全部设备累计以设备真实上报秒数汇总，跨设备不按墙上时钟去重；
    // 禁止用设备数乘窗口长度兜底。单设备内事件仍按区间并集，fallback 汇总按上报的
    // TotalTimeVisibleMs 折算秒数；单设备结果不得超过该设备窗口并集，全部设备结果不得超过
    // 请求窗裁剪后的实际窗口并集，满足 单设备最大 ≤ 总时长 ≤ 窗口并集。
    private static long ComputeUnionSeconds(IReadOnlyList<UsageRow> rows)
    {
        if (rows.Count == 0) return 0;
        var windowUnionSeconds = UnionSeconds(rows.Select(row => (row.StartUtc, row.EndUtc)));
        var deviceTotals = rows
            .GroupBy(row => row.DeviceId, StringComparer.Ordinal)
            .Select(group => ComputeDeviceCumulativeSeconds(group.ToList()))
            .ToList();
        return Math.Min(windowUnionSeconds, deviceTotals.Sum());
    }

    private static long ComputeDeviceCumulativeSeconds(IReadOnlyList<UsageRow> deviceRows)
    {
        var deviceWindowSeconds = UnionSeconds(deviceRows.Select(row => (row.StartUtc, row.EndUtc)));
        var eventSeconds = UnionSeconds(deviceRows
            .Where(row => row.Source == "events")
            .Select(row => (row.StartUtc, row.EndUtc)));
        var fallbackReportedSeconds = deviceRows
            .Where(row => row.Source == "fallback")
            .Sum(row => row.ForegroundSeconds);
        // fallback 窗口可能长于上报时长；事件与 fallback 也可能跨应用重叠，
        // 因此以设备窗口并集为上限，避免把窗口长度冒充为真实使用时长。
        return Math.Min(deviceWindowSeconds, eventSeconds + fallbackReportedSeconds);
    }

    private static long UnionSeconds(IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> source)
    {
        var intervals = source.OrderBy(interval => interval.Start).ToList();
        if (intervals.Count == 0) return 0;
        var merged = new List<(DateTimeOffset Start, DateTimeOffset End)> { intervals[0] };
        for (var i = 1; i < intervals.Count; i++)
        {
            var last = merged[^1];
            var current = intervals[i];
            if (current.Start <= last.End)
                merged[^1] = (last.Start, current.End > last.End ? current.End : last.End);
            else
                merged.Add(current);
        }
        return merged.Sum(interval => (long)(interval.End - interval.Start).TotalSeconds);
    }

    private static string LocalDate(DateTimeOffset value, TimeZoneInfo timeZoneInfo)
        => TimeZoneInfo.ConvertTime(value, timeZoneInfo).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static TimeZoneInfo ChinaTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(MobileAnalyticsDefaults.DefaultTimezone);
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
        }
    }

    private static Classification BuiltIn(string packageName)
        => packageName switch
        {
            "com.tencent.mobileqq" => new("QQ", MobileLifeCategories.Chat, false, true),
            "com.tencent.mm" => new("微信", MobileLifeCategories.Chat, false, true),
            "com.ss.android.ugc.aweme" => new("抖音", MobileLifeCategories.Video, false, true),
            "com.smile.gifmaker" => new("快手", MobileLifeCategories.Video, false, true),
            "com.netease.cloudmusic" => new("网易云音乐", MobileLifeCategories.Other, false, true),
            "com.android.systemui" => new("系统界面", MobileLifeCategories.ToolsSystem, true, true),
            _ when packageName.Contains("launcher", StringComparison.OrdinalIgnoreCase) => new(packageName, MobileLifeCategories.ToolsSystem, true, true),
            _ => new(packageName, null, false, false)
        };

    private static string? MapAndroidCategory(string? category)
        => category?.ToLowerInvariant() switch
        {
            "0" => MobileLifeCategories.Game,
            "1" => MobileLifeCategories.Other,
            "2" => MobileLifeCategories.Video,
            "3" => MobileLifeCategories.Other,
            "4" => MobileLifeCategories.Chat,
            "5" => MobileLifeCategories.Learning,
            "6" => MobileLifeCategories.Other,
            "7" => MobileLifeCategories.Documents,
            "communication" => MobileLifeCategories.Chat,
            "social" => MobileLifeCategories.Chat,
            "video" => MobileLifeCategories.Video,
            "entertainment" => MobileLifeCategories.Video,
            "game" => MobileLifeCategories.Game,
            "games" => MobileLifeCategories.Game,
            "audio" => MobileLifeCategories.Other,
            "music" => MobileLifeCategories.Other,
            "news" => MobileLifeCategories.Learning,
            "education" => MobileLifeCategories.Learning,
            "learning" => MobileLifeCategories.Learning,
            "productivity" => MobileLifeCategories.Documents,
            "business" => MobileLifeCategories.Documents,
            "tools" => MobileLifeCategories.ToolsSystem,
            "system" => MobileLifeCategories.ToolsSystem,
            "browser" => MobileLifeCategories.Other,
            "maps" => MobileLifeCategories.Other,
            "navigation" => MobileLifeCategories.Other,
            "shopping" => MobileLifeCategories.Other,
            "finance" => MobileLifeCategories.Other,
            "health" => MobileLifeCategories.Other,
            "fitness" => MobileLifeCategories.Other,
            "camera" => MobileLifeCategories.Other,
            "image" => MobileLifeCategories.Other,
            _ => null
        };

    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right)
        => left >= right ? left : right;

    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right)
        => left <= right ? left : right;

    private static long ProratedSeconds(
        DateTimeOffset sourceStartUtc,
        DateTimeOffset sourceEndUtc,
        DateTimeOffset overlapStartUtc,
        DateTimeOffset overlapEndUtc,
        long totalVisibleMs)
    {
        if (totalVisibleMs <= 0 || overlapEndUtc <= overlapStartUtc)
            return 0;

        var sourceMs = (sourceEndUtc - sourceStartUtc).TotalMilliseconds;
        var overlapMs = (overlapEndUtc - overlapStartUtc).TotalMilliseconds;
        if (sourceMs <= 0)
            return Math.Max(0, totalVisibleMs / 1000);

        var ratio = Math.Clamp(overlapMs / sourceMs, 0, 1);
        var effectiveTotalMs = Math.Min(totalVisibleMs, (long)Math.Max(0, sourceMs));
        return Math.Max(0, Convert.ToInt64(Math.Floor(effectiveTotalMs * ratio / 1000)));
    }

    private static async Task<List<MobileUsageSummaryEntity>> DeduplicateFallbackSummariesAsync(
        IQueryable<MobileUsageSummaryEntity> query,
        CancellationToken ct)
    {
        var summaries = await query.ToListAsync(ct);
        var shanghai = BusinessDay.TimeZone;
        return summaries
            .GroupBy(s =>
            {
                var localStart = TimeZoneInfo.ConvertTime(s.WindowStartUtc, shanghai);
                var hourKey = new DateTime(localStart.Year, localStart.Month, localStart.Day, localStart.Hour, 0, 0);
                return (DeviceId: s.DeviceId, Package: s.PackageName.ToLowerInvariant(), HourStart: hourKey);
            })
            .Select(group => group.OrderByDescending(s => s.TotalTimeVisibleMs).First())
            .ToList();
    }

    private static string FirstNonBlank(params string?[] values)
        => values.Select(value => value?.Trim()).First(value => !string.IsNullOrWhiteSpace(value))!;

    private sealed record UsageRow(
        string DeviceId,
        string PackageName,
        string DisplayName,
        string LifeCategory,
        DateTimeOffset StartUtc,
        DateTimeOffset EndUtc,
        long ForegroundSeconds,
        string Source,
        bool IsSystemNoise,
        bool IsStale,
        IReadOnlyList<string> QualityFlags);

    /// <summary>物化服务复用同一行结构（#247②），因此对程序集内可见。</summary>
    internal sealed record UsageBucketRow(
        string DeviceId,
        string PackageName,
        string DisplayName,
        string LifeCategory,
        DateTimeOffset BucketStartUtc,
        DateTimeOffset BucketEndUtc,
        string LocalDate,
        int LocalHour,
        long BucketSeconds,
        string Source,
        bool IsSystemNoise,
        bool IsStale,
        IReadOnlyList<string> QualityFlags,
        int SourceRowIndex);

    private sealed record Classification(
        string DisplayName,
        string? LifeCategory,
        bool IsSystemNoise,
        bool HasMetadata)
    {
        public static Classification Default(string packageName)
            => new(packageName, MobileLifeCategories.Uncategorized, false, false);
    }
}
