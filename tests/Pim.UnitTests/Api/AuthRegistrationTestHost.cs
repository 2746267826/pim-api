using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Operations;
using Pim.Core.Ai;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// 认证/首次管理员初始化共用测试宿主。
///
/// 与既有 E2E 同构：真实宿主装配（真实路由 / 真实鉴权 / 真实服务层）+ 隔离 InMemory 库。
/// Q01 / e377 起公开注册已移除：需要会话的用例走「隔离夹具落用户 + 真实登录」，
/// 需要验证初始化链路的用例通过 DI 取一次性 bootstrap token 再调用正式初始化端点。
/// </summary>
internal static class AuthRegistrationTestHost
{
    public const string DefaultPassword = "password123";

    public static WebApplicationFactory<Program> Create(
        string dbName,
        IAuditLogService? auditLog = null,
        Action<IWebHostBuilder>? configure = null)
    {
        var root = Path.Combine(
            Path.GetTempPath(), "pim-auth-test-host", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("DisableHangfire", "true").UseSetting("Database:Migrations:FailFast", "false");
            b.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            b.UseSetting("DataProtection:KeysPath", Path.Combine(root, "keys"))
                .UseSetting("NativeNotes:StorageRoot", Path.Combine(root, "native-notes"))
                .UseSetting("ManagedStorage:Root", Path.Combine(root, "managed-storage"));
            configure?.Invoke(b);
            b.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<PimDbContext>));
                if (descriptor is not null) services.Remove(descriptor);
                services.AddDbContext<PimDbContext>(o => o.UseInMemoryDatabase(dbName));

                // 故障注入：替换审计服务，用来证明「审计写失败 ⇒ 业务改动不落库」
                if (auditLog is not null)
                {
                    var existing = services.SingleOrDefault(d => d.ServiceType == typeof(IAuditLogService));
                    if (existing is not null) services.Remove(existing);
                    services.AddSingleton(auditLog);
                }
            });
        });
    }

    public static string NewDbName(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    public static WebApplicationFactory<Program> WithSyntheticAiInputCapabilities(
        this WebApplicationFactory<Program> factory) => factory.WithWebHostBuilder(builder =>
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IAiModelInputCapabilityResolver, SyntheticAiModelInputCapabilityResolver>();
        }));

    // ===== HTTP =====

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return ParseJson(body);
    }

    private static JsonElement ParseJson(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    /// <summary>读取 ApiResponse 信封里的 code / message。</summary>
    public static async Task<(int Code, string? Message)> ReadErrorAsync(HttpResponseMessage response)
    {
        var root = await ReadJsonAsync(response);
        return (
            root.GetProperty("code").GetInt32(),
            root.TryGetProperty("message", out var message) ? message.GetString() : null);
    }

    public static HttpClient Authed(WebApplicationFactory<Program> factory, string accessToken)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    /// <summary>
    /// 通过正式启动路径的同一个 store 轮换并取回一次性 bootstrap token。
    /// 只用于隔离测试库；生产 token 的唯一出口是启动日志。
    /// </summary>
    public static async Task<string> RotateBootstrapTokenAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IFirstAdminBootstrapTokenStore>();
        var token = await store.RotateIfDatabaseEmptyAsync(CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(token), "空库应生成一次性 bootstrap token");
        return token!;
    }

    /// <summary>用正式初始化端点创建首个管理员（断言 201）。</summary>
    public static async Task InitializeFirstAdminAsync(
        WebApplicationFactory<Program> factory,
        string username,
        string? password = null)
    {
        var token = await RotateBootstrapTokenAsync(factory);
        var response = await factory.CreateClient().PostAsJsonAsync("/api/setup/initialize", new
        {
            token,
            username,
            password = password ?? DefaultPassword
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    /// <summary>初始化首个管理员并通过真实登录拿到会话。</summary>
    public static async Task<Session> InitializeFirstAdminAndLoginAsync(
        WebApplicationFactory<Program> factory,
        string username,
        string? password = null)
    {
        await InitializeFirstAdminAsync(factory, username, password);
        return await LoginOkAsync(factory, username, password ?? DefaultPassword);
    }

    /// <summary>
    /// 登录。失败时服务端返回 <c>401</c> 且**响应体为空**（<c>Results.Unauthorized()</c>），
    /// 所以这里对空体宽容：<c>Root</c> 为 null 表示没有可解析的信封。
    /// </summary>
    public static async Task<(HttpStatusCode Status, JsonElement? Root)> LoginAsync(
        WebApplicationFactory<Program> factory,
        string username,
        string password)
    {
        var response = await factory.CreateClient()
            .PostAsJsonAsync("/api/v1/auth/login", new { username, password });
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, string.IsNullOrWhiteSpace(body) ? null : ParseJson(body));
    }

    public static async Task<Session> LoginOkAsync(
        WebApplicationFactory<Program> factory,
        string username,
        string password = DefaultPassword)
    {
        var (status, root) = await LoginAsync(factory, username, password);
        Assert.Equal(HttpStatusCode.OK, status);
        return Session.FromAuthResponse(root!.Value);
    }

    public static Task<HttpResponseMessage> RefreshAsync(WebApplicationFactory<Program> factory, string refreshToken)
        => factory.CreateClient().PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken });

    // ===== 数据 =====

    /// <summary>直接落一个用户（绕过注册），用于构造「库非空」「已有管理员」等前态。</summary>
    public static async Task<Guid> SeedUserAsync(
        WebApplicationFactory<Program> factory,
        string username,
        string role = "user",
        string password = DefaultPassword,
        bool isActive = true,
        string? email = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var user = new UserEntity
        {
            Username = username,
            Email = (email ?? $"{username}@example.com").ToLowerInvariant(),
            PasswordHash = PasswordHasher.Hash(password),
            DisplayName = username,
            Role = role,
            IsActive = isActive
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    /// <summary>先落一个用户再登录，拿到该用户的完整会话（含当前设备的 refresh token）。</summary>
    public static async Task<Session> SeedAndLoginAsync(
        WebApplicationFactory<Program> factory,
        string username,
        string role = "user",
        string password = DefaultPassword)
    {
        var userId = await SeedUserAsync(factory, username, role, password);
        var session = await LoginOkAsync(factory, username, password);
        Assert.Equal(userId, session.UserId);
        return session;
    }

    /// <summary>把用户置为软删除（`deleted_at` 非空），用于验证「软删除 != 表为空」。</summary>
    public static async Task SoftDeleteUserAsync(WebApplicationFactory<Program> factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var user = await db.Users.IgnoreQueryFilters().FirstAsync(u => u.Id == userId);
        user.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// 直接落一条 refresh token 行（可指定过期时间/撤销时间），
    /// 用于构造「本人已过期但未撤销」这类真实分支。
    /// </summary>
    public static async Task SeedRefreshTokenAsync(
        WebApplicationFactory<Program> factory,
        Guid userId,
        string plaintext,
        DateTimeOffset expiresAt,
        DateTimeOffset? revokedAt = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        db.RefreshTokens.Add(new RefreshTokenEntity
        {
            UserId = userId,
            TokenHash = RefreshTokenSessions.HashSecret(plaintext),
            ExpiresAt = expiresAt,
            RevokedAt = revokedAt
        });
        await db.SaveChangesAsync();
    }

    /// <summary>表行数（含软删除行；AC-1.3 / AC-3.7 / AC-3.8 的「无写入」判定基准）。</summary>
    public static async Task<(int Users, int RefreshTokens, int AuditLogs)> TableCountsAsync(
        WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        return (
            await db.Users.IgnoreQueryFilters().CountAsync(),
            await db.RefreshTokens.IgnoreQueryFilters().CountAsync(),
            await db.AuditLogs.IgnoreQueryFilters().CountAsync());
    }

    public static async Task<UserEntity?> FindUserAsync(WebApplicationFactory<Program> factory, string username)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        return await db.Users.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(u => u.Username == username);
    }

    public static async Task<List<AuditLogEntity>> AuditLogsAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        return await db.AuditLogs.IgnoreQueryFilters().AsNoTracking().ToListAsync();
    }

    public static async Task<FirstAdminBootstrapTokenEntity?> GetBootstrapTokenAsync(
        WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        return await db.FirstAdminBootstrapTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == FirstAdminBootstrapTokenEntity.SingletonId);
    }

    public static async Task ExpireBootstrapTokenAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var row = await db.FirstAdminBootstrapTokens
            .FirstAsync(t => t.Id == FirstAdminBootstrapTokenEntity.SingletonId);
        row.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
    }

    /// <summary>该用户所有「未撤销」refresh token 的条数。</summary>
    public static async Task<int> ActiveRefreshTokenCountAsync(WebApplicationFactory<Program> factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        return await db.RefreshTokens.IgnoreQueryFilters()
            .CountAsync(t => t.UserId == userId && t.RevokedAt == null);
    }

    public sealed record Session(Guid UserId, string AccessToken, string RefreshToken)
    {
        public static Session FromAuthResponse(JsonElement root)
        {
            var data = root.GetProperty("data");
            var user = data.GetProperty("user");
            return new Session(
                Guid.Parse(user.GetProperty("id").GetString()!),
                data.GetProperty("accessToken").GetString()!,
                data.GetProperty("refreshToken").GetString()!);
        }
    }
}

internal sealed class SyntheticAiModelInputCapabilityResolver : IAiModelInputCapabilityResolver
{
    public AiModelInputCapabilityDto Describe(AiModelProfileEntity profile) => new(
        "documented",
        ["image/png", "image/jpeg", "image/webp", "image/gif", "image/bmp"],
        40_000_000,
        ["audio/mpeg", "audio/wav", "audio/flac", "audio/mp4", "audio/ogg"],
        40_000_000,
        48L * 1024 * 1024,
        64L * 1024 * 1024,
        120_000,
        8_192,
        "max_completion_tokens",
        "synthetic-test-utf8-byte-count-v1",
        [],
        MaxImagePixels: 8_388_608,
        ImageTokenEstimatorId: AiModelInputCapabilityCatalog.MimoImageTokenEstimatorId,
        AudioTokenEstimatorId: AiModelAudioTokenEstimator.SyntheticKilobyteCountVersion,
        AudioInputTransport: "base64");
}
