using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;

namespace Pim.Api.Endpoints;

public static class AiEndpoints
{
    public static void MapAiEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapAiModelEndpoints();
        var group = endpoints.MapGroup("/api/v1/ai")
            .RequireAuthorization(new AuthorizeAttribute { Roles = "admin" })
            .RequireCurrentActiveAdmin();
        var ownerGroup = endpoints.MapGroup("/api/v1/ai")
            .RequireAuthorization()
            .RequireCurrentActiveUser();

        group.MapGet("/requests", async (
            DateTimeOffset? from,
            DateTimeOffset? to,
            string? module,
            string? purpose,
            string? sourceObjectType,
            string? sourceObjectId,
            string? model,
            string? status,
            Guid? userId,
            Guid? connectionId,
            Guid? modelProfileId,
            int? page,
            int? pageSize,
            [FromServices] IAiUsageService usage,
            CancellationToken ct) =>
        {
            if (!TryParseStatus(status, out var parsedStatus))
            {
                return Results.BadRequest(ApiResponse<string>.Error(400, "AI 请求状态无效。"));
            }

            var filter = new AiRequestLogFilter(from, to, module, purpose, sourceObjectType, sourceObjectId, model, parsedStatus, userId,
                Page: page ?? 1, PageSize: pageSize ?? 50,
                ProviderConnectionId: connectionId, ModelProfileId: modelProfileId);
            return Results.Ok(ApiResponse<PagedResult<AiRequestLogListItemDto>>.Ok(await usage.ListRequestsAsync(filter, ct)));
        })
        .Produces<ApiResponse<PagedResult<AiRequestLogListItemDto>>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        ownerGroup.MapGet("/my/requests", async (
            DateTimeOffset? from, DateTimeOffset? to, string? module, string? purpose,
            string? sourceObjectType, string? sourceObjectId, string? model, string? status,
            int? page, int? pageSize, [FromServices] ICurrentUserService currentUser,
            [FromServices] IAiUsageService usage, CancellationToken ct) =>
        {
            if (currentUser.UserId is not Guid ownerId) return Results.Unauthorized();
            if (!TryParseStatus(status, out var parsedStatus))
                return Results.BadRequest(ApiResponse<string>.Error(400, "AI 请求状态无效。"));

            var filter = new AiRequestLogFilter(from, to, module, purpose, sourceObjectType,
                sourceObjectId, model, parsedStatus, ownerId, page ?? 1, pageSize ?? 50);
            return Results.Ok(ApiResponse<PagedResult<AiRequestLogListItemDto>>.Ok(
                await usage.ListRequestsAsync(filter, ct)));
        })
        .Produces<ApiResponse<PagedResult<AiRequestLogListItemDto>>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        ownerGroup.MapGet("/requests/{id:guid}", async (
            Guid id,
            [FromServices] IAiUsageService usage,
            [FromServices] ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            if (currentUser.UserId is not Guid requesterUserId)
            {
                return Results.Unauthorized();
            }

            var detail = await usage.GetRequestDetailAsync(id, requesterUserId, ct);
            if (detail is null)
                return Results.NotFound(ApiResponse<string>.Error(404, "AI 请求日志不存在。"));
            return detail.Complete is not null
                ? Results.Ok(ApiResponse<AiRequestLogDetailDto>.Ok(detail.Complete))
                : Results.Ok(ApiResponse<AiRequestLogDiagnosticDto>.Ok(detail.Diagnostic!));
        })
        .Produces<ApiResponse<AiRequestLogDetailDto>>(200)
        .Produces<ApiResponse<AiRequestLogDiagnosticDto>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(500);

        ownerGroup.MapGet("/my/requests/{id:guid}", async (
            Guid id,
            [FromServices] IAiUsageService usage,
            [FromServices] ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            if (currentUser.UserId is not Guid ownerId) return Results.Unauthorized();
            var detail = await usage.GetOwnedRequestDetailAsync(id, ownerId, ct);
            return detail is null
                ? Results.NotFound(ApiResponse<string>.Error(404, "AI 请求日志不存在。"))
                : Results.Ok(ApiResponse<AiRequestLogDetailDto>.Ok(detail));
        })
        .Produces<ApiResponse<AiRequestLogDetailDto>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/usage/summary", async (DateTimeOffset? from, DateTimeOffset? to, Guid? connectionId,
            Guid? modelProfileId, string? purpose, [FromServices] IAiUsageService usage, CancellationToken ct) =>
            Results.Ok(ApiResponse<AiUsageSummaryDto>.Ok(await usage.GetUsageSummaryAsync(
                from, to, ct, connectionId, modelProfileId, purpose))))
        .Produces<ApiResponse<AiUsageSummaryDto>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

    }

    public static bool TryParseStatus(string? value, out AiRequestStatus? status)
    {
        status = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        status = value.Trim().ToLowerInvariant() switch
        {
            "succeeded" => AiRequestStatus.Succeeded,
            "failed" => AiRequestStatus.Failed,
            "blocked" => AiRequestStatus.Blocked,
            "timedout" => AiRequestStatus.TimedOut,
            "timed_out" => AiRequestStatus.TimedOut,
            "failedvalidation" => AiRequestStatus.FailedValidation,
            "failed_validation" => AiRequestStatus.FailedValidation,
            "preparing" => AiRequestStatus.Preparing,
            "queued" => AiRequestStatus.Queued,
            "running" => AiRequestStatus.Running,
            "cancelling" => AiRequestStatus.Cancelling,
            "cancelled" => AiRequestStatus.Cancelled,
            "incomplete" => AiRequestStatus.Incomplete,
            _ => null
        };

        return status is not null;
    }
}
