using System.Net;
using Microsoft.AspNetCore.Http;

namespace Pim.Core.Http;

/// <summary>
/// 进程内 MCP 调用的来源。它不经过 socket，因此不能用回环地址冒充真实网络来源：
/// HTTP 入口传播已由可信转发头解析过的客户端地址，stdio 入口使用独立标记。
/// </summary>
public sealed record McpInProcessSource(
    string Kind,
    string? CallerAddress = null,
    string? ClientId = null)
{
    public const string HttpKind = "http";
    public const string StdioKind = "stdio";

    /// <summary>
    /// 限流键。HTTP 入口直接用真实调用方地址，与该客户端的直连请求共用同一并发额度，
    /// 防止经 MCP 走另一条通道绕过限流；stdio 没有 socket，用独立键保持可区分。
    /// </summary>
    public string RateLimitKey => Kind == HttpKind
        ? CallerAddress ?? "mcp:http:unknown"
        : "mcp:stdio";

    public static McpInProcessSource Stdio(string? clientId = null)
        => new(StdioKind, CallerAddress: null, ClientId: clientId);

    public static McpInProcessSource FromHttpContext(HttpContext? context)
    {
        if (context is null)
        {
            return Stdio();
        }

        var address = context.Connection.RemoteIpAddress;
        if (address is not null && address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return new McpInProcessSource(HttpKind, address?.ToString());
    }
}

/// <summary>挂在进程内 <see cref="HttpContext.Features"/> 上的可审计来源标记。</summary>
public interface IMcpInProcessRequestFeature
{
    McpInProcessSource Source { get; }
}

public sealed class McpInProcessRequestFeature(McpInProcessSource source)
    : IMcpInProcessRequestFeature
{
    public McpInProcessSource Source { get; } = source;
}

public static class McpInProcessRequestOptions
{
    /// <summary>由 <c>McpInProcessClient</c> 写入、由 dispatcher 读取的来源标记。</summary>
    public static readonly HttpRequestOptionsKey<McpInProcessSource> Source =
        new("Pim.Mcp.InProcessSource");
}
