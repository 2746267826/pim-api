using Pim.Api.Health;
using Pim.Api.Infrastructure.Ops;
using Pim.Core.Common;
using Prometheus;

namespace Pim.Api;

public partial class ModuleRegistry
{
    private static void MapHealth(IEndpointRouteBuilder endpoints)
    {
        // Health check endpoint
        endpoints.MapGet("/health", () => Results.Ok(new HealthResponse("healthy", DateTimeOffset.UtcNow)))
            .AllowAnonymous()
            .Produces<HealthResponse>(200)
            .Produces<ApiResponse<string>>(500);

        // Liveness（进程存活）与 Readiness（依赖可用；可选依赖仅 Degraded）
        endpoints.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
        {
            Predicate = _ => false
        }).AllowAnonymous();
        endpoints.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains("ready"),
            ResponseWriter = Pim.Api.Health.PimHealthChecks.WriteReadyResponse
        }).AllowAnonymous();

        // Prometheus 指标端点：admin JWT 或 OpsKey（X-PIM-Ops-Key / Bearer）鉴权，不公开。
        // 传输门禁将 /metrics 视为运营端点豁免明文（见 TransportSecurityPolicy），
        // 但鉴权仍由该过滤器强制执行——Prometheus 以 HTTP 抓取时也必须携带 OpsKey。
        endpoints.MapMetrics("/metrics").AddEndpointFilter(MetricsAuthorizationFilter.InvokeAsync);
    }
}
