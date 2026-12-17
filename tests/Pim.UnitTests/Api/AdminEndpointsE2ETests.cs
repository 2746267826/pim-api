using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Audit;
using Pim.Infrastructure.Data;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// 管理员体系端到端测试：首次管理员初始化、admin 端点鉴权、角色/状态管理、停用账号拦截。
/// 使用 WebApplicationFactory + InMemory 数据库替换，覆盖完整 HTTP 链路。
/// </summary>
public class AdminEndpointsE2ETests
{
    private static WebApplicationFactory<Program> CreateFactory(string dbName)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("DisableHangfire", "true").UseSetting("Database:Migrations:FailFast", "false");
            b.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            b.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(
                    d => d.ServiceType == typeof(DbContextOptions<PimDbContext>));
                if (descriptor != null) services.Remove(descriptor);
                services.AddDbContext<PimDbContext>(o => o.UseInMemoryDatabase(dbName));
            });
        });

    private static async Task<(HttpStatusCode Status, string? Role, string? AccessToken, string? RefreshToken)> CreateUserAsync(
        WebApplicationFactory<Program> factory, string username, string role = "user")
    {
        await AuthRegistrationTestHost.SeedUserAsync(factory, username, role);
        var session = await AuthRegistrationTestHost.LoginOkAsync(factory, username);
        return (HttpStatusCode.OK, role, session.AccessToken, session.RefreshToken);
    }

    private static HttpClient Authed(WebApplicationFactory<Program> factory, string token)
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonElement> ReadDataAsync(HttpResponseMessage resp)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task FullAdminLifecycle_FirstUserAdmin_ManageUsers_DisabledBlocked()
    {
        using var factory = CreateFactory($"admin-e2e-{Guid.NewGuid()}");
        var anon = factory.CreateClient();

        // 1. 空库：正式初始化创建首个管理员（不再走公开注册）
        var aliceSession = await AuthRegistrationTestHost.InitializeFirstAdminAndLoginAsync(factory, "alice");
        var aliceMe = await AuthRegistrationTestHost.Authed(factory, aliceSession.AccessToken)
            .GetAsync("/api/v1/auth/me");
        Assert.Equal("admin", (await ReadDataAsync(aliceMe)).GetProperty("data")
            .GetProperty("role").GetString());
        var r1 = (Status: HttpStatusCode.Created, Role: "admin",
            AccessToken: aliceSession.AccessToken, RefreshToken: aliceSession.RefreshToken);

        // 2. 管理员在「用户管理」里新增第二个普通用户
        var alice = Authed(factory, r1.AccessToken!);
        var createBob = await alice.PostAsJsonAsync("/api/v1/admin/users", new
        {
            username = "bob",
            email = "bob@example.com",
            password = "password123",
            role = "user"
        });
        Assert.Equal(HttpStatusCode.Created, createBob.StatusCode);
        var bobSession = await AuthRegistrationTestHost.LoginOkAsync(factory, "bob");
        var bobMe = await AuthRegistrationTestHost.Authed(factory, bobSession.AccessToken)
            .GetAsync("/api/v1/auth/me");
        Assert.Equal("user", (await ReadDataAsync(bobMe)).GetProperty("data")
            .GetProperty("role").GetString());
        var r2 = (Status: HttpStatusCode.Created, Role: "user",
            AccessToken: bobSession.AccessToken, RefreshToken: bobSession.RefreshToken);

        // 3. admin 可以列出用户
        var listResp = await alice.GetAsync("/api/v1/admin/users");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var list = await ReadDataAsync(listResp);
        Assert.Equal(2, list.GetProperty("data").GetArrayLength());

        // 4. 普通用户访问管理端点 → 403
        var bob = Authed(factory, r2.AccessToken!);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.GetAsync("/api/v1/admin/users")).StatusCode);

        // 5. 匿名访问管理端点 → 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/admin/users")).StatusCode);

        // 6. 降级最后一名管理员 → 400（保护）
        var demoteResp = await alice.PostAsJsonAsync($"/api/v1/admin/users/{GetUserId(list, "alice")}/role", new { role = "user" });
        Assert.Equal(HttpStatusCode.BadRequest, demoteResp.StatusCode);
        var demoteBody = await ReadDataAsync(demoteResp);
        Assert.Equal(40042, demoteBody.GetProperty("code").GetInt32());

        // 7. 先提升 bob 为 admin，再降级 alice → 成功
        var promoteResp = await alice.PostAsJsonAsync($"/api/v1/admin/users/{GetUserId(list, "bob")}/role", new { role = "admin" });
        Assert.Equal(HttpStatusCode.OK, promoteResp.StatusCode);
        var demoteResp2 = await alice.PostAsJsonAsync($"/api/v1/admin/users/{GetUserId(list, "alice")}/role", new { role = "user" });
        Assert.Equal(HttpStatusCode.OK, demoteResp2.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Authed(factory, r1.AccessToken!).GetAsync("/api/v1/admin/users")).StatusCode);
        var staleAdminClient = Authed(factory, r1.AccessToken!);
        var staleAdminAuditVersionId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AuditVersions.Add(new AuditVersionEntity
            {
                Id = staleAdminAuditVersionId,
                UserId = GetUserId(factory, "alice"),
                ObjectType = "event",
                ObjectId = Guid.NewGuid(),
                Source = "synthetic-stale-admin",
                BeforeJson = "{}",
                AfterJson = "{\"title\":\"stale\"}",
                ChangedFieldsJson = "[\"title\"]",
            });
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Forbidden,
            (await staleAdminClient.GetAsync(
                $"/api/v1/operations/audit/event/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await staleAdminClient.GetAsync("/api/v1/operations/audit/export")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await staleAdminClient.GetAsync("/api/v1/calendar/data-center/audit/export")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await staleAdminClient.PostAsync(
                $"/api/v1/operations/audit/{Guid.NewGuid()}/restore-preview", null)).StatusCode);
        var staleGovernanceRequests = new (string Method, string Path, object? Body)[]
        {
            ("POST", "/api/v1/calendar/data-center/batch/preview", new { action = "archive", objects = Array.Empty<object>() }),
            ("POST", "/api/v1/calendar/data-center/batch/request-confirmation", new { action = "archive", objects = Array.Empty<object>() }),
            ("POST", "/api/v1/calendar/data-center/batch/execute", new { confirmationId = Guid.NewGuid() }),
            ("POST", "/api/v1/calendar/data-center/restore/preview", new { auditVersionId = Guid.NewGuid(), reason = "synthetic" }),
            ("POST", "/api/v1/calendar/data-center/restore/request-confirmation", new { auditVersionId = Guid.NewGuid(), reason = "synthetic" }),
        };
        foreach (var (method, path, body) in staleGovernanceRequests)
        {
            Assert.Equal(HttpStatusCode.Forbidden,
                (await SendAsync(staleAdminClient, method, path, body)).StatusCode);
        }

        var staleQueryResponse = await staleAdminClient.PostAsJsonAsync(
            "/api/v1/calendar/data-center/query",
            new
            {
                search = (string?)null,
                objectType = (string?)null,
                source = (string?)null,
                pendingOnly = false,
                page = 1,
                pageSize = 50
            });
        Assert.Equal(HttpStatusCode.OK, staleQueryResponse.StatusCode);
        var staleQueryData = (await ReadDataAsync(staleQueryResponse)).GetProperty("data");
        Assert.DoesNotContain(staleQueryData.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("objectType").GetString() == "audit-version");

        // 7b. bob 重新登录获取带 admin 角色的新令牌（旧令牌仍是 user 角色）
        var bobLogin = await anon.PostAsJsonAsync("/api/v1/auth/login", new { username = "bob", password = "password123" });
        Assert.Equal(HttpStatusCode.OK, bobLogin.StatusCode);
        using var bobLoginDoc = JsonDocument.Parse(await bobLogin.Content.ReadAsStringAsync());
        var bobAdminToken = bobLoginDoc.RootElement.GetProperty("data").GetProperty("accessToken").GetString()!;
        var bobAdmin = Authed(factory, bobAdminToken);

        // 8. bob（现为 admin）停用 alice
        var disableResp = await bobAdmin.PostAsJsonAsync($"/api/v1/admin/users/{GetUserId(list, "alice")}/status", new { isActive = false });
        Assert.Equal(HttpStatusCode.OK, disableResp.StatusCode);

        // 9. 已停用账号登录 → 403 + 40030
        var loginResp = await anon.PostAsJsonAsync("/api/v1/auth/login", new { username = "alice", password = "password123" });
        Assert.Equal(HttpStatusCode.Forbidden, loginResp.StatusCode);
        var loginBody = await ReadDataAsync(loginResp);
        Assert.Equal(40030, loginBody.GetProperty("code").GetInt32());

        // 10. 已停用账号刷新令牌 → 401
        var refreshResp = await anon.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = r1.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, refreshResp.StatusCode);

        // 11. /me 返回当前用户角色
        var meResp = await bobAdmin.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
        var meBody = await ReadDataAsync(meResp);
        Assert.Equal("admin", meBody.GetProperty("data").GetProperty("role").GetString());
    }

    [Fact]
    public async Task AdminUsers_Anonymous_Returns401()
    {
        using var factory = CreateFactory($"admin-authz-{Guid.NewGuid()}");
        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/admin/users")).StatusCode);
    }

    [Fact]
    public async Task AdminUsers_NonAdminJwt_Returns403()
    {
        using var factory = CreateFactory($"admin-authz-{Guid.NewGuid()}");
        var jwt = factory.Services.GetRequiredService<JwtService>();
        var token = jwt.GenerateAccessToken(Guid.NewGuid(), "someone", "user");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/users")).StatusCode);
    }

    [Fact]
    public async Task AdminUsers_DisabledAdminToken_Returns403()
    {
        using var factory = CreateFactory($"admin-authz-{Guid.NewGuid()}");
        var admin = await CreateUserAsync(factory, "disabled-admin", AdminBootstrap.AdminRole);
        Assert.Equal(AdminBootstrap.AdminRole, admin.Role);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var user = await db.Users.SingleAsync(u => u.Username == "disabled-admin");
            user.IsActive = false;
            await db.SaveChangesAsync();
        }

        var client = Authed(factory, admin.AccessToken!);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/users")).StatusCode);
    }

    [Fact]
    public async Task Me_Anonymous_Returns401()
    {
        using var factory = CreateFactory($"admin-authz-{Guid.NewGuid()}");
        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/auth/me")).StatusCode);
    }

    [Fact]
    public async Task ChangeRole_InvalidRole_Returns400()
    {
        using var factory = CreateFactory($"admin-e2e-{Guid.NewGuid()}");
        var anon = factory.CreateClient();
        var r1 = await CreateUserAsync(factory, "alice", AdminBootstrap.AdminRole);
        var r2 = await CreateUserAsync(factory, "bob");
        var alice = Authed(factory, r1.AccessToken!);
        var list = await ReadDataAsync(await alice.GetAsync("/api/v1/admin/users"));

        var resp = await alice.PostAsJsonAsync($"/api/v1/admin/users/{GetUserId(list, "bob")}/role", new { role = "superuser" });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var body = await ReadDataAsync(resp);
        Assert.Equal(40041, body.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task OperationsAudit_IsAdminOnly()
    {
        using var factory = CreateFactory($"z01-audit-authz-{Guid.NewGuid()}");
        var anon = factory.CreateClient();
        var admin = await CreateUserAsync(factory, "audit-admin", AdminBootstrap.AdminRole);
        var ordinary = await CreateUserAsync(factory, "audit-user");
        var objectId = Guid.NewGuid();
        var path = $"/api/v1/operations/audit/event/{objectId}";

        var adminClient = Authed(factory, admin.AccessToken!);
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/api/v1/operations/audit/export")).StatusCode);
        var adminRestoreVersionId = Guid.NewGuid();
        var adminUserId = GetUserId(factory, "audit-admin");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AuditVersions.Add(new AuditVersionEntity
            {
                Id = adminRestoreVersionId,
                UserId = adminUserId,
                ObjectType = "event",
                ObjectId = objectId,
                Source = "synthetic",
                BeforeJson = "{}",
                AfterJson = "{\"title\":\"synthetic\"}",
                ChangedFieldsJson = "[\"title\"]",
            });
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.OK,
            (await adminClient.PostAsync($"/api/v1/operations/audit/{adminRestoreVersionId}/restore-preview", null)).StatusCode);

        var ordinaryClient = Authed(factory, ordinary.AccessToken!);
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinaryClient.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinaryClient.GetAsync("/api/v1/operations/audit/export")).StatusCode);
        var restorePath = $"/api/v1/operations/audit/{Guid.NewGuid()}/restore-preview";
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinaryClient.PostAsync(restorePath, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/operations/audit/export")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync(restorePath, null)).StatusCode);
    }

    [Fact]
    public async Task CalendarGovernance_IsAdminOnly_ButDataCenterQueryRemainsAvailableToOrdinaryUsers()
    {
        using var factory = CreateFactory($"z01-calendar-governance-{Guid.NewGuid()}");
        var anon = factory.CreateClient();
        var admin = await CreateUserAsync(factory, "calendar-admin", AdminBootstrap.AdminRole);
        var ordinary = await CreateUserAsync(factory, "calendar-user");
        var adminClient = Authed(factory, admin.AccessToken!);
        var ordinaryClient = Authed(factory, ordinary.AccessToken!);
        var objectId = Guid.NewGuid();
        var adminAuditVersionId = Guid.NewGuid();
        var ordinaryAuditVersionId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AuditVersions.AddRange(
                new AuditVersionEntity
                {
                    Id = adminAuditVersionId,
                    UserId = GetUserId(factory, "calendar-admin"),
                    ObjectType = "event",
                    ObjectId = objectId,
                    Source = "synthetic-admin",
                    BeforeJson = "{}",
                    AfterJson = "{\"title\":\"admin\"}",
                    ChangedFieldsJson = "[\"title\"]",
                },
                new AuditVersionEntity
                {
                    Id = ordinaryAuditVersionId,
                    UserId = GetUserId(factory, "calendar-user"),
                    ObjectType = "event",
                    ObjectId = Guid.NewGuid(),
                    Source = "synthetic-ordinary",
                    BeforeJson = "{}",
                    AfterJson = "{\"title\":\"ordinary\"}",
                    ChangedFieldsJson = "[\"title\"]",
                });
            await db.SaveChangesAsync();
        }
        var governanceRequests = new (string Method, string Path, object? Body)[]
        {
            ("POST", "/api/v1/calendar/data-center/batch/preview", new { action = "archive", objects = new[] { new { objectType = "task", objectId } } }),
            ("POST", "/api/v1/calendar/data-center/batch/request-confirmation", new { action = "archive", objects = new[] { new { objectType = "task", objectId } } }),
            ("POST", "/api/v1/calendar/data-center/batch/execute", new { confirmationId = Guid.NewGuid() }),
            ("GET", "/api/v1/calendar/data-center/audit/export", null),
            ("POST", "/api/v1/calendar/data-center/restore/preview", new { auditVersionId = Guid.NewGuid(), reason = "synthetic" }),
            ("POST", "/api/v1/calendar/data-center/restore/request-confirmation", new { auditVersionId = Guid.NewGuid(), reason = "synthetic" }),
        };

        foreach (var (method, path, body) in governanceRequests)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(anon, method, path, body)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(ordinaryClient, method, path, body)).StatusCode);
        }

        var query = new { search = (string?)null, objectType = (string?)null, source = (string?)null, pendingOnly = false, page = 1, pageSize = 50 };
        Assert.Equal(HttpStatusCode.OK, (await ordinaryClient.PostAsJsonAsync("/api/v1/calendar/data-center/query", query)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsJsonAsync("/api/v1/calendar/data-center/query", query)).StatusCode);
        var auditQuery = new { search = (string?)null, objectType = "audit-version", source = "synthetic-admin", pendingOnly = false, page = 1, pageSize = 50 };
        var ordinaryAuditResponse = await ordinaryClient.PostAsJsonAsync(
            "/api/v1/calendar/data-center/query", auditQuery);
        Assert.Equal(HttpStatusCode.OK, ordinaryAuditResponse.StatusCode);
        var ordinaryAuditData = (await ReadDataAsync(ordinaryAuditResponse)).GetProperty("data");
        Assert.Equal(0, ordinaryAuditData.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, ordinaryAuditData.GetProperty("items").GetArrayLength());

        var adminAuditResponse = await adminClient.PostAsJsonAsync(
            "/api/v1/calendar/data-center/query", auditQuery);
        Assert.Equal(HttpStatusCode.OK, adminAuditResponse.StatusCode);
        var adminAuditData = (await ReadDataAsync(adminAuditResponse)).GetProperty("data");
        Assert.Equal(1, adminAuditData.GetProperty("totalCount").GetInt32());
        var adminAuditItem = Assert.Single(adminAuditData.GetProperty("items").EnumerateArray());
        Assert.Equal(adminAuditVersionId.ToString("D"), adminAuditItem.GetProperty("objectId").GetString());
        Assert.NotEqual(ordinaryAuditVersionId.ToString("D"), adminAuditItem.GetProperty("objectId").GetString());

        var batchPreview = await adminClient.PostAsJsonAsync("/api/v1/calendar/data-center/batch/preview",
            new { action = "archive", objects = new[] { new { objectType = "task", objectId } } });
        Assert.Equal(HttpStatusCode.OK, batchPreview.StatusCode);
        var batchConfirmation = await adminClient.PostAsJsonAsync("/api/v1/calendar/data-center/batch/request-confirmation",
            new { action = "archive", objects = new[] { new { objectType = "task", objectId } } });
        Assert.Equal(HttpStatusCode.OK, batchConfirmation.StatusCode);
        var batchConfirmationId = (await ReadDataAsync(batchConfirmation)).GetProperty("data").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK,
            (await adminClient.PostAsync($"/api/v1/operations/confirmations/{batchConfirmationId}/confirm-strict", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await adminClient.PostAsJsonAsync("/api/v1/calendar/data-center/batch/execute",
                new { confirmationId = batchConfirmationId })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/api/v1/calendar/data-center/audit/export")).StatusCode);

        var auditVersionId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AuditVersions.Add(new AuditVersionEntity
            {
                Id = auditVersionId,
                UserId = GetUserId(factory, "calendar-admin"),
                ObjectType = "event",
                ObjectId = objectId,
                Source = "synthetic",
                BeforeJson = "{}",
                AfterJson = "{\"title\":\"synthetic\"}",
                ChangedFieldsJson = "[\"title\"]",
            });
            await db.SaveChangesAsync();
        }

        var restorePreview = await adminClient.PostAsJsonAsync("/api/v1/calendar/data-center/restore/preview",
            new { auditVersionId, reason = "synthetic" });
        Assert.Equal(HttpStatusCode.OK, restorePreview.StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await adminClient.PostAsJsonAsync("/api/v1/calendar/data-center/restore/request-confirmation",
                new { auditVersionId, reason = "synthetic" })).StatusCode);
    }

    [Fact]
    public async Task CalendarGovernance_DisabledAdminToken_IsForbidden()
    {
        using var factory = CreateFactory($"z01-calendar-disabled-admin-{Guid.NewGuid()}");
        var anon = factory.CreateClient();
        var admin = await CreateUserAsync(factory, "calendar-disabled-admin", AdminBootstrap.AdminRole);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var user = await db.Users.SingleAsync(u => u.Username == "calendar-disabled-admin");
            user.IsActive = false;
            await db.SaveChangesAsync();
        }

        var client = Authed(factory, admin.AccessToken!);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.GetAsync("/api/v1/calendar/data-center/audit/export")).StatusCode);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path, object? body)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static Guid GetUserId(WebApplicationFactory<Program> factory, string username)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        return db.Users.Single(u => u.Username == username).Id;
    }

    private static string GetUserId(JsonElement listResponse, string username)
    {
        foreach (var u in listResponse.GetProperty("data").EnumerateArray())
        {
            if (u.GetProperty("username").GetString() == username)
                return u.GetProperty("id").GetString()!;
        }
        throw new InvalidOperationException($"user {username} not found");
    }
}
