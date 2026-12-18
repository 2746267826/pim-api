using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Pim.Infrastructure.Auth;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// Q01 / e377：空库首次管理员初始化与旧公开注册关闭。
///
/// <para>
/// 覆盖：公开状态只回 <c>needsSetup</c>、初始化必须携带一次性 token、失败文案统一、
/// token 过期/复用/换发后失效、初始化成功后两个入口关闭、限流、密码不进入响应、
/// 首管管理第二账号（建号/改角色/停用）与普通用户/匿名受限、无自助注册。
/// 真实 PostgreSQL 上的并发/多进程/重启证据见 <c>FirstAdminSetupRealDbTests</c>。
/// </para>
/// </summary>
public sealed class FirstAdminSetupE2ETests
{
    private const string Password = AuthRegistrationTestHost.DefaultPassword;

    [Fact]
    public async Task Status_EmptyDatabase_ReturnsOnlyNeedsSetup_AndIsNotCacheable()
    {
        using var factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("setup-status"));
        var response = await factory.CreateClient().GetAsync("/api/setup/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("no-cache", response.Headers.CacheControl!.ToString(), StringComparison.OrdinalIgnoreCase);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(new[] { "needsSetup" }, root.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.True(root.GetProperty("needsSetup").GetBoolean());
    }

    [Fact]
    public async Task OldPublicRegisterEndpoint_IsGone_EvenOnEmptyDatabase()
    {
        using var factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("setup-no-register"));
        var before = await AuthRegistrationTestHost.TableCountsAsync(factory);

        var response = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/register", new
        {
            username = "self-service",
            email = "self-service@example.com",
            password = Password
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var after = await AuthRegistrationTestHost.TableCountsAsync(factory);
        Assert.Equal(before.Users, after.Users);
        Assert.Null(await AuthRegistrationTestHost.FindUserAsync(factory, "self-service"));
    }

    [Fact]
    public async Task Initialize_WithValidToken_CreatesAdmin_ConsumesToken_AndClosesBothRoutes()
    {
        using var factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("setup-ok"));
        var client = factory.CreateClient();
        var token = await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factory);

        var response = await client.PostAsJsonAsync("/api/setup/initialize", new
        {
            token,
            username = "first-admin",
            password = Password
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(token, body, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, body, StringComparison.Ordinal);

        var user = await AuthRegistrationTestHost.FindUserAsync(factory, "first-admin");
        Assert.NotNull(user);
        Assert.Equal(AdminBootstrap.AdminRole, user!.Role);
        Assert.True(user.IsActive);

        var stored = await AuthRegistrationTestHost.GetBootstrapTokenAsync(factory);
        Assert.NotNull(stored);
        Assert.NotNull(stored!.ConsumedAt);

        // 初始化后：状态恒 false，注册与初始化入口都不可用。
        using var statusDoc = JsonDocument.Parse(
            await (await client.GetAsync("/api/setup/status")).Content.ReadAsStringAsync());
        Assert.False(statusDoc.RootElement.GetProperty("needsSetup").GetBoolean());

        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync("/api/setup/initialize", new
            {
                token,
                username = "second-admin",
                password = Password
            })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync("/api/v1/auth/register", new
            {
                username = "second-admin",
                email = "second-admin@example.com",
                password = Password
            })).StatusCode);

        Assert.Equal(1, (await AuthRegistrationTestHost.TableCountsAsync(factory)).Users);
        Assert.Null(await AuthRegistrationTestHost.FindUserAsync(factory, "second-admin"));
    }

    [Theory]
    [InlineData("", Password, "first-admin")]
    [InlineData("wrong-token", Password, "first-admin")]
    [InlineData("wrong-token", "seven77", "first-admin")]
    [InlineData("wrong-token", "        ", "first-admin")]
    [InlineData("wrong-token", Password, "")]
    [InlineData("wrong-token", Password, "this-username-is-far-too-long-for-the-column-limit-1234567890")]
    public async Task Initialize_InvalidTokenOrArguments_ReturnsUniformMessage_AndWritesNothing(
        string token, string password, string username)
    {
        using var factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("setup-invalid"));
        var client = factory.CreateClient();
        var before = await AuthRegistrationTestHost.TableCountsAsync(factory);

        var response = await client.PostAsJsonAsync("/api/setup/initialize", new
        {
            token = token == "wrong-token"
                ? await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factory) + "-wrong"
                : token,
            username,
            password
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(FirstAdminSetupErrors.InvalidCode, document.RootElement.GetProperty("code").GetInt32());
        Assert.Equal(FirstAdminSetupErrors.InvalidMessage,
            document.RootElement.GetProperty("message").GetString());

        var after = await AuthRegistrationTestHost.TableCountsAsync(factory);
        Assert.Equal(before.Users, after.Users);
    }

    [Theory]
    [InlineData("malformed-json")]
    [InlineData("wrong-field-type")]
    [InlineData("empty-body")]
    public async Task Initialize_UnparseableBody_ReturnsUniformMessage_AndWritesNothing(string kind)
    {
        using var factory = AuthRegistrationTestHost.Create(
            AuthRegistrationTestHost.NewDbName("setup-binding-invalid"));
        var client = factory.CreateClient();
        var before = await AuthRegistrationTestHost.TableCountsAsync(factory);
        const string fixtureToken = "fixture-token-not-issued";
        const string fixturePassword = "fixture-password-not-issued";

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/setup/initialize");
        request.Content = kind switch
        {
            "malformed-json" => new StringContent(
                $"{{\"token\":\"{fixtureToken}\",\"username\":\"broken-body\",\"password\":\"{fixturePassword}\"",
                Encoding.UTF8, "application/json"),
            "wrong-field-type" => new StringContent(
                JsonSerializer.Serialize(new
                {
                    token = fixtureToken,
                    username = 123,
                    password = fixturePassword
                }),
                Encoding.UTF8, "application/json"),
            _ => new StringContent(string.Empty, Encoding.UTF8, "application/json")
        };

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(body));
        using var document = JsonDocument.Parse(body);
        Assert.Equal(FirstAdminSetupErrors.InvalidCode,
            document.RootElement.GetProperty("code").GetInt32());
        Assert.Equal(FirstAdminSetupErrors.InvalidMessage,
            document.RootElement.GetProperty("message").GetString());
        Assert.DoesNotContain(fixtureToken, body, StringComparison.Ordinal);
        Assert.DoesNotContain(fixturePassword, body, StringComparison.Ordinal);
        foreach (var detail in new[] { "JSON", "Failed to read parameter", "LineNumber", "BytePosition" })
            Assert.DoesNotContain(detail, body, StringComparison.OrdinalIgnoreCase);

        var after = await AuthRegistrationTestHost.TableCountsAsync(factory);
        Assert.Equal(before.Users, after.Users);
        using var statusDocument = JsonDocument.Parse(
            await (await client.GetAsync("/api/setup/status")).Content.ReadAsStringAsync());
        Assert.True(statusDocument.RootElement.GetProperty("needsSetup").GetBoolean());
    }

    [Fact]
    public async Task OtherEndpoint_BadJson_KeepsExistingErrorEnvelope()
    {
        using var factory = AuthRegistrationTestHost.Create(
            AuthRegistrationTestHost.NewDbName("setup-binding-scope"));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = new StringContent("{", Encoding.UTF8, "application/json")
        };

        var response = await factory.CreateClient().SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        Assert.Equal(40000, document.RootElement.GetProperty("code").GetInt32());
        Assert.StartsWith("请求参数格式无效", document.RootElement.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("malformed-json")]
    [InlineData("wrong-field-type")]
    [InlineData("empty-body")]
    [InlineData("valid-replay")]
    public async Task Initialize_AfterSetup_ClosingWinsBeforeBodyParsing(string kind)
    {
        using var factory = AuthRegistrationTestHost.Create(
            AuthRegistrationTestHost.NewDbName("setup-closed-binding"));
        var client = factory.CreateClient();
        var token = await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factory);
        var created = await client.PostAsJsonAsync("/api/setup/initialize", new
        {
            token,
            username = "closed-admin",
            password = Password
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var before = await AuthRegistrationTestHost.TableCountsAsync(factory);

        const string fixtureToken = "fixture-token-not-issued";
        const string fixturePassword = "fixture-password-not-issued";
        HttpContent content = kind switch
        {
            "malformed-json" => new StringContent(
                $"{{\"token\":\"{fixtureToken}\",\"username\":\"broken-body\"",
                Encoding.UTF8, "application/json"),
            "wrong-field-type" => new StringContent(
                JsonSerializer.Serialize(new
                {
                    token = fixtureToken,
                    username = 123,
                    password = fixturePassword
                }),
                Encoding.UTF8, "application/json"),
            "empty-body" => new StringContent(string.Empty, Encoding.UTF8, "application/json"),
            _ => JsonContent.Create(new
            {
                token,
                username = "replay-admin",
                password = Password
            })
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/setup/initialize")
        {
            Content = content
        };

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(fixtureToken, body, StringComparison.Ordinal);
        Assert.DoesNotContain(fixturePassword, body, StringComparison.Ordinal);
        Assert.DoesNotContain(token, body, StringComparison.Ordinal);
        var after = await AuthRegistrationTestHost.TableCountsAsync(factory);
        Assert.Equal(before.Users, after.Users);
    }

    [Fact]
    public async Task Initialize_ExpiredOrConsumedToken_IsRejected()
    {
        using var factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("setup-expired"));
        var client = factory.CreateClient();
        var token = await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factory);
        await AuthRegistrationTestHost.ExpireBootstrapTokenAsync(factory);

        var expired = await client.PostAsJsonAsync("/api/setup/initialize", new
        {
            token,
            username = "expired-admin",
            password = Password
        });
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.Equal(0, (await AuthRegistrationTestHost.TableCountsAsync(factory)).Users);
    }

    [Fact]
    public async Task RotatedToken_InvalidatesPreviousToken()
    {
        using var factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("setup-rotate"));
        var client = factory.CreateClient();
        var oldToken = await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factory);
        var newToken = await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factory);
        Assert.NotEqual(oldToken, newToken);

        var oldResponse = await client.PostAsJsonAsync("/api/setup/initialize", new
        {
            token = oldToken,
            username = "old-token-admin",
            password = Password
        });
        Assert.Equal(HttpStatusCode.BadRequest, oldResponse.StatusCode);

        var newResponse = await client.PostAsJsonAsync("/api/setup/initialize", new
        {
            token = newToken,
            username = "new-token-admin",
            password = Password
        });
        Assert.Equal(HttpStatusCode.Created, newResponse.StatusCode);
    }

    [Fact]
    public async Task Initialize_RateLimit_Returns429_AfterConfiguredPermitLimit()
    {
        using var factory = AuthRegistrationTestHost.Create(
            AuthRegistrationTestHost.NewDbName("setup-rate-limit"),
            configure: b =>
            {
                b.UseSetting("Auth:Setup:RateLimit:PermitLimit", "3");
                b.UseSetting("Auth:Setup:RateLimit:WindowMinutes", "15");
            });
        var client = factory.CreateClient();
        var token = await AuthRegistrationTestHost.RotateBootstrapTokenAsync(factory);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var response = await client.PostAsJsonAsync("/api/setup/initialize", new
            {
                token = "not-the-token",
                username = "nobody",
                password = Password
            });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var limited = await client.PostAsJsonAsync("/api/setup/initialize", new
        {
            token,
            username = "rate-limited-admin",
            password = Password
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.Equal(0, (await AuthRegistrationTestHost.TableCountsAsync(factory)).Users);
    }

    [Fact]
    public async Task Initialize_ClosedDatabase_WinsOverExhaustedRateLimit()
    {
        using var factory = AuthRegistrationTestHost.Create(
            AuthRegistrationTestHost.NewDbName("setup-closed-rate-limit"),
            configure: b =>
            {
                b.UseSetting("Auth:Setup:RateLimit:PermitLimit", "2");
                b.UseSetting("Auth:Setup:RateLimit:WindowMinutes", "15");
            });
        var client = factory.CreateClient();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var response = await client.PostAsJsonAsync("/api/setup/initialize", new
            {
                token = "not-the-token",
                username = "nobody",
                password = Password
            });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var limited = await client.PostAsJsonAsync("/api/setup/initialize", new
        {
            token = "still-not-the-token",
            username = "nobody",
            password = Password
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        // 模拟另一个进程已初始化：同一限流分区的配额仍处于耗尽状态。
        await AuthRegistrationTestHost.SeedUserAsync(
            factory, "other-process-admin", AdminBootstrap.AdminRole);

        var afterClose = await client.PostAsJsonAsync("/api/setup/initialize", new
        {
            token = "anything",
            username = "late-admin",
            password = Password
        });
        Assert.Equal(HttpStatusCode.NotFound, afterClose.StatusCode);

        using var malformed = new HttpRequestMessage(HttpMethod.Post, "/api/setup/initialize")
        {
            Content = new StringContent("{", Encoding.UTF8, "application/json")
        };
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(malformed)).StatusCode);

        var counts = await AuthRegistrationTestHost.TableCountsAsync(factory);
        Assert.Equal(1, counts.Users);
        using var statusDoc = JsonDocument.Parse(
            await (await client.GetAsync("/api/setup/status")).Content.ReadAsStringAsync());
        Assert.False(statusDoc.RootElement.GetProperty("needsSetup").GetBoolean());
    }

    [Fact]
    public async Task FirstAdmin_CanCreateSecondUser_ChangeRole_Disable_AndSecondUserHasNoAdminAccess()
    {
        using var factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("setup-admin-flow"));
        var admin = await AuthRegistrationTestHost.InitializeFirstAdminAndLoginAsync(factory, "admin-one");
        var adminClient = AuthRegistrationTestHost.Authed(factory, admin.AccessToken);
        var anon = factory.CreateClient();

        var create = await adminClient.PostAsJsonAsync("/api/v1/admin/users", new
        {
            username = "member-two",
            email = "member-two@example.com",
            password = Password,
            role = "user"
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var member = await AuthRegistrationTestHost.LoginOkAsync(factory, "member-two");
        var memberClient = AuthRegistrationTestHost.Authed(factory, member.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await memberClient.GetAsync("/api/v1/admin/users")).StatusCode);

        // 普通用户不能借管理端点自建账号（含管理员角色）；匿名无 token 为 401。
        Assert.Equal(HttpStatusCode.Forbidden,
            (await memberClient.PostAsJsonAsync("/api/v1/admin/users", new
            {
                username = "member-evil",
                email = "member-evil@example.com",
                password = Password,
                role = "admin"
            })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anon.GetAsync("/api/v1/admin/users")).StatusCode);
        Assert.Null(await AuthRegistrationTestHost.FindUserAsync(factory, "member-evil"));

        // 普通用户也没有自助注册路径：带登录态调注册/初始化仍关闭。
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.PostAsJsonAsync("/api/v1/auth/register", new
            {
                username = "member-self",
                email = "member-self@example.com",
                password = Password
            })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await memberClient.PostAsJsonAsync("/api/setup/initialize", new
            {
                token = "anything",
                username = "member-self",
                password = Password
            })).StatusCode);
        Assert.Null(await AuthRegistrationTestHost.FindUserAsync(factory, "member-self"));

        using var listDoc = JsonDocument.Parse(
            await (await adminClient.GetAsync("/api/v1/admin/users")).Content.ReadAsStringAsync());
        var users = listDoc.RootElement.GetProperty("data");
        var memberId = users.EnumerateArray()
            .Single(u => u.GetProperty("username").GetString() == "member-two")
            .GetProperty("id").GetString();

        var promote = await adminClient.PostAsJsonAsync($"/api/v1/admin/users/{memberId}/role",
            new { role = "admin" });
        Assert.Equal(HttpStatusCode.OK, promote.StatusCode);
        using (var promotedDoc = JsonDocument.Parse(
            await promote.Content.ReadAsStringAsync()))
        {
            Assert.Equal("admin",
                promotedDoc.RootElement.GetProperty("data")
                    .GetProperty("role").GetString());
        }

        var demote = await adminClient.PostAsJsonAsync($"/api/v1/admin/users/{memberId}/role",
            new { role = "user" });
        Assert.Equal(HttpStatusCode.OK, demote.StatusCode);
        using (var demotedDoc = JsonDocument.Parse(
            await demote.Content.ReadAsStringAsync()))
        {
            Assert.Equal("user",
                demotedDoc.RootElement.GetProperty("data")
                    .GetProperty("role").GetString());
        }

        var disable = await adminClient.PostAsJsonAsync($"/api/v1/admin/users/{memberId}/status",
            new { isActive = false });
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        using (var disabledDoc = JsonDocument.Parse(
            await disable.Content.ReadAsStringAsync()))
        {
            Assert.False(disabledDoc.RootElement.GetProperty("data")
                .GetProperty("isActive").GetBoolean());
        }

        var disabledLogin = await anon.PostAsJsonAsync("/api/v1/auth/login", new
        {
            username = "member-two",
            password = Password
        });
        Assert.Equal(HttpStatusCode.Forbidden, disabledLogin.StatusCode);

        // 第二个账号没有任何自助注册路径：注册端点不存在，初始化入口也已关闭。
        Assert.Equal(HttpStatusCode.NotFound,
            (await anon.PostAsJsonAsync("/api/v1/auth/register", new
            {
                username = "member-three",
                email = "member-three@example.com",
                password = Password
            })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await anon.PostAsJsonAsync("/api/setup/initialize", new
            {
                token = "anything",
                username = "member-three",
                password = Password
            })).StatusCode);
        Assert.Null(await AuthRegistrationTestHost.FindUserAsync(factory, "member-three"));

        // 收尾：全库恰好首管 + 第二账号，唯一管理员仍是首管。
        var finalCounts = await AuthRegistrationTestHost.TableCountsAsync(factory);
        Assert.Equal(2, finalCounts.Users);
        var finalMember = await AuthRegistrationTestHost.FindUserAsync(factory, "member-two");
        Assert.NotNull(finalMember);
        Assert.Equal(AdminBootstrap.UserRole, finalMember!.Role);
        Assert.False(finalMember.IsActive);
    }

    [Fact]
    public async Task Login_Refresh_AndMe_RemainAvailable_AfterSetup()
    {
        using var factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("setup-login"));
        var session = await AuthRegistrationTestHost.InitializeFirstAdminAndLoginAsync(factory, "login-admin");

        var me = await AuthRegistrationTestHost.Authed(factory, session.AccessToken)
            .GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);

        var refresh = await AuthRegistrationTestHost.RefreshAsync(factory, session.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
    }
}
