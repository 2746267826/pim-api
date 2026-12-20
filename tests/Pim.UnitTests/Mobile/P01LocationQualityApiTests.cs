using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Module.Mobile.DTOs;
using Pim.Module.Mobile.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Mobile;

/// <summary>
/// P01 API 专测：只封服务端定位质量门在真实 HTTP 与隔离真库中的消费边界。
/// 按 2026-11-19 用户确认的三条规则钉住可观察行为：
/// 1) accepted / rejected 点分列：history 的双层精度口径、tracks 的
///    IncludeRejected 取证通道、segment points 的原始点详情；
/// 2) 孤立漂移只留在原始详情，不进主轨迹、分段里程、总里程和最高速度；
/// 3) 连续高速按有效路径形成 move、里程和合理最高速度；
/// 4) 缺样按证据接线或留断点，不合成中间点，跨缺口不贡献主指标。
/// 本类不重复产品实现，也不把 RealDb HTTP 结果冒充真机、真实 Chromium 或生产 smoke。
/// </summary>
/// <remarks>
/// 宿主选择：与 R02TimezoneDeterminacyApiTests 同构，走真实 PostgreSQL 一次性隔离库
/// 加 WebApplicationFactory，因为本片要证「HTTP 写入落库 -> HTTP 读回」整链；
/// InMemory 测不出 numeric 精度落库与真实迁移 schema。
/// CI 的 build-api 已提供 PIM_TEST_CONN 指向一次性 postgres:16；本地无真库时本类
/// 经 SkippableFact 显式 Skip（与 RealDb 既定约定一致，不静默通过）。
/// 认证边界：带 token 用例从宿主 DI 取 <see cref="JwtService"/> 签发 access token，
/// 证明「带本宿主认可签名的请求进入受保护 handler」，不证明注册/登录链路。
/// </remarks>
[Trait("DataSource", "RealDb")]
public sealed class P01LocationQualityApiTests
{
    private static readonly DateTimeOffset Base = DateTimeOffset.Parse("2026-12-01T00:00:00Z");

    [SkippableFact]
    public async Task AccuracyTiers_SeparateUsableHistoryFromRejectedForensics()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-quality-device";
        var acceptedAt = Base.AddMinutes(10);
        var rejectedAt = Base.AddMinutes(20);
        const string acceptedRaw = "{\"p01\":\"accepted\"}";
        const string rejectedRaw = "{\"p01\":\"rejected\"}";

        // batch 回执：12m 点 accepted，120m 点写入门标 rejected 并给出原因。
        var upload = await SubmitBatchAsync(client,
            Point(deviceId, acceptedAt, 12, rawJson: acceptedRaw),
            Point(deviceId, rejectedAt, 120, speedMetersPerSecond: 99, rawJson: rejectedRaw));
        Assert.Equal(1, upload.GetProperty("acceptedCount").GetInt32());
        Assert.Equal(1, upload.GetProperty("rejectedCount").GetInt32());
        var itemResults = upload.GetProperty("itemResults").EnumerateArray().ToList();
        var acceptedItem = Assert.Single(
            itemResults.Where(item => item.GetProperty("outcome").GetString() == "accepted"));
        Assert.Equal("accepted", acceptedItem.GetProperty("code").GetString());
        var rejectedItem = Assert.Single(
            itemResults.Where(item => item.GetProperty("outcome").GetString() == "rejected"));
        Assert.Equal("unusable-accuracy", rejectedItem.GetProperty("code").GetString());

        // history 的真实双层口径：maxAccuracyMeters 放宽到 250，accepted 可见，
        // 已在写入门标 rejected 的 120m 点仍不返回。
        var start = Base;
        var end = Base.AddHours(2);
        var history = await GetHistoryAsync(client, deviceId, start, end, maxAccuracyMeters: 250);
        var historyTimes = EnumeratePoints(history)
            .Select(point => point.GetProperty("recordedAtUtc").GetDateTimeOffset())
            .ToList();
        Assert.Contains(acceptedAt, historyTimes);
        Assert.DoesNotContain(rejectedAt, historyTimes);

        // 主轨迹默认口径不纳入 rejected 点。
        var mainTracks = await GetTracksAsync(client, deviceId, start, end, includeRejected: false);
        var mainPathTimes = AllPathTimes(mainTracks);
        Assert.Contains(acceptedAt, mainPathTimes);
        Assert.DoesNotContain(rejectedAt, mainPathTimes);

        // overview 的 raw 计数能看到 rejected，但 usable/主指标只看 accepted。
        var overview = await GetOverviewAsync(client, deviceId, start, end, includeRejected: false);
        Assert.Equal(2, overview.GetProperty("pointCount").GetInt32());
        Assert.Equal(1, overview.GetProperty("usablePointCount").GetInt32());
        Assert.Equal(1, overview.GetProperty("rejectedPointCount").GetInt32());
        Assert.Equal(0d, overview.GetProperty("distanceMeters").GetDouble());
        Assert.Contains("rejected-points", StringList(overview, "qualityFlags"));

        // movement-stats 的最高速度不消费 rejected 点上报的 99 m/s。
        var movement = await GetMovementStatsAsync(client, deviceId, start, end, includeRejected: false);
        Assert.Equal(0d, movement.GetProperty("distanceMeters").GetDouble());
        Assert.Equal(JsonValueKind.Null, movement.GetProperty("maxSpeedMetersPerSecond").ValueKind);

        // 取证通道语义（与主轨迹区分）：IncludeRejected=true 是原始取证通道，
        // tracks/segment path 保留 rejected 点供定位问题，但该通道不作为呈现主轨迹；
        // 默认 IncludeRejected=false 才是主轨迹与主指标口径（上方已断言 rejected 不进入）。
        // segment points 回读完整原始字段。
        var forensicTracks = await GetTracksAsync(client, deviceId, start, end, includeRejected: true);
        var rejectedSegment = RequireSegmentContaining(forensicTracks, rejectedAt);
        Assert.Contains("rejected-points", StringList(rejectedSegment, "qualityFlags"));
        var rejectedPathPoint = RequirePathPoint(rejectedSegment, rejectedAt);
        Assert.Equal("rejected", rejectedPathPoint.GetProperty("quality").GetString());
        Assert.Equal(120d, rejectedPathPoint.GetProperty("horizontalAccuracyMeters").GetDouble());
        Assert.Equal(31.230416, rejectedPathPoint.GetProperty("latitude").GetDouble(), 6);
        Assert.Equal(121.473701, rejectedPathPoint.GetProperty("longitude").GetDouble(), 6);
        Assert.Contains(rejectedAt, AllPathTimes(forensicTracks));
        Assert.Contains(acceptedAt, AllPathTimes(forensicTracks));

        var segmentId = rejectedSegment.GetProperty("id").GetString()!;
        var segmentReadBack = await GetSegmentAsync(
            client, segmentId, deviceId, start, end, includeRejected: true);
        Assert.Equal(segmentId, segmentReadBack.GetProperty("id").GetString());
        Assert.Contains("rejected-points", StringList(segmentReadBack, "qualityFlags"));

        var page = await GetSegmentPointsAsync(
            client, segmentId, deviceId, start, end, includeRejected: true);
        var rejectedDetail = RequireItemAt(page, rejectedAt);
        Assert.Equal("rejected", rejectedDetail.GetProperty("quality").GetString());
        Assert.Equal(120d, rejectedDetail.GetProperty("horizontalAccuracyMeters").GetDouble());
        Assert.Equal(99d, rejectedDetail.GetProperty("speedMetersPerSecond").GetDouble());
        Assert.Equal(rejectedAt, rejectedDetail.GetProperty("recordedAtUtc").GetDateTimeOffset());
        Assert.Equal(31.230416, rejectedDetail.GetProperty("latitude").GetDouble(), 6);
        Assert.Equal(121.473701, rejectedDetail.GetProperty("longitude").GetDouble(), 6);
        AssertRawMarker(rejectedDetail, "rejected");
    }

    [SkippableFact]
    public async Task LateOutOfOrderUploads_EvictAnalyticsAndReadBackByTimestamp()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-late-upload-device";
        var firstAt = Base.AddMinutes(10);
        var middleAt = firstAt.AddSeconds(30);
        var lastAt = firstAt.AddMinutes(1);
        const string walking = "{\"motionSignal\":\"Walking\",\"samplingProfile\":\"standard\"}";

        // Warm the normal cached read paths before any points exist.
        Assert.Empty((await GetAnalyticsAsync(
            client, "tracks", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false))
            .EnumerateArray());
        Assert.Equal(0d, (await GetAnalyticsAsync(
            client, "overview", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false))
            .GetProperty("distanceMeters").GetDouble());
        Assert.Equal(0d, (await GetAnalyticsAsync(
            client, "movement-stats", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false))
            .GetProperty("distanceMeters").GetDouble());

        // Submit the newer sample first to model queued, delayed batch delivery.
        var upload = await SubmitBatchAsync(client,
            Point(deviceId, lastAt, 12, 31.231916, 121.473701, 2.78, walking, bearingDegrees: 0),
            Point(deviceId, firstAt, 12, 31.230416, 121.473701, 2.78, walking, bearingDegrees: 0));
        Assert.Equal(2, upload.GetProperty("acceptedCount").GetInt32());

        var firstRead = await GetAnalyticsAsync(
            client, "tracks", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);
        var track = Assert.Single(firstRead.EnumerateArray());
        var firstPathTimes = AllSegments(firstRead)
            .SelectMany(PathTimes)
            .ToList();
        Assert.Equal(new[] { firstAt, lastAt }, firstPathTimes);
        Assert.Equal(2, track.GetProperty("pointCount").GetInt32());
        Assert.InRange(track.GetProperty("distanceMeters").GetDouble(), 150, 180);
        Assert.InRange((await GetAnalyticsAsync(
            client, "overview", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false))
            .GetProperty("distanceMeters").GetDouble(), 150, 180);
        Assert.InRange((await GetAnalyticsAsync(
            client, "movement-stats", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false))
            .GetProperty("distanceMeters").GetDouble(), 150, 180);

        // Add an older point after the populated response is cached. Readback must rebuild
        // the affected path and metrics, with no dependence on upload order.
        var lateUpload = await SubmitBatchAsync(client,
            Point(deviceId, middleAt, 12, 31.231166, 121.473701, 2.78, walking, bearingDegrees: 0));
        Assert.Equal(1, lateUpload.GetProperty("acceptedCount").GetInt32());

        var refreshedTracks = await GetAnalyticsAsync(
            client, "tracks", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);
        var refreshedTrack = Assert.Single(refreshedTracks.EnumerateArray());
        var refreshedTimes = AllSegments(refreshedTracks)
            .SelectMany(PathTimes)
            .ToList();
        Assert.Equal(new[] { firstAt, middleAt, lastAt }, refreshedTimes);
        Assert.Equal(3, refreshedTrack.GetProperty("pointCount").GetInt32());
        Assert.InRange(refreshedTrack.GetProperty("distanceMeters").GetDouble(), 150, 180);

        var overview = await GetAnalyticsAsync(
            client, "overview", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);
        Assert.InRange(overview.GetProperty("distanceMeters").GetDouble(), 150, 180);
        var movement = await GetAnalyticsAsync(
            client, "movement-stats", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);
        Assert.InRange(movement.GetProperty("distanceMeters").GetDouble(), 150, 180);
        Assert.InRange(NullableDouble(movement.GetProperty("maxSpeedMetersPerSecond")) ?? 0, 2.5, 3.1);

        var singlePointAt = firstAt.AddSeconds(15);
        var singleResponse = await client.PostAsJsonAsync(
            "/api/v1/mobile/location/points",
            Point(deviceId, singlePointAt, 12, 31.230791, 121.473701, 2.78, walking, bearingDegrees: 0));
        Assert.Equal(HttpStatusCode.OK, singleResponse.StatusCode);
        await ReadDataAsync(singleResponse);

        var finalTracks = await GetAnalyticsAsync(
            client, "tracks", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);
        var finalTrack = Assert.Single(finalTracks.EnumerateArray());
        var finalTimes = AllSegments(finalTracks)
            .SelectMany(PathTimes)
            .ToList();
        Assert.Equal(new[] { firstAt, singlePointAt, middleAt, lastAt }, finalTimes);
        Assert.Equal(4, finalTrack.GetProperty("pointCount").GetInt32());
        Assert.InRange(finalTrack.GetProperty("distanceMeters").GetDouble(), 150, 180);
        Assert.InRange((await GetAnalyticsAsync(
            client, "overview", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false))
            .GetProperty("distanceMeters").GetDouble(), 150, 180);
        Assert.InRange((await GetAnalyticsAsync(
            client, "movement-stats", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false))
            .GetProperty("distanceMeters").GetDouble(), 150, 180);
    }

    [SkippableFact]
    public async Task LateDriftPoint_ReclassifiesCachedPathAndRemainsAvailableForForensics()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-late-drift-device";
        var firstAt = Base.AddMinutes(10);
        var driftAt = firstAt.AddSeconds(10);
        var lastAt = firstAt.AddSeconds(20);
        var first = Point(deviceId, firstAt, 12, 31.230416, 121.473701, 7.3,
            "{\"motionSignal\":\"InVehicle\",\"samplingProfile\":\"high-frequency\"}",
            bearingDegrees: 45);
        var last = Point(deviceId, lastAt, 12, 31.231416, 121.474701, 7.3,
            "{\"motionSignal\":\"InVehicle\",\"samplingProfile\":\"high-frequency\"}",
            bearingDegrees: 45);

        await SubmitBatchAsync(client, first, last);
        var cachedTracks = await GetAnalyticsAsync(
            client, "tracks", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);
        var cachedTrack = Assert.Single(cachedTracks.EnumerateArray());
        Assert.Equal(2, cachedTrack.GetProperty("pointCount").GetInt32());
        Assert.Equal(new[] { firstAt, lastAt }, AllSegments(cachedTracks).SelectMany(PathTimes));
        await GetAnalyticsAsync(
            client, "overview", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);
        await GetAnalyticsAsync(
            client, "movement-stats", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);

        var lateUpload = await SubmitBatchAsync(client,
            Point(deviceId, driftAt, 12, 31.250416, 121.473701, 45,
                "{\"motionSignal\":\"Moving\",\"p01\":\"late-drift\"}",
                bearingDegrees: 0));
        Assert.Equal(1, lateUpload.GetProperty("acceptedCount").GetInt32());

        var tracks = await GetAnalyticsAsync(
            client, "tracks", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);
        var track = Assert.Single(tracks.EnumerateArray());
        var mainPathTimes = AllSegments(tracks).SelectMany(PathTimes).ToList();
        Assert.Equal(new[] { firstAt, lastAt }, mainPathTimes);
        Assert.Equal(2, track.GetProperty("pointCount").GetInt32());
        Assert.InRange(track.GetProperty("distanceMeters").GetDouble(), 140, 180);

        var overview = await GetAnalyticsAsync(
            client, "overview", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);
        Assert.InRange(overview.GetProperty("distanceMeters").GetDouble(), 140, 180);
        var movement = await GetAnalyticsAsync(
            client, "movement-stats", deviceId, Base, Base.AddHours(1), includeRejected: false, force: false);
        Assert.InRange(movement.GetProperty("distanceMeters").GetDouble(), 140, 180);
        Assert.InRange(NullableDouble(movement.GetProperty("maxSpeedMetersPerSecond")) ?? 0, 7, 7.6);

        var segment = RequireSegmentSpanning(tracks, driftAt);
        var points = await GetSegmentPointsAsync(
            client, segment.GetProperty("id").GetString()!, deviceId, Base, Base.AddHours(1), includeRejected: true);
        var drift = RequireItemAt(points, driftAt);
        Assert.Equal("suspected-drift", drift.GetProperty("quality").GetString());
        Assert.Equal(45d, drift.GetProperty("speedMetersPerSecond").GetDouble());
    }

    [SkippableFact]
    public async Task IsolatedDrift_RemainsVisibleInForensics()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-drift-forensics-device";
        var aAt = Base.AddMinutes(10);
        var driftAt = aAt.AddSeconds(10);
        var bAt = aAt.AddSeconds(20);

        // A/O/B 都是 accepted（accuracy=12），O 偏离路线且带异常速度 45 m/s。
        var upload = await SubmitBatchAsync(client,
            Point(deviceId, aAt, 12, speedMetersPerSecond: 7.3,
                rawJson: "{\"motionSignal\":\"InVehicle\",\"samplingProfile\":\"high-frequency\"}",
                bearingDegrees: 45, bearingAccuracyDegrees: 2, speedAccuracyMetersPerSecond: 0.5),
            Point(deviceId, driftAt, 12, 31.250416, 121.473701, 45,
                "{\"motionSignal\":\"Moving\",\"p01\":\"drift\"}",
                bearingDegrees: 0, bearingAccuracyDegrees: 2, speedAccuracyMetersPerSecond: 1),
            Point(deviceId, bAt, 12, 31.231416, 121.474701, 7.3,
                "{\"motionSignal\":\"InVehicle\",\"samplingProfile\":\"high-frequency\"}",
                bearingDegrees: 45, bearingAccuracyDegrees: 2, speedAccuracyMetersPerSecond: 0.5));
        Assert.Equal(3, upload.GetProperty("acceptedCount").GetInt32());

        var tracks = await GetTracksAsync(client, deviceId, Base, Base.AddHours(1), includeRejected: true);
        // 漂移点已退出主 Path，故按段起止时间窗定位承载它的分段，再经 segment points 取证。
        var segment = RequireSegmentSpanning(tracks, driftAt);
        var segmentId = segment.GetProperty("id").GetString()!;
        var page = await GetSegmentPointsAsync(
            client, segmentId, deviceId, Base, Base.AddHours(1), includeRejected: true);
        var aDetail = RequireItemAt(page, aAt);
        var driftDetail = RequireItemAt(page, driftAt);
        var bDetail = RequireItemAt(page, bAt);

        Assert.Equal(7.3, aDetail.GetProperty("speedMetersPerSecond").GetDouble(), 3);
        Assert.Equal(0.5, aDetail.GetProperty("speedAccuracyMetersPerSecond").GetDouble(), 3);
        Assert.Equal(45d, aDetail.GetProperty("bearingDegrees").GetDouble());
        Assert.Equal("suspected-drift", driftDetail.GetProperty("quality").GetString());
        Assert.Equal(12d, driftDetail.GetProperty("horizontalAccuracyMeters").GetDouble());
        Assert.Equal(45d, driftDetail.GetProperty("speedMetersPerSecond").GetDouble());
        Assert.Equal(1d, driftDetail.GetProperty("speedAccuracyMetersPerSecond").GetDouble(), 3);
        Assert.Equal(0d, driftDetail.GetProperty("bearingDegrees").GetDouble());
        Assert.Equal(2d, driftDetail.GetProperty("bearingAccuracyDegrees").GetDouble());
        Assert.Equal(31.250416, driftDetail.GetProperty("latitude").GetDouble(), 6);
        Assert.Equal(121.473701, driftDetail.GetProperty("longitude").GetDouble(), 6);
        Assert.Equal(7.3, bDetail.GetProperty("speedMetersPerSecond").GetDouble(), 3);
        Assert.Equal(45d, bDetail.GetProperty("bearingDegrees").GetDouble());
        AssertRawMarker(driftDetail, "drift");
    }

    [SkippableFact]
    public async Task IsolatedDrift_IsExcludedFromMainPath()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-drift-path-device";
        var aAt = Base.AddMinutes(10);
        var driftAt = aAt.AddSeconds(10);
        var bAt = aAt.AddSeconds(20);

        await SubmitBatchAsync(client,
            Point(deviceId, aAt, 12, speedMetersPerSecond: 7.3,
                rawJson: "{\"motionSignal\":\"InVehicle\",\"samplingProfile\":\"high-frequency\"}",
                bearingDegrees: 45, bearingAccuracyDegrees: 2, speedAccuracyMetersPerSecond: 0.5),
            Point(deviceId, driftAt, 12, 31.250416, 121.473701, 45,
                "{\"motionSignal\":\"Moving\"}", bearingDegrees: 0, bearingAccuracyDegrees: 2,
                speedAccuracyMetersPerSecond: 1),
            Point(deviceId, bAt, 12, 31.231416, 121.474701, 7.3,
                "{\"motionSignal\":\"InVehicle\",\"samplingProfile\":\"high-frequency\"}",
                bearingDegrees: 45, bearingAccuracyDegrees: 2, speedAccuracyMetersPerSecond: 0.5));

        var tracks = await GetTracksAsync(client, deviceId, Base, Base.AddHours(1), includeRejected: false);
        var pathTimes = AllPathTimes(tracks);
        var actual = string.Join(", ", pathTimes.Select(at => at.ToString("O")));

        Assert.True(
            !pathTimes.Contains(driftAt) && pathTimes.Contains(aAt) && pathTimes.Contains(bAt),
            $"孤立漂移 O（{driftAt:O}）不得进入主轨迹 Path（服务端不得以 flags 标记代替排除）；实际主轨迹时间: {actual}");
    }

    [SkippableFact]
    public async Task IsolatedDrift_DoesNotContributeToDistanceOrMaxSpeed()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-drift-metrics-device";
        var aAt = Base.AddMinutes(10);
        var driftAt = aAt.AddSeconds(10);
        var bAt = aAt.AddSeconds(20);

        await SubmitBatchAsync(client,
            Point(deviceId, aAt, 12, speedMetersPerSecond: 7.3,
                rawJson: "{\"motionSignal\":\"InVehicle\",\"samplingProfile\":\"high-frequency\"}",
                bearingDegrees: 45, bearingAccuracyDegrees: 2, speedAccuracyMetersPerSecond: 0.5),
            Point(deviceId, driftAt, 12, 31.250416, 121.473701, 45,
                "{\"motionSignal\":\"Moving\"}", bearingDegrees: 0, bearingAccuracyDegrees: 2,
                speedAccuracyMetersPerSecond: 1),
            Point(deviceId, bAt, 12, 31.231416, 121.474701, 7.3,
                "{\"motionSignal\":\"InVehicle\",\"samplingProfile\":\"high-frequency\"}",
                bearingDegrees: 45, bearingAccuracyDegrees: 2, speedAccuracyMetersPerSecond: 0.5));

        var overview = await GetOverviewAsync(
            client, deviceId, Base, Base.AddHours(1), includeRejected: false);
        var movement = await GetMovementStatsAsync(
            client, deviceId, Base, Base.AddHours(1), includeRejected: false);
        var tracks = await GetTracksAsync(
            client, deviceId, Base, Base.AddHours(1), includeRejected: false);
        var trackSegment = RequireSegmentContaining(tracks, bAt);
        var segmentReadBack = await GetSegmentAsync(
            client,
            trackSegment.GetProperty("id").GetString()!,
            deviceId,
            Base,
            Base.AddHours(1),
            includeRejected: false);
        var overviewDistance = overview.GetProperty("distanceMeters").GetDouble();
        var movementDistance = movement.GetProperty("distanceMeters").GetDouble();
        var segmentDistance = segmentReadBack.GetProperty("distanceMeters").GetDouble();
        var maxSpeed = NullableDouble(movement.GetProperty("maxSpeedMetersPerSecond"));
        var trackDistance = tracks.EnumerateArray()
            .Sum(track => track.GetProperty("distanceMeters").GetDouble());
        var expectedDistance = DistanceMeters(31.230416, 121.473701, 31.231416, 121.474701);
        var expectedSpeed = 7.3;
        var trackPointCount = tracks.EnumerateArray()
            .Sum(track => track.GetProperty("pointCount").GetInt32());
        var segmentPointCount = segmentReadBack.GetProperty("pointCount").GetInt32();
        var pathTimes = PathTimes(segmentReadBack);
        var actual = $"trackPointCount={trackPointCount}; segmentPointCount={segmentPointCount}; "
            + $"path=[{string.Join(",", pathTimes.Select(at => at.ToString("O")))}]; "
            + $"trackDistance={trackDistance:0.###}; segmentDistance={segmentDistance:0.###}; "
            + $"overview.distanceMeters={overviewDistance:0.###}; "
            + $"movement.distanceMeters={movementDistance:0.###}; "
            + $"movement.maxSpeedMetersPerSecond={(maxSpeed is null ? "null" : maxSpeed.Value.ToString("0.###"))}; "
            + $"expectedBridgeDistance={expectedDistance:0.###}; expectedMaxSpeed={expectedSpeed:0.###}";

        Assert.True(
            trackPointCount == 2
            && segmentPointCount == 2
            && !pathTimes.Contains(driftAt)
            && Math.Abs(trackDistance - expectedDistance) < 10
            && Math.Abs(segmentDistance - expectedDistance) < 10
            && Math.Abs(overviewDistance - expectedDistance) < 10
            && Math.Abs(movementDistance - expectedDistance) < 10
            && maxSpeed is not null && Math.Abs(maxSpeed.Value - expectedSpeed) < 0.5,
            $"孤立漂移 O 不得进入主轨迹/分段计数，亦不得贡献里程或最高速度；A/B 间可信连接只计一次，实际 {actual}");
    }

    [SkippableFact]
    public async Task ContinuousHighSpeed_FormsMoveWithDistanceAndPlausibleMaxSpeed()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-high-speed-device";

        // 5 个连续点，每 20s 北移约 644m（32.2 m/s），高于现行 jump pair 门限但证据连续。
        var points = Enumerable.Range(0, 5)
            .Select(index => Point(
                deviceId,
                Base.AddSeconds(index * 20),
                12,
                31.230416 + index * 0.0058,
                121.473701,
                32.2,
                "{\"motionSignal\":\"InVehicle\",\"samplingProfile\":\"high-frequency\"}",
                bearingDegrees: 0,
                bearingAccuracyDegrees: 2))
            .ToArray();
        var upload = await SubmitBatchAsync(client, points);
        Assert.Equal(5, upload.GetProperty("acceptedCount").GetInt32());

        var start = Base;
        var end = Base.AddMinutes(5);
        var tracks = await GetTracksAsync(client, deviceId, start, end, includeRejected: false);
        var trackSegments = AllSegments(tracks);
        var segments = new List<JsonElement>();
        foreach (var segment in trackSegments)
            segments.Add(await GetSegmentAsync(
                client, segment.GetProperty("id").GetString()!, deviceId, start, end, includeRejected: false));
        var overview = await GetOverviewAsync(client, deviceId, start, end, includeRejected: false);
        var movement = await GetMovementStatsAsync(client, deviceId, start, end, includeRejected: false);
        var maxSpeed = NullableDouble(movement.GetProperty("maxSpeedMetersPerSecond"));
        var expectedDistance = points
            .Zip(points.Skip(1), (from, to) => DistanceMeters(from.Latitude, from.Longitude, to.Latitude, to.Longitude))
            .Sum();
        var trackDistance = tracks.EnumerateArray()
            .Sum(track => track.GetProperty("distanceMeters").GetDouble());
        var segmentDistance = segments.Sum(segment => segment.GetProperty("distanceMeters").GetDouble());
        var overviewDistance = overview.GetProperty("distanceMeters").GetDouble();
        var movementDistance = movement.GetProperty("distanceMeters").GetDouble();
        var allPath = segments.SelectMany(EnumeratePath).ToList();
        var actual = $"segments={DescribeSegments(segments)}; trackDistance={trackDistance:0.###}; "
            + $"segmentDistance={segmentDistance:0.###}; overviewDistance={overviewDistance:0.###}; "
            + $"movementDistance={movementDistance:0.###}; maxSpeed={maxSpeed?.ToString("0.###") ?? "null"}; "
            + $"expectedDistance={expectedDistance:0.###}; pathCount={allPath.Count}";
        var issues = new List<string>();
        if (!segments.Any(segment => segment.GetProperty("kind").GetString() == "move"))
            issues.Add("no move segment");
        if (tracks.EnumerateArray().Sum(track => track.GetProperty("pointCount").GetInt32()) != 5
            || allPath.Count != 5)
            issues.Add("track/path point count is not five");
        if (segments.SelectMany(segment => StringList(segment, "qualityFlags")).Contains("jump-point"))
            issues.Add("continuous points flagged jump-point");
        if (Math.Abs(trackDistance - expectedDistance) > 200
            || Math.Abs(segmentDistance - expectedDistance) > 200
            || Math.Abs(overviewDistance - expectedDistance) > 200
            || Math.Abs(movementDistance - expectedDistance) > 200)
            issues.Add("one or more distance projections do not match the continuous path");
        if (maxSpeed is null || maxSpeed <= 30 || maxSpeed >= 35)
            issues.Add("max speed is not in the expected 30-35 m/s interval");
        Assert.True(issues.Count == 0, $"连续高速不应因单一 pair-speed 门槛被丢弃：{string.Join("; ", issues)}；实际 {actual}");
    }

    [SkippableFact]
    public async Task ContinuousHighSpeed_LegacyRecordsWithoutSpeedBearingProfile_FormMove()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-high-speed-legacy-device";

        // 旧记录正对照：5 点同向、同间隔、合法精度，但缺 speed/bearing/samplingProfile，
        // 仅以坐标、时间、精度和几何连续性判为连续移动。
        var points = Enumerable.Range(0, 5)
            .Select(index => Point(
                deviceId,
                Base.AddSeconds(index * 20),
                12,
                31.230416 + index * 0.0058,
                121.473701,
                speedMetersPerSecond: null,
                rawJson: "{}",
                bearingDegrees: null,
                bearingAccuracyDegrees: null))
            .ToArray();
        var upload = await SubmitBatchAsync(client, points);
        Assert.Equal(5, upload.GetProperty("acceptedCount").GetInt32());

        var start = Base;
        var end = Base.AddMinutes(5);
        var tracks = await GetTracksAsync(client, deviceId, start, end, includeRejected: false);
        var segments = AllSegments(tracks);
        var expectedDistance = points
            .Zip(points.Skip(1), (from, to) => DistanceMeters(from.Latitude, from.Longitude, to.Latitude, to.Longitude))
            .Sum();
        var trackDistance = tracks.EnumerateArray()
            .Sum(track => track.GetProperty("distanceMeters").GetDouble());
        var hasMove = segments.Any(segment => segment.GetProperty("kind").GetString() == "move");
        var hasJumpFlag = segments.SelectMany(segment => StringList(segment, "qualityFlags")).Contains("jump-point");
        var pathCount = segments.SelectMany(EnumeratePath).Count();
        Assert.True(
            hasMove && !hasJumpFlag && pathCount == 5 && Math.Abs(trackDistance - expectedDistance) < 200,
            $"旧记录连续高速（缺 speed/bearing/profile）应按坐标/时间/精度/连续性形成 move；"
            + $"hasMove={hasMove}, hasJumpFlag={hasJumpFlag}, pathCount={pathCount}, "
            + $"trackDistance={trackDistance:0.###}, expectedDistance={expectedDistance:0.###}, segments={DescribeSegments(segments)}");
    }

    [SkippableFact]
    public async Task ContinuousHighSpeed_LegacyRecordsWithDirectionBreak_RemainJumpExcluded()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-high-speed-legacy-break-device";

        // 旧记录反对照：点距/间隔同为高速尺度，但方向在第 3 点折返，几何连续性不成立，
        // 不得以缺字段为由整段豁免 jump 门限。
        var latitudeSteps = new[] { 0.0, 0.0058, 0.0116, 0.0058, 0.0 };
        var points = Enumerable.Range(0, 5)
            .Select(index => Point(
                deviceId,
                Base.AddSeconds(index * 20),
                12,
                31.230416 + latitudeSteps[index],
                121.473701,
                speedMetersPerSecond: null,
                rawJson: "{}",
                bearingDegrees: null,
                bearingAccuracyDegrees: null))
            .ToArray();
        var upload = await SubmitBatchAsync(client, points);
        Assert.Equal(5, upload.GetProperty("acceptedCount").GetInt32());

        var tracks = await GetTracksAsync(client, deviceId, Base, Base.AddMinutes(5), includeRejected: false);
        var segments = AllSegments(tracks);
        var trackDistance = tracks.EnumerateArray()
            .Sum(track => track.GetProperty("distanceMeters").GetDouble());
        var hasJumpFlag = segments.SelectMany(segment => StringList(segment, "qualityFlags")).Contains("jump-point");
        Assert.True(
            hasJumpFlag && trackDistance == 0,
            $"旧记录高速方向折返不得被判为连续 move；hasJumpFlag={hasJumpFlag}, trackDistance={trackDistance:0.###}, "
            + $"segments={DescribeSegments(segments)}");
    }

    [SkippableFact]
    public async Task SupportedShortGap_ConnectsMoveSegment()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-short-gap-device";
        var aAt = Base.AddMinutes(10);
        var bAt = aAt.AddMinutes(1);

        await SubmitBatchAsync(client,
            Point(deviceId, aAt, 12, 31.230416, 121.473701, 3.3,
                "{\"motionSignal\":\"Walking\",\"samplingProfile\":\"standard\"}", bearingDegrees: 0),
            Point(deviceId, bAt, 12, 31.232416, 121.473701, 3.3,
                "{\"motionSignal\":\"Walking\",\"samplingProfile\":\"standard\"}", bearingDegrees: 0));

        var tracks = await GetTracksAsync(client, deviceId, Base, Base.AddHours(1), includeRejected: false);
        var trackSegment = RequireSegmentContaining(tracks, bAt);
        var segment = await GetSegmentAsync(
            client, trackSegment.GetProperty("id").GetString()!, deviceId, Base, Base.AddHours(1), includeRejected: false);
        Assert.Equal("move", segment.GetProperty("kind").GetString());
        var pathTimes = PathTimes(segment);
        Assert.Contains(aAt, pathTimes);
        Assert.Contains(bAt, pathTimes);
        Assert.InRange(segment.GetProperty("distanceMeters").GetDouble(), 150, 250);

        var overview = await GetOverviewAsync(client, deviceId, Base, Base.AddHours(1), includeRejected: false);
        Assert.InRange(overview.GetProperty("distanceMeters").GetDouble(), 150, 250);
        var movement = await GetMovementStatsAsync(client, deviceId, Base, Base.AddHours(1), includeRejected: false);
        Assert.InRange(movement.GetProperty("distanceMeters").GetDouble(), 150, 250);
        Assert.InRange(NullableDouble(movement.GetProperty("maxSpeedMetersPerSecond")) ?? 0, 2.5, 3.5);
    }

    [SkippableFact]
    public async Task UnsupportedGap_LeavesBreakpointOrMissingFlag()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-long-gap-device";
        var aAt = Base.AddMinutes(10);
        var bAt = Base.AddMinutes(50);

        // 40 分钟缺口、两端位移仍落在缓动/静止区间，证据不足以认定连续移动。
        await SubmitBatchAsync(client,
            Point(deviceId, aAt, 12, 31.230416, 121.473701, rawJson: "{\"motionSignal\":\"Still\"}"),
            Point(deviceId, bAt, 12, 31.240416, 121.473701, rawJson: "{\"motionSignal\":\"Still\"}"));

        var tracks = await GetTracksAsync(client, deviceId, Base, Base.AddHours(1), includeRejected: false);
        var trackSegments = AllSegments(tracks);
        var segments = new List<JsonElement>();
        foreach (var segment in trackSegments)
            segments.Add(await GetSegmentAsync(
                client,
                segment.GetProperty("id").GetString()!,
                deviceId,
                Base,
                Base.AddHours(1),
                includeRejected: false));
        var spansGap = segments.Any(segment =>
        {
            var pathTimes = PathTimes(segment);
            return pathTimes.Contains(aAt) && pathTimes.Contains(bAt);
        });
        var gapSpanningSegments = segments
            .Where(segment =>
            {
                var pathTimes = PathTimes(segment);
                return pathTimes.Contains(aAt) && pathTimes.Contains(bAt);
            })
            .ToList();
        var gapEdgeSeconds = gapSpanningSegments.Count == 0
            ? 0
            : (long)(bAt - aAt).TotalSeconds;
        var overview = await GetOverviewAsync(client, deviceId, Base, Base.AddHours(1), includeRejected: false);
        var flags = segments.SelectMany(segment => StringList(segment, "qualityFlags"))
            .Concat(StringList(overview, "qualityFlags"))
            .ToList();
        // 无条件要求：缺口两侧分段均须经现有 qualityFlags 字段读回 large-gap 与实际缺失秒数，
        // 不以断点成立真空放行标记/时长要求。
        var expectedGapFlag = $"large-gap:{(long)(bAt - aAt).TotalSeconds}";
        var segmentsWithGapFlag = segments
            .Count(segment => StringList(segment, "qualityFlags").Contains(expectedGapFlag));
        var hasMissingFlag = flags.Contains(expectedGapFlag);
        var hasBreakFlagOnGapSegment = segmentsWithGapFlag == segments.Count && segments.Count == 2;
        var gapsAreBreakpoints = !spansGap
            && segments.Count == 2
            && segments.All(segment => segment.GetProperty("path").GetArrayLength() == 1);
        var movement = await GetMovementStatsAsync(client, deviceId, Base, Base.AddHours(1), includeRejected: false);
        var stays = overview.GetProperty("stayCount").GetInt32();
        var longestStaySeconds = overview.GetProperty("longestStaySeconds").GetInt64();
        var statsDistance = movement.GetProperty("distanceMeters").GetDouble();
        var maxSpeed = NullableDouble(movement.GetProperty("maxSpeedMetersPerSecond"));
        var trackDistance = tracks.EnumerateArray()
            .Sum(track => track.GetProperty("distanceMeters").GetDouble());
        var segmentDistance = segments.Sum(segment => segment.GetProperty("distanceMeters").GetDouble());

        Assert.True(
            gapsAreBreakpoints
            && hasMissingFlag
            && hasBreakFlagOnGapSegment
            && longestStaySeconds < (long)TimeSpan.FromMinutes(30).TotalSeconds
            && trackDistance == 0
            && segmentDistance == 0
            && statsDistance == 0
            && maxSpeed is null,
            $"证据不足的 40 分钟缺口必须断点且两侧分段读回 large-gap:{(long)(bAt - aAt).TotalSeconds}，并不得连线、计里程、最高速度或 stay；实际 spansGap={spansGap}, gapEdgeSeconds={gapEdgeSeconds}, gapsAreBreakpoints={gapsAreBreakpoints}, segmentsWithGapFlag={segmentsWithGapFlag}/{segments.Count}, hasBreakFlagOnGapSegment={hasBreakFlagOnGapSegment}, "
            + $"flags=[{string.Join(",", flags)}], stayCount={stays}, longestStaySeconds={longestStaySeconds}, "
            + $"track/segment/movement distance={trackDistance:0.###}/{segmentDistance:0.###}/{statsDistance:0.###}, "
            + $"maxSpeed={maxSpeed?.ToString("0.###") ?? "null"}, "
            + $"segments={DescribeSegments(segments)}");
    }

    [SkippableFact]
    public async Task SignalGap_DoesNotSynthesizeIntermediatePoints()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-gap-device";

        var firstAt = Base.AddMinutes(10);
        var secondAt = Base.AddMinutes(15);
        var thirdAt = Base.AddMinutes(20);
        var fourthAt = Base.AddMinutes(50);
        var fifthAt = Base.AddMinutes(55);
        var first = (Latitude: 31.230416, Longitude: 121.473701);
        var second = (Latitude: 31.234416, Longitude: 121.473701);
        var third = (Latitude: 31.238416, Longitude: 121.473701);
        var fourth = (Latitude: 31.338416, Longitude: 121.473701);
        var fifth = (Latitude: 31.342416, Longitude: 121.473701);
        await SubmitBatchAsync(client,
            Point(deviceId, firstAt, 12, first.Latitude, first.Longitude, rawJson: "{\"motionSignal\":\"Walking\"}"),
            Point(deviceId, secondAt, 12, second.Latitude, second.Longitude, rawJson: "{\"motionSignal\":\"Walking\"}"),
            Point(deviceId, thirdAt, 12, third.Latitude, third.Longitude, rawJson: "{\"motionSignal\":\"Walking\"}"),
            Point(deviceId, fourthAt, 12, fourth.Latitude, fourth.Longitude, rawJson: "{\"motionSignal\":\"Still\"}"),
            Point(deviceId, fifthAt, 12, fifth.Latitude, fifth.Longitude, rawJson: "{\"motionSignal\":\"Walking\"}"));

        var data = await GetHistoryAsync(client, deviceId, Base, Base.AddHours(2));
        var times = EnumeratePoints(data)
            .Select(p => p.GetProperty("recordedAtUtc").GetDateTimeOffset())
            .OrderBy(t => t)
            .ToList();

        Assert.Equal(5, times.Count);
        Assert.Equal(new[] { firstAt, secondAt, thirdAt, fourthAt, fifthAt }, times);
        // 缺口真实存在：相邻两点间隔 30 分钟，未被任何合成点填充。
        var maxGap = times.Zip(times.Skip(1), (a, b) => b - a).Max();
        Assert.Equal(TimeSpan.FromMinutes(30), maxGap);
        Assert.DoesNotContain(times, t => t > thirdAt && t < fourthAt);
        Assert.All(EnumeratePoints(data), point =>
            Assert.Equal(12d, point.GetProperty("horizontalAccuracyMeters").GetDouble()));

        var tracks = await GetTracksAsync(client, deviceId, Base, Base.AddHours(2), includeRejected: false);
        var trackSegments = AllSegments(tracks);
        var segments = new List<JsonElement>();
        foreach (var segment in trackSegments)
            segments.Add(await GetSegmentAsync(
                client,
                segment.GetProperty("id").GetString()!,
                deviceId,
                Base,
                Base.AddHours(2),
                includeRejected: false));
        var pathTimes = AllPathTimes(tracks);
        var expectedDistance = DistanceMeters(first.Latitude, first.Longitude, second.Latitude, second.Longitude)
            + DistanceMeters(second.Latitude, second.Longitude, third.Latitude, third.Longitude)
            + DistanceMeters(fourth.Latitude, fourth.Longitude, fifth.Latitude, fifth.Longitude);
        var trackDistance = tracks.EnumerateArray().Sum(track => track.GetProperty("distanceMeters").GetDouble());
        var segmentDistance = segments.Sum(segment => segment.GetProperty("distanceMeters").GetDouble());
        var overview = await GetOverviewAsync(client, deviceId, Base, Base.AddHours(2), includeRejected: false);
        var movement = await GetMovementStatsAsync(client, deviceId, Base, Base.AddHours(2), includeRejected: false);
        var overviewDistance = overview.GetProperty("distanceMeters").GetDouble();
        var movementDistance = movement.GetProperty("distanceMeters").GetDouble();
        var maxSpeed = NullableDouble(movement.GetProperty("maxSpeedMetersPerSecond"));
        var flags = StringList(overview, "qualityFlags")
            .Concat(segments.SelectMany(segment => StringList(segment, "qualityFlags")))
            .ToList();
        var crossesGap = segments.Any(segment =>
        {
            var segmentTimes = PathTimes(segment);
            return segmentTimes.Contains(thirdAt) && segmentTimes.Contains(fourthAt);
        });
        var expectedGapFlag = $"large-gap:{(long)(fourthAt - thirdAt).TotalSeconds}";
        var hasGapMarker = flags.Contains(expectedGapFlag);
        var segmentsBorderingGap = segments
            .Where(segment =>
            {
                var segmentTimes = PathTimes(segment);
                return segmentTimes.Contains(thirdAt) || segmentTimes.Contains(fourthAt);
            })
            .ToList();
        var gapBorderSegmentsCarryFlag = segmentsBorderingGap.Count == 2
            && segmentsBorderingGap.All(segment => StringList(segment, "qualityFlags").Contains(expectedGapFlag));
        var segmentPages = new List<JsonElement>();
        foreach (var segment in segments)
            segmentPages.Add(await GetSegmentPointsAsync(
                client, segment.GetProperty("id").GetString()!, deviceId, Base, Base.AddHours(2), includeRejected: false));
        var detailTimes = segmentPages
            .SelectMany(page => page.GetProperty("items").EnumerateArray())
            .Select(point => point.GetProperty("recordedAtUtc").GetDateTimeOffset())
            .OrderBy(at => at)
            .ToList();

        Assert.Equal(new[] { firstAt, secondAt, thirdAt, fourthAt, fifthAt }, pathTimes.OrderBy(at => at));
        Assert.Equal(new[] { firstAt, secondAt, thirdAt, fourthAt, fifthAt }, detailTimes);
        var coversGapEdge = segments.Any(segment =>
        {
            var times = PathTimes(segment).OrderBy(at => at).ToList();
            for (var i = 1; i < times.Count; i++)
            {
                if (times[i - 1] == thirdAt && times[i] == fourthAt)
                    return true;
            }

            return false;
        });
        var gapEdgeSeconds = (fourthAt - thirdAt).TotalSeconds;
        Assert.True(
            !coversGapEdge
            && !crossesGap
            && hasGapMarker
            && gapBorderSegmentsCarryFlag
            && Math.Abs(trackDistance - expectedDistance) < 50
            && Math.Abs(segmentDistance - expectedDistance) < 50
            && Math.Abs(overviewDistance - expectedDistance) < 50
            && Math.Abs(movementDistance - expectedDistance) < 50
            && maxSpeed is not null && maxSpeed < 2,
            $"30 分钟矛盾缺口必须断点、两侧分段读回 large-gap:{(long)(fourthAt - thirdAt).TotalSeconds} 且不得跨线计入轨迹/分段/里程/最高速度；coversGapEdge={coversGapEdge}, gapEdgeSeconds={gapEdgeSeconds}, crossesGap={crossesGap}, "
            + $"hasGapMarker={hasGapMarker}, gapBorderSegmentsCarryFlag={gapBorderSegmentsCarryFlag} ({segmentsBorderingGap.Count} segments), flags=[{string.Join(",", flags)}], "
            + $"distance track/segment/overview/movement={trackDistance:0.###}/{segmentDistance:0.###}/{overviewDistance:0.###}/{movementDistance:0.###}, "
            + $"expectedSupportedDistance={expectedDistance:0.###}, maxSpeed={maxSpeed?.ToString("0.###") ?? "null"}, "
            + $"segments={DescribeSegments(segments)}");
    }

    [SkippableFact]
    public async Task HistoryReadBack_EchoesEffectiveAccuracyAndHonorsDeviceAndWindow()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-echo-device";
        const string otherDeviceId = "p01-other-device";

        var insideAt = Base.AddMinutes(30);
        var beforeAt = Base.AddMinutes(-30);
        var afterAt = Base.AddMinutes(90);
        await SubmitPointAsync(client, deviceId, insideAt, accuracyMeters: 12);
        await SubmitPointAsync(client, deviceId, beforeAt, accuracyMeters: 12);
        await SubmitPointAsync(client, deviceId, afterAt, accuracyMeters: 12);
        await SubmitPointAsync(client, otherDeviceId, insideAt.AddMinutes(5), accuracyMeters: 12);

        var start = Base;
        var end = Base.AddHours(1);
        var data = await GetHistoryAsync(client, deviceId, start, end, maxAccuracyMeters: 80);

        // 响应回显有效精度参数与请求一致。
        Assert.Equal(80d, data.GetProperty("maxAccuracyMeters").GetDouble());
        Assert.Equal(deviceId, data.GetProperty("deviceId").GetString());
        Assert.Equal(start, data.GetProperty("start").GetDateTimeOffset());
        Assert.Equal(end, data.GetProperty("end").GetDateTimeOffset());

        var points = EnumeratePoints(data);
        var single = Assert.Single(points);
        Assert.Equal(deviceId, single.GetProperty("deviceId").GetString());
        Assert.Equal(insideAt, single.GetProperty("recordedAtUtc").GetDateTimeOffset());
    }

    [SkippableFact]
    public async Task UnauthenticatedHistoryRequest_FailsClosed()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var anonymous = factory.CreateClient();

        var response = await anonymous.GetAsync(
            $"/api/v1/mobile/location/history?deviceId=p01-quality-device"
            + $"&start={Uri.EscapeDataString(Base.ToString("O"))}"
            + $"&end={Uri.EscapeDataString(Base.AddHours(2).ToString("O"))}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("\"points\"", raw, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(TempMigrationDatabase Db, WebApplicationFactory<Program> Factory)>
        NewIsolatedHostAsync()
    {
        PimDbContext.RegisterModuleAssembly(typeof(MobileLocationPointEntity).Assembly);
        var temp = await TempMigrationDatabase.CreateAsync("test_p01_location_quality");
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
                Path.Combine(Path.GetTempPath(), $"pim-p01-dp-{Guid.NewGuid():N}"));
        });
        return (temp, factory);
    }

    private static HttpClient Authed(WebApplicationFactory<Program> factory, Guid userId)
    {
        var jwt = factory.Services.GetRequiredService<JwtService>();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", jwt.GenerateAccessToken(userId, $"p01-{userId:N}", "user"));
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
            Username = $"p01-{userId:N}"[..24],
            Email = $"p01-{userId:N}@example.com",
            PasswordHash = PasswordHasher.Hash("p01-location-quality-secret"),
            DisplayName = "P01 tester",
            Role = "user",
            IsActive = true
        });
        await db.SaveChangesAsync();
        return userId;
    }

    private static async Task<JsonElement> SubmitPointAsync(
        HttpClient client, string deviceId, DateTimeOffset recordedAtUtc, double accuracyMeters)
    {
        var response = await client.PostAsJsonAsync(
            "/api/v1/mobile/location/points",
            Point(deviceId, recordedAtUtc, accuracyMeters));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadDataAsync(response);
    }

    private static async Task<JsonElement> SubmitBatchAsync(
        HttpClient client, params MobileLocationPointRequest[] points)
    {
        var response = await client.PostAsJsonAsync(
            "/api/v1/mobile/location/points/batch",
            new MobileLocationPointsUploadRequest(points));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadDataAsync(response);
    }

    private static MobileLocationPointRequest Point(
        string deviceId,
        DateTimeOffset recordedAtUtc,
        double accuracyMeters,
        double latitude = 31.230416,
        double longitude = 121.473701,
        double? speedMetersPerSecond = null,
        string rawJson = "{}",
        double? bearingDegrees = null,
        double? bearingAccuracyDegrees = null,
        double? speedAccuracyMetersPerSecond = null)
        => new(
            deviceId,
            recordedAtUtc,
            latitude,
            longitude,
            accuracyMeters,
            "gps",
            "manual",
            null,
            null,
            speedMetersPerSecond,
            speedAccuracyMetersPerSecond,
            bearingDegrees,
            bearingAccuracyDegrees,
            false,
            rawJson);

    private static async Task<JsonElement> GetHistoryAsync(
        HttpClient client,
        string deviceId,
        DateTimeOffset start,
        DateTimeOffset end,
        double? maxAccuracyMeters = null)
    {
        var url = $"/api/v1/mobile/location/history?deviceId={Uri.EscapeDataString(deviceId)}"
            + $"&start={Uri.EscapeDataString(start.ToString("O"))}"
            + $"&end={Uri.EscapeDataString(end.ToString("O"))}";
        if (maxAccuracyMeters is not null)
            url += $"&maxAccuracyMeters={maxAccuracyMeters.Value}";

        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadDataAsync(response);
    }

    private static Task<JsonElement> GetTracksAsync(
        HttpClient client,
        string deviceId,
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeRejected)
        => GetAnalyticsAsync(client, "tracks", deviceId, start, end, includeRejected);

    private static Task<JsonElement> GetOverviewAsync(
        HttpClient client,
        string deviceId,
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeRejected)
        => GetAnalyticsAsync(client, "overview", deviceId, start, end, includeRejected);

    private static Task<JsonElement> GetMovementStatsAsync(
        HttpClient client,
        string deviceId,
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeRejected)
        => GetAnalyticsAsync(client, "movement-stats", deviceId, start, end, includeRejected);

    private static async Task<JsonElement> GetAnalyticsAsync(
        HttpClient client,
        string route,
        string deviceId,
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeRejected,
        bool force = true)
    {
        var url = $"/api/v1/mobile/location/analytics/{route}?"
            + AnalyticsQuery(deviceId, start, end, includeRejected, force);
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadDataAsync(response);
    }

    private static async Task<JsonElement> GetSegmentAsync(
        HttpClient client,
        string segmentId,
        string deviceId,
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeRejected)
    {
        var url = $"/api/v1/mobile/location/analytics/segments/{Uri.EscapeDataString(segmentId)}?"
            + AnalyticsQuery(deviceId, start, end, includeRejected);
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadDataAsync(response);
    }

    private static async Task<JsonElement> GetSegmentPointsAsync(
        HttpClient client,
        string segmentId,
        string deviceId,
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeRejected)
    {
        var url = $"/api/v1/mobile/location/analytics/segments/{Uri.EscapeDataString(segmentId)}/points?"
            + AnalyticsQuery(deviceId, start, end, includeRejected);
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadDataAsync(response);
    }

    private static string AnalyticsQuery(
        string deviceId, DateTimeOffset start, DateTimeOffset end, bool includeRejected, bool force = true)
        => $"rangeStartUtc={Uri.EscapeDataString(start.ToString("O"))}"
            + $"&rangeEndUtc={Uri.EscapeDataString(end.ToString("O"))}"
            + $"&timezone={Uri.EscapeDataString("Asia/Shanghai")}"
            + $"&deviceId={Uri.EscapeDataString(deviceId)}"
            + $"&includeRejected={(includeRejected ? "true" : "false")}"
            + (force ? "&force=true" : string.Empty);

    private static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(raw), $"Empty response body for {(int)response.StatusCode}");
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        Assert.Equal(0, root.GetProperty("code").GetInt32());
        return root.GetProperty("data").Clone();
    }

    private static List<JsonElement> EnumeratePoints(JsonElement data)
    {
        Assert.Equal(JsonValueKind.Object, data.ValueKind);
        var points = data.GetProperty("points");
        Assert.Equal(JsonValueKind.Array, points.ValueKind);
        return points.EnumerateArray().Select(point => point.Clone()).ToList();
    }

    private static List<JsonElement> AllSegments(JsonElement tracks)
    {
        Assert.Equal(JsonValueKind.Array, tracks.ValueKind);
        return tracks.EnumerateArray()
            .SelectMany(track => track.GetProperty("segments").EnumerateArray())
            .Select(segment => segment.Clone())
            .ToList();
    }

    private static List<JsonElement> EnumeratePath(JsonElement segment)
    {
        var path = segment.GetProperty("path");
        Assert.Equal(JsonValueKind.Array, path.ValueKind);
        return path.EnumerateArray().Select(point => point.Clone()).ToList();
    }

    private static List<DateTimeOffset> PathTimes(JsonElement segment)
        => EnumeratePath(segment)
            .Select(point => point.GetProperty("recordedAtUtc").GetDateTimeOffset())
            .ToList();

    private static List<DateTimeOffset> AllPathTimes(JsonElement tracks)
        => AllSegments(tracks).SelectMany(PathTimes).ToList();

    private static JsonElement RequireSegmentContaining(JsonElement tracks, DateTimeOffset at)
    {
        var segments = AllSegments(tracks);
        var found = segments.FirstOrDefault(segment => PathTimes(segment).Contains(at));
        Assert.True(
            found.ValueKind != JsonValueKind.Undefined,
            $"没有 segment 包含点 {at:O}; segments={DescribeSegments(segments)}");
        return found;
    }

    private static JsonElement RequireSegmentSpanning(JsonElement tracks, DateTimeOffset at)
    {
        var segments = AllSegments(tracks);
        var found = segments.FirstOrDefault(segment =>
            at >= segment.GetProperty("startUtc").GetDateTimeOffset()
            && at <= segment.GetProperty("endUtc").GetDateTimeOffset());
        Assert.True(
            found.ValueKind != JsonValueKind.Undefined,
            $"没有 segment 时间窗覆盖点 {at:O}; segments={DescribeSegments(segments)}");
        return found;
    }

    private static JsonElement RequirePathPoint(JsonElement segment, DateTimeOffset at)
    {
        var found = EnumeratePath(segment)
            .FirstOrDefault(point => point.GetProperty("recordedAtUtc").GetDateTimeOffset() == at);
        Assert.True(
            found.ValueKind != JsonValueKind.Undefined,
            $"segment path 不含点 {at:O}; path={string.Join(",", PathTimes(segment).Select(t => t.ToString("O")))}");
        return found;
    }

    private static JsonElement RequireItemAt(JsonElement page, DateTimeOffset at)
    {
        Assert.Equal(JsonValueKind.Object, page.ValueKind);
        var items = page.GetProperty("items").EnumerateArray().ToList();
        var found = items.FirstOrDefault(item =>
            item.GetProperty("recordedAtUtc").GetDateTimeOffset() == at);
        Assert.True(
            found.ValueKind != JsonValueKind.Undefined,
            $"segment points 不含点 {at:O}; items={string.Join(",", items.Select(item => item.GetProperty("recordedAtUtc").GetDateTimeOffset().ToString("O")))}");
        return found;
    }

    private static List<string> StringList(JsonElement element, string property)
    {
        var array = element.GetProperty(property);
        Assert.Equal(JsonValueKind.Array, array.ValueKind);
        return array.EnumerateArray().Select(value => value.GetString()!).ToList();
    }

    private static double? NullableDouble(JsonElement element)
        => element.ValueKind == JsonValueKind.Null ? null : element.GetDouble();

    private static void AssertRawMarker(JsonElement point, string expected)
    {
        var raw = point.GetProperty("rawJson").GetString();
        Assert.False(string.IsNullOrWhiteSpace(raw), "rawJson 不得丢失");
        using var document = JsonDocument.Parse(raw!);
        Assert.Equal(expected, document.RootElement.GetProperty("p01").GetString());
    }

    private static string DescribeSegments(IReadOnlyList<JsonElement> segments)
        => segments.Count == 0
            ? "<none>"
            : string.Join(
                " | ",
                segments.Select(segment =>
                    $"kind={segment.GetProperty("kind").GetString()}, "
                    + $"distance={segment.GetProperty("distanceMeters").GetDouble():0.###}, "
                    + $"path=[{string.Join(",", PathTimes(segment).Select(at => at.ToString("HH:mm:ss")))}], "
                    + $"flags=[{string.Join(",", StringList(segment, "qualityFlags"))}]"));

    private static double DistanceMeters(
        double latitude1, double longitude1, double latitude2, double longitude2)
    {
        const double earthRadiusMeters = 6371000;
        var lat1 = latitude1 * Math.PI / 180;
        var lat2 = latitude2 * Math.PI / 180;
        var deltaLat = (latitude2 - latitude1) * Math.PI / 180;
        var deltaLon = (longitude2 - longitude1) * Math.PI / 180;
        var a = Math.Sin(deltaLat / 2) * Math.Sin(deltaLat / 2)
            + Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(deltaLon / 2) * Math.Sin(deltaLon / 2);
        return earthRadiusMeters * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }
}
