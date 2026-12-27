using Pim.Api.Endpoints;

namespace Pim.Api;

public partial class ModuleRegistry
{
    private static void MapNotes(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapNoteMaterialEndpoints();
        endpoints.MapNoteMaterialFailEndpoints();
        endpoints.MapNoteFolderEndpoints();
        endpoints.MapNoteLibraryEndpoints();
        endpoints.MapNoteAsrEndpoints();
        endpoints.MapNoteAsrBatchSubmissionEndpoints();
        endpoints.MapNoteAsrReprocessEndpoints();
        endpoints.MapNoteAsrRoutingEndpoints();
        endpoints.MapNoteDerivedEndpoints();
        endpoints.MapNoteExportEndpoints();
        endpoints.MapNoteProcessingEndpoints();
        endpoints.MapNoteOrganizationEndpoints();
        endpoints.MapNoteMcpEndpoints();
        endpoints.MapRecycleBinEndpoints();
    }
}
