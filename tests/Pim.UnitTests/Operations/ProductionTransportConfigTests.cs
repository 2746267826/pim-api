using Xunit;

namespace Pim.UnitTests.Operations;

/// <summary>
/// Q04 生产传输门禁的配置回归：生产 compose 必须默认强制 HTTPS，同时
/// Prometheus 的 HTTP 抓取必须仍然可用；可信代理必须显式配置，
/// 不再从 PIM_NETWORK_SUBNET 推导网关或默认信任回环。
/// </summary>
public class ProductionTransportConfigTests
{
    private static string RepoFile(params string[] relative)
        => File.ReadAllText(Path.Combine(["..", "..", "..", "..", "..", .. relative])).ReplaceLineEndings("\n");

    [Fact]
    public void ProdCompose_DefaultsToEnforcedHttpsAndRejectsLoopbackCleartext()
    {
        var compose = RepoFile("docker-compose.prod.yml");

        Assert.Contains("PIM_REQUIRE_HTTPS=${PIM_REQUIRE_HTTPS:-true}", compose);
        Assert.Contains(
            "PIM_ALLOW_LOOPBACK_CLEARTEXT=${PIM_ALLOW_LOOPBACK_CLEARTEXT:-false}",
            compose);
    }

    [Fact]
    public void ProdCompose_RequiresExplicitTrustedProxies()
    {
        var compose = RepoFile("docker-compose.prod.yml");

        Assert.Contains(
            "- PIM_TRUSTED_PROXIES=${PIM_TRUSTED_PROXIES:?PIM_TRUSTED_PROXIES must be set to the reverse proxy IP/CIDR}",
            compose);
        Assert.DoesNotContain("PIM_TRUSTED_PROXIES=${PIM_TRUSTED_PROXIES:-}", compose);
        Assert.DoesNotContain("PIM_NETWORK_SUBNET=", compose);
        // 网关仍由 network ipam 决定，但不再作为隐式可信代理输入传给 API。
        Assert.Contains("subnet: ${PIM_NETWORK_SUBNET:-172.31.240.0/24}", compose);
    }

    [Fact]
    public void ProdEnvExample_SetsExplicitTrustedProxy()
    {
        var env = RepoFile(".env.prod.example");

        Assert.Contains("PIM_REQUIRE_HTTPS=true", env);
        Assert.Contains("PIM_ALLOW_LOOPBACK_CLEARTEXT=false", env);
        Assert.Contains("PIM_TRUSTED_PROXIES=172.31.240.1/32", env);
        Assert.Contains("生产环境缺失时", env);
        Assert.Contains("不会默认信任回环", env);
    }

    [Fact]
    public void DevCompose_ProductionEnvironmentHasExplicitTrustedProxy()
    {
        // docker-compose.yml 以 Production 环境启动，ForwardedHeadersConfigurator
        // 会 fail-closed 要求显式可信代理；缺少该项时本地开发栈无法启动。
        var compose = RepoFile("docker-compose.yml");

        Assert.Contains("ASPNETCORE_ENVIRONMENT=Production", compose);
        Assert.Contains("PIM_TRUSTED_PROXIES=", compose);
    }

    [Fact]
    public void Prometheus_ProdScrapesMetricsOverHttpWithOpsKey()
    {
        var prometheus = RepoFile("deploy", "prometheus", "prometheus.prod.yml");

        Assert.Contains("metrics_path: /metrics", prometheus);
        Assert.Contains("scheme: http", prometheus);
        Assert.Contains("bearer_token_file: /etc/prometheus/ops_token", prometheus);
        Assert.Contains("targets:", prometheus);
        Assert.Contains("- pim:5000", prometheus);
    }

    [Fact]
    public void Readme_DocumentsThe426ContractAndMetricsExemption()
    {
        var readme = RepoFile("README.md");

        Assert.Contains("/metrics", readme);
        Assert.Contains("42600", readme);
        Assert.Contains("X-Pim-Transport: https-required", readme);
        Assert.Contains("OpsKey", readme);
        Assert.Contains("PIM_NETWORK_SUBNET", readme);
        Assert.Contains("PIM_TRUSTED_PROXIES", readme);
        Assert.Contains("verify-transport-gate.sh", readme);
    }
}
