using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;

namespace Pim.Api.Endpoints;

public static class NoteMaterialFailEndpoints
{
    public static IEndpointRouteBuilder MapNoteMaterialFailEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/native-notes").RequireAuthorization().WithTags("Native notes");
        group.MapPost("/versions/{versionId:guid}/fail", (Guid versionId,
            FailNoteMaterialUploadRequest request, ICurrentUserService user) =>
        {
            _ = user.UserId ?? throw new DomainException(40101, "请先登录");
            _ = request;
            throw new DomainException(40401, "材料上传失败标记尚未实现");
        })
            .Produces<ApiResponse<NoteMaterialUploadDto>>().Produces(401).Produces<ApiResponse<string>>(400)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        return endpoints;
    }
}
