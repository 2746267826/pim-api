using Pim.Core.Common;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Notes;

namespace Pim.Api.Endpoints;

public static class NoteOrganizationEndpoints
{
    public static void MapNoteOrganizationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/native-notes/{noteId:guid}/organization-preferences")
            .RequireAuthorization()
            .WithTags("Native note organization preferences");
        group.MapGet("/", async (Guid noteId, ICurrentUserService user,
            NoteMaterialUploadStore materials, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteOrganizationPreferencesDto>.Ok(
                await materials.GetOrganizationPreferencesAsync(
                    user.UserId ?? throw new Pim.Core.Exceptions.DomainException(40101, "请先登录"),
                    noteId, ct))))
            .Produces<ApiResponse<NoteOrganizationPreferencesDto>>()
            .Produces(401).Produces(403).Produces(404);
        group.MapPut("/", async (Guid noteId, SaveNoteOrganizationPreferencesRequest request,
            ICurrentUserService user, NoteMaterialUploadStore materials, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteOrganizationPreferencesDto>.Ok(
                await materials.SaveOrganizationPreferencesAsync(
                    user.UserId ?? throw new Pim.Core.Exceptions.DomainException(40101, "请先登录"),
                    noteId, request, ct))))
            .Produces<ApiResponse<NoteOrganizationPreferencesDto>>()
            .Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);

        var titles = endpoints.MapGroup("/api/v1/native-notes/{noteId:guid}/title")
            .RequireAuthorization()
            .WithTags("Native note title");
        titles.MapGet("/", async (Guid noteId, ICurrentUserService user,
            NoteMaterialUploadStore materials, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteTitleDto>.Ok(await materials.GetTitleAsync(
                user.UserId ?? throw new Pim.Core.Exceptions.DomainException(40101, "请先登录"),
                noteId, ct))))
            .Produces<ApiResponse<NoteTitleDto>>().Produces(401).Produces(403).Produces(404);
        titles.MapPut("/", async (Guid noteId, SaveNoteTitleRequest request,
            ICurrentUserService user, NoteMaterialUploadStore materials, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteTitleDto>.Ok(await materials.SaveTitleAsync(
                user.UserId ?? throw new Pim.Core.Exceptions.DomainException(40101, "请先登录"),
                noteId, request, ct))))
            .Produces<ApiResponse<NoteTitleDto>>().Produces(400).Produces(401).Produces(403)
            .Produces(404).Produces(409);
        titles.MapPost("/apply-suggestion", async (Guid noteId,
            ApplyNoteTitleSuggestionRequest request, ICurrentUserService user,
            NoteMaterialUploadStore materials, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteTitleMutationDto>.Ok(await materials.ApplyTitleSuggestionAsync(
                user.UserId ?? throw new Pim.Core.Exceptions.DomainException(40101, "请先登录"),
                noteId, request, ct))))
            .Produces<ApiResponse<NoteTitleMutationDto>>().Produces(400).Produces(401).Produces(403)
            .Produces(404).Produces(409);
    }
}
