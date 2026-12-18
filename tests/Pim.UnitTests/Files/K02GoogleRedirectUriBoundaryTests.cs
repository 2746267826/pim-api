using Pim.Module.Files.Providers.Abstractions;
using Pim.Module.Files.Providers.Google;
using Xunit;

namespace Pim.UnitTests.Files;

/// <summary>
/// WO-K02-CLOUD-OAUTH-CONFIG：Google 浏览器跳转授权的回调地址边界。
///
/// 这里只测 <see cref="GoogleAuthorizer.BeginAsync"/>：它必须在**不发起任何网络请求**的前提下，
/// 只接受「绝对 HTTPS + 配置主机/端口 + 精确回调路径」的 redirect URI，并继续生成授权 URL。
/// 反例覆盖相对地址、非 HTTPS、userinfo、query、fragment、路径前后缀、尾斜杠，以及会被
/// Uri 规范化成同一路径的点段/反斜杠/百分号编码等畸形形状。
/// 真实 Google OAuth、真实账号、真实浏览器与生产部署不在本文件证明范围内。
/// </summary>
public sealed class K02GoogleRedirectUriBoundaryTests
{
    private static readonly Guid UserId = Guid.Parse("5c9f0f5e-6a4b-4f6e-9d1a-2b3c4d5e6f70");
    private const string ClientId = "k02-client-id";
    private const string ClientSecret = "k02-client-secret-marker";
    private const string ExpectedCallbackPath = "/api/v1/files/google/callback";
    private const string ValidCallback = "https://home.hsww.party:15858" + ExpectedCallbackPath;

    private sealed class RecordingHttpClientFactory : IHttpClientFactory
    {
        public int CreateClientCalls { get; private set; }

        public HttpClient CreateClient(string name)
        {
            CreateClientCalls++;
            throw new InvalidOperationException("K02 BeginAsync 不得创建 HTTP 客户端");
        }
    }

    private static GoogleAuthorizer CreateAuthorizer(RecordingHttpClientFactory factory)
        => new(new GoogleDriveClient(factory));

    private static FileProviderAuthorizationRequest Request(
        string? redirectUri,
        string? clientId = ClientId,
        string? clientSecret = ClientSecret)
        => new(Guid.NewGuid(), UserId, clientId, clientSecret, redirectUri);

    [Theory]
    [InlineData("https://home.hsww.party:15858/api/v1/files/google/callback")]
    [InlineData("https://files.example.test:8443/api/v1/files/google/callback")]
    [InlineData("https://files.example.test/api/v1/files/google/callback")]
    public async Task BeginAsync_AcceptsExactHttpsCallbackOnConfiguredHostAndPort(string redirectUri)
    {
        var factory = new RecordingHttpClientFactory();
        var authorizer = CreateAuthorizer(factory);

        var challenge = await authorizer.BeginAsync(Request(redirectUri));

        Assert.Equal(FileProviderAuthorizationMode.BrowserRedirect, challenge.Mode);
        Assert.Equal(ExpectedCallbackPath, authorizer.CallbackPath);
        Assert.False(string.IsNullOrWhiteSpace(challenge.State));
        Assert.Equal(0, factory.CreateClientCalls);

        var url = challenge.AuthorizationUrl!;
        Assert.StartsWith(GoogleAuthorizer.AuthorizationEndpoint + "?", url, StringComparison.Ordinal);
        Assert.Contains("redirect_uri=" + Uri.EscapeDataString(redirectUri), url, StringComparison.Ordinal);
        Assert.Contains("response_type=code", url, StringComparison.Ordinal);
        Assert.DoesNotContain(ClientSecret, url, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", url, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh_token", url, StringComparison.Ordinal);
        Assert.DoesNotContain("&code=", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BeginAsync_ExactCallback_GeneratesStateAndUrlWithoutNetwork()
    {
        var factory = new RecordingHttpClientFactory();
        var challenge = await CreateAuthorizer(factory).BeginAsync(Request(ValidCallback));

        Assert.Equal(0, factory.CreateClientCalls);
        Assert.False(string.IsNullOrWhiteSpace(challenge.State));

        var url = challenge.AuthorizationUrl!;
        Assert.Contains("state=" + Uri.EscapeDataString(challenge.State!), url, StringComparison.Ordinal);
        Assert.Contains("redirect_uri=" + Uri.EscapeDataString(ValidCallback), url, StringComparison.Ordinal);
        Assert.DoesNotContain(ClientSecret, url, StringComparison.Ordinal);
    }

    [Fact]
    public Task BeginAsync_RejectsRelativeUri()
        => AssertRejectedAsync(ExpectedCallbackPath);

    [Fact]
    public Task BeginAsync_RejectsSchemeRelativeUri()
        => AssertRejectedAsync("//home.hsww.party:15858" + ExpectedCallbackPath);

    [Fact]
    public Task BeginAsync_RejectsNonHttpsUri()
        => AssertRejectedAsync("http://home.hsww.party:15858" + ExpectedCallbackPath);

    [Fact]
    public Task BeginAsync_RejectsUserInfo()
        => AssertRejectedAsync("https://k02userinfomarker:k02passwordmarker@home.hsww.party:15858"
            + ExpectedCallbackPath);

    [Fact]
    public Task BeginAsync_RejectsQueryString()
        => AssertRejectedAsync(ValidCallback + "?next=1");

    [Fact]
    public Task BeginAsync_RejectsFragment()
        => AssertRejectedAsync(ValidCallback + "#fragment");

    [Fact]
    public Task BeginAsync_RejectsPathPrefix()
        => AssertRejectedAsync("https://home.hsww.party:15858/api/v1/files/google");

    [Fact]
    public Task BeginAsync_RejectsPathSuffix()
        => AssertRejectedAsync(ValidCallback + "-suffix");

    [Fact]
    public Task BeginAsync_RejectsTrailingSlash()
        => AssertRejectedAsync(ValidCallback + "/");

    [Fact]
    public Task BeginAsync_RejectsDoubleSlashPath()
        => AssertRejectedAsync("https://home.hsww.party:15858//api/v1/files/google/callback");

    [Fact]
    public Task BeginAsync_RejectsDotSegmentPathEquivalence()
        => AssertRejectedAsync("https://home.hsww.party:15858/api/v1/files/google/./callback");

    [Fact]
    public Task BeginAsync_RejectsParentSegmentPathEquivalence()
        => AssertRejectedAsync("https://home.hsww.party:15858/api/v1/files/google/ignored/../callback");

    [Fact]
    public Task BeginAsync_RejectsBackslashPathEquivalence()
        => AssertRejectedAsync("https://home.hsww.party:15858/ignored\\../api/v1/files/google/callback");

    [Fact]
    public Task BeginAsync_RejectsPercentEncodedPathEquivalence()
        => AssertRejectedAsync(ValidCallback + "%2F..%2Fother");

    [Fact]
    public Task BeginAsync_RejectsCallbackPathOnlyInQuery()
        => AssertRejectedAsync("https://home.hsww.party:15858/other?next=" + ExpectedCallbackPath);

    [Fact]
    public Task BeginAsync_RejectsCallbackPathOnlyInFragment()
        => AssertRejectedAsync("https://home.hsww.party:15858/other#" + ExpectedCallbackPath);

    [Fact]
    public Task BeginAsync_RejectsMissingHost()
        => AssertRejectedAsync("https://" + ExpectedCallbackPath);

    [Fact]
    public Task BeginAsync_RejectsWhitespacePaddedUri()
        => AssertRejectedAsync(" " + ValidCallback + " ");

    [Fact]
    public async Task BeginAsync_RejectsUserInfoWithoutEchoingRawUriOrClientSecret()
    {
        const string userMarker = "k02userinfomarker";
        const string passwordMarker = "k02passwordmarker";
        var redirectUri = $"https://{userMarker}:{passwordMarker}@home.hsww.party:15858"
            + ExpectedCallbackPath;

        var failure = await AssertRejectedAsync(redirectUri);

        Assert.DoesNotContain(userMarker, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(passwordMarker, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ClientSecret, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(redirectUri, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BeginAsync_WithoutRedirectUri_PreservesExplicitConfigurationError(string? redirectUri)
    {
        var factory = new RecordingHttpClientFactory();
        var failure = await Assert.ThrowsAsync<FileProviderAuthorizationFailedException>(
            () => CreateAuthorizer(factory).BeginAsync(Request(redirectUri)));

        Assert.Equal("Google Drive 未配置回调地址", failure.Message);
        Assert.Equal(0, factory.CreateClientCalls);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", "   ")]
    [InlineData(ClientId, null)]
    [InlineData(null, ClientSecret)]
    public async Task BeginAsync_WithoutCredentials_PreservesExplicitConfigurationError(
        string? clientId,
        string? clientSecret)
    {
        var factory = new RecordingHttpClientFactory();
        var failure = await Assert.ThrowsAsync<FileProviderAuthorizationFailedException>(
            () => CreateAuthorizer(factory).BeginAsync(Request(ValidCallback, clientId, clientSecret)));

        Assert.Contains("PIM_FILES_GOOGLE_CLIENT_ID", failure.Message, StringComparison.Ordinal);
        Assert.Contains("PIM_FILES_GOOGLE_CLIENT_SECRET", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, factory.CreateClientCalls);
    }

    private static async Task<FileProviderAuthorizationFailedException> AssertRejectedAsync(string redirectUri)
    {
        var factory = new RecordingHttpClientFactory();
        var exception = await Record.ExceptionAsync(
            () => CreateAuthorizer(factory).BeginAsync(Request(redirectUri)));

        if (exception is not FileProviderAuthorizationFailedException failure)
        {
            throw new Xunit.Sdk.XunitException(
                "非法 Google 回调 URI 未被 FileProviderAuthorizationFailedException 拒绝"
                + $"（当前 Contains 校验接受）：{redirectUri}");
        }

        Assert.Equal(0, factory.CreateClientCalls);
        Assert.Contains("回调地址", failure.Message, StringComparison.Ordinal);
        Assert.Contains(ExpectedCallbackPath, failure.Message, StringComparison.Ordinal);
        return failure;
    }
}
