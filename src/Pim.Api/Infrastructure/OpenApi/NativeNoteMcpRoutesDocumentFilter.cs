using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Pim.Api.Infrastructure.OpenApi;

/// <summary>Removes internal MCP transport routes from the public REST contract.</summary>
public sealed class NativeNoteMcpRoutesDocumentFilter : IDocumentFilter
{
    private const string InternalRoutePrefix = "/api/v1/native-notes/mcp/";

    public void Apply(OpenApiDocument document, DocumentFilterContext context)
    {
        var paths = document.Paths.Keys
            .Where(path => path.StartsWith(InternalRoutePrefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var path in paths) document.Paths.Remove(path);
    }
}
