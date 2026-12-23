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

        group.MapGet("/folders/{folderId:guid}/delete-preview", async (Guid folderId,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteFolderDeletePreviewDto>.Ok(
                await store.GetFolderDeletePreviewAsync(UserId(user), folderId, ct))))
            .Produces<ApiResponse<NativeNoteFolderDeletePreviewDto>>().Produces(401)
            .Produces<ApiResponse<string>>(404);

        group.MapDelete("/folders/{folderId:guid}", async (Guid folderId,
            [FromQuery] string expectedPreviewToken,
            NativeNoteRecycleService recycle, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteFolderRecycleDto>.Ok(
                await recycle.SoftDeleteFolderAsync(UserId(user), folderId, ct,
                    expectedPreviewToken))))
            .Produces<ApiResponse<NativeNoteFolderRecycleDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapGet("/folders/{folderId:guid}/restore-preview", async (Guid folderId,
            DateTimeOffset expectedDeletedAt, NativeNoteRecycleService recycle,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteFolderRestorePreviewDto>.Ok(
                await recycle.GetFolderRestorePreviewAsync(UserId(user), folderId,
                    expectedDeletedAt, ct))))
            .Produces<ApiResponse<NativeNoteFolderRestorePreviewDto>>().Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapPost("/folders/{folderId:guid}/restore", async (Guid folderId,
            RestoreNativeNoteFolderRequest request, NativeNoteRecycleService recycle,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteFolderRecycleDto>.Ok(
                await recycle.RestoreFolderAsync(UserId(user), folderId,
                    request.ExpectedDeletedAt, request.ConfirmRootFallback, ct,
                    request.ExpectedRestoredName))))
            .Produces<ApiResponse<NativeNoteFolderRecycleDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapPut("/{noteId:guid}/folder", async (Guid noteId,
            MoveNativeNoteToFolderRequest request, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteFolderAssignmentDto>.Ok(
                await store.MoveNoteToFolderAsync(UserId(user), noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteFolderAssignmentDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapGet("/tags", async (NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<NativeNoteTagDto>>.Ok(
                await store.ListTagsAsync(UserId(user), ct))))
            .Produces<ApiResponse<IReadOnlyList<NativeNoteTagDto>>>().Produces(401);

        group.MapGet("/{noteId:guid}/tags", async (Guid noteId,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteTagAssignmentDto>.Ok(
                await store.GetNoteTagsAsync(UserId(user), noteId, ct))))
            .Produces<ApiResponse<NativeNoteTagAssignmentDto>>().Produces(401)
            .Produces<ApiResponse<string>>(404);

        group.MapPut("/{noteId:guid}/tags", async (Guid noteId,
            SetNativeNoteTagsRequest request, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteTagAssignmentDto>.Ok(
                await store.SetNoteTagsAsync(UserId(user), noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteTagAssignmentDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapPatch("/tags/{tagId:guid}", async (Guid tagId,
            RenameNativeNoteTagRequest request, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteTagDto>.Ok(
                await store.RenameTagAsync(UserId(user), tagId, request, ct))))
            .Produces<ApiResponse<NativeNoteTagDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapGet("/tags/{tagId:guid}/rename-preview", async (Guid tagId,
            [FromQuery] string name, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteTagRenamePreviewDto>.Ok(
                await store.GetTagRenamePreviewAsync(UserId(user), tagId, name, ct))))
            .Produces<ApiResponse<NativeNoteTagRenamePreviewDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404);

        group.MapDelete("/tags/{tagId:guid}", async (Guid tagId,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteTagRecycleDto>.Ok(
                await store.DeleteTagAsync(UserId(user), tagId, ct))))
            .Produces<ApiResponse<NativeNoteTagRecycleDto>>().Produces(401)
            .Produces<ApiResponse<string>>(404);

        group.MapGet("/tags/{tagId:guid}/restore-preview", async (Guid tagId,
            [FromQuery] DateTimeOffset expectedDeletedAt, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteTagRestorePreviewDto>.Ok(
                await store.GetTagRestorePreviewAsync(UserId(user), tagId,
                    expectedDeletedAt, ct))))
            .Produces<ApiResponse<NativeNoteTagRestorePreviewDto>>().Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapGet("/tags/{tagId:guid}/directory", async (Guid tagId,
            NoteMaterialUploadStore store, NoteProcessingService processing,
            ICurrentUserService user, CancellationToken ct,
            [FromQuery] int offset = 0, [FromQuery] int limit = 50,
            [FromQuery] string? sort = null, [FromQuery] string? cursor = null) =>
            Results.Ok(ApiResponse<NativeNoteTagBrowsePageDto>.Ok(
                await store.ListTaggedNotesAsync(UserId(user), tagId, offset, limit,
                    NoteMaterialEndpoints.ParseSort(sort), cursor,
                    processing.GetNativeNoteListSummaryAsync, ct))))
            .Produces<ApiResponse<NativeNoteTagBrowsePageDto>>().Produces(400).Produces(401)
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
