using Pim.Api.Endpoints;
using Pim.Api.Infrastructure.Ops;

namespace Pim.Api;

public partial class ModuleRegistry
{
    private static void MapOps(IEndpointRouteBuilder endpoints)
    {
        // Ops endpoints
        endpoints.MapOpsLogsEndpoints();
        endpoints.MapOpsDbEndpoints();
        endpoints.MapOpsHealthEndpoints();
    }
}
