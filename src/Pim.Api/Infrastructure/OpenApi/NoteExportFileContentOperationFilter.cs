using System.Text.RegularExpressions;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Pim.Api.Infrastructure.OpenApi;

/// <summary>
/// A note export is a direct file response. Document every supported binary format and the
/// cache/download headers that keep the authenticated snapshot private and usable by clients.
/// </summary>
public sealed class NoteExportFileContentOperationFilter : IOperationFilter
{
    private static readonly Regex ExportPath = new(
        @"^/?api/v1/native-notes/\{noteId(?::guid)?\}/exports/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var description = context.ApiDescription;
        if (!string.Equals(description.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
            description.RelativePath is null || !ExportPath.IsMatch(description.RelativePath))
            return;

        operation.Responses.TryAdd("200", new OpenApiResponse { Description = "Generated note export file" });
        var response = operation.Responses["200"];
        foreach (var contentType in new[]
                 {
                     "application/pdf", "image/png", "text/markdown", "application/zip"
                 })
        {
            response.Content[contentType] = new OpenApiMediaType
            {
                Schema = new OpenApiSchema { Type = "string", Format = "binary" }
            };
        }
        response.Headers["Cache-Control"] = new OpenApiHeader
        {
            Description = "Authenticated export content is private and must not be stored by shared caches.",
            Schema = new OpenApiSchema { Type = "string" }
        };
        response.Headers["X-Content-Type-Options"] = new OpenApiHeader
        {
            Description = "Always nosniff for generated export content.",
            Schema = new OpenApiSchema { Type = "string" }
        };
        response.Headers["Content-Disposition"] = new OpenApiHeader
        {
            Description = "Safe attachment filename for the generated export.",
            Schema = new OpenApiSchema { Type = "string" }
        };
    }
}
