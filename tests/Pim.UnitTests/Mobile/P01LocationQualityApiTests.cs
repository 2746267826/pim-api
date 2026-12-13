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
/// 主干已有 POST /location/points、POST /location/points/batch 与
/// GET /location/history，本类不重复产品实现，只钉住三类可观察行为：
/// 1) 时间窗 + 精度口径的读回过滤（默认口径过滤低精度点，放宽口径同一批点返回）；
/// 2) 无信号长间隔不合成中间轨迹点，段边界保持真实时间间隔；
/// 3) 响应有效精度参数与请求一致，设备过滤、时间窗边界与未认证守卫失败关闭。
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
    public async Task DefaultAccuracyWindow_ExcludesLowAccuracyPoints_AndRelaxedWindowIncludesThem()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        await using var _ = db;
        using var factoryScope = factory;
        var userId = await SeedUserAsync(factory);
        var client = Authed(factory, userId);
        const string deviceId = "p01-quality-device";

        var preciseAt = Base.AddMinutes(10);
        var coarseAt = Base.AddMinutes(20);
        var upload = await SubmitBatchAsync(client,
            Point(deviceId, preciseAt, accuracyMeters: 12),
            Point(deviceId, coarseAt, accuracyMeters: 120));
        Assert.Equal(1, upload.GetProperty("acceptedCount").GetInt32());
        Assert.Equal(1, upload.GetProperty("rejectedCount").GetInt32());

        // 默认口径（maxAccuracyMeters=50）：120m 精度点被过滤，计数与时间窗一致。
        var start = Base;
        var end = Base.AddHours(2);
        var defaultData = await GetHistoryAsync(client, deviceId, start, end);
        Assert.Equal(50d, defaultData.GetProperty("maxAccuracyMeters").GetDouble());
        var defaultPoints = EnumeratePoints(defaultData);
        var defaultTimes = defaultPoints.Select(p => p.GetProperty("recordedAtUtc").GetDateTimeOffset()).ToList();
        Assert.Contains(preciseAt, defaultTimes);
        Assert.DoesNotContain(coarseAt, defaultTimes);
        Assert.All(defaultPoints, p => Assert.True(p.GetProperty("horizontalAccuracyMeters").GetDouble() < 50));

        // 放宽口径：同一批点按请求口径返回，证明过滤来自请求参数。
        var relaxedData = await GetHistoryAsync(client, deviceId, start, end, maxAccuracyMeters: 250);
        Assert.Equal(250d, relaxedData.GetProperty("maxAccuracyMeters").GetDouble());
        var relaxedTimes = EnumeratePoints(relaxedData)
            .Select(p => p.GetProperty("recordedAtUtc").GetDateTimeOffset())
            .ToList();
        Assert.Contains(preciseAt, relaxedTimes);
        Assert.Contains(coarseAt, relaxedTimes);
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
        // 故意缺失 30 分钟无信号段（firstAt + 5min 之后到 thirdAt 之前不应有任何点）。
        var fourthAt = Base.AddMinutes(50);
        var fifthAt = Base.AddMinutes(55);
        foreach (var at in new[] { firstAt, secondAt, thirdAt, fourthAt, fifthAt })
            await SubmitPointAsync(client, deviceId, at, accuracyMeters: 12);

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
        Assert.DoesNotContain("points", raw, StringComparison.OrdinalIgnoreCase);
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
        string deviceId, DateTimeOffset recordedAtUtc, double accuracyMeters)
        => new(
            deviceId,
            recordedAtUtc,
            31.230416,
            121.473701,
            accuracyMeters,
            "gps",
            "manual",
            null,
            null,
            null,
            null,
            null,
            null,
            false,
            "{}");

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
}
