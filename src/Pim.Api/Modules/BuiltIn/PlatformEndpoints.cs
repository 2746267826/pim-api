using Pim.Api.Endpoints;
using Pim.Api.Search;
using Pim.Api.Today;

namespace Pim.Api;

public partial class ModuleRegistry
{
    private static void MapPlatform(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapSearchEndpoints();
        endpoints.MapStatusEndpoints();
        endpoints.MapDiagnosticEndpoints();
        endpoints.MapDaemonEndpoints();
        endpoints.MapEndpointEndpoints();
        endpoints.MapOperationsEndpoints();
        endpoints.MapDataReliabilityEndpoints();
        endpoints.MapTodayEndpoints();
        endpoints.MapAiEndpoints();
    }
}
