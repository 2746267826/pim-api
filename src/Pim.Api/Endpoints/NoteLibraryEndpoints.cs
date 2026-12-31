using Microsoft.AspNetCore.Mvc;
using Pim.Api.Infrastructure;
using Pim.Api.Search;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Notes;

namespace Pim.Api.Endpoints;

public static class NoteLibraryEndpoints
{
    public static IEndpointRouteBuilder MapNoteLibraryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/native-notes")
            .RequireAuthorization().WithTags("Native note library");

        group.MapGet("/{noteId:guid}/organization", async (Guid noteId,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteOrganizationDto>.Ok(
                await store.GetOrganizationAsync(UserId(user), noteId, ct))))
            .Produces<ApiResponse<NativeNoteOrganizationDto>>().Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapPut("/{noteId:guid}/markers", async (Guid noteId, SetNativeNoteMarkersRequest request,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteOrganizationDto>.Ok(
                await store.SetMarkersAsync(UserId(user), noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteOrganizationDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapPut("/{noteId:guid}/recording-lease", async (Guid noteId,
            SetNativeNoteRecordingLeaseRequest request, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteRecordingLeaseDto>.Ok(
                await store.SetRecordingLeaseAsync(UserId(user), noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteRecordingLeaseDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);

        group.MapGet("/favorites", async (NoteMaterialUploadStore store,
            NoteProcessingService processing, ICurrentUserService user, CancellationToken ct,
            [FromQuery] int offset = 0, [FromQuery] int limit = 50,
            [FromQuery] string? sort = null, [FromQuery] string? cursor = null) =>
            Results.Ok(ApiResponse<NativeNoteDirectoryPageDto>.Ok(
                await store.ListFavoritesAsync(UserId(user), offset, limit,
                    NoteMaterialEndpoints.ParseSort(sort), cursor,
                    processing.GetNativeNoteListSummaryAsync, ct))))
            .Produces<ApiResponse<NativeNoteDirectoryPageDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(409);

        group.MapPost("/bulk/scope", async (NativeNoteBulkScopeRequest request,
            NoteMaterialUploadStore store, SearchIndexCoordinator coordinator,
            ICurrentUserService user, HttpContext http, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var scope = request.Scope == "search"
                ? new NativeNoteBulkScopeDto([], await SearchEndpoints.SelectAllNotesAsync(
                    request.Q, request.Match, request.NoteFields, coordinator, owner,
                    http.TraceIdentifier,
                    http.Items[CorrelationIdMiddleware.HeaderName]?.ToString() ?? http.TraceIdentifier, ct))
                : await store.GetBulkScopeAsync(owner, request, ct);
            return Results.Ok(ApiResponse<NativeNoteBulkScopeDto>.Ok(scope));
        })
            .Produces<ApiResponse<NativeNoteBulkScopeDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(503);

        group.MapPost("/bulk/preview", async (NativeNoteBulkPreviewRequest request,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteBulkPreviewDto>.Ok(
                await store.PreviewBulkAsync(UserId(user), request, ct))))
            .Produces<ApiResponse<NativeNoteBulkPreviewDto>>().Produces(400).Produces(401);

        group.MapPost("/bulk/execute", async (NativeNoteBulkExecuteRequest request,
            NativeNoteRecycleService recycle, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteBulkReceiptDto>.Ok(
                await recycle.ExecuteBulkAsync(UserId(user), request, ct))))
            .Produces<ApiResponse<NativeNoteBulkReceiptDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(409);

        group.MapGet("/bulk/{operationId:guid}/{attemptId:guid}", async (Guid operationId, Guid attemptId,
            NativeNoteRecycleService recycle, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteBulkReceiptDto>.Ok(
                await recycle.GetBulkReceiptAsync(UserId(user), operationId, attemptId, false, ct))))
            .Produces<ApiResponse<NativeNoteBulkReceiptDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404);

        group.MapPost("/bulk/{operationId:guid}/{attemptId:guid}/close", async (Guid operationId, Guid attemptId,
            NativeNoteRecycleService recycle, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteBulkReceiptDto>.Ok(
                await recycle.GetBulkReceiptAsync(UserId(user), operationId, attemptId, true, ct))))
            .Produces<ApiResponse<NativeNoteBulkReceiptDto>>().Produces(400).Produces(401);

        return endpoints;
    }

    private static Guid UserId(ICurrentUserService user) =>
        user.UserId ?? throw new DomainException(40101, "请先登录");
}
