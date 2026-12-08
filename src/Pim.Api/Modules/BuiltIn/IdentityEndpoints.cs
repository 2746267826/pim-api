using Pim.Api.Endpoints;

namespace Pim.Api;

public partial class ModuleRegistry
{
    private static void MapIdentity(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapVersionEndpoints();
        // Auth endpoints (before modules so they're not auth-protected)
        endpoints.MapAuthEndpoints();
        endpoints.MapAdminEndpoints();
        endpoints.MapSetupEndpoints();
    }
}
