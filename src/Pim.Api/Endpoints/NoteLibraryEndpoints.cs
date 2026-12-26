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
        group.MapPut("/{noteId:guid}/recording-lease", async (Guid noteId,
            SetNativeNoteRecordingLeaseRequest request, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteRecordingLeaseDto>.Ok(
                await store.SetRecordingLeaseAsync(UserId(user), noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteRecordingLeaseDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        return endpoints;
    }

    private static Guid UserId(ICurrentUserService user) =>
        user.UserId ?? throw new DomainException(40101, "请先登录");
}
