using Microsoft.AspNetCore.Mvc;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Notes;

namespace Pim.Api.Endpoints;

public static class NoteFolderEndpoints
{
    public static IEndpointRouteBuilder MapNoteFolderEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/native-notes")
            .RequireAuthorization()
            .WithTags("Native note folders");

        group.MapGet("/folders", async (NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<NativeNoteFolderDto>>.Ok(
                await store.ListFoldersAsync(UserId(user), ct))))
            .Produces<ApiResponse<IReadOnlyList<NativeNoteFolderDto>>>().Produces(401);

        group.MapPost("/folders", async (CreateNativeNoteFolderRequest request,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteFolderDto>.Ok(
                await store.CreateFolderAsync(UserId(user), request, ct))))
            .Produces<ApiResponse<NativeNoteFolderDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapPatch("/folders/{folderId:guid}", async (Guid folderId,
            RenameNativeNoteFolderRequest request, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteFolderDto>.Ok(
                await store.RenameFolderAsync(UserId(user), folderId, request, ct))))
            .Produces<ApiResponse<NativeNoteFolderDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapPost("/folders/{folderId:guid}/move", async (Guid folderId,
            MoveNativeNoteFolderRequest request, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteFolderDto>.Ok(
                await store.MoveFolderAsync(UserId(user), folderId, request, ct))))
            .Produces<ApiResponse<NativeNoteFolderDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapPut("/{noteId:guid}/folder", async (Guid noteId,
            MoveNativeNoteToFolderRequest request, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteFolderAssignmentDto>.Ok(
                await store.MoveNoteToFolderAsync(UserId(user), noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteFolderAssignmentDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapGet("/directory", async (NoteMaterialUploadStore store,
            NoteProcessingService processing, ICurrentUserService user, CancellationToken ct,
            [FromQuery] Guid? folderId = null, [FromQuery] bool includeDescendants = true,
            [FromQuery] int offset = 0, [FromQuery] int limit = 50,
            [FromQuery] string? sort = null, [FromQuery] string? cursor = null) =>
            Results.Ok(ApiResponse<NativeNoteDirectoryPageDto>.Ok(
                await store.ListDirectoryAsync(UserId(user), folderId, includeDescendants,
                    offset, limit, NoteMaterialEndpoints.ParseSort(sort), cursor,
                    processing.GetNativeNoteListSummaryAsync, ct))))
            .Produces<ApiResponse<NativeNoteDirectoryPageDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(409)
            .Produces<ApiResponse<string>>(404);

        return endpoints;
    }

    private static Guid UserId(ICurrentUserService user) =>
        user.UserId ?? throw new DomainException(40101, "请先登录");
}
