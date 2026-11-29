using Pim.Core.Http;

namespace Pim.Api.Infrastructure.Ops;

public static class OpsIpHelper
{
    /// <summary>
    /// Unified client IP resolution for ops endpoints.
    /// Relies on UseForwardedHeaders (XForwardedFor|XForwardedProto) having already rewritten
    /// HttpContext.Connection.RemoteIpAddress to the real client IP. No manual X-Forwarded-For parsing.
    /// </summary>
    public static string GetClientIp(HttpContext ctx)
    {
        // 进程内 MCP 调用没有真实 socket。按显式来源键分桶（mcp:http:<caller> / mcp:stdio），
        // 既不复用回环限流桶，也保留可审计的来源语义。
        if (ctx.Features.Get<IMcpInProcessRequestFeature>() is { } inProcess)
        {
            return inProcess.Source.RateLimitKey;
        }

        return ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }
}
