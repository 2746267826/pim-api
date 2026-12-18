using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Pim.Api.Infrastructure.Http;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Operations;

/// <summary>
/// Q04 公网 HTTPS 部署探针（<c>scripts/deploy/verify-public-https.sh</c>）的验收回归。
///
/// <para><b>链路形状</b>：每一例真实用例都在系统分配的临时端口上启动一个真实 TLS
/// 反向代理（<see cref="TcpListener"/> + <see cref="SslStream"/>），代理把请求转发到
/// <c>WebApplicationFactory&lt;Program&gt;</c> 真实宿主——成功路径因此消费真实
/// <c>VersionEndpoints</c> 与 <c>TransportSecurityMiddleware</c> 的响应，而不是合成数据。
/// 合成响应只出现在负例（错误 JSON / HTTP 错误状态）里，用来隔离探针的校验阶段。</para>
///
/// <para><b>证书纪律</b>：根 CA 与服务器证书在测试运行时生成，私钥只留在内存
/// （服务器证书经 PFX 内存往返后交给 <see cref="SslStream"/>），不写私钥文件；
/// 公共 CA PEM 写在测试临时目录，结束时整目录删除。监听器一律用系统分配端口（0），
/// 数据库每例新建隔离库并在结束时 DROP。</para>
///
/// <para><b>计数语义</b>：代理只在 TLS 握手成功且读到 HTTP 请求之后才计一次
/// <c>/api/version</c> 业务请求；证书不被信任（未信任 / 过期 / 域名不符）时握手在
/// 业务请求之前失败，计数必须为零，这正是“探针不会把坏证书降级成明文请求”的证据。</para>
/// </summary>
[Trait("DataSource", "RealDb")]
public sealed class Q04PublicHttpsProbeAcceptanceTests
{
    private readonly ITestOutputHelper _output;

    public Q04PublicHttpsProbeAcceptanceTests(ITestOutputHelper output) => _output = output;

    // ── 成功：运行时根 CA 被显式信任 + 真实 API + X-Forwarded-Proto: https ──

    [SkippableFact]
    public async Task TrustedPrivateCa_RealApiViaTlsProxy_ProbeSucceedsAndConsumesRealVersion()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        var certDir = Directory.CreateTempSubdirectory("pim-q04-public-https-");
        TestAuthority? authority = null;
        X509Certificate2? serverCertificate = null;
        TlsProbeProxy? proxy = null;
        try
        {
            var realVersion = await GetRealVersionAsync(factory);
            authority = new TestAuthority();
            var caPath = Path.Combine(certDir.FullName, "ca.pem");
            authority.WritePublicPem(caPath);
            serverCertificate = authority.IssueServerCertificate(
                IPAddress.Loopback,
                DateTimeOffset.UtcNow.AddHours(-1),
                DateTimeOffset.UtcNow.AddDays(1));

            IReadOnlyList<(string Name, string Value)>? upstreamHeaders = null;
            using var upstreamClient = factory.CreateClient();
            proxy = await TlsProbeProxy.StartAsync(
                serverCertificate,
                CreateForwardHandler(upstreamClient, includeForwardedProto: true, headers => upstreamHeaders = headers));

            var result = await RunProbeAsync(proxy.BaseUrl, caPath);
            _output.WriteLine(result.Output);

            Assert.True(result.ExitCode == 0, result.Output);
            Assert.Contains("stage=ok", result.Output);
            Assert.Contains($"version={realVersion}", result.Output);
            Assert.Equal(1, proxy.VersionRequestCount);
            Assert.Equal(0, proxy.HandshakeFailureCount);
            Assert.NotNull(upstreamHeaders);
            Assert.Equal(
                "https",
                HeaderValue(upstreamHeaders!, RequestSchemeHeaderMiddleware.HeaderName));
            Assert.Contains(
                $"max-age={TransportSecurityOptions.DefaultHstsMaxAgeSeconds}",
                HeaderValue(upstreamHeaders!, "Strict-Transport-Security"));
            Assert.Null(HeaderValue(upstreamHeaders!, TransportSecurityMiddleware.TransportHeaderName));
        }
        finally
        {
            if (proxy is not null) await proxy.DisposeAsync();
            serverCertificate?.Dispose();
            authority?.Dispose();
            factory.Dispose();
            await db.DisposeAsync();
            certDir.Delete(recursive: true);
        }
    }

    // ── 证书失败三联：未信任 / 过期 / 域名不符，独立非零退出 + 业务请求零计数 ──

    [SkippableFact]
    public async Task UntrustedCertificate_ProbeFailsTlsAndVersionRequestCountStaysZero()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        var certDir = Directory.CreateTempSubdirectory("pim-q04-public-https-");
        TestAuthority? authority = null;
        TestAuthority? otherAuthority = null;
        X509Certificate2? serverCertificate = null;
        TlsProbeProxy? proxy = null;
        try
        {
            authority = new TestAuthority();
            otherAuthority = new TestAuthority();
            var otherCaPath = Path.Combine(certDir.FullName, "other-ca.pem");
            otherAuthority.WritePublicPem(otherCaPath);
            serverCertificate = authority.IssueServerCertificate(
                IPAddress.Loopback,
                DateTimeOffset.UtcNow.AddHours(-1),
                DateTimeOffset.UtcNow.AddDays(1));

            using var upstreamClient = factory.CreateClient();
            proxy = await TlsProbeProxy.StartAsync(
                serverCertificate,
                CreateForwardHandler(upstreamClient, includeForwardedProto: true));

            // 探针被显式告知去信任另一个根 CA：本服务器证书链不可信，握手必须失败。
            var result = await RunProbeAsync(proxy.BaseUrl, otherCaPath);
            _output.WriteLine(result.Output);

            Assert.Equal(10, result.ExitCode);
            Assert.Contains("stage=tls", result.Output);
            Assert.Equal(0, proxy.VersionRequestCount);
            await AssertAbortedBeforeAnyHttpRequestAsync(proxy);
        }
        finally
        {
            if (proxy is not null) await proxy.DisposeAsync();
            serverCertificate?.Dispose();
            authority?.Dispose();
            otherAuthority?.Dispose();
            factory.Dispose();
            await db.DisposeAsync();
            certDir.Delete(recursive: true);
        }
    }

    [SkippableFact]
    public async Task ExpiredCertificate_ProbeFailsTlsAndVersionRequestCountStaysZero()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        var certDir = Directory.CreateTempSubdirectory("pim-q04-public-https-");
        TestAuthority? authority = null;
        X509Certificate2? serverCertificate = null;
        TlsProbeProxy? proxy = null;
        try
        {
            authority = new TestAuthority();
            var caPath = Path.Combine(certDir.FullName, "ca.pem");
            authority.WritePublicPem(caPath);
            // 证书链可信、域名正确，但有效期已结束（昨天到期）。
            serverCertificate = authority.IssueServerCertificate(
                IPAddress.Loopback,
                DateTimeOffset.UtcNow.AddDays(-3),
                DateTimeOffset.UtcNow.AddDays(-1));

            using var upstreamClient = factory.CreateClient();
            proxy = await TlsProbeProxy.StartAsync(
                serverCertificate,
                CreateForwardHandler(upstreamClient, includeForwardedProto: true));

            var result = await RunProbeAsync(proxy.BaseUrl, caPath);
            _output.WriteLine(result.Output);

            Assert.Equal(10, result.ExitCode);
            Assert.Contains("stage=tls", result.Output);
            Assert.Equal(0, proxy.VersionRequestCount);
            await AssertAbortedBeforeAnyHttpRequestAsync(proxy);
        }
        finally
        {
            if (proxy is not null) await proxy.DisposeAsync();
            serverCertificate?.Dispose();
            authority?.Dispose();
            factory.Dispose();
            await db.DisposeAsync();
            certDir.Delete(recursive: true);
        }
    }

    [SkippableFact]
    public async Task DomainMismatchCertificate_ProbeFailsTlsAndVersionRequestCountStaysZero()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        var certDir = Directory.CreateTempSubdirectory("pim-q04-public-https-");
        TestAuthority? authority = null;
        X509Certificate2? serverCertificate = null;
        TlsProbeProxy? proxy = null;
        try
        {
            authority = new TestAuthority();
            var caPath = Path.Combine(certDir.FullName, "ca.pem");
            authority.WritePublicPem(caPath);
            // 证书只对 10.255.255.1 有效，却被拿来守 127.0.0.1：域名/IP 不符。
            serverCertificate = authority.IssueServerCertificate(
                IPAddress.Parse("10.255.255.1"),
                DateTimeOffset.UtcNow.AddHours(-1),
                DateTimeOffset.UtcNow.AddDays(1));

            using var upstreamClient = factory.CreateClient();
            proxy = await TlsProbeProxy.StartAsync(
                serverCertificate,
                CreateForwardHandler(upstreamClient, includeForwardedProto: true));

            var result = await RunProbeAsync(proxy.BaseUrl, caPath);
            _output.WriteLine(result.Output);

            Assert.Equal(10, result.ExitCode);
            Assert.Contains("stage=tls", result.Output);
            Assert.Equal(0, proxy.VersionRequestCount);
            await AssertAbortedBeforeAnyHttpRequestAsync(proxy);
        }
        finally
        {
            if (proxy is not null) await proxy.DisposeAsync();
            serverCertificate?.Dispose();
            authority?.Dispose();
            factory.Dispose();
            await db.DisposeAsync();
            certDir.Delete(recursive: true);
        }
    }

    // ── TLS 正确但代理漏转发头：API 仍按明文看待，探针必须在传输头阶段失败 ──

    [SkippableFact]
    public async Task MissingForwardedProtoHeader_ProbeFailsTransportHeadersStage()
    {
        var (db, factory) = await NewIsolatedHostAsync();
        var certDir = Directory.CreateTempSubdirectory("pim-q04-public-https-");
        TestAuthority? authority = null;
        X509Certificate2? serverCertificate = null;
        TlsProbeProxy? proxy = null;
        try
        {
            authority = new TestAuthority();
            var caPath = Path.Combine(certDir.FullName, "ca.pem");
            authority.WritePublicPem(caPath);
            serverCertificate = authority.IssueServerCertificate(
                IPAddress.Loopback,
                DateTimeOffset.UtcNow.AddHours(-1),
                DateTimeOffset.UtcNow.AddDays(1));

            IReadOnlyList<(string Name, string Value)>? upstreamHeaders = null;
            using var upstreamClient = factory.CreateClient();
            proxy = await TlsProbeProxy.StartAsync(
                serverCertificate,
                CreateForwardHandler(
                    upstreamClient,
                    includeForwardedProto: false,
                    headers => upstreamHeaders = headers));

            var result = await RunProbeAsync(proxy.BaseUrl, caPath);
            _output.WriteLine(result.Output);

            Assert.Equal(13, result.ExitCode);
            Assert.Contains("stage=transport-headers", result.Output);
            // TLS 已通过、业务请求已到达真实 API；失败纯粹来自转发头缺失后的明文标记。
            Assert.Equal(1, proxy.VersionRequestCount);
            Assert.NotNull(upstreamHeaders);
            Assert.Equal(
                "http",
                HeaderValue(upstreamHeaders!, RequestSchemeHeaderMiddleware.HeaderName));
            Assert.Equal(
                TransportSecurityMiddleware.CleartextValue,
                HeaderValue(upstreamHeaders!, TransportSecurityMiddleware.TransportHeaderName));
            Assert.Null(HeaderValue(upstreamHeaders!, "Strict-Transport-Security"));
        }
        finally
        {
            if (proxy is not null) await proxy.DisposeAsync();
            serverCertificate?.Dispose();
            authority?.Dispose();
            factory.Dispose();
            await db.DisposeAsync();
            certDir.Delete(recursive: true);
        }
    }

    // ── 合成负例：错误版本 JSON（仅负例使用合成响应）──

    [Theory]
    [InlineData("not-json-at-all")]
    [InlineData("""{"capabilities":["mobileItemResultsV1"]}""")]
    [InlineData("""{"version":123,"capabilities":["mobileItemResultsV1"]}""")]
    [InlineData("""{"version":"","capabilities":["mobileItemResultsV1"]}""")]
    public async Task WrongVersionJson_ProbeFailsVersionJsonStage(string syntheticBody)
    {
        var certDir = Directory.CreateTempSubdirectory("pim-q04-public-https-");
        using var authority = new TestAuthority();
        var caPath = Path.Combine(certDir.FullName, "ca.pem");
        authority.WritePublicPem(caPath);
        using var serverCertificate = authority.IssueServerCertificate(
            IPAddress.Loopback,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        await using var proxy = await TlsProbeProxy.StartAsync(
            serverCertificate, SyntheticHandler(200, syntheticBody));
        try
        {
            var result = await RunProbeAsync(proxy.BaseUrl, caPath);
            _output.WriteLine(result.Output);

            Assert.Equal(12, result.ExitCode);
            Assert.Contains("stage=version-json", result.Output);
            Assert.Equal(1, proxy.VersionRequestCount);
        }
        finally
        {
            certDir.Delete(recursive: true);
        }
    }

    // ── 合成负例：HTTP 错误状态（响应体即便带合法 version 也不许放行）──

    [Fact]
    public async Task HttpErrorStatus_ProbeFailsHttpStatusStageEvenWithVersionBody()
    {
        var certDir = Directory.CreateTempSubdirectory("pim-q04-public-https-");
        using var authority = new TestAuthority();
        var caPath = Path.Combine(certDir.FullName, "ca.pem");
        authority.WritePublicPem(caPath);
        using var serverCertificate = authority.IssueServerCertificate(
            IPAddress.Loopback,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        await using var proxy = await TlsProbeProxy.StartAsync(
            serverCertificate,
            SyntheticHandler(
                500,
                """{"version":"synthetic-500","capabilities":["mobileItemResultsV1"]}"""));
        try
        {
            var result = await RunProbeAsync(proxy.BaseUrl, caPath);
            _output.WriteLine(result.Output);

            Assert.Equal(11, result.ExitCode);
            Assert.Contains("stage=http-status", result.Output);
            Assert.DoesNotContain("stage=ok", result.Output);
        }
        finally
        {
            certDir.Delete(recursive: true);
        }
    }

    // ── 地址脱敏：凭据与签名参数绝不能回显到探针输出 ──

    [Fact]
    public async Task CredentialAndSignatureInUrl_AreRedactedFromProbeOutput()
    {
        var result = await RunProbeAsync(
            "https://q04user:REDACTION-CANARY-7@127.0.0.1:9/api/version?sig=TOPSECRET_SIGNATURE",
            cacertPath: null);
        _output.WriteLine(result.Output);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("stage=argument", result.Output);
        Assert.DoesNotContain("REDACTION-CANARY-7", result.Output);
        Assert.DoesNotContain("TOPSECRET_SIGNATURE", result.Output);
        Assert.DoesNotContain("q04user", result.Output);
    }

    // ───────────────────────── 宿主与探针装配 ─────────────────────────

    private static async Task<(TempMigrationDatabase Db, WebApplicationFactory<Program> Factory)>
        NewIsolatedHostAsync()
    {
        // 模块程序集先登记（与 CalendarMutePolicyEndpointE2ETests 同构），
        // 否则宿主里没有日历模块实体、迁移模型不完整。
        PimDbContext.RegisterModuleAssembly(typeof(EventEntity).Assembly);

        var temp = await TempMigrationDatabase.CreateAsync("test_q04_public_https");
        await temp.MigrateAsync();

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("DisableHangfire", "true");
            builder.UseSetting("Database:Migrations:FailFast", "false");
            builder.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            builder.UseSetting("GitHub:WindowsRepo", "invalid/invalid-test-repo-xyz");
            builder.UseSetting("GitHub:AndroidRepo", "invalid/invalid-test-repo-xyz");
            builder.UseSetting("ConnectionStrings:DefaultConnection", temp.ConnectionString);
            builder.UseSetting(
                "DataProtection:KeysPath",
                Path.Combine(Path.GetTempPath(), $"pim-dp-{Guid.NewGuid():N}"));
            // 与生产门禁对齐：强制 HTTPS、拒绝回环明文数据请求、HSTS 一年。
            // 否则 Test 环境默认 HstsMaxAgeSeconds=0，成功路径根本不会有 STS 头可验。
            builder.UseSetting("TransportSecurity:EnforceHttps", "true");
            builder.UseSetting("TransportSecurity:AllowLoopbackCleartext", "false");
            builder.UseSetting(
                "TransportSecurity:HstsMaxAgeSeconds",
                TransportSecurityOptions.DefaultHstsMaxAgeSeconds.ToString());
            // TestServer 的对端是回环；显式写明只信任回环转发头，不读进程环境碰运气。
            builder.UseSetting("ReverseProxy:KnownProxies", "127.0.0.1/32,::1/128");
        });

        return (temp, factory);
    }

    private static async Task<string> GetRealVersionAsync(WebApplicationFactory<Program> factory)
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/version");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        var version = root.GetProperty("version").GetString();
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.True(root.GetProperty("capabilities").ValueKind == JsonValueKind.Array);
        return version!;
    }

    private static async Task AssertAbortedBeforeAnyHttpRequestAsync(TlsProbeProxy proxy)
    {
        // The probe process exits as soon as curl's own TLS stack rejects the
        // certificate, while the proxy handles the connection on a background
        // task: the server may only observe the client's abort a moment later.
        // Wait (bounded) for that observation instead of racing it.
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (proxy.HandshakeFailureCount >= 1)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(
            proxy.HandshakeFailureCount >= 1,
            $"期望至少一次 TLS 中止（未进入 HTTP 请求），实际 HandshakeFailureCount={proxy.HandshakeFailureCount}");
    }

    private static string? HeaderValue(
        IReadOnlyList<(string Name, string Value)> headers, string name)
        => headers
            .Where(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase))
            .Select(h => h.Value)
            .LastOrDefault();

    private static string ResolveRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Pim.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException($"未能从 {AppContext.BaseDirectory} 向上找到含 Pim.sln 的仓库根");
    }

    private static async Task<ProbeResult> RunProbeAsync(string url, string? cacertPath)
    {
        var script = Path.Combine(
            ResolveRepositoryRoot(), "scripts", "deploy", "verify-public-https.sh");
        Assert.True(File.Exists(script), $"部署探针脚本不存在：{script}");

        var startInfo = new ProcessStartInfo("bash")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = ResolveRepositoryRoot(),
        };
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add(url);
        if (cacertPath is not null)
        {
            startInfo.ArgumentList.Add("--cacert");
            startInfo.ArgumentList.Add(cacertPath);
        }

        // 探针子进程只应直连回环 TLS 入口：清掉可能把回环请求送进系统代理的环境，
        // 并清掉会影响脚本入参的 PIM_PUBLIC_*（本用例全部走显式参数）。
        foreach (var proxyVariable in new[]
                 {
                     "http_proxy", "https_proxy", "HTTP_PROXY", "HTTPS_PROXY",
                     "all_proxy", "ALL_PROXY",
                     "PIM_PUBLIC_URL", "PIM_PUBLIC_CACERT", "PIM_PUBLIC_HTTP_URL",
                 })
        {
            startInfo.Environment.Remove(proxyVariable);
        }

        startInfo.Environment["NO_PROXY"] = "127.0.0.1,localhost";
        startInfo.Environment["no_proxy"] = "127.0.0.1,localhost";

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"公网 HTTPS 探针 30 秒内未退出（{url}）");
        }

        return new ProbeResult(
            process.ExitCode,
            await stdout,
            await stderr);
    }

    private sealed record ProbeResult(int ExitCode, string StdOut, string StdErr)
    {
        public string Output => StdOut + StdErr;
    }

    // ───────────────────────── TLS 反向代理 ─────────────────────────

    private sealed record ProxyResponse(
        int StatusCode,
        IReadOnlyList<(string Name, string Value)> Headers,
        byte[] Body);

    private delegate Task<ProxyResponse> ProxyHandler(
        string method,
        string path,
        IReadOnlyDictionary<string, string> requestHeaders);

    private static ProxyHandler CreateForwardHandler(
        HttpClient upstreamClient,
        bool includeForwardedProto,
        Action<IReadOnlyList<(string Name, string Value)>>? captureHeaders = null)
    {
        return async (method, path, _) =>
        {
            if (!string.Equals(path, "/api/version", StringComparison.Ordinal))
            {
                return new ProxyResponse(
                    404,
                    new (string, string)[] { ("Content-Type", "application/json") },
                    Encoding.UTF8.GetBytes("""{"error":"not-found"}"""));
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/version");
            if (includeForwardedProto)
            {
                request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                request.Headers.TryAddWithoutValidation("X-Forwarded-For", "127.0.0.1");
                request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "127.0.0.1");
            }

            using var response = await upstreamClient.SendAsync(request);
            var body = await response.Content.ReadAsByteArrayAsync();
            var headers = new List<(string, string)>();
            foreach (var header in response.Headers)
            {
                headers.Add((header.Key, string.Join(", ", header.Value)));
            }

            foreach (var header in response.Content.Headers)
            {
                if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    headers.Add((header.Key, string.Join(", ", header.Value)));
                }
            }

            captureHeaders?.Invoke(headers);
            return new ProxyResponse((int)response.StatusCode, headers, body);
        };
    }

    private static ProxyHandler SyntheticHandler(int statusCode, string body)
    {
        return (_, _, _) => Task.FromResult(new ProxyResponse(
            statusCode,
            new (string, string)[]
            {
                ("Content-Type", "application/json"),
                (RequestSchemeHeaderMiddleware.HeaderName, "https"),
                (
                    "Strict-Transport-Security",
                    $"max-age={TransportSecurityOptions.DefaultHstsMaxAgeSeconds}"),
            },
            Encoding.UTF8.GetBytes(body)));
    }

    /// <summary>
    /// 系统分配端口上的真实 TLS 反向代理：先完成 TLS 握手，再解析 HTTP 请求，
    /// 最后把（转发给真实 API 的 / 合成的）响应原样写回去。
    /// </summary>
    private sealed class TlsProbeProxy : IAsyncDisposable
    {
        private readonly X509Certificate2 _serverCertificate;
        private readonly ProxyHandler _handler;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Task _acceptLoop;
        private int _versionRequestCount;
        private int _handshakeFailureCount;

        private TlsProbeProxy(X509Certificate2 serverCertificate, ProxyHandler handler)
        {
            _serverCertificate = serverCertificate;
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public string BaseUrl => $"https://127.0.0.1:{Port}";

        public int VersionRequestCount => Volatile.Read(ref _versionRequestCount);

        public int HandshakeFailureCount => Volatile.Read(ref _handshakeFailureCount);

        public static Task<TlsProbeProxy> StartAsync(
            X509Certificate2 serverCertificate, ProxyHandler handler)
            => Task.FromResult(new TlsProbeProxy(serverCertificate, handler));

        private async Task AcceptLoopAsync()
        {
            while (!_shutdown.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
                }
                catch (Exception) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => HandleConnectionAsync(client));
            }
        }

        private async Task HandleConnectionAsync(TcpClient client)
        {
            using (client)
            {
                var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                await using (ssl)
                {
                    using var handshakeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try
                    {
                        await ssl.AuthenticateAsServerAsync(
                            new SslServerAuthenticationOptions
                            {
                                ServerCertificate = _serverCertificate,
                                ClientCertificateRequired = false,
                                // TLS 1.2 only: in TLS 1.3 the server handshake can
                                // appear to succeed before the client rejects the
                                // certificate, which would make handshake-failure
                                // counting nondeterministic. The probe requires
                                // TLS 1.2+ (--tlsv1.2), so 1.2 exercises the path.
                                EnabledSslProtocols = SslProtocols.Tls12,
                            },
                            handshakeTimeout.Token);
                    }
                    catch (Exception)
                    {
                        // 证书不可信 / 已过期 / 域名不符：握手在产生任何 HTTP 业务请求
                        // 之前失败，计数保持为零。
                        Interlocked.Increment(ref _handshakeFailureCount);
                        return;
                    }

                    using var reader = new StreamReader(ssl, Encoding.ASCII, false, 1024, true);
                    string requestLine;
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        var firstLine = await reader.ReadLineAsync();
                        if (string.IsNullOrWhiteSpace(firstLine))
                        {
                            Interlocked.Increment(ref _handshakeFailureCount);
                            return;
                        }

                        requestLine = firstLine;
                        string? line;
                        while ((line = await reader.ReadLineAsync()) is not null && line.Length > 0)
                        {
                            var separator = line.IndexOf(':');
                            if (separator > 0)
                            {
                                headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // When the client aborts right after rejecting the
                        // certificate, .NET may already have completed the
                        // server handshake and only surface the abort (alert /
                        // EOF) on this first read. That is still a TLS abort
                        // that never became an HTTP business request.
                        Interlocked.Increment(ref _handshakeFailureCount);
                        return;
                    }

                    var parts = requestLine.Split(' ');
                    var method = parts.Length > 0 ? parts[0] : string.Empty;
                    var path = parts.Length > 1 ? parts[1] : string.Empty;
                    if (string.Equals(path, "/api/version", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _versionRequestCount);
                    }

                    var response = await _handler(method, path, headers);
                    var headerText = new StringBuilder();
                    headerText.Append($"HTTP/1.1 {response.StatusCode} {_handlerStatusText(response.StatusCode)}\r\n");
                    foreach (var (name, value) in response.Headers)
                    {
                        if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        headerText.Append($"{name}: {value}\r\n");
                    }

                    headerText.Append($"Content-Length: {response.Body.Length}\r\n");
                    headerText.Append("Connection: close\r\n");
                    headerText.Append("\r\n");
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes(headerText.ToString()));
                    await ssl.WriteAsync(response.Body);
                    await ssl.FlushAsync();
                }
            }
        }

        private static string _handlerStatusText(int statusCode) => statusCode switch
        {
            200 => "OK",
            404 => "Not Found",
            500 => "Internal Server Error",
            _ => "Status",
        };

        public async ValueTask DisposeAsync()
        {
            _shutdown.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // 接受循环可能因侦听器停止而 faults；关闭路径不再向测试抛噪音。
            }

            _shutdown.Dispose();
        }
    }

    // ───────────────────────── 测试证书签发 ─────────────────────────

    /// <summary>
    /// 仅供测试的根 CA：私钥只存在于本对象的 RSA 实例中，从不落盘；
    /// 服务器证书私钥经 PFX 内存往返后交给代理，同样不写私钥文件。
    /// </summary>
    private sealed class TestAuthority : IDisposable
    {
        private readonly RSA _caKey = RSA.Create(2048);
        private readonly X509Certificate2 _caCertificate;

        public TestAuthority()
        {
            var request = new CertificateRequest(
                "CN=Q04 Public HTTPS Test Root CA",
                _caKey,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                    true));
            request.CertificateExtensions.Add(
                new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            _caCertificate = request.CreateSelfSigned(
                // Backdated 30 days so an expired leaf (notBefore 3 days ago,
                // notAfter yesterday) is still inside the issuer's validity
                // window — CertificateRequest.Create rejects a leaf whose
                // notBefore precedes the issuer's NotBefore.
                DateTimeOffset.UtcNow.AddDays(-30),
                DateTimeOffset.UtcNow.AddDays(2));
        }

        public void WritePublicPem(string path) => File.WriteAllText(path, _caCertificate.ExportCertificatePem());

        public X509Certificate2 IssueServerCertificate(
            IPAddress sanIp,
            DateTimeOffset notBefore,
            DateTimeOffset notAfter)
        {
            using var leafKey = RSA.Create(2048);
            var request = new CertificateRequest(
                $"CN={sanIp}",
                leafKey,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var sanBuilder = new SubjectAlternativeNameBuilder();
            sanBuilder.AddIpAddress(sanIp);
            request.CertificateExtensions.Add(sanBuilder.Build());
            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                    true));
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },
                    false));
            request.CertificateExtensions.Add(
                new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

            var serial = RandomNumberGenerator.GetBytes(8);
            serial[0] &= 0x7F;
            if (serial[0] == 0)
            {
                serial[0] = 1;
            }

            using var publicCert = request.Create(_caCertificate, notBefore, notAfter, serial);
            using var leafWithKey = publicCert.CopyWithPrivateKey(leafKey);
            var pfx = leafWithKey.Export(X509ContentType.Pfx, "q04-test-pfx-canary");
            return new X509Certificate2(
                pfx,
                "q04-test-pfx-canary",
                X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        }

        public void Dispose()
        {
            _caCertificate.Dispose();
            _caKey.Dispose();
        }
    }
}
