using Pim.Api.Endpoints;
using Pim.Api.Modules.ClientShell;
using Pim.Api.Tiles;

namespace Pim.Api;

public partial class ModuleRegistry
{
    private static void MapClientSupport(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapClientShell();
        endpoints.MapTileEndpoints();
    }
}
