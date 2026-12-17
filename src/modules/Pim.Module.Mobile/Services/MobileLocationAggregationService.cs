using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Mobile.DTOs;
using Pim.Module.Mobile.Entities;

namespace Pim.Module.Mobile.Services;

public sealed class MobileLocationAggregationService
{
    private static readonly TimeSpan TrackGapThreshold = TimeSpan.FromHours(2);

    // 缺口按采样节奏判定：相邻间隔超过期望节奏数倍即为缺样，证据不足时断点而非连线。
    private static readonly TimeSpan SupportedGapLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan UnsupportedGapThreshold = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan StayGapBreakThreshold = TimeSpan.FromMinutes(6);

    private const double NoiseDisplacementFloorMeters = 30;
    private const double StaySpeedThresholdMetersPerSecond = 0.3;
    private const double MoveSpeedThresholdMetersPerSecond = 1.0;
    private const double JumpSpeedThresholdMetersPerSecond = 30;
    private const double HighSpeedEvidenceDirectionToleranceDegrees = 45;
    private const double HighSpeedEvidenceSpeedToleranceRatio = 0.5;
    private const double SupportedGapMaxSpeedMetersPerSecond = 3.5;
    private const double EarthRadiusMeters = 6371000;

    private readonly PimDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly MobileLocationQueryService _queryService;
    private readonly TimeProvider _timeProvider;

    public MobileLocationAggregationService(
        PimDbContext db,
        ICurrentUserService currentUser,
        MobileLocationQueryService queryService,
        TimeProvider timeProvider)
    {
        _db = db;
        _currentUser = currentUser;
        _queryService = queryService;
        _timeProvider = timeProvider;
    }

    public async Task<MobileLocationAnalyticsOverviewResponse> GetOverviewAsync(
        MobileLocationQueryRequest request,
        CancellationToken ct = default)
    {
        var context = _queryService.Normalize(request);
        var rawPoints = await LoadRawPointsAsync(context, ct);
        var segmentMerges = await LoadSegmentMergesAsync(context, ct);
        var usablePoints = rawPoints.Where(point => IsUsable(point, context)).ToList();
        var gaps = CountLargeGaps(usablePoints);
        var qualityFlags = QualityFlags(rawPoints, usablePoints, context, gaps).ToList();
        var hasDrift = HasDriftPoints(usablePoints);
        if (hasDrift)
            qualityFlags.Add("suspected-drift");
        if (HasJumpPoints(usablePoints) || hasDrift)
            qualityFlags.Add("jump-point");
        qualityFlags = qualityFlags.Distinct(StringComparer.Ordinal).ToList();
        var rejectedCount = rawPoints.Count - usablePoints.Count;
        var activeSpanSeconds = usablePoints.Count <= 1
            ? 0
            : Convert.ToInt64((usablePoints[^1].RecordedAtUtc - usablePoints[0].RecordedAtUtc).TotalSeconds);

        return new MobileLocationAnalyticsOverviewResponse(
            context.Range,
            _timeProvider.GetUtcNow(),
            rawPoints.Count,
            usablePoints.Count,
            rejectedCount,
            Math.Max(0, activeSpanSeconds),
            Math.Round(TotalDistanceMetersByDevice(usablePoints, segmentMerges), 1),
            CountStaySegments(usablePoints, segmentMerges),
            LongestStaySeconds(usablePoints, segmentMerges),
            Math.Round(AverageAccuracyMeters(usablePoints), 1),
            rejectedCount + gaps,
            qualityFlags);
    }

    public async Task<IReadOnlyList<MobileLocationTrackDto>> GetTracksAsync(
        MobileLocationQueryRequest request,
        CancellationToken ct = default)
    {
        var context = _queryService.Normalize(request);
        var points = await LoadTrackPointsAsync(context, ct);
        var segmentMerges = await LoadSegmentMergesAsync(context, ct);
        return BuildTracks(points, context, segmentMerges);
    }

    /// <summary>
    /// 复用 GetTracksAsync 的既有分段输出，返回按设备分组的 move 段扁平列表
    /// （疑似漂移点已从主轨迹 path 与里程剔除，仅在 segment points 原始详情取证）。
    /// </summary>
    public async Task<IReadOnlyList<MobileMovementSegmentDto>> GetMovementSegmentsAsync(
        MobileLocationQueryRequest request,
        CancellationToken ct = default)
    {
        var tracks = await GetTracksAsync(request, ct);
        return tracks
            .SelectMany(track => track.Segments)
            .Where(segment => segment.Kind == "move")
            .Select(segment => new MobileMovementSegmentDto(
                segment.DeviceId,
                segment.StartUtc,
                segment.EndUtc,
                segment.DistanceMeters))
            .ToList();
    }

    /// <summary>
    /// 返回窗口内疑似漂移点 ID，与主轨迹剔除口径一致。供移动统计最高速度排除漂移点上报速度。
    /// </summary>
    public async Task<IReadOnlySet<Guid>> GetDriftPointIdsAsync(
        MobileLocationQueryRequest request,
        CancellationToken ct = default)
    {
        var context = _queryService.Normalize(request);
        var points = await LoadUsablePointsForDriftAsync(context, ct);
        return MarkDriftPoints(points);
    }

    public async Task<MobileLocationSegmentDto?> GetSegmentAsync(
        string segmentId,
        MobileLocationQueryRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(segmentId))
            return null;

        var tracks = await GetTracksAsync(request, ct);
        return tracks
            .SelectMany(track => track.Segments)
            .FirstOrDefault(segment => string.Equals(segment.Id, segmentId, StringComparison.Ordinal));
    }

    public async Task<MobileLocationSegmentPointPageDto> GetSegmentPointsAsync(
        string segmentId,
        MobileLocationQueryRequest request,
        CancellationToken ct = default)
    {
        var userId = MobileUserContext.RequireUserId(_currentUser);
        var context = _queryService.Normalize(request);
        if (string.IsNullOrWhiteSpace(segmentId))
            return new MobileLocationSegmentPointPageDto([], null, false);

        var boundary = await MobileLocationSegmentBoundaries.ResolveAsync(
            _db,
            userId,
            segmentId.Trim(),
            context,
            ct);
        if (boundary is null)
            return new MobileLocationSegmentPointPageDto([], null, false);

        var cursor = string.IsNullOrWhiteSpace(context.Cursor)
            ? (MobileLocationCursorValue?)null
            : MobileLocationCursor.Parse(context.Cursor);
        if (cursor is { Kind: MobileLocationCursorKind.LegacyPointId } legacy)
        {
            var recordedAtUtc = await _db.Set<MobileLocationPointEntity>()
                .AsNoTracking()
                .Where(point => point.UserId == userId && point.Id == legacy.Id)
                .Select(point => (DateTimeOffset?)point.RecordedAtUtc)
                .SingleOrDefaultAsync(ct);
            if (recordedAtUtc is null)
                throw new DomainException(6208, "分页游标已失效。");
            cursor = legacy with { Kind = MobileLocationCursorKind.Encoded, RecordedAtUtc = recordedAtUtc.Value };
        }

        var query = _db.Set<MobileLocationPointEntity>()
            .AsNoTracking()
            .Where(point => point.UserId == userId
                && !point.IsExcluded
                && point.RecordedAtUtc >= context.Range.RangeStartUtc
                && point.RecordedAtUtc < context.Range.RangeEndUtc);
        if (!string.IsNullOrWhiteSpace(context.DeviceId))
            query = query.Where(point => point.DeviceId == context.DeviceId);
        query = MobileLocationSegmentBoundaries.Apply(
            query,
            boundary,
            context.MaxAccuracyMeters,
            context.IncludeRejected);
        if (cursor is { Kind: MobileLocationCursorKind.Encoded } encoded)
            query = MobileLocationCursor.Apply(query, encoded);

        var page = await query
            .OrderBy(point => point.RecordedAtUtc)
            .ThenBy(point => point.Id)
            .Take(context.PageSize + 1)
            .ToListAsync(ct);
        var driftPointIds = MarkDriftPoints(page);
        var hasMore = page.Count > context.PageSize;
        if (hasMore)
            page.RemoveAt(page.Count - 1);
        var nextCursor = hasMore && page.Count > 0
            ? MobileLocationCursor.Encode(page[^1].RecordedAtUtc, page[^1].Id)
            : null;

        return new MobileLocationSegmentPointPageDto(
            page.Select(point => MapPoint(point, driftPointIds.Contains(point.Id))).ToList(),
            nextCursor,
            hasMore);
    }

    private async Task<List<MobileLocationPointEntity>> LoadRawPointsAsync(
        MobileLocationQueryContext context,
        CancellationToken ct)
    {
        var userId = MobileUserContext.RequireUserId(_currentUser);
        var query = _db.Set<MobileLocationPointEntity>()
            .AsNoTracking()
            .Where(point => point.UserId == userId
                && !point.IsExcluded
                && point.RecordedAtUtc >= context.Range.RangeStartUtc
                && point.RecordedAtUtc < context.Range.RangeEndUtc);

        if (!string.IsNullOrWhiteSpace(context.DeviceId))
            query = query.Where(point => point.DeviceId == context.DeviceId);

        return await query
            .OrderBy(point => point.RecordedAtUtc)
            .ThenBy(point => point.Id)
            .ToListAsync(ct);
    }

    private async Task<List<MobileLocationPointEntity>> LoadTrackPointsAsync(
        MobileLocationQueryContext context,
        CancellationToken ct)
    {
        var points = await LoadRawPointsAsync(context, ct);
        return points
            .Where(point => !point.IsExcluded && (context.IncludeRejected || IsUsable(point, context)))
            .ToList();
    }

    /// <summary>
    /// 分段合并覆盖很小，按用户/设备一次取回后在内存里按边界匹配；
    /// 轨迹、停留统计和里程都复用同一份覆盖，避免地图与指标口径分叉。
    /// </summary>
    private async Task<IReadOnlyDictionary<(Guid Before, Guid After), string>> LoadSegmentMergesAsync(
        MobileLocationQueryContext context,
        CancellationToken ct)
    {
        var userId = MobileUserContext.RequireUserId(_currentUser);
        var query = _db.Set<MobileLocationSegmentMergeEntity>()
            .AsNoTracking()
            .Where(merge => merge.UserId == userId);
        if (!string.IsNullOrWhiteSpace(context.DeviceId))
            query = query.Where(merge => merge.DeviceId == context.DeviceId);

        var merges = await query.ToListAsync(ct);
        return merges.ToDictionary(
            merge => (merge.BeforePointId, merge.AfterPointId),
            merge => merge.Kind);
    }

    private async Task<List<MobileLocationPointEntity>> LoadUsablePointsForDriftAsync(
        MobileLocationQueryContext context,
        CancellationToken ct)
    {
        var points = await LoadRawPointsAsync(context, ct);
        return points.Where(point => IsUsable(point, context)).ToList();
    }

    private static IReadOnlyList<MobileLocationTrackDto> BuildTracks(
        List<MobileLocationPointEntity> points,
        MobileLocationQueryContext context,
        IReadOnlyDictionary<(Guid Before, Guid After), string>? segmentMerges = null)
    {
        if (points.Count == 0)
            return [];

        var tracks = new List<MobileLocationTrackDto>();
        foreach (var devicePoints in points.GroupBy(point => point.DeviceId).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var current = new List<MobileLocationPointEntity>();
            foreach (var point in devicePoints.OrderBy(point => point.RecordedAtUtc).ThenBy(point => point.Id))
            {
                if (current.Count > 0 && point.RecordedAtUtc - current[^1].RecordedAtUtc > TrackGapThreshold)
                {
                    tracks.Add(BuildTrack(current, context, segmentMerges));
                    current = [];
                }

                current.Add(point);
            }

            if (current.Count > 0)
                tracks.Add(BuildTrack(current, context, segmentMerges));
        }

        return tracks;
    }

    private static MobileLocationTrackDto BuildTrack(
        List<MobileLocationPointEntity> points,
        MobileLocationQueryContext context,
        IReadOnlyDictionary<(Guid Before, Guid After), string>? segmentMerges)
    {
        var first = points[0];
        var last = points[^1];
        var trackId = StableId("track", first.Id, last.Id);
        var segments = BuildSegments(points, context, trackId, segmentMerges);
        var mainPoints = segments.SelectMany(segment => segment.Path)
            .Select(pathPoint => points.FirstOrDefault(point =>
                point.Id.ToString() == pathPoint.Id))
            .Where(point => point is not null)
            .Select(point => point!)
            .DistinctBy(point => point.Id)
            .OrderBy(point => point.RecordedAtUtc)
            .ThenBy(point => point.Id)
            .ToList();
        var bounds = Bounds(mainPoints.Count > 0 ? mainPoints : points);
        var flags = segments.SelectMany(segment => segment.QualityFlags).Distinct(StringComparer.Ordinal).ToList();
        var mainPointCount = segments.Sum(segment => segment.PointCount);

        return new MobileLocationTrackDto(
            trackId,
            first.DeviceId,
            first.RecordedAtUtc,
            last.RecordedAtUtc,
            Math.Round(segments.Sum(segment => segment.DistanceMeters), 1),
            DurationSeconds(first.RecordedAtUtc, last.RecordedAtUtc),
            mainPointCount,
            segments.Count,
            bounds,
            flags,
            segments);
    }

    private static IReadOnlyList<MobileLocationSegmentDto> BuildSegments(
        List<MobileLocationPointEntity> points,
        MobileLocationQueryContext context,
        string trackId,
        IReadOnlyDictionary<(Guid Before, Guid After), string>? segmentMerges)
    {
        if (points.Count <= 1)
            return [BuildSegment(points, "stay", new HashSet<Guid>(), new HashSet<Guid>(), context, trackId)];

        var driftPointIds = MarkDriftPoints(points);
        var jumpPointIds = MarkJumpPoints(points, driftPointIds);
        var segments = new List<MobileLocationSegmentDto>();
        var current = new List<MobileLocationPointEntity> { points[0] };
        var currentEvidence = PairEvidence.None;
        var lastCountedIndex = 0;
        var pendingGapFlags = new List<string>();
        for (var index = 1; index < points.Count; index++)
        {
            if (driftPointIds.Contains(points[index].Id))
            {
                current.Add(points[index]);
                continue;
            }

            var gap = points[index].RecordedAtUtc - points[lastCountedIndex].RecordedAtUtc;
            var precedent = points[lastCountedIndex];
            if (IsUnsupportedGap(precedent, points[index], gap)
                || IsStayGapBreak(precedent, points[index], gap, currentEvidence))
            {
                var gapSeconds = Convert.ToInt64(gap.TotalSeconds);
                var gapFlags = new List<string> { "large-gap", $"large-gap:{gapSeconds}" };
                segments.Add(BuildSegment(current, KindOf(currentEvidence), driftPointIds, jumpPointIds, context, trackId,
                    pendingGapFlags.Concat(gapFlags).Distinct(StringComparer.Ordinal).ToList()));
                pendingGapFlags = gapFlags;
                current = [points[index]];
                currentEvidence = PairEvidence.None;
                lastCountedIndex = index;
                continue;
            }

            var classification = ClassifyPair(points, lastCountedIndex, index, currentEvidence);
            if (classification.Evidence != PairEvidence.None)
            {
                if (currentEvidence == PairEvidence.None)
                {
                    currentEvidence = classification.Evidence;
                }
                else if (classification.Evidence != currentEvidence)
                {
                    segments.Add(BuildSegment(current, KindOf(currentEvidence), driftPointIds, jumpPointIds, context, trackId, pendingGapFlags));
                    pendingGapFlags = [];
                    current = [points[lastCountedIndex]];
                    currentEvidence = classification.Evidence;
                }
            }

            current.Add(points[index]);
            lastCountedIndex = index;
        }

        segments.Add(BuildSegment(current, KindOf(currentEvidence), driftPointIds, jumpPointIds, context, trackId, pendingGapFlags));
        return ApplySegmentMerges(segments, points, context, trackId, driftPointIds, jumpPointIds, segmentMerges);
    }

    /// <summary>
    /// P05 分段合并：相邻分段共享边界点。只合并人工明确指定的边界，
    /// 合并后的段用指定类型重新计算里程/速度/质量标记，而不是仅改显示。
    /// </summary>
    private static IReadOnlyList<MobileLocationSegmentDto> ApplySegmentMerges(
        List<MobileLocationSegmentDto> segments,
        List<MobileLocationPointEntity> points,
        MobileLocationQueryContext context,
        string trackId,
        IReadOnlySet<Guid> driftPointIds,
        IReadOnlySet<Guid> jumpPointIds,
        IReadOnlyDictionary<(Guid Before, Guid After), string>? segmentMerges)
    {
        if (segmentMerges is null || segmentMerges.Count == 0 || segments.Count < 2)
            return segments;

        var pointsById = points.ToDictionary(point => point.Id);
        var merged = new List<MobileLocationSegmentDto>();
        foreach (var segment in segments)
        {
            if (merged.Count == 0)
            {
                merged.Add(segment);
                continue;
            }

            var previous = merged[^1];
            var boundary = previous.Path[^1].Id;
            var nextStart = segment.Path[0].Id;
            if (!string.Equals(boundary, nextStart, StringComparison.Ordinal)
                || !Guid.TryParse(boundary, out var boundaryId)
                || !segmentMerges.TryGetValue((boundaryId, boundaryId), out var mergedKind))
            {
                merged.Add(segment);
                continue;
            }

            var combined = previous.Path
                .Select(point => Guid.Parse(point.Id))
                .Concat(segment.Path.Skip(1).Select(point => Guid.Parse(point.Id)))
                .Select(id => pointsById[id])
                .ToList();
            merged[^1] = BuildSegment(
                combined,
                string.Equals(mergedKind, "stay", StringComparison.OrdinalIgnoreCase) ? "stay" : "move",
                driftPointIds,
                jumpPointIds,
                context,
                trackId);
        }

        return merged;
    }

    private static MobileLocationSegmentDto BuildSegment(
        List<MobileLocationPointEntity> points,
        string kind,
        IReadOnlySet<Guid> driftPointIds,
        IReadOnlySet<Guid> jumpPointIds,
        MobileLocationQueryContext context,
        string trackId,
        IReadOnlyList<string>? leadingGapFlags = null)
    {
        // 主轨迹 Path 排除疑似漂移点：现行 Web 直接连线 path 点，不读取点级 flags，
        // 故必须在服务端剔除，漂移点仅经 segment points 原始详情取证（时间窗回读）。
        var displayPoints = points.Where(point => !driftPointIds.Contains(point.Id)).ToList();
        if (displayPoints.Count == 0)
            displayPoints = points;
        var mainPointCount = points.Count(point => !driftPointIds.Contains(point.Id));
        var mainPoints = points.Where(point => !driftPointIds.Contains(point.Id)).ToList();
        var first = displayPoints[0];
        var last = displayPoints[^1];
        var distanceMeters = kind == "move" ? MoveDistanceMeters(points, driftPointIds, jumpPointIds) : 0;
        var durationSeconds = DurationSeconds(first.RecordedAtUtc, last.RecordedAtUtc);
        var qualityFlags = SegmentQualityFlags(points, context, driftPointIds, jumpPointIds);
        if (leadingGapFlags is { Count: > 0 })
        {
            qualityFlags = qualityFlags.Concat(leadingGapFlags).Distinct(StringComparer.Ordinal).ToList();
        }

        var quality = qualityFlags.Count == 0 ? "usable" : "review";

        return new MobileLocationSegmentDto(
            StableId("segment", points[0].Id, points[^1].Id),
            trackId,
            first.DeviceId,
            kind,
            first.RecordedAtUtc,
            last.RecordedAtUtc,
            LocalLabel(first.RecordedAtUtc, context.Range.Timezone),
            LocalLabel(last.RecordedAtUtc, context.Range.Timezone),
            durationSeconds,
            Math.Round(distanceMeters, 1),
            mainPointCount,
            durationSeconds <= 0 ? 0 : Math.Round(distanceMeters / durationSeconds, 3),
            Math.Round(AverageAccuracyMeters(mainPoints.Count > 0 ? mainPoints : points), 1),
            Math.Round(mainPoints.Count == 0 ? 0 : mainPoints.Max(AccuracyMeters), 1),
            quality,
            qualityFlags,
            Bounds(mainPoints.Count > 0 ? mainPoints : points),
            displayPoints.Select(point => MapPathPoint(point, jumpPointIds.Contains(point.Id), driftPointIds.Contains(point.Id))).ToList());
    }

    // 孤立漂移：内点与前后两条边都超 jump 门限，且邻点间直接连接可信（短间隔、低速）。
    private static HashSet<Guid> MarkDriftPoints(IReadOnlyList<MobileLocationPointEntity> points)
    {
        var driftIds = new HashSet<Guid>();
        for (var index = 1; index < points.Count - 1; index++)
        {
            if (!IsJumpPair(points[index - 1], points[index])
                || !IsJumpPair(points[index], points[index + 1]))
            {
                continue;
            }

            var bridgeSeconds = DurationSeconds(points[index - 1].RecordedAtUtc, points[index + 1].RecordedAtUtc);
            var bridgeDistance = DistanceMeters(points[index - 1], points[index + 1]);
            if (bridgeSeconds <= 0)
                continue;

            if (bridgeDistance / bridgeSeconds <= JumpSpeedThresholdMetersPerSecond)
                driftIds.Add(points[index].Id);
        }

        return driftIds;
    }

    private static HashSet<Guid> MarkJumpPoints(
        IReadOnlyList<MobileLocationPointEntity> points,
        IReadOnlySet<Guid>? driftPointIds = null)
    {
        var excluded = driftPointIds ?? new HashSet<Guid>();
        var jumpPairCount = new int[points.Count];
        for (var index = 0; index < points.Count - 1; index++)
        {
            if (excluded.Contains(points[index].Id) || excluded.Contains(points[index + 1].Id))
            {
                jumpPairCount[index]++;
                jumpPairCount[index + 1]++;
                continue;
            }

            if (IsJumpPair(points[index], points[index + 1])
                && !IsSustainedHighSpeedRun(points, index))
            {
                jumpPairCount[index]++;
                jumpPairCount[index + 1]++;
            }
        }

        var jumpIds = new HashSet<Guid>();
        for (var index = 0; index < points.Count; index++)
        {
            if (excluded.Contains(points[index].Id))
                continue;

            if (jumpPairCount[index] == 0)
                continue;

            if (jumpPairCount[index] >= 2)
            {
                jumpIds.Add(points[index].Id);
                continue;
            }

            var partnerIndex = index > 0 && IsJumpPair(points[index - 1], points[index])
                ? index - 1
                : index + 1;
            if (partnerIndex >= 0
                && partnerIndex < points.Count
                && !excluded.Contains(points[partnerIndex].Id)
                && jumpPairCount[partnerIndex] == 1)
                jumpIds.Add(points[index].Id);
        }

        return jumpIds;
    }

    // 连续高速只有在至少三条边、四个点形成同向同速证据链时才豁免 jump 门限。
    private static bool IsSustainedHighSpeedRun(IReadOnlyList<MobileLocationPointEntity> points, int edgeIndex)
    {
        var runStart = edgeIndex;
        while (runStart > 0
            && IsJumpPair(points[runStart - 1], points[runStart])
            && HighSpeedEdgesCoherent(points[runStart - 1], points[runStart], points[runStart + 1]))
            runStart--;

        var runEnd = edgeIndex;
        while (runEnd < points.Count - 2
            && IsJumpPair(points[runEnd + 1], points[runEnd + 2])
            && HighSpeedEdgesCoherent(points[runEnd], points[runEnd + 1], points[runEnd + 2]))
            runEnd++;

        return runEnd - runStart + 1 >= 3;
    }

    private static bool HighSpeedEdgesCoherent(
        MobileLocationPointEntity first,
        MobileLocationPointEntity middle,
        MobileLocationPointEntity last)
    {
        var firstSeconds = DurationSeconds(first.RecordedAtUtc, middle.RecordedAtUtc);
        var secondSeconds = DurationSeconds(middle.RecordedAtUtc, last.RecordedAtUtc);
        if (firstSeconds <= 0 || secondSeconds <= 0)
            return false;

        var firstSpeed = DistanceMeters(first, middle) / firstSeconds;
        var secondSpeed = DistanceMeters(middle, last) / secondSeconds;
        if (firstSpeed <= 0 || secondSpeed <= 0)
            return false;

        var speedRatio = Math.Max(firstSpeed, secondSpeed) / Math.Min(firstSpeed, secondSpeed);
        if (speedRatio - 1 > HighSpeedEvidenceSpeedToleranceRatio)
            return false;

        var firstDirection = BearingDegrees(first, middle);
        var secondDirection = BearingDegrees(middle, last);
        var directionDifference = Math.Abs(((secondDirection - firstDirection + 540) % 360) - 180);
        if (directionDifference > HighSpeedEvidenceDirectionToleranceDegrees)
            return false;

        if (middle.BearingDegrees is { } bearingDecimal && Convert.ToDouble(bearingDecimal) is { } bearing)
        {
            var reportedDifference = Math.Abs(((secondDirection - bearing + 540) % 360) - 180);
            if (reportedDifference > HighSpeedEvidenceDirectionToleranceDegrees)
                return false;
        }

        // 旧记录缺 speed/bearing/samplingProfile 时以坐标、时间、精度和连续性为准：
        // 三点齐备才要求档位一致，任一缺失档位不单独否决连续高速证据链。
        var firstProfile = SamplingProfile(first);
        var middleProfile = SamplingProfile(middle);
        var lastProfile = SamplingProfile(last);
        if (firstProfile is null || middleProfile is null || lastProfile is null)
            return true;

        return string.Equals(firstProfile, middleProfile, StringComparison.OrdinalIgnoreCase)
            && string.Equals(middleProfile, lastProfile, StringComparison.OrdinalIgnoreCase);
    }

    private static double BearingDegrees(MobileLocationPointEntity from, MobileLocationPointEntity to)
    {
        var deltaLon = DegreesToRadians(Longitude(to) - Longitude(from));
        var lat1 = DegreesToRadians(Latitude(from));
        var lat2 = DegreesToRadians(Latitude(to));
        var y = Math.Sin(deltaLon) * Math.Cos(lat2);
        var x = Math.Cos(lat1) * Math.Sin(lat2)
            - Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(deltaLon);
        return (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360;
    }

    private static string? SamplingProfile(MobileLocationPointEntity point)
    {
        if (string.IsNullOrWhiteSpace(point.RawJson))
            return null;

        try
        {
            using var document = JsonDocument.Parse(point.RawJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("samplingProfile", out var profile)
                && profile.ValueKind == JsonValueKind.String
                ? profile.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsStayGapBreak(
        MobileLocationPointEntity from,
        MobileLocationPointEntity to,
        TimeSpan gap,
        PairEvidence evidence)
    {
        if (gap <= StayGapBreakThreshold
            || evidence == PairEvidence.Move
            || evidence == PairEvidence.None
            || IsUnsupportedGap(from, to, gap))
            return false;

        var seconds = gap.TotalSeconds;
        return seconds > 0 && DistanceMeters(from, to) / seconds < StaySpeedThresholdMetersPerSecond;
    }

    private static bool IsUnsupportedGap(
        MobileLocationPointEntity from,
        MobileLocationPointEntity to,
        TimeSpan gap)
    {
        if (gap > UnsupportedGapThreshold)
            return true;

        if (gap <= SupportedGapLimit || !IsGapCandidate(from, to, gap))
            return false;

        var seconds = gap.TotalSeconds;
        if (seconds <= 0)
            return true;

        var speed = DistanceMeters(from, to) / seconds;
        if (speed >= MoveSpeedThresholdMetersPerSecond)
            return false;

        var direction = BearingDegrees(from, to);
        var fromBearing = from.BearingDegrees is { } fromDecimal
            ? Math.Abs(((direction - Convert.ToDouble(fromDecimal) + 540) % 360) - 180)
            : 0;
        var toBearing = to.BearingDegrees is { } toDecimal
            ? Math.Abs(((direction - Convert.ToDouble(toDecimal) + 540) % 360) - 180)
            : 0;
        var consistent = speed <= SupportedGapMaxSpeedMetersPerSecond
            && speed >= MoveSpeedThresholdMetersPerSecond
            && fromBearing <= HighSpeedEvidenceDirectionToleranceDegrees
            && toBearing <= HighSpeedEvidenceDirectionToleranceDegrees
            && IsMovingSignal(MotionSignalFromRawJson(from.RawJson))
            && IsMovingSignal(MotionSignalFromRawJson(to.RawJson))
            && SamplingProfile(from) is { } profile
            && string.Equals(profile, SamplingProfile(to), StringComparison.OrdinalIgnoreCase);

        return !consistent;
    }

    private static bool IsGapCandidate(
        MobileLocationPointEntity from,
        MobileLocationPointEntity to,
        TimeSpan gap)
    {
        if (gap <= SupportedGapLimit)
            return false;

        var seconds = gap.TotalSeconds;
        if (seconds <= 0)
            return true;

        var speed = DistanceMeters(from, to) / seconds;
        if (speed >= MoveSpeedThresholdMetersPerSecond)
            return true;

        var direction = BearingDegrees(from, to);
        var fromBearingDiff = from.BearingDegrees is { } fd
            ? Math.Abs(((direction - Convert.ToDouble(fd) + 540) % 360) - 180)
            : 0;
        var toBearingDiff = to.BearingDegrees is { } td
            ? Math.Abs(((direction - Convert.ToDouble(td) + 540) % 360) - 180)
            : 0;
        var movingSignals = IsMovingSignal(MotionSignalFromRawJson(from.RawJson))
            && IsMovingSignal(MotionSignalFromRawJson(to.RawJson));
        return movingSignals
            && fromBearingDiff <= HighSpeedEvidenceDirectionToleranceDegrees
            && toBearingDiff <= HighSpeedEvidenceDirectionToleranceDegrees;
    }

    private static bool IsInSegmentTimeWindow(
        MobileLocationPointEntity point,
        MobileLocationSegmentDto segment)
        => point.RecordedAtUtc >= segment.StartUtc && point.RecordedAtUtc <= segment.EndUtc;

    private static HashSet<Guid> DriftPointIdsInWindow(
        IReadOnlyList<MobileLocationPointEntity> points,
        MobileLocationSegmentDto segment)
    {
        var windowPoints = points
            .Where(point => IsInSegmentTimeWindow(point, segment))
            .OrderBy(point => point.RecordedAtUtc)
            .ThenBy(point => point.Id)
            .ToList();
        return MarkDriftPoints(windowPoints);
    }

    private static bool IsJumpPair(MobileLocationPointEntity from, MobileLocationPointEntity to)
    {
        var elapsedSeconds = DurationSeconds(from.RecordedAtUtc, to.RecordedAtUtc);
        if (elapsedSeconds <= 0)
            return false;

        var distanceMeters = DistanceMeters(from, to);
        return distanceMeters > 0
            && distanceMeters / elapsedSeconds > JumpSpeedThresholdMetersPerSecond;
    }

    private static PairClassification ClassifyPair(
        IReadOnlyList<MobileLocationPointEntity> points,
        int fromIndex,
        int toIndex,
        PairEvidence carry)
    {
        var from = points[fromIndex];
        var to = points[toIndex];
        var elapsedSeconds = DurationSeconds(from.RecordedAtUtc, to.RecordedAtUtc);
        var distanceMeters = DistanceMeters(from, to);
        if (elapsedSeconds <= 0 || distanceMeters <= 0)
            return new PairClassification(PairEvidence.None, false);

        var medianAccuracy = MedianAccuracy(from, to);
        var noiseFloorMeters = Math.Clamp(
            Math.Max(NoiseDisplacementFloorMeters, 2 * medianAccuracy),
            NoiseDisplacementFloorMeters, 100.0);
        if (distanceMeters < noiseFloorMeters)
            return new PairClassification(PairEvidence.None, false);

        var speedMetersPerSecond = distanceMeters / elapsedSeconds;
        if (speedMetersPerSecond > JumpSpeedThresholdMetersPerSecond
            && !(toIndex == fromIndex + 1 && IsSustainedHighSpeedRun(points, fromIndex)))
            return new PairClassification(PairEvidence.None, true);

        if (speedMetersPerSecond < StaySpeedThresholdMetersPerSecond)
            return new PairClassification(PairEvidence.Stay, false);

        if (speedMetersPerSecond > MoveSpeedThresholdMetersPerSecond)
            return new PairClassification(PairEvidence.Move, false);

        return new PairClassification(MotionSignalEvidence(from, to) ?? carry, false);
    }

    private static PairEvidence? MotionSignalEvidence(MobileLocationPointEntity from, MobileLocationPointEntity to)
    {
        var fromSignal = MotionSignalFromRawJson(from.RawJson);
        var toSignal = MotionSignalFromRawJson(to.RawJson);
        foreach (var signal in new[] { fromSignal, toSignal })
        {
            if (string.Equals(signal, "Still", StringComparison.OrdinalIgnoreCase))
                return PairEvidence.Stay;
            if (IsMovingSignal(signal))
                return PairEvidence.Move;
        }

        return null;
    }

    private static bool IsMovingSignal(string signal)
        => signal.Trim().ToLowerInvariant() is "walking" or "running" or "onbicycle" or "invehicle" or "moving";

    private static string MotionSignalFromRawJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return "Unknown";

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("motionSignal", out var signal)
                || signal.ValueKind != JsonValueKind.String)
            {
                return "Unknown";
            }

            return signal.GetString() ?? "Unknown";
        }
        catch (JsonException)
        {
            return "Unknown";
        }
    }

    private static double MoveDistanceMeters(
        IReadOnlyList<MobileLocationPointEntity> points,
        IReadOnlySet<Guid> driftPointIds,
        IReadOnlySet<Guid> jumpPointIds)
    {
        var countedPoints = points
            .Where(point => !driftPointIds.Contains(point.Id))
            .ToList();
        var distance = 0d;
        for (var index = 1; index < countedPoints.Count; index++)
        {
            var from = countedPoints[index - 1];
            var to = countedPoints[index];
            if (jumpPointIds.Contains(from.Id) || jumpPointIds.Contains(to.Id))
                continue;

            var gap = to.RecordedAtUtc - from.RecordedAtUtc;
            if (IsUnsupportedGap(from, to, gap))
                continue;

            distance += DistanceMeters(from, to);
        }

        return distance;
    }

    private static string KindOf(PairEvidence evidence)
        => evidence == PairEvidence.Move ? "move" : "stay";

    private static IReadOnlyList<string> SegmentQualityFlags(
        IReadOnlyList<MobileLocationPointEntity> points,
        MobileLocationQueryContext context,
        IReadOnlySet<Guid> driftPointIds,
        IReadOnlySet<Guid> jumpPointIds)
    {
        var flags = new List<string>();
        if (points.Count <= 1)
            flags.Add("single-point");
        if (points.Any(point => !IsUsable(point, context)))
            flags.Add("low-accuracy");
        if (points.Any(point => string.Equals(point.Quality, "rejected", StringComparison.OrdinalIgnoreCase)))
            flags.Add("rejected-points");
        if (points.Any(point => driftPointIds.Contains(point.Id)))
        {
            flags.Add("suspected-drift");
            flags.Add("jump-point");
        }
        if (points.Any(point => jumpPointIds.Contains(point.Id)))
            flags.Add("jump-point");
        for (var index = 1; index < points.Count; index++)
        {
            var gap = points[index].RecordedAtUtc - points[index - 1].RecordedAtUtc;
            if (IsUnsupportedGap(points[index - 1], points[index], gap))
            {
                // 经现有 qualityFlags 字段承载缺失秒数（契约无新增时长字段）：
                // large-gap 为向后兼容标记，large-gap:<seconds> 为可读回断言的实际时长。
                flags.Add("large-gap");
                flags.Add($"large-gap:{Convert.ToInt64(gap.TotalSeconds)}");
                break;
            }
        }

        return flags.Distinct(StringComparer.Ordinal).ToList();
    }

    private static IReadOnlyList<string> QualityFlags(
        IReadOnlyList<MobileLocationPointEntity> rawPoints,
        IReadOnlyList<MobileLocationPointEntity> usablePoints,
        MobileLocationQueryContext context,
        int largeGapCount)
    {
        var flags = new List<string>();
        if (rawPoints.Any(point => AccuracyMeters(point) >= context.MaxAccuracyMeters))
            flags.Add("low-accuracy-cluster");
        if (rawPoints.Any(point => string.Equals(point.Quality, "rejected", StringComparison.OrdinalIgnoreCase)))
            flags.Add("rejected-points");
        if (largeGapCount > 0 || HasUnsupportedGap(usablePoints))
            flags.Add("large-gap");
        if (rawPoints.Count > 0 && usablePoints.Count == 0)
            flags.Add("no-usable-points");
        return flags;
    }

    private static bool HasUnsupportedGap(IReadOnlyList<MobileLocationPointEntity> points)
    {
        foreach (var devicePoints in points.GroupBy(point => point.DeviceId))
        {
            var ordered = devicePoints.OrderBy(point => point.RecordedAtUtc).ThenBy(point => point.Id).ToList();
            for (var index = 1; index < ordered.Count; index++)
            {
                var gap = ordered[index].RecordedAtUtc - ordered[index - 1].RecordedAtUtc;
                if (IsUnsupportedGap(ordered[index - 1], ordered[index], gap))
                    return true;
            }
        }

        return false;
    }

    private static bool HasJumpPoints(IReadOnlyList<MobileLocationPointEntity> points)
    {
        foreach (var devicePoints in points.GroupBy(p => p.DeviceId))
        {
            var ordered = devicePoints.OrderBy(p => p.RecordedAtUtc).ThenBy(p => p.Id).ToList();
            if (MarkJumpPoints(ordered, MarkDriftPoints(ordered)).Count > 0)
                return true;
        }
        return false;
    }

    private static bool HasDriftPoints(IReadOnlyList<MobileLocationPointEntity> points)
    {
        foreach (var devicePoints in points.GroupBy(p => p.DeviceId))
        {
            var ordered = devicePoints.OrderBy(p => p.RecordedAtUtc).ThenBy(p => p.Id).ToList();
            if (MarkDriftPoints(ordered).Count > 0)
                return true;
        }
        return false;
    }

    private static int CountLargeGaps(IReadOnlyList<MobileLocationPointEntity> points)
    {
        var gaps = 0;
        foreach (var devicePoints in points.GroupBy(point => point.DeviceId))
        {
            var ordered = devicePoints.OrderBy(point => point.RecordedAtUtc).ToList();
            for (var index = 1; index < ordered.Count; index++)
            {
                if (ordered[index].RecordedAtUtc - ordered[index - 1].RecordedAtUtc > TrackGapThreshold)
                    gaps++;
            }
        }

        return gaps;
    }

    private static int CountStaySegments(
        List<MobileLocationPointEntity> points,
        IReadOnlyDictionary<(Guid Before, Guid After), string>? segmentMerges)
        => BuildTracks(points, DefaultSegmentContext(), segmentMerges)
            .SelectMany(track => track.Segments)
            .Count(segment => segment.Kind == "stay");

    private static long LongestStaySeconds(
        List<MobileLocationPointEntity> points,
        IReadOnlyDictionary<(Guid Before, Guid After), string>? segmentMerges)
        => BuildTracks(points, DefaultSegmentContext(), segmentMerges)
            .SelectMany(track => track.Segments)
            .Where(segment => segment.Kind == "stay")
            .Select(segment => segment.DurationSeconds)
            .DefaultIfEmpty(0)
            .Max();

    private static double TotalDistanceMetersByDevice(
        List<MobileLocationPointEntity> points,
        IReadOnlyDictionary<(Guid Before, Guid After), string>? segmentMerges)
        => BuildTracks(points, DefaultSegmentContext(), segmentMerges)
            .Sum(track => track.DistanceMeters);

    private static MobileLocationQueryContext DefaultSegmentContext()
        => new(
            new MobileAnalyticsRangeDto(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, MobileAnalyticsDefaults.DefaultTimezone, "0001-01-01", "9999-12-31"),
            null,
            MobileLocationQueryService.DefaultMaxAccuracyMeters,
            false,
            null,
            MobileLocationQueryService.DefaultPageSize);

    private static MobileGeoBoundsDto? Bounds(IReadOnlyList<MobileLocationPointEntity> points)
    {
        if (points.Count == 0)
            return null;

        return new MobileGeoBoundsDto(
            points.Min(Latitude),
            points.Min(Longitude),
            points.Max(Latitude),
            points.Max(Longitude));
    }

    private static MobileLocationPathPointDto MapPathPoint(MobileLocationPointEntity point, bool isJump, bool isDrift = false)
        => new(
            point.Id.ToString(),
            point.RecordedAtUtc,
            Latitude(point),
            Longitude(point),
            AccuracyMeters(point),
            point.Quality,
            isDrift ? ["jump-point", "suspected-drift"] : isJump ? ["jump-point"] : []);

    private static MobileLocationPointDto MapPoint(MobileLocationPointEntity point, bool isSuspectedDrift = false)
        => new(
            point.Id,
            point.DeviceId,
            point.RecordedAtUtc,
            point.CreatedAt,
            Latitude(point),
            Longitude(point),
            AccuracyMeters(point),
            point.Provider,
            point.Source,
            DecimalToDouble(point.AltitudeMeters),
            DecimalToDouble(point.VerticalAccuracyMeters),
            DecimalToDouble(point.SpeedMetersPerSecond),
            DecimalToDouble(point.SpeedAccuracyMetersPerSecond),
            DecimalToDouble(point.BearingDegrees),
            DecimalToDouble(point.BearingAccuracyDegrees),
            string.Equals(point.Source, "auto", StringComparison.OrdinalIgnoreCase),
            isSuspectedDrift ? "suspected-drift" : point.Quality,
            point.RawJson);

    private static bool IsUsable(MobileLocationPointEntity point, MobileLocationQueryContext context)
        => !point.IsExcluded
            && !string.Equals(point.Quality, "rejected", StringComparison.OrdinalIgnoreCase)
            && AccuracyMeters(point) < context.MaxAccuracyMeters;

    private static long DurationSeconds(DateTimeOffset start, DateTimeOffset end)
        => Math.Max(0, Convert.ToInt64((end - start).TotalSeconds));

    private static string StableId(string prefix, Guid firstPointId, Guid lastPointId)
        => $"{prefix}_{firstPointId:N}_{lastPointId:N}";

    private static double DistanceMeters(MobileLocationPointEntity from, MobileLocationPointEntity to)
    {
        var lat1 = DegreesToRadians(Latitude(from));
        var lat2 = DegreesToRadians(Latitude(to));
        var deltaLat = DegreesToRadians(Latitude(to) - Latitude(from));
        var deltaLon = DegreesToRadians(Longitude(to) - Longitude(from));
        var a = Math.Sin(deltaLat / 2) * Math.Sin(deltaLat / 2)
            + Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(deltaLon / 2) * Math.Sin(deltaLon / 2);
        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return EarthRadiusMeters * c;
    }

    private static double DegreesToRadians(double degrees)
        => degrees * Math.PI / 180;

    private static double AverageAccuracyMeters(IReadOnlyList<MobileLocationPointEntity> points)
        => points.Count == 0 ? 0 : points.Average(AccuracyMeters);

    private static string LocalLabel(DateTimeOffset value, string timezone)
        => TimeZoneInfo.ConvertTime(value, ResolveTimezone(timezone)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static TimeZoneInfo ResolveTimezone(string timezone)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timezone);
        }
        catch (TimeZoneNotFoundException) when (timezone == MobileAnalyticsDefaults.DefaultTimezone)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
        }
        catch (InvalidTimeZoneException) when (timezone == MobileAnalyticsDefaults.DefaultTimezone)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
        }
    }

    private static double Latitude(MobileLocationPointEntity point)
        => Convert.ToDouble(point.Latitude);

    private static double Longitude(MobileLocationPointEntity point)
        => Convert.ToDouble(point.Longitude);

    private static double AccuracyMeters(MobileLocationPointEntity point)
        => Convert.ToDouble(point.HorizontalAccuracyMeters);

    private static double MedianAccuracy(MobileLocationPointEntity a, MobileLocationPointEntity b)
    {
        var values = new[] { AccuracyMeters(a), AccuracyMeters(b) };
        Array.Sort(values);
        // lower median to be robust against single outlier (for 2 values == min)
        return values[(values.Length - 1) / 2];
    }

    private static double? DecimalToDouble(decimal? value)
        => value is null ? null : Convert.ToDouble(value.Value);

    private enum PairEvidence
    {
        None,
        Stay,
        Move
    }

    private readonly record struct PairClassification(PairEvidence Evidence, bool IsJump);
}
