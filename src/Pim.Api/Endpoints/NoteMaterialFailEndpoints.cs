using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Notes;

namespace Pim.Api.Endpoints;

public static class NoteMaterialFailEndpoints
{
    public static IEndpointRouteBuilder MapNoteMaterialFailEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/native-notes").RequireAuthorization().WithTags("Native notes");
        group.MapPost("/versions/{versionId:guid}/fail", async (Guid versionId,
            FailNoteMaterialUploadRequest request, NoteMaterialUploadStore store,
            ICurrentUserService user, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            var owner = user.UserId ?? throw new DomainException(40101, "请先登录");
            var failed = await store.FailAsync(owner, versionId, request.Reason, ct);
            var logger = loggerFactory.CreateLogger(nameof(NoteMaterialFailEndpoints));
            logger.LogWarning(
                "Native note material upload entered Failed. Version {VersionId} at {FailedAt}. Reason {FailureReason}",
                versionId, failed.FailedAt, failed.FailureReason);
            return Results.Ok(ApiResponse<NoteMaterialUploadDto>.Ok(
                failed));
        })
            .Produces<ApiResponse<NoteMaterialUploadDto>>().Produces(401).Produces<ApiResponse<string>>(400)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        return endpoints;
    }
}
