using Pim.Infrastructure.Operations;
using System.Globalization;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Common;
using Pim.Core.Caching;
using Pim.Core.Modules;
using Pim.Module.Mobile.Entities;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Mobile.DTOs;
using Pim.Module.Mobile.Diagnostics;
using Pim.Module.Mobile.Services;

namespace Pim.Module.Mobile;

public sealed class MobileModule : IModule
{
    public string Name => "mobile";
    public string Version => "1.0.0";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        PimDbContext.RegisterModuleAssembly(Assembly.GetExecutingAssembly());
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<MobileDeviceService>();
        services.AddScoped<MobileGapService>();
        services.AddScoped<MobileUsageIngestService>();
        services.AddScoped<MobileForensicIngestService>();
        services.AddScoped<MobileLivenessService>();
        // 体检的「设备存活」数据项（REQ-10）：由本模块实现，核心体检服务经 DI 可选消费。
        // 注册成同一个实例，保证 REST/MCP 摘要与体检数据项用的是同一份口径实现（AC-13.1）。
        services.AddScoped<Pim.Core.Liveness.IDeviceLivenessInspectionProvider>(
            sp => sp.GetRequiredService<MobileLivenessService>());
        services.AddScoped<MobileSessionInterpreter>();
        services.AddScoped<MobileLocationService>();
        services.AddScoped<MobileLocationCorrectionService>();
        services.AddScoped<IMobileLocationRecalculationService, MobileLocationRecalculationService>();
        services.AddScoped<MobileSavedPlaceService>();
        services.AddScoped<MobileLocationQueryService>();
        services.AddScoped<MobileLocationAggregationService>();
        services.AddScoped<MobileFrequentPlaceService>();
        services.AddScoped<MobileMovementStatsService>();
        services.AddScoped<MobileUsageQueryService>();
        services.AddScoped<MobileQualityService>();
        // 报告（工单 01）的「收集质量 · 手机」数据源：复用上面同一个质量服务的口径，
        // 报告侧经 Pim.Core.Quality 抽象可选消费，模块之间不直接引用。
        services.AddScoped<Pim.Core.Quality.ICollectionQualityProvider, MobileCollectionQualityProvider>();
        services.AddScoped<MobileAnalyticsQueryService>();
        services.AddScoped<MobileAppClassificationService>();
        services.AddScoped<MobileAppCatalogOverrideService>();
        services.AddScoped<MobileUsageGoalService>();
        services.AddScoped<MobileUsageAggregationService>();
        services.AddScoped<MobileTimelineBlockService>();
        services.AddScoped<MobileAnalyticsMaterializationService>();
        services.AddScoped<DeviceManagementService>();
        services.AddScoped<MobileSyncBacklogInspector>();
        services.AddScoped<IDataQualityInspector, MobileSyncBacklogInspector>();
        services.AddScoped<DiagnosticEventService>();

        // #568：入库执行入口（脱离请求连接）+ 耗时分解落表 + 孤儿批次回收。
        services.AddSingleton<MobileSyncIngestTimingWriter>();
        services.AddSingleton<MobileSyncIngestRunner>();
        services.AddHostedService<MobileSyncBatchReaper>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(MobileEndpointPaths.Root)
            .RequireAuthorization();

        group.MapGet("/devices", async (
            [FromServices] MobileDeviceService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileDeviceDto>>.Ok(await service.ListAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileDeviceDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/devices/manage", async ([FromServices] DeviceManagementService svc, [FromQuery] string? sortBy, CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<DeviceListDto>>.Ok(await svc.ListDevicesAsync(sortBy, ct))))
        .Produces<ApiResponse<IReadOnlyList<DeviceListDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);
        group.MapGet("/devices/{deviceId}/detail", async ([FromRoute] string deviceId, [FromServices] DeviceManagementService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<DeviceDetailDto>.Ok(await svc.GetDetailAsync(deviceId, ct))))
        .Produces<ApiResponse<DeviceDetailDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);
        group.MapPost("/devices/{deviceId}/rename", async ([FromRoute] string deviceId, [FromBody] DeviceRenameRequest req, [FromServices] DeviceManagementService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<DeviceDto>.Ok(await svc.RenameAsync(deviceId, req.DisplayName, ct))))
        .Produces<ApiResponse<DeviceDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);
        group.MapPost("/devices/merge/preview", async ([FromBody] DeviceMergeRequest req, [FromServices] DeviceManagementService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<DeviceMergePreviewDto>.Ok(await svc.PreviewMergeAsync(req.SourceDeviceIds, req.TargetDeviceId, ct))))
        .Produces<ApiResponse<DeviceMergePreviewDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);
        group.MapPost("/devices/merge", async ([FromBody] DeviceMergeRequest req, [FromServices] DeviceManagementService svc, CancellationToken ct) =>
        {
            await svc.MergeAsync(req.SourceDeviceIds, req.TargetDeviceId, ct);
            return Results.Ok(ApiResponse<string>.Ok("merged"));
        })
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(500);
        group.MapGet("/devices/{deviceId}/delete-preview", async ([FromRoute] string deviceId, [FromServices] DeviceManagementService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<DeviceDeletePreviewDto>.Ok(await svc.PreviewDeleteAsync(deviceId, ct))))
        .Produces<ApiResponse<DeviceDeletePreviewDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);
        group.MapDelete("/devices/{deviceId}", async ([FromRoute] string deviceId, [FromServices] DeviceManagementService svc, CancellationToken ct) =>
        {
            // 回传逐表的实际删除计数（工单 02 C3 / AC-3）：这些数字来自真正执行删除的
            // ExecuteDelete 受影响行数，调用方因此可以拿它与 delete-preview 逐字段比对。
            var result = await svc.DeleteAsync(deviceId, ct);
            return Results.Ok(ApiResponse<DeviceDeleteResultDto>.Ok(result));
        })
        .Produces<ApiResponse<DeviceDeleteResultDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);
        group.MapGet("/devices/{deviceId}/export", async ([FromRoute] string deviceId, [FromServices] DeviceManagementService svc, CancellationToken ct) =>
        {
            var exp = await svc.ExportAsync(deviceId, ct);
            return Results.File(System.Text.Encoding.UTF8.GetBytes(exp.Json), "application/json", exp.FileName);
        })
        .Produces<byte[]>(200, "application/json")
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/devices/register", async (
            [FromBody] MobileDeviceRegisterRequest request,
            [FromServices] MobileDeviceService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileDeviceDto>.Ok(await service.RegisterAsync(request, ct))))
        .Produces<ApiResponse<MobileDeviceDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/sync/gaps", async (
            [FromBody] MobileGapRequest request,
            [FromServices] MobileGapService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileGapResponse>.Ok(await service.GetGapsAsync(request, ct))))
        .Produces<ApiResponse<MobileGapResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/usage/events", async (
            HttpContext httpContext,
            [FromBody] MobileUsageEventsUploadRequest request,
            [FromServices] MobileSyncIngestRunner runner,
            [FromServices] ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            // #568：用户身份必须在**请求作用域**里解析——执行放在独立作用域，
            // 那里没有 HttpContext，ICurrentUserService 解析出来是空的。
            var userId = MobileUserContext.RequireUserId(currentUser);
            var result = await runner.RunAsync(userId, request, ct);
            // 客户端已经走了：批次照样落库，但不必再写响应——写一个已断开的响应只会
            // 让中间件记一条误导性的 499（看着像又失败了一次，其实这批已经成功，#568）。
            if (httpContext.RequestAborted.IsCancellationRequested)
                return Results.Empty;
            if (result.ProcessingState is null)
                return Results.Ok(ApiResponse<MobileUsageIngestResult>.Ok(result));

            httpContext.Response.Headers.RetryAfter =
                result.RetryAfterSeconds!.Value.ToString(CultureInfo.InvariantCulture);
            return Results.Json(
                ApiResponse<MobileUsageIngestResult>.Ok(result),
                statusCode: StatusCodes.Status202Accepted);
        })
        .Produces<ApiResponse<MobileUsageIngestResult>>(200)
        .Produces<ApiResponse<MobileUsageIngestResult>>(202)
        .WithMetadata(new MobileUsageProcessingResponseAttribute())
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // ===== 阶段一取证通道（REQ-5 / REQ-6 / REQ-9）：独立于 mobile_sync_batches 既有语义 =====
        group.MapPost("/forensics/events", async (
            [FromBody] MobileForensicsUploadRequest request,
            [FromServices] MobileForensicIngestService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileForensicsIngestResult>.Ok(await service.IngestAsync(request, ct))))
        .Produces<ApiResponse<MobileForensicsIngestResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // 存活页 / 摘要 / 体检共用同一份摘要实现，四条路径的数字必须一致（AC-11.2 / AC-13.1）。
        group.MapGet("/liveness/overview", async (
            [FromQuery] DateTimeOffset? rangeStartUtc,
            [FromQuery] DateTimeOffset? rangeEndUtc,
            [FromServices] MobileLivenessService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileLivenessOverviewResponse>.Ok(
                await service.GetOverviewAsync(rangeStartUtc, rangeEndUtc, ct))))
        .Produces<ApiResponse<MobileLivenessOverviewResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/devices/{deviceId}/liveness", async (
            [FromRoute] string deviceId,
            [FromQuery] DateTimeOffset? rangeStartUtc,
            [FromQuery] DateTimeOffset? rangeEndUtc,
            [FromServices] MobileLivenessService service,
            CancellationToken ct) =>
        {
            var block = await service.GetDeviceLivenessAsync(deviceId, rangeStartUtc, rangeEndUtc, ct);
            // AC-11.4：无数据设备返回明确空态（200 + hasData=false + "无数据/未上报"），不返回 0%。
            // 设备根本不存在时才 404，两者的区别对调用方可见。
            return block is null
                ? Results.NotFound(ApiResponse<string>.Error(404, "设备不存在。"))
                : Results.Ok(ApiResponse<MobileDeviceLivenessDto>.Ok(block));
        })
        .Produces<ApiResponse<MobileDeviceLivenessDto>>(200)
        .Produces<ApiResponse<string>>(404)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/devices/{deviceId}/liveness/events", async (
            [FromRoute] string deviceId,
            [FromQuery] DateTimeOffset? rangeStartUtc,
            [FromQuery] DateTimeOffset? rangeEndUtc,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            [FromServices] MobileLivenessService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileLivenessEventPageDto>.Ok(
                await service.GetEventsAsync(deviceId, rangeStartUtc, rangeEndUtc, page, pageSize, ct))))
        .Produces<ApiResponse<MobileLivenessEventPageDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/devices/{deviceId}/dropped-reasons", async (
            [FromRoute] string deviceId,
            [FromQuery] DateTimeOffset? rangeStartUtc,
            [FromQuery] DateTimeOffset? rangeEndUtc,
            [FromServices] MobileLivenessService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileDroppedReasonResponse>.Ok(
                await service.GetDroppedReasonsAsync(deviceId, rangeStartUtc, rangeEndUtc, ct))))
        .Produces<ApiResponse<MobileDroppedReasonResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/location/points", async (
            [FromBody] MobileLocationPointRequest request,
            [FromServices] MobileLocationService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileLocationPointDto>.Ok(await service.SubmitAsync(request, ct))))
        .Produces<ApiResponse<MobileLocationPointDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // 批量补传通道（#246）：客户端积压时一次请求上传多个点，逐条返回结果。
        group.MapPost("/location/points/batch", async (
            [FromBody] MobileLocationPointsUploadRequest request,
            [FromServices] MobileLocationService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileLocationPointsUploadResult>.Ok(await service.SubmitBatchAsync(request, ct))))
        .Produces<ApiResponse<MobileLocationPointsUploadResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // P05：历史位置手动纠正。GET 与既有上传 POST 共用 /location/points 路径，
        // 语义分别是大数据量原始点管理列表与采集端上报，互不影响。
        group.MapGet("/location/points", async (
            [AsParameters] MobileManagedLocationEndpointQuery query,
            [FromServices] MobileLocationCorrectionService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileManagedLocationPointPageDto>.Ok(
                await service.GetPointsAsync(query.ToRequest(), ct))))
        .Produces<ApiResponse<MobileManagedLocationPointPageDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPatch("/location/points/{pointId:guid}", async (
            [FromRoute] Guid pointId,
            [FromBody] MobileLocationPointCorrectionRequest request,
            [FromServices] MobileLocationCorrectionService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileLocationPointMutationResult>.Ok(
                await service.CorrectAsync(pointId, request, ct))))
        .Produces<ApiResponse<MobileLocationPointMutationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/location/points/{pointId:guid}/restore", async (
            [FromRoute] Guid pointId,
            [FromBody] MobileLocationPointRestoreRequest request,
            [FromServices] MobileLocationCorrectionService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileLocationPointMutationResult>.Ok(
                await service.RestoreAsync(pointId, request, ct))))
        .Produces<ApiResponse<MobileLocationPointMutationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/location/points/exclusions", async (
            [FromBody] MobileLocationPointExclusionRequest request,
            [FromServices] MobileLocationCorrectionService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileLocationBatchMutationResult>.Ok(
                await service.SetExclusionAsync(request, ct))))
        .Produces<ApiResponse<MobileLocationBatchMutationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/location/points/{pointId:guid}", async (
            [FromRoute] Guid pointId,
            [FromQuery] int? revision,
            [FromServices] MobileLocationCorrectionService service,
            CancellationToken ct) =>
        {
            if (revision is null)
                throw new Pim.Core.Exceptions.DomainException(6208, "永久删除必须携带当前修订号。");
            return Results.Ok(ApiResponse<MobileLocationPointDeleteResult>.Ok(
                await service.DeleteAsync(pointId, revision.Value, ct)));
        })
        .Produces<ApiResponse<MobileLocationPointDeleteResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/location/points/{pointId:guid}/revisions", async (
            [FromRoute] Guid pointId,
            [FromServices] MobileLocationCorrectionService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileLocationPointRevisionDto>>.Ok(
                await service.GetRevisionsAsync(pointId, ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileLocationPointRevisionDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/location/points/fill", async (
            [FromBody] MobileLocationFillRequest request,
            [FromServices] MobileLocationCorrectionService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileLocationPointMutationResult>.Ok(
                await service.FillAsync(request, ct))))
        .Produces<ApiResponse<MobileLocationPointMutationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/location/segments/merge", async (
            [FromBody] MobileLocationSegmentMergeRequest request,
            [FromServices] MobileLocationCorrectionService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileLocationSegmentMergeResult>.Ok(
                await service.MergeAdjacentSegmentsAsync(request, ct))))
        .Produces<ApiResponse<MobileLocationSegmentMergeResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/location/places", async (
            [FromServices] MobileSavedPlaceService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileSavedPlaceDto>>.Ok(await service.ListAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileSavedPlaceDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/location/places", async (
            [FromBody] MobileSavedPlaceCreateRequest request,
            [FromServices] MobileSavedPlaceService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileSavedPlaceDto>.Ok(await service.CreateAsync(request, ct))))
        .Produces<ApiResponse<MobileSavedPlaceDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPatch("/location/places/{placeId:guid}", async (
            [FromRoute] Guid placeId,
            [FromBody] MobileSavedPlaceUpdateRequest request,
            [FromServices] MobileSavedPlaceService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileSavedPlaceDto>.Ok(await service.UpdateAsync(placeId, request, ct))))
        .Produces<ApiResponse<MobileSavedPlaceDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/summary", async (
            [FromQuery] string? date,
            [FromQuery] string? deviceId,
            [FromQuery] DateTimeOffset? rangeStartUtc,
            [FromQuery] DateTimeOffset? rangeEndUtc,
            [FromServices] MobileUsageQueryService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileUsageSummaryResponse>.Ok(await service.GetSummaryAsync(
                BuildSummaryQuery(deviceId, date, rangeStartUtc, rangeEndUtc),
                ct))))
        .Produces<ApiResponse<MobileUsageSummaryResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/timeline", async (
            [FromQuery] string? date,
            [FromQuery] string? deviceId,
            [FromQuery] DateTimeOffset? rangeStartUtc,
            [FromQuery] DateTimeOffset? rangeEndUtc,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            [FromServices] MobileUsageQueryService service,
            CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(ApiResponse<MobileTimelineResponse>.Ok(await service.GetTimelineAsync(
                    BuildTimelineQuery(deviceId, date, rangeStartUtc, rangeEndUtc, page, pageSize),
                    ct)));
            }
            catch (ArgumentOutOfRangeException ex)
            {
                // 分页偏移超过可读上限：明确 400，而不是静默物化整段历史（#330 review）。
                return Results.BadRequest(ApiResponse<string>.Error(400, ex.Message));
            }
        })
        .Produces<ApiResponse<MobileTimelineResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/location/history", async (
            [FromQuery] string? deviceId,
            [FromQuery] DateTimeOffset? start,
            [FromQuery] DateTimeOffset? end,
            [FromQuery] double? maxAccuracyMeters,
            [FromQuery] DateTimeOffset? rangeStartUtc,
            [FromQuery] DateTimeOffset? rangeEndUtc,
            [FromServices] MobileLocationService service,
            CancellationToken ct) =>
        {
            var effectiveStart = start ?? rangeStartUtc;
            var effectiveEnd = end ?? rangeEndUtc;
            var effectiveMaxAccuracy = maxAccuracyMeters is > 0 ? maxAccuracyMeters.Value : 50;
            var points = await service.GetHistoryAsync(
                deviceId,
                effectiveStart,
                effectiveEnd,
                effectiveMaxAccuracy,
                ct);
            return Results.Ok(ApiResponse<MobileLocationHistoryResponse>.Ok(new MobileLocationHistoryResponse(
                effectiveStart,
                effectiveEnd,
                deviceId,
                effectiveMaxAccuracy,
                points)));
        })
        .Produces<ApiResponse<MobileLocationHistoryResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/location/analytics/overview", async (
            [AsParameters] MobileLocationEndpointQuery query,
            [FromServices] MobileLocationAggregationService service,
            [FromServices] IAggregateResultCache cache,
            HttpContext httpContext,
            [FromQuery] bool force = false,
            CancellationToken ct = default) =>
            Results.Ok(ApiResponse<MobileLocationAnalyticsOverviewResponse>.Ok(await cache.GetOrCreateAsync(
                AggregateResultCacheKeys.Build(httpContext.Request),
                force,
                () => service.GetOverviewAsync(query.ToRequest(), ct),
                ct))))
        .Produces<ApiResponse<MobileLocationAnalyticsOverviewResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/location/analytics/tracks", async (
            [AsParameters] MobileLocationEndpointQuery query,
            [FromServices] MobileLocationAggregationService service,
            [FromServices] IAggregateResultCache cache,
            HttpContext httpContext,
            [FromQuery] bool force = false,
            CancellationToken ct = default) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileLocationTrackDto>>.Ok(await cache.GetOrCreateAsync(
                AggregateResultCacheKeys.Build(httpContext.Request),
                force,
                () => service.GetTracksAsync(query.ToRequest(), ct),
                ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileLocationTrackDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/location/analytics/segments/{segmentId}", async (
            [FromRoute] string segmentId,
            [AsParameters] MobileLocationEndpointQuery query,
            [FromServices] MobileLocationAggregationService service,
            [FromServices] IAggregateResultCache cache,
            HttpContext httpContext,
            [FromQuery] bool force = false,
            CancellationToken ct = default) =>
        {
            var segment = await cache.GetOrCreateAsync(
                AggregateResultCacheKeys.Build(httpContext.Request),
                force,
                () => service.GetSegmentAsync(segmentId, query.ToRequest(), ct),
                ct);
            return segment is null
                ? Results.NotFound(ApiResponse<string>.Error(404, "Location segment not found."))
                : Results.Ok(ApiResponse<MobileLocationSegmentDto>.Ok(segment));
        })
        .Produces<ApiResponse<MobileLocationSegmentDto>>(200)
        .Produces<ApiResponse<string>>(404)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/location/analytics/frequent-places", async (
            [AsParameters] MobileLocationEndpointQuery query,
            [FromServices] MobileFrequentPlaceService service,
            [FromServices] IAggregateResultCache cache,
            HttpContext httpContext,
            [FromQuery] bool force = false,
            CancellationToken ct = default) =>
            Results.Ok(ApiResponse<MobileFrequentPlacesResponse>.Ok(await cache.GetOrCreateAsync(
                AggregateResultCacheKeys.Build(httpContext.Request),
                force,
                () => service.GetFrequentPlacesAsync(query.ToRequest(), ct),
                ct))))
        .Produces<ApiResponse<MobileFrequentPlacesResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/location/analytics/movement-stats", async (
            [AsParameters] MobileLocationEndpointQuery query,
            [FromServices] MobileMovementStatsService service,
            [FromServices] IAggregateResultCache cache,
            HttpContext httpContext,
            [FromQuery] bool force = false,
            CancellationToken ct = default) =>
            Results.Ok(ApiResponse<MobileMovementStatsResponse>.Ok(await cache.GetOrCreateAsync(
                AggregateResultCacheKeys.Build(httpContext.Request),
                force,
                () => service.GetMovementStatsAsync(query.ToRequest(), ct),
                ct))))
        .Produces<ApiResponse<MobileMovementStatsResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/location/analytics/segments/{segmentId}/points", async (
            [FromRoute] string segmentId,
            [AsParameters] MobileLocationEndpointQuery query,
            [FromServices] MobileLocationAggregationService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileLocationSegmentPointPageDto>.Ok(await service.GetSegmentPointsAsync(segmentId, query.ToRequest(), ct))))
        .Produces<ApiResponse<MobileLocationSegmentPointPageDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/apps/missing-metadata", async (
            [FromQuery] string? deviceId,
            [FromQuery] DateTimeOffset? rangeStartUtc,
            [FromQuery] DateTimeOffset? rangeEndUtc,
            [FromQuery] int? limit,
            [FromServices] MobileQualityService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<MobileMissingAppMetadataResponse>.Ok(
                await service.GetMissingAppMetadataAsync(
                    rangeStartUtc,
                    rangeEndUtc,
                    deviceId,
                    limit ?? 200,
                    ct))))
        .Produces<ApiResponse<MobileMissingAppMetadataResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/quality", async (
            [FromQuery] string? date,
            [FromQuery] string? deviceId,
            [FromQuery] DateTimeOffset? rangeStartUtc,
            [FromQuery] DateTimeOffset? rangeEndUtc,
            [FromServices] MobileQualityService service,
            CancellationToken ct) =>
        {
            var query = BuildSummaryQuery(deviceId, date, rangeStartUtc, rangeEndUtc);
            return Results.Ok(ApiResponse<MobileQualityResponse>.Ok(await service.GetQualityAsync(
                query.RangeStartUtc,
                query.RangeEndUtc,
                ct,
                query.DeviceId)));
        })
        .Produces<ApiResponse<MobileQualityResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/analytics/overview", async (
            [AsParameters] MobileAnalyticsEndpointQuery query,
            [FromServices] MobileUsageAggregationService service,
            [FromServices] IAggregateResultCache cache,
            HttpContext httpContext,
            [FromQuery] bool force = false,
            CancellationToken ct = default) =>
            Results.Ok(ApiResponse<MobileAnalyticsOverviewResponse>.Ok(await cache.GetOrCreateAsync(
                AggregateResultCacheKeys.Build(httpContext.Request),
                force,
                () => service.GetOverviewAsync(query.ToRequest(), ct),
                ct))))
        .Produces<ApiResponse<MobileAnalyticsOverviewResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/analytics/heatmap", async (
            [AsParameters] MobileAnalyticsEndpointQuery query,
            [FromServices] MobileUsageAggregationService service,
            [FromServices] IAggregateResultCache cache,
            HttpContext httpContext,
            [FromQuery] bool force = false,
            CancellationToken ct = default) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileHeatmapBucketDto>>.Ok(await cache.GetOrCreateAsync(
                AggregateResultCacheKeys.Build(httpContext.Request),
                force,
                () => service.GetHeatmapAsync(query.ToRequest(), ct),
                ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileHeatmapBucketDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/analytics/charts", async (
            [AsParameters] MobileAnalyticsEndpointQuery query,
            [FromServices] MobileUsageAggregationService service,
            [FromServices] IAggregateResultCache cache,
            HttpContext httpContext,
            [FromQuery] bool force = false,
            CancellationToken ct = default) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileAnalyticsChartDto>>.Ok(await cache.GetOrCreateAsync(
                AggregateResultCacheKeys.Build(httpContext.Request),
                force,
                () => service.GetChartsAsync(query.ToRequest(), ct),
                ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileAnalyticsChartDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/analytics/timeline-blocks", async (
            [AsParameters] MobileAnalyticsEndpointQuery query,
            [FromServices] MobileTimelineBlockService service,
            [FromServices] IAggregateResultCache cache,
            HttpContext httpContext,
            [FromQuery] bool force = false,
            CancellationToken ct = default) =>
            Results.Ok(ApiResponse<MobileTimelineBlockPageDto>.Ok(await cache.GetOrCreateAsync(
                AggregateResultCacheKeys.Build(httpContext.Request),
                force,
                () => service.GetBlocksAsync(query.ToRequest(), ct),
                ct))))
        .Produces<ApiResponse<MobileTimelineBlockPageDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/analytics/timeline-blocks/{blockId}/sessions", async (
            [FromRoute] string blockId,
            [AsParameters] MobileAnalyticsEndpointQuery query,
            [FromServices] MobileTimelineBlockService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileTimelineBlockSessionDto>>.Ok(await service.GetSessionsForBlockAsync(blockId, query.ToRequest(), ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileTimelineBlockSessionDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/analytics/sessions/{sessionId}/events", async (
            [FromRoute] string sessionId,
            [FromServices] MobileTimelineBlockService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileSessionEventDto>>.Ok(await service.GetSessionEventsAsync(sessionId, ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileSessionEventDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/analytics/goals", async (
            [FromServices] MobileUsageGoalService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileUsageGoalDto>>.Ok(await service.ListAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileUsageGoalDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/analytics/goals", async (
            [FromBody] MobileUsageGoalUpsertRequest request,
            [FromServices] MobileUsageGoalService service,
            [FromServices] IAggregateResultCache cache,
            CancellationToken ct) =>
        {
            var result = await service.SaveAsync(request, ct);
            cache.EvictByPrefix("/api/v1/mobile/");
            return Results.Ok(ApiResponse<MobileUsageGoalDto>.Ok(result));
        })
        .Produces<ApiResponse<MobileUsageGoalDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/analytics/goals/{goalId}", async (
            [FromRoute] string goalId,
            [FromServices] MobileUsageGoalService service,
            [FromServices] IAggregateResultCache cache,
            CancellationToken ct) =>
        {
            var ok = await service.DeleteAsync(goalId, ct);
            cache.EvictByPrefix("/api/v1/mobile/");
            return Results.Ok(ApiResponse<string>.Ok(ok ? goalId : string.Empty));
        })
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/apps/catalog-overrides", async (
            [FromServices] MobileAppCatalogOverrideService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileAppCatalogOverrideDto>>.Ok(await service.ListOverridesAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileAppCatalogOverrideDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPut("/apps/catalog-overrides", async (
            [FromBody] MobileAppCatalogOverrideUpsertRequest request,
            [FromServices] MobileAppCatalogOverrideService service,
            [FromServices] IAggregateResultCache cache,
            CancellationToken ct) =>
        {
            var result = await service.UpsertOverrideAsync(request, ct);
            cache.EvictByPrefix("/api/v1/mobile/");
            return Results.Ok(ApiResponse<MobileAppCatalogOverrideDto>.Ok(result));
        })
        .Produces<ApiResponse<MobileAppCatalogOverrideDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPut("/apps/catalog-overrides/{packageName}", async (
            [FromRoute] string packageName,
            [FromBody] MobileAppCatalogOverrideUpsertRequest request,
            [FromServices] MobileAppCatalogOverrideService service,
            [FromServices] IAggregateResultCache cache,
            CancellationToken ct) =>
        {
            var result = await service.UpsertOverrideAsync(request with { PackageName = packageName }, ct);
            cache.EvictByPrefix("/api/v1/mobile/");
            return Results.Ok(ApiResponse<MobileAppCatalogOverrideDto>.Ok(result));
        })
        .Produces<ApiResponse<MobileAppCatalogOverrideDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/apps/catalog-overrides/{packageName}", async (
            [FromRoute] string packageName,
            [FromServices] MobileAppCatalogOverrideService service,
            [FromServices] IAggregateResultCache cache,
            CancellationToken ct) =>
        {
            var ok = await service.DeleteOverrideAsync(packageName, ct);
            cache.EvictByPrefix("/api/v1/mobile/");
            return Results.Ok(ApiResponse<string>.Ok(ok ? packageName : string.Empty));
        })
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/apps/category-rules", async (
            [FromServices] MobileAppCatalogOverrideService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<MobileAppCategoryRuleDto>>.Ok(await service.ListCategoryRulesAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<MobileAppCategoryRuleDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/apps/category-rules", async (
            [FromBody] MobileAppCategoryRuleUpsertRequest request,
            [FromServices] MobileAppCatalogOverrideService service,
            [FromServices] IAggregateResultCache cache,
            CancellationToken ct) =>
        {
            var result = await service.CreateCategoryRuleAsync(request, ct);
            cache.EvictByPrefix("/api/v1/mobile/");
            return Results.Ok(ApiResponse<MobileAppCategoryRuleDto>.Ok(result));
        })
        .Produces<ApiResponse<MobileAppCategoryRuleDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPut("/apps/category-rules/{ruleId}", async (
            [FromRoute] string ruleId,
            [FromBody] MobileAppCategoryRuleUpsertRequest request,
            [FromServices] MobileAppCatalogOverrideService service,
            [FromServices] IAggregateResultCache cache,
            CancellationToken ct) =>
        {
            var result = await service.UpdateCategoryRuleAsync(ruleId, request, ct);
            cache.EvictByPrefix("/api/v1/mobile/");
            return Results.Ok(ApiResponse<MobileAppCategoryRuleDto>.Ok(result));
        })
        .Produces<ApiResponse<MobileAppCategoryRuleDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/apps/category-rules/{ruleId}", async (
            [FromRoute] string ruleId,
            [FromServices] MobileAppCatalogOverrideService service,
            [FromServices] IAggregateResultCache cache,
            CancellationToken ct) =>
        {
            var ok = await service.DeleteCategoryRuleAsync(ruleId, ct);
            cache.EvictByPrefix("/api/v1/mobile/");
            return Results.Ok(ApiResponse<string>.Ok(ok ? ruleId : string.Empty));
        })
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);
    }

    public async Task InitializeAsync(IServiceProvider serviceProvider)
    {
        using var scope = serviceProvider.CreateScope();
        try
        {
            var quality = scope.ServiceProvider.GetService<MobileQualityService>();
            if (quality != null)
            {
                // trigger cleanup on startup; use current user context if available – for tests this is no-op
                // best effort: iterate known users via devices
                var db = scope.ServiceProvider.GetService<Pim.Infrastructure.Data.PimDbContext>();
                if (db != null)
                {
                    var userIds = await db.Set<MobileDeviceEntity>().Select(d => d.UserId).Distinct().ToListAsync();
                    foreach (var uid in userIds)
                    {
                        // cleanup is per-user via CurrentUser; skip auto for now to avoid missing context
                    }
                }
            }
        }
        catch { }
    }

    private sealed record DeviceRenameRequest(string DisplayName);
    public sealed record DeviceMergeRequest(IReadOnlyList<string> SourceDeviceIds, string TargetDeviceId);

    /// <summary>
    /// 把按日接口的 <c>date</c> 解析为统一业务日窗口（EPIC #254 · D-1）：
    /// 业务日 D = <c>[D 04:00, D+1 04:00)</c>（Asia/Shanghai，左闭右开）。
    /// 调用方不再传时区，日界只有一条线（数据字段 / 接口窗口 / 页面展示共用）。
    /// </summary>
    public static MobileSummaryQuery BuildSummaryQuery(
        string? deviceId,
        string? date,
        DateTimeOffset? rangeStartUtc,
        DateTimeOffset? rangeEndUtc)
    {
        if (!BusinessDay.TryParseDate(date, out var day))
            return new MobileSummaryQuery(deviceId, rangeStartUtc, rangeEndUtc);

        var (start, end) = BusinessDay.GetRangeUtc(day);
        return new MobileSummaryQuery(deviceId, start, end);
    }

    /// <summary>
    /// timeline 的查询构造（#330）：业务日窗口口径与 <see cref="BuildSummaryQuery"/> 完全一致，
    /// 额外带上分页参数（仅 timeline 支持分页）。
    /// </summary>
    public static MobileTimelineQuery BuildTimelineQuery(
        string? deviceId,
        string? date,
        DateTimeOffset? rangeStartUtc,
        DateTimeOffset? rangeEndUtc,
        int? page,
        int? pageSize)
    {
        if (!BusinessDay.TryParseDate(date, out var day))
            return new MobileTimelineQuery(deviceId, rangeStartUtc, rangeEndUtc, page, pageSize);

        var (start, end) = BusinessDay.GetRangeUtc(day);
        return new MobileTimelineQuery(deviceId, start, end, page, pageSize);
    }
}

public static class MobileEndpointPaths
{
    public const string Root = "/api/v1/mobile";
    public const string Devices = $"{Root}/devices";
    public const string RegisterDevice = $"{Devices}/register";
    public const string SyncGaps = $"{Root}/sync/gaps";
    public const string UsageEvents = $"{Root}/usage/events";
    public const string LocationPoints = $"{Root}/location/points";
    public const string LocationPointsBatch = $"{Root}/location/points/batch";
    public const string Summary = $"{Root}/summary";
    public const string Timeline = $"{Root}/timeline";
    public const string LocationHistory = $"{Root}/location/history";
    public const string Quality = $"{Root}/quality";
    public const string ForensicEvents = $"{Root}/forensics/events";
    public const string LivenessOverview = $"{Root}/liveness/overview";
    public static string DeviceLiveness(string deviceId) => $"{Devices}/{deviceId}/liveness";
    public static string DeviceLivenessEvents(string deviceId) => $"{DeviceLiveness(deviceId)}/events";
    public static string DeviceDroppedReasons(string deviceId) => $"{Devices}/{deviceId}/dropped-reasons";
}

public sealed record MobileAnalyticsEndpointQuery(
    DateTimeOffset? RangeStartUtc,
    DateTimeOffset? RangeEndUtc,
    string? Timezone,
    string? DeviceId,
    string? Category,
    string? PackageName,
    string? Source,
    bool? IncludeSystemNoise,
    int? MinDurationSeconds,
    string? Granularity,
    string? Cursor,
    int? Page,
    int? PageSize)
{
    public MobileAnalyticsQueryRequest ToRequest()
        => new(
            RangeStartUtc,
            RangeEndUtc,
            Timezone,
            DeviceId,
            Category,
            PackageName,
            Source,
            IncludeSystemNoise,
            MinDurationSeconds,
            Granularity,
            Cursor,
            Page,
            PageSize);
}

public sealed record MobileLocationEndpointQuery(
    DateTimeOffset? RangeStartUtc,
    DateTimeOffset? RangeEndUtc,
    string? Timezone,
    string? DeviceId,
    double? MaxAccuracyMeters,
    bool? IncludeRejected,
    string? Cursor,
    int? PageSize)
{
    public MobileLocationQueryRequest ToRequest()
        => new(
            RangeStartUtc,
            RangeEndUtc,
            Timezone,
            DeviceId,
            MaxAccuracyMeters,
            IncludeRejected,
            Cursor,
            PageSize);
}

public sealed record MobileManagedLocationEndpointQuery(
    DateTimeOffset? RangeStartUtc,
    DateTimeOffset? RangeEndUtc,
    string? Timezone,
    string? DeviceId,
    string? SegmentId,
    bool IncludeExcluded,
    string? Cursor,
    int? PageSize)
{
    public MobileManagedLocationQueryRequest ToRequest()
        => new(
            RangeStartUtc,
            RangeEndUtc,
            Timezone,
            DeviceId,
            SegmentId,
            IncludeExcluded,
            Cursor,
            PageSize);
}
