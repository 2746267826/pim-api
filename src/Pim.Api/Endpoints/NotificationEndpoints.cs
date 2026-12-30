using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Pim.Core.Common;
using Pim.Core.Notifications;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Notifications;

namespace Pim.Api.Endpoints;

public static class NotificationEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/notifications")
            .RequireAuthorization();

        group.MapGet("/capabilities", (
            [FromServices] NotificationSubscriptionService subscriptions) =>
            Results.Ok(ApiResponse<NotificationCapabilitiesDto>.Ok(
                subscriptions.GetCapabilities())))
        .Produces<ApiResponse<NotificationCapabilitiesDto>>(200)
        .Produces(401);

        group.MapGet("/preferences", async (
            [FromHeader(Name = "X-Pim-Device-Id")] string? deviceId,
            [FromServices] NotificationPreferenceService preferences,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationPreferenceDto>.Ok(
                await preferences.GetAsync(deviceId, ct))))
        .Produces<ApiResponse<NotificationPreferenceDto>>(200)
        .Produces(401);

        group.MapPut("/preferences", async (
            [FromHeader(Name = "X-Pim-Device-Id")] string? deviceId,
            [FromBody] UpdateNotificationPreferencesRequest request,
            [FromServices] NotificationPreferenceService preferences,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationPreferenceDto>.Ok(
                await preferences.UpdateAsync(request, deviceId, ct))))
        .Produces<ApiResponse<NotificationPreferenceDto>>(200)
        .Produces<ApiResponse<string>>(400)
        .Produces(401);

        group.MapGet("/subscriptions", async (
            [FromServices] NotificationSubscriptionService subscriptions,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<NotificationSubscriptionDto>>.Ok(
                await subscriptions.ListAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<NotificationSubscriptionDto>>>(200)
        .Produces(401);

        group.MapPost("/subscriptions", async (
            [FromBody] CreateNotificationSubscriptionRequest request,
            [FromServices] NotificationSubscriptionService subscriptions,
            CancellationToken ct) =>
        {
            var result = await subscriptions.UpsertAsync(request, ct);
            return Results.Ok(ApiResponse<NotificationSubscriptionDto>.Ok(result));
        })
        .Produces<ApiResponse<NotificationSubscriptionDto>>(200)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(409)
        .Produces(401);

        group.MapPost("/subscriptions/revoke-current", async (
            [FromBody] RevokeCurrentNotificationSubscriptionRequest request,
            [FromServices] NotificationSubscriptionService subscriptions,
            CancellationToken ct) =>
        {
            var result = await subscriptions.RevokeCurrentAsync(request, ct);
            return Results.Ok(ApiResponse<NotificationSubscriptionRevokeResponse>.Ok(result));
        })
        .Produces<ApiResponse<NotificationSubscriptionRevokeResponse>>(200)
        .Produces<ApiResponse<string>>(400)
        .Produces(401);

        group.MapDelete("/subscriptions/{id:guid}", async (
            Guid id,
            [FromServices] NotificationSubscriptionService subscriptions,
            CancellationToken ct) =>
        {
            var result = await subscriptions.RevokeAsync(id, ct);
            return result is null
                ? Results.NotFound(ApiResponse<string>.Error(40401, "订阅不存在"))
                : Results.Ok(ApiResponse<NotificationSubscriptionDto>.Ok(result));
        })
        .Produces<ApiResponse<NotificationSubscriptionDto>>(200)
        .Produces<ApiResponse<string>>(404)
        .Produces(401);

        group.MapGet("", async (
            [FromHeader(Name = "X-Pim-Device-Id")] string? deviceId,
            [FromQuery] int? limit,
            [FromQuery] long? before,
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationListResponse>.Ok(
                await query.ListAsync(limit ?? 50, before, ct, deviceId))))
        .Produces<ApiResponse<NotificationListResponse>>(200)
        .Produces(401);

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromHeader(Name = "X-Pim-Device-Id")] string? deviceId,
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
        {
            var result = await query.GetAsync(id, deviceId, ct);
            return result is null
                ? Results.NotFound(ApiResponse<string>.Error(40401, "通知不存在或已过期"))
                : Results.Ok(ApiResponse<NotificationDto>.Ok(result));
        })
        .Produces<ApiResponse<NotificationDto>>(200)
        .Produces<ApiResponse<string>>(404)
        .Produces(401);

        group.MapPost("/{id:guid}/read", async (
            Guid id,
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationReadResponse>.Ok(
                await query.MarkReadAsync(id, ct))))
        .Produces<ApiResponse<NotificationReadResponse>>(200)
        .Produces<ApiResponse<string>>(404)
        .Produces(401);

        group.MapPost("/{id:guid}/dismiss", async (
            Guid id,
            [FromHeader(Name = "X-Pim-Device-Id")] string? deviceId,
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationDismissResponse>.Ok(
                await query.DismissAsync(id, deviceId, ct))))
        .Produces<ApiResponse<NotificationDismissResponse>>(200)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces(401);

        group.MapPost("/{id:guid}/clicked", async (
            Guid id,
            [FromHeader(Name = "X-Pim-Device-Id")] string? deviceId,
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationClickedResponse>.Ok(
                await query.MarkClickedAsync(id, deviceId, ct))))
        .Produces<ApiResponse<NotificationClickedResponse>>(200)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces(401);

        group.MapPost("/{id:guid}/local-post-accepted", async (
            Guid id,
            [FromHeader(Name = "X-Pim-Device-Id")] string deviceId,
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationLocalPostAcceptedResponse>.Ok(
                await query.MarkLocalPostAcceptedAsync(id, deviceId, ct))))
        .WithDescription("Records a client-reported local notification handoff acceptance after the platform notification framework accepts the handoff. This timestamp does not confirm operating-system rendering or human visibility. The receipt is stored per device and does not change delivered_at, click, or dismiss state. For notes.summary_ready reported by a server-classified Web device, the server also marks the account notification as read and suppresses pending or retrying deliveries for other devices. Android device receipts only record local_post_accepted_at and never mark the account notification as read. Other categories only record the per-device receipt, and the Web consumer separately calls the account read endpoint after display to preserve its existing behavior.")
        .Produces<ApiResponse<NotificationLocalPostAcceptedResponse>>(200)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces(401);

        group.MapPost("/{id:guid}/resolve", async (
            Guid id,
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationResolveResponse>.Ok(
                await query.ResolveAsync(id, ct))))
        .Produces<ApiResponse<NotificationResolveResponse>>(200)
        .Produces<ApiResponse<string>>(404)
        .Produces(401);

        group.MapPost("/read-all", async (
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationReadAllResponse>.Ok(
                await query.MarkAllReadAsync(ct))))
        .Produces<ApiResponse<NotificationReadAllResponse>>(200)
        .Produces(401);

        group.MapGet("/deliveries", async (
            [FromQuery] int? limit,
            [FromQuery] string? status,
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationDeliveryListResponse>.Ok(
                await query.ListDeliveriesAsync(limit ?? 50, status, ct))))
        .Produces<ApiResponse<NotificationDeliveryListResponse>>(200)
        .Produces<ApiResponse<string>>(400)
        .Produces(401);

        group.MapPost("/deliveries/{id:guid}/retry", async (
            Guid id,
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationDeliveryDto>.Ok(
                await query.RetryDeliveryAsync(id, ct))))
        .Produces<ApiResponse<NotificationDeliveryDto>>(200)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(409)
        .Produces(401);

        group.MapPost("/events/{id:guid}/retry", async (
            Guid id,
            [FromServices] NotificationQueryService query,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NotificationDto>.Ok(
                await query.RetryEventAsync(id, ct))))
        .Produces<ApiResponse<NotificationDto>>(200)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(409)
        .Produces(401);

        group.MapPost("/test", async (
            [FromServices] NotificationEventWriter writer,
            [FromServices] ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId
                ?? throw new Pim.Core.Exceptions.DomainException(40101, "请先登录");
            var outcome = await writer.TryEnqueueAsync(
                userId,
                new NotificationEventDraft(
                    NotificationEventTypes.Test,
                    $"notification-test:{Guid.NewGuid():D}",
                    "测试通知",
                    "这是一条来自 PIM 的测试通知。",
                    "/settings/notifications"),
                ct);
            var enqueued = outcome == NotificationEnqueueOutcome.Enqueued;
            return Results.Ok(ApiResponse<NotificationTestResponse>.Ok(
                new NotificationTestResponse(
                    enqueued,
                    outcome switch
                    {
                        NotificationEnqueueOutcome.Enqueued =>
                            "测试通知已入队；站内通知与已订阅通道会按偏好送达。",
                        NotificationEnqueueOutcome.Duplicate =>
                            "测试通知重复，未再次创建。",
                        NotificationEnqueueOutcome.Disabled =>
                            "通知偏好已关闭全部通道，事件已作为抑制记录保存。",
                        _ => "测试通知入队失败，请稍后重试。"
                    })));
        })
        .Produces<ApiResponse<NotificationTestResponse>>(200)
        .Produces(401);

        group.MapGet("/stream", async (
            HttpContext http,
            [FromHeader(Name = "X-Pim-Device-Id")] string? deviceId,
            [FromQuery] long? after,
            [FromServices] NotificationQueryService query,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] IOptions<NotificationDispatcherOptions> options,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId;
            if (userId is null)
                return Results.Unauthorized();

            var cursor = after
                ?? ParseLastEventId(http.Request.Headers["Last-Event-ID"].FirstOrDefault())
                ?? await query.LatestCursorAsync(userId.Value, ct);

            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers.Connection = "keep-alive";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            await http.Response.WriteAsync("retry: 3000\n\n", ct);
            await http.Response.Body.FlushAsync(ct);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(
                Math.Max(5, options.Value.PollIntervalSeconds * 5));
            var nextHeartbeat = DateTimeOffset.UtcNow.AddSeconds(10);
            try
            {
                while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
                {
                    var items = await query.ReadStreamBatchAsync(
                        userId.Value, cursor, 50, ct, deviceId);
                    foreach (var item in items)
                    {
                        var payload = JsonSerializer.Serialize(item, Json);
                        await http.Response.WriteAsync(
                            $"id: {item.Cursor}\nevent: notification\ndata: {payload}\n\n",
                            ct);
                        cursor = item.Cursor;
                    }
                    if (items.Count > 0)
                    {
                        await http.Response.Body.FlushAsync(ct);
                        nextHeartbeat = DateTimeOffset.UtcNow.AddSeconds(10);
                    }
                    else if (DateTimeOffset.UtcNow >= nextHeartbeat)
                    {
                        await http.Response.WriteAsync(": keep-alive\n\n", ct);
                        var syncCursor = await query.LatestCursorAsync(userId.Value, ct);
                        await http.Response.WriteAsync(
                            $"event: notification-sync\ndata: {JsonSerializer.Serialize(new { cursor = syncCursor })}\n\n",
                            ct);
                        await http.Response.Body.FlushAsync(ct);
                        nextHeartbeat = DateTimeOffset.UtcNow.AddSeconds(10);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            return Results.Empty;
        })
        .Produces(200, contentType: "text/event-stream")
        .Produces(401);

        return endpoints;
    }

    private static long? ParseLastEventId(string? value) =>
        long.TryParse(value, out var parsed) && parsed > 0 ? parsed : null;

}
