using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Pim.Api.Infrastructure.Http;

/// <summary>
/// 反向代理信任边界。生产环境必须用 <c>ReverseProxy:KnownProxies</c> 或
/// <c>PIM_TRUSTED_PROXIES</c> 显式填写实际代理 IP/CIDR；缺失时启动失败，绝不从
/// <c>PIM_NETWORK_SUBNET</c> 推导网关或默认信任回环。开发/Test 环境为方便本机调试，
/// 未显式配置时只信任回环地址。未列出的来源发来的 X-Forwarded-Proto 会被框架忽略。
/// </summary>
public static class ForwardedHeadersConfigurator
{
    public const string ConfigurationKey = "ReverseProxy:KnownProxies";
    public const string EnvironmentVariable = "PIM_TRUSTED_PROXIES";
    private const string DefaultTrustedProxies = "127.0.0.1/32,::1/128";

    public static ForwardedHeadersOptions Create(
        string? configured,
        string? environmentName = null)
    {
        var productionLike = environmentName is not null
            && !string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(environmentName, "Test", StringComparison.OrdinalIgnoreCase);
        if (productionLike && string.IsNullOrWhiteSpace(configured))
        {
            throw new InvalidOperationException(
                "生产环境必须显式配置 PIM_TRUSTED_PROXIES（或 ReverseProxy:KnownProxies）："
                + "只填写反向代理/负载均衡器的 IP 或 CIDR，例如 172.31.240.1/32。"
                + "未配置时 API 不会采信任何 X-Forwarded-Proto，避免客户端伪造 HTTPS。");
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1,
        };
        options.KnownProxies.Clear();
        options.KnownNetworks.Clear();

        var raw = string.IsNullOrWhiteSpace(configured) ? DefaultTrustedProxies : configured;
        foreach (var token in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IPAddress.TryParse(token, out var address))
            {
                options.KnownProxies.Add(address);
                continue;
            }

            var slash = token.IndexOf('/');
            if (slash <= 0
                || !IPAddress.TryParse(token[..slash], out var networkAddress)
                || !int.TryParse(token[(slash + 1)..], out var prefixLength)
                || prefixLength < 0
                || prefixLength > (networkAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128))
            {
                throw new InvalidOperationException(
                    $"可信代理配置项无效：{token}。请填写 IP 或 CIDR，例如 127.0.0.1/32 或 172.31.240.0/24。");
            }

            if (prefixLength == 0)
            {
                throw new InvalidOperationException(
                    $"可信代理配置不能使用默认路由（{token}）；请填写实际反向代理 IP 或最小 CIDR。");
            }

            options.KnownNetworks.Add(
                new Microsoft.AspNetCore.HttpOverrides.IPNetwork(networkAddress, prefixLength));
        }

        if (options.KnownProxies.Count == 0 && options.KnownNetworks.Count == 0)
        {
            throw new InvalidOperationException("可信代理列表不能为空。");
        }

        return options;
    }
}
