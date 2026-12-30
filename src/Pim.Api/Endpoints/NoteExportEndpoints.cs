using Microsoft.AspNetCore.Mvc;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;

namespace Pim.Api.Endpoints;

public static class NoteExportEndpoints
{
    public static void MapNoteExportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/native-notes/{noteId:guid}/exports")
            .RequireAuthorization().WithTags("Native note exports");

        group.MapGet("/options", async (Guid noteId, HttpContext context, NoteExportService service,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            try
            {
                return Results.Ok(ApiResponse<NoteExportOptionsDto>.Ok(await service.OptionsAsync(noteId, ct)));
            }
            catch (DomainException error) when (error.ErrorCode is 40401 or 40901)
            {
                loggerFactory.CreateLogger(nameof(NoteExportEndpoints)).LogInformation(
                    "Native note export options returned domain status {ErrorCode}", error.ErrorCode);
                throw;
            }
        })
            .Produces<ApiResponse<NoteExportOptionsDto>>().Produces(400).Produces(401)
            .Produces(404).Produces(409).Produces(500);

        group.MapPost("", async (Guid noteId, [FromBody] NoteExportRequest? request,
            HttpContext context, NoteExportService service, ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            try
            {
                var file = await service.ExportAsync(noteId, request, ct);
                return Results.File(file.Bytes, file.ContentType, file.FileName, enableRangeProcessing: false);
            }
            catch (NoteExportUnavailableException error)
            {
                loggerFactory.CreateLogger(nameof(NoteExportEndpoints)).LogWarning(
                    "Native note export resources unavailable for format {Format} and {SectionCount} sections",
                    request?.Format, request?.Sections?.Count ?? 0);
                return Results.UnprocessableEntity(ApiResponse<string>.Error(42201, error.Message));
            }
            catch (InvalidDataException)
            {
                loggerFactory.CreateLogger(nameof(NoteExportEndpoints)).LogWarning(
                    "Native note export contains an invalid image for format {Format} and {SectionCount} sections",
                    request?.Format, request?.Sections?.Count ?? 0);
                return Results.UnprocessableEntity(ApiResponse<string>.Error(42202,
                    "图片资源无效或已损坏，导出未完成"));
            }
            catch (DomainException error) when (error.ErrorCode is 40401 or 40901)
            {
                loggerFactory.CreateLogger(nameof(NoteExportEndpoints)).LogInformation(
                    "Native note export request returned domain status {ErrorCode} for format {Format} and {SectionCount} sections",
                    error.ErrorCode, request?.Format, request?.Sections?.Count ?? 0);
                throw;
            }
            catch (Exception error) when (error is not OperationCanceledException and not DomainException)
            {
                loggerFactory.CreateLogger(nameof(NoteExportEndpoints)).LogError(
                    "Native note export rendering failed ({FailureType}) for format {Format} and {SectionCount} sections",
                    error.GetType().Name, request?.Format, request?.Sections?.Count ?? 0);
                return Results.Json(ApiResponse<string>.Error(50001,
                    "导出文件生成失败，请保留当前预览后重试"), statusCode: StatusCodes.Status500InternalServerError);
            }
        })
            .Accepts<NoteExportRequest>("application/json")
            .WithMetadata(new RequestSizeLimitAttribute(16 * 1024))
            .Produces(200, contentType: "application/pdf")
            .Produces(200, contentType: "image/png")
            .Produces(200, contentType: "text/markdown")
            .Produces(200, contentType: "application/zip")
            .Produces<ApiResponse<string>>(400).Produces(401).Produces(404)
            .Produces(409).Produces<ApiResponse<string>>(422).Produces<ApiResponse<string>>(500)
            .WithName("ExportNativeNote");
    }
}
