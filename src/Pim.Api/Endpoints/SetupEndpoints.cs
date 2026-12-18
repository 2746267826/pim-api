using Microsoft.EntityFrameworkCore;
using Pim.Api.DTOs;
using Pim.Core.Common;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;

namespace Pim.Api.Endpoints;

/// <summary>
/// 公开初始化入口（Q01 / e377）。Web 首屏先读 <c>GET /api/setup/status</c>；
/// <c>needsSetup=true</c> 时只接受带一次性 bootstrap token 的初始化，库非空后两个入口关闭。
/// </summary>
public static class SetupEndpoints
{
    public const string InitializeRateLimitPolicy = "first-admin-setup";
    public const string GroupPrefix = "/api/setup";
    public const string InitializePath = GroupPrefix + "/initialize";

    public static void MapSetupEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(GroupPrefix).AllowAnonymous();

        group.MapGet("/status", async (
            PimDbContext db,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            // e377：禁止缓存过时状态 —— 初始化成功后同一 URL 的下一次读取必须立刻为 false。
            httpContext.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate, max-age=0";
            httpContext.Response.Headers.Pragma = "no-cache";
            httpContext.Response.Headers.Expires = "0";

            var needsSetup = !await db.Users.IgnoreQueryFilters().AnyAsync(ct);
            return Results.Ok(new SetupStatusResponse(needsSetup));
        })
        .Produces<SetupStatusResponse>(200)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/initialize", async (
            SetupInitializeRequest request,
            IFirstAdminSetupService setup,
            CancellationToken ct) =>
        {
            var outcome = await setup.InitializeAsync(request.Token, request.Username, request.Password, ct);
            return outcome switch
            {
                FirstAdminSetupOutcome.Created => Results.Json(
                    ApiResponse<string>.Ok("管理员已创建"),
                    statusCode: StatusCodes.Status201Created),

                // e377：初始化成功后相关端点返回 404/403；不返回任何用户信息。
                FirstAdminSetupOutcome.Closed => Results.NotFound(),

                _ => Results.BadRequest(ApiResponse<string>.Error(
                    FirstAdminSetupErrors.InvalidCode,
                    FirstAdminSetupErrors.InvalidMessage))
            };
        })
        .RequireRateLimiting(InitializeRateLimitPolicy)
        .Produces<ApiResponse<string>>(201)
        .Produces<ApiResponse<string>>(400)
        .Produces(404)
        .Produces<ApiResponse<string>>(429)
        .Produces<ApiResponse<string>>(500);
    }
}
