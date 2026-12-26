using Microsoft.AspNetCore.Mvc;
using Pim.Core.Common;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;

namespace Pim.Api.Endpoints;

public static class NoteProcessingEndpoints
{
    public static void MapNoteProcessingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/native-notes/processing")
            .RequireAuthorization().WithTags("Native note processing");
        group.MapGet("/preferences", async (
            [FromServices] NoteProcessingPreferencesService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteProcessingPreferencesDto>.Ok(
                await service.GetAsync(ct))))
            .Produces<ApiResponse<NoteProcessingPreferencesDto>>().Produces(401).Produces(403);
        group.MapPut("/preferences", async (
            SaveNoteProcessingPreferencesRequest request,
            [FromServices] NoteProcessingPreferencesService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteProcessingPreferencesDto>.Ok(
                await service.SaveAsync(request, ct))))
            .Produces<ApiResponse<NoteProcessingPreferencesDto>>().Produces(400).Produces(401)
            .Produces(403).Produces(409);
        group.MapGet("/plan", async ([FromQuery] Guid noteId, [FromQuery] Guid versionId,
            [FromServices] NoteProcessingService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteProcessingPlanDto>.Ok(
                await service.PlanAsync(noteId, versionId, ct))))
            .Produces<ApiResponse<NoteProcessingPlanDto>>().Produces(400).Produces(401)
            .Produces(403).Produces(404).Produces(409);
        group.MapGet("/current/plan", async ([FromQuery] Guid noteId,
            [FromServices] NoteProcessingService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteProcessingPlanDto>.Ok(
                await service.CurrentPlanAsync(noteId, ct))))
            .Produces<ApiResponse<NoteProcessingPlanDto>>().Produces(400).Produces(401)
            .Produces(403).Produces(404).Produces(409);
        group.MapPost("/start", async (StartNoteProcessingRequest request,
            [FromServices] NoteProcessingService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteProcessingStatusDto>.Ok(
                await service.StartAsync(request, ct))))
            .WithMetadata(new RequestSizeLimitAttribute(64 * 1024))
            .Produces<ApiResponse<NoteProcessingStatusDto>>().Produces(400).Produces(401)
            .Produces(403).Produces(404).Produces(409).Produces(413).Produces(503);
        group.MapPost("/current/start", async (StartCurrentNoteProcessingRequest request,
            [FromServices] NoteProcessingService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteProcessingStatusDto>.Ok(
                await service.StartCurrentAsync(request, ct))))
            .WithMetadata(new RequestSizeLimitAttribute(64 * 1024))
            .Produces<ApiResponse<NoteProcessingStatusDto>>().Produces(400).Produces(401)
            .Produces(403).Produces(404).Produces(409).Produces(413).Produces(503);
        endpoints.MapGet("/api/v1/native-notes/processing", async ([FromQuery] Guid noteId,
            [FromQuery] Guid versionId,
            [FromServices] NoteProcessingService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteProcessingStatusDto>.Ok(
                await service.GetAsync(noteId, versionId, ct))))
            .RequireAuthorization().WithTags("Native note processing")
            .Produces<ApiResponse<NoteProcessingStatusDto>>().Produces(400).Produces(401)
            .Produces(403).Produces(404);
        group.MapGet("/{processingId:guid}", async (Guid processingId,
            [FromServices] NoteProcessingService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteProcessingStatusDto>.Ok(
                await service.GetByProcessingIdAsync(processingId, ct))))
            .Produces<ApiResponse<NoteProcessingStatusDto>>().Produces(400).Produces(401)
            .Produces(403).Produces(404);
    }
}
