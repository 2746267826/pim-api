using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Pim.Core.Audit;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Modules;
using Pim.Core.Planning;
using Pim.Core.Operations;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Secrets;
using Hangfire;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Search;
using Pim.Module.Calendar.Services;

namespace Pim.Module.Calendar;

public class CalendarModule : IModule
{
    public string Name => "calendar";
    public string Version => "1.0.0";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        PimDbContext.RegisterModuleAssembly(Assembly.GetExecutingAssembly());

        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped<CalendarService>();
        services.AddScoped<IcsService>();
        services.AddScoped<OutlookIcsService>();
        services.AddScoped<RecurrenceService>();
        services.AddScoped<SchedulingEngine>();
        services.AddScoped<OutlookSyncService>();
        services.AddScoped<OutlookTokenService>();
        services.AddScoped<IMicrosoftGraphClient, MicrosoftGraphDeviceCodeClient>();
        services.AddSingleton<OutlookTokenCacheLock>();
        services.AddScoped<OutlookTokenCacheStore>();
        services.AddScoped<IMsalPublicClientAdapter, MsalPublicClientAdapter>();
        services.AddScoped<IOutlookAccessTokenProvider, MsalOutlookAuthCoordinator>();
        services.AddSingleton<OutlookAuthorizationSessionRunner>();
        services.AddHttpClient("outlook");
        services.AddScoped<OutlookConflictService>();
        services.AddScoped<CalendarAuditWriter>();
        services.AddScoped<CalendarDeleteService>();
        services.AddScoped<CalendarRecycleBinService>();
        services.AddScoped<PlanningModelService>();
        services.AddScoped<DataCenterQueryService>();
        services.AddScoped<DataCenterGovernanceService>();
        services.AddScoped<ReminderService>();
        services.AddScoped<RestoredReminderDeliveryJob>();
        services.AddScoped<ReportService>();

        services.AddScoped<ISearchProvider, TaskSearchProvider>();
        services.AddScoped<ISearchProvider, EventSearchProvider>();
        services.AddScoped<ISearchIndexProvider, TaskSearchProvider>();
        services.AddScoped<ISearchIndexProvider, EventSearchProvider>();

        // New lightweight chain (Task 7)
        services.AddScoped<GraphCalendarClient>();
        services.AddScoped<EventAttachmentService>();
        services.AddScoped<OutlookCalendarSyncService>();
        services.AddScoped<OutlookEventWriteService>();
        services.AddScoped<OutlookCalendarWritebackGateway>();
        services.AddScoped<OutlookCalendarSyncJob>();
        services.AddHostedService<OutlookWritebackAuditRecoveryWorker>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(CalendarEndpointPaths.Root)
            .RequireAuthorization();

        // Workbench queries
        group.MapGet("/layers", async (
            [FromQuery] DateTimeOffset start,
            [FromQuery] DateTimeOffset end,
            [FromQuery] string? layers,
            [FromQuery] bool? outlookOnly,
            [FromQuery] string? timezone,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
        {
            // timezone param is accepted for compatibility (issue #171 passes ?timezone=Asia/Shanghai) but ignored:
            // start/end carry their own offset — which is NOT necessarily UTC (#352: +08:00 used to 500).
            // Any non-zero offset is normalized to UTC at the database boundary by
            // UtcDateTimeOffsetParameterInterceptor, so the instant is preserved either way.
            _ = timezone;
            var requestedLayers = string.IsNullOrWhiteSpace(layers)
                ? null
                : layers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var result = await svc.GetCalendarLayersAsync(
                new CalendarLayerQuery(start, end, requestedLayers, outlookOnly ?? false),
                ct);
            return Results.Ok(ApiResponse<CalendarLayerResponse>.Ok(result));
        })
        .Produces<ApiResponse<CalendarLayerResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/data-center/query", async (
            [FromBody] DataCenterQueryRequest req,
            [FromServices] DataCenterQueryService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<DataCenterQueryResponse>.Ok(await svc.QueryAsync(req, ct))))
        .Produces<ApiResponse<DataCenterQueryResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        var governanceGroup = group.MapGroup("/data-center")
            .RequireAuthorization(new AuthorizeAttribute { Roles = AdminBootstrap.AdminRole })
            .RequireCurrentActiveAdmin();

        governanceGroup.MapPost("/batch/preview", async (
            [FromBody] DataCenterBatchOperationRequest req,
            [FromServices] DataCenterGovernanceService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<DataCenterBatchPreviewResponse>.Ok(
                await svc.PreviewBatchOperationAsync(req, ct))))
        .Produces<ApiResponse<DataCenterBatchPreviewResponse>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        governanceGroup.MapPost("/batch/request-confirmation", async (
            [FromBody] DataCenterBatchOperationRequest req,
            [FromServices] DataCenterGovernanceService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<OperationConfirmationDto>.Ok(
                await svc.RequestBatchConfirmationAsync(req, ct))))
        .Produces<ApiResponse<OperationConfirmationDto>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        governanceGroup.MapPost("/batch/execute", async (
            [FromBody] DataCenterExecuteBatchRequest req,
            [FromServices] DataCenterGovernanceService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<DataCenterBatchExecutionResponse>.Ok(
                await svc.ExecuteConfirmedBatchAsync(req.ConfirmationId, ct))))
        .Produces<ApiResponse<DataCenterBatchExecutionResponse>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        governanceGroup.MapGet("/audit/export", async (
            [FromQuery] DateTimeOffset? start,
            [FromQuery] DateTimeOffset? end,
            [FromServices] DataCenterGovernanceService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<AuditExportResponse>.Ok(
                await svc.ExportAuditAsync(
                    start ?? DateTimeOffset.MinValue,
                    end ?? DateTimeOffset.MaxValue,
                    ct))))
        .Produces<ApiResponse<Pim.Core.Audit.AuditExportResponse>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        governanceGroup.MapPost("/restore/preview", async (
            [FromBody] DataCenterRestoreRequest req,
            [FromServices] DataCenterGovernanceService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<RestorePreviewResponse>.Ok(
                await svc.PreviewRestoreAsync(req, ct))))
        .Produces<ApiResponse<Pim.Core.Audit.RestorePreviewResponse>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        governanceGroup.MapPost("/restore/request-confirmation", async (
            [FromBody] DataCenterRestoreRequest req,
            [FromServices] DataCenterGovernanceService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<OperationConfirmationDto>.Ok(
                await svc.RequestRestoreConfirmationAsync(req, ct))))
        .Produces<ApiResponse<OperationConfirmationDto>>(200)
        .Produces(401)
        .Produces(403)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/projects", async (
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<DomainProjectDto>>.Ok(await svc.ListProjectsAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<DomainProjectDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/projects", async (
            [FromBody] CreateDomainProjectRequest req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Created("/api/v1/calendar/projects",
                ApiResponse<DomainProjectDto>.Ok(await svc.CreateProjectAsync(req, ct))))
        .Produces<ApiResponse<DomainProjectDto>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/task-books", async (
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<TaskBookDto>>.Ok(await svc.ListTaskBooksAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<TaskBookDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/task-books", async (
            [FromBody] CreateTaskBookRequest req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Created("/api/v1/calendar/task-books",
                ApiResponse<TaskBookDto>.Ok(await svc.CreateTaskBookAsync(req, ct))))
        .Produces<ApiResponse<TaskBookDto>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // api#443：读取清单（此前只有增/改/删）。客户端与 MCP 的 get_task_checklist 都依赖它。
        // 错误约定与其它任务子资源一致：任务不存在或不属于当前用户 → 400 + body code=02004
        // （不区分两种情况，避免泄露存在性）；没有 404，客户端应按 body 里的 code 分支。
        group.MapGet("/tasks/{id:guid}/checklist", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<TaskChecklistItemDto>>.Ok(
                await svc.ListChecklistItemsAsync(id, ct))))
        .Produces<ApiResponse<IReadOnlyList<TaskChecklistItemDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/tasks/{id:guid}/checklist", async (
            Guid id,
            [FromBody] AddTaskChecklistItemRequest req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Created($"/api/v1/calendar/tasks/{id}/checklist",
                ApiResponse<TaskChecklistItemDto>.Ok(await svc.AddChecklistItemAsync(id, req, ct))))
        .Produces<ApiResponse<TaskChecklistItemDto>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPut("/tasks/{id:guid}/checklist/{itemId:guid}", async (
            Guid id,
            Guid itemId,
            [FromBody] UpdateTaskChecklistItemRequest req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<TaskChecklistItemDto>.Ok(
                await svc.UpdateChecklistItemAsync(id, itemId, req, ct))))
        .Produces<ApiResponse<TaskChecklistItemDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/tasks/{id:guid}/checklist/{itemId:guid}", async (
            Guid id,
            Guid itemId,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<string>.Ok(
                await svc.DeleteChecklistItemAsync(id, itemId, ct))))
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/habits", async (
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<HabitRoutineDto>>.Ok(await svc.ListHabitsAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<HabitRoutineDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/habits/{id:guid}", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<HabitRoutineDto>.Ok(await svc.GetHabitAsync(id, ct))))
        .Produces<ApiResponse<HabitRoutineDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/habits", async (
            [FromBody] CreateHabitRequest req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Created("/api/v1/calendar/habits",
                ApiResponse<HabitRoutineDto>.Ok(await svc.CreateHabitAsync(req, ct))))
        .Produces<ApiResponse<HabitRoutineDto>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // #351：习惯创建后必须可编辑 / 归档 / 删除，否则只能直接改库。
        // PUT 为部分更新语义（只覆盖显式传入的字段）。
        group.MapPut("/habits/{id:guid}", async (
            Guid id,
            [FromBody] UpdateHabitRequest req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<HabitRoutineDto>.Ok(await svc.UpdateHabitAsync(id, req, ct))))
        .Produces<ApiResponse<HabitRoutineDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/habits/{id:guid}", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
        {
            await svc.DeleteHabitAsync(id, ct);
            return Results.Ok(ApiResponse<DeletedHabitResponse>.Ok(new DeletedHabitResponse(id)));
        })
        .Produces<ApiResponse<DeletedHabitResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/habits/{id:guid}/archive", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<HabitRoutineDto>.Ok(await svc.ArchiveHabitAsync(id, ct))))
        .Produces<ApiResponse<HabitRoutineDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/habits/{id:guid}/occurrences", async (
            Guid id,
            [FromQuery] DateTimeOffset start,
            [FromQuery] DateTimeOffset end,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<HabitOccurrenceDto>>.Ok(
                await svc.ListHabitOccurrencesAsync(id, start, end, ct))))
        .Produces<ApiResponse<IReadOnlyList<HabitOccurrenceDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/habits/{id:guid}/occurrences", async (
            Guid id,
            [FromBody] CreateHabitOccurrenceRequest req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Created($"/api/v1/calendar/habits/{id}/occurrences",
                ApiResponse<HabitOccurrenceDto>.Ok(await svc.CreateHabitOccurrenceAsync(id, req, ct))))
        .Produces<ApiResponse<HabitOccurrenceDto>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/availability", async (
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<AvailabilityWindowDto>>.Ok(await svc.ListAvailabilityAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<AvailabilityWindowDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/availability", async (
            [FromBody] CreateAvailabilityWindowRequest req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Created("/api/v1/calendar/availability",
                ApiResponse<AvailabilityWindowDto>.Ok(await svc.CreateAvailabilityWindowAsync(req, ct))))
        .Produces<ApiResponse<AvailabilityWindowDto>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/ai-placeholders", async (
            [FromBody] CreateAiPlanningPlaceholderRequest req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Created("/api/v1/calendar/ai-placeholders",
                ApiResponse<AiPlanningPlaceholderDto>.Ok(await svc.CreateAiPlaceholderAsync(req, ct))))
        .Produces<ApiResponse<AiPlanningPlaceholderDto>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/ai-placeholders", async (
            [FromQuery] string? status,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<AiPlanPlaceholderViewDto>>.Ok(await svc.ListAiPlaceholdersAsync(status, ct))))
        .Produces<ApiResponse<IReadOnlyList<AiPlanPlaceholderViewDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/ai-placeholders/generate", async (
            [FromBody] GenerateAiPlanRequest? req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<GenerateAiPlanResponse>.Ok(await svc.GenerateAiPlanAsync(req ?? new GenerateAiPlanRequest(), ct))))
        .Produces<ApiResponse<GenerateAiPlanResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/ai-placeholders/{id:guid}/confirm", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<OperationConfirmationDto>.Ok(await svc.ConfirmAiPlaceholderAsync(id, ct))))
        .Produces<ApiResponse<OperationConfirmationDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/ai-placeholders/{id:guid}/dismiss", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<AiPlanPlaceholderViewDto>.Ok(await svc.DismissAiPlaceholderAsync(id, ct))))
        .Produces<ApiResponse<AiPlanPlaceholderViewDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/reminders", async (
            [FromServices] ReminderService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<ReminderResponse>>.Ok(await svc.ListAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<ReminderResponse>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/reminders", async (
            [FromBody] CreateReminderRequest req,
            [FromServices] ReminderService svc,
            CancellationToken ct) =>
            Results.Created("/api/v1/calendar/reminders",
                ApiResponse<ReminderResponse>.Ok(await svc.CreateAsync(req, ct))))
        .Produces<ApiResponse<ReminderResponse>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/reminders/{id:guid}/snooze", async (
            Guid id,
            [FromQuery] DateTimeOffset? scheduledAt,
            [FromServices] ReminderService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<ReminderResponse>.Ok(await svc.SnoozeAsync(
                id,
                scheduledAt,
                ct))))
        .Produces<ApiResponse<ReminderResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/reminders/{id:guid}/dismiss", async (
            Guid id,
            [FromServices] ReminderService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<ReminderResponse>.Ok(await svc.DismissAsync(id, ct))))
        .Produces<ApiResponse<ReminderResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/reminders/{id:guid}/restore", async (
            Guid id,
            [FromServices] ReminderService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<ReminderResponse>.Ok(await svc.RestoreAsync(id, ct))))
        .WithSummary("Restore a dismissed reminder in place")
        .WithDescription("Keeps the ID and scheduled time. Only Dismissed transitions to Open. "
            + "An expired time is marked isMissed and is excluded from due delivery until rescheduled into the future.")
        .Produces<ApiResponse<ReminderResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/reminders/{id:guid}/actions/{action}", async (
            Guid id,
            string action,
            [FromServices] ReminderService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<ReminderActionResponse>.Ok(await svc.HandleActionAsync(id, action, ct))))
        .Produces<ApiResponse<ReminderActionResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/reminders/delivery-log", async (
            [FromServices] ReminderService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<ReminderDeliveryDto>>.Ok(await svc.GetDeliveryLogAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<ReminderDeliveryDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/reports", async (
            [FromServices] ReportService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<ReportArtifactDto>>.Ok(await svc.ListAsync(ct))))
        .Produces<ApiResponse<IReadOnlyList<ReportArtifactDto>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/reports/generate", async (
            [FromBody] GenerateReportRequest req,
            [FromServices] ReportService svc,
            CancellationToken ct) =>
        {
            var report = await svc.GenerateAsync(req, ct);
            return Results.Created($"/api/v1/calendar/reports/{report.Id}",
                ApiResponse<ReportArtifactDto>.Ok(report));
        })
        .Produces<ApiResponse<ReportArtifactDto>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/reports/{id:guid}", async (
            Guid id,
            [FromServices] ReportService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<ReportArtifactDto>.Ok(await svc.GetAsync(id, ct))))
        .Produces<ApiResponse<ReportArtifactDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/reports/{id:guid}/archive", async (
            Guid id,
            [FromServices] ReportService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<ReportArtifactDto>.Ok(await svc.ArchiveAsync(id, ct))))
        .Produces<ApiResponse<ReportArtifactDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/reports/suggestions/{id:guid}/request-action", async (
            Guid id,
            [FromServices] ReportService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<OperationConfirmationDto>.Ok(
                await svc.RequestSuggestionActionAsync(id, ct))))
        .Produces<ApiResponse<OperationConfirmationDto>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // Calendars
        group.MapGet("/calendars", async (
            [FromQuery] string? kind,
            [FromServices] CalendarService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<List<CalendarResponse>>.Ok(await svc.GetCalendarsAsync(kind, ct))))
        .Produces<ApiResponse<List<CalendarResponse>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/calendars", async (
            [FromBody] CreateCalendarRequest req,
            [FromServices] CalendarService svc, CancellationToken ct) =>
            Results.Created($"/api/v1/calendar/calendars/{{id}}",
                ApiResponse<CalendarResponse>.Ok(await svc.CreateCalendarAsync(req, ct))))
        .Produces<ApiResponse<CalendarResponse>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPut("/calendars/{id:guid}", async (
            Guid id, [FromBody] CreateCalendarRequest req,
            [FromServices] CalendarService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarResponse>.Ok(await svc.UpdateCalendarAsync(id, req, ct))))
        .Produces<ApiResponse<CalendarResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // 工单 04 E1.3：把一个日历本下的日程统一设为静音开/关 —— 写该本默认（后续同步日程自动套用）
        // 并把既有（未删除）日程统一写成显式值。只动 PIM 原生列，不写回 Outlook。
        group.MapPut("/calendars/{id:guid}/mute-policy", async (
            Guid id, [FromBody] SetCalendarMutePolicyRequest req,
            [FromServices] CalendarService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarMutePolicyResponse>.Ok(
                await svc.SetCalendarMutePolicyAsync(id, req.IsMuted, ct))))
        .Produces<ApiResponse<CalendarMutePolicyResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/calendars/{id:guid}/delete-preview", async (
            Guid id, [FromServices] CalendarDeleteService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarDeletePreviewResponse>.Ok(await svc.PreviewCalendarDeleteAsync(id, ct))))
        .Produces<ApiResponse<CalendarDeletePreviewResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/calendars/{id:guid}", async (
            Guid id, [FromServices] CalendarDeleteService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarOperationResult>.Ok(await svc.DeleteCalendarAsync(id, ct))))
        .Produces<ApiResponse<CalendarOperationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/calendars/{id:guid}/restore", async (
            Guid id, [FromServices] CalendarRecycleBinService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarOperationResult>.Ok(await svc.RestoreAsync("calendar", id, new CalendarRestoreRequest(), ct))))
        .Produces<ApiResponse<CalendarOperationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // Events — R02：start/end 必填、最长 366 天，且始终返回统一分页结构。
        group.MapGet("/events", async (
            [FromQuery] string? start,
            [FromQuery] string? end,
            [FromQuery] string? search,
            [FromQuery] Guid? calendarId,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            [FromServices] CalendarService svc,
            CancellationToken ct) =>
        {
            var (rangeStart, rangeEnd) = EventQueryContract.ParseQueryRange(start, end);
            var (requestedPage, requestedPageSize) =
                EventQueryContract.ValidatePagination(page, pageSize);
            var result = await svc.GetEventsPagedAsync(
                search, calendarId, rangeStart, rangeEnd, requestedPage, requestedPageSize, ct);
            return Results.Ok(ApiResponse<PagedResult<EventResponse>>.Ok(result));
        })
        .Produces<ApiResponse<PagedResult<EventResponse>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/events/{id:guid}", async (
            Guid id,
            [FromQuery] string? occurrence,
            [FromServices] CalendarService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<EventResponse>.Ok(await svc.GetEventAsync(id, occurrence, ct))))
        .Produces<ApiResponse<EventResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/events", async (
            [FromBody] CreateEventRequest req,
            [FromQuery] Guid? clientOperationId,
            [FromServices] CalendarService svc,
            [FromServices] OutlookCalendarWritebackGateway outlookWriteback,
            [FromServices] ICurrentUserService currentUser,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var operationId = clientOperationId is { } requested && requested != Guid.Empty
                ? requested
                : Guid.NewGuid();
            try
            {
                var outlookResult = await outlookWriteback.CreateAsync(
                    currentUser.UserId!.Value, req, operationId, ct);
                if (outlookResult is not null)
                    return MapOutlookWriteResult(
                        outlookResult, created: true, httpContext: httpContext);

                var result = await svc.CreateEventAsync(req, ct);
                return Results.Created($"/api/v1/calendar/events/{result.Id}",
                    ApiResponse<EventResponse>.Ok(result));
            }
            catch (DomainException ex)
            {
                return MapOutlookValidationError(ex, operationId);
            }
        })
        .Produces<ApiResponse<EventResponse>>(201)
        .Produces<ApiResponse<EventResponse>>(200)
        .Produces<ApiResponse<OutlookWriteResult>>(403)
        .Produces<ApiResponse<OutlookWriteResult>>(404)
        .Produces<ApiResponse<OutlookWriteResult>>(409)
        .Produces<ApiResponse<OutlookWriteResult>>(502)
        .Produces(401)
        .Produces<ApiResponse<OutlookWriteResult>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPatch("/events/{id:guid}", async (
            Guid id, [FromBody] JsonElement body,
            [FromQuery] string? scope,
            [FromQuery] string? recurrenceId,
            [FromQuery] Guid? originalEventId,
            [FromQuery] Guid? clientOperationId,
            [FromQuery] string? expectedEtag,
            [FromQuery] DateTimeOffset? expectedUpdatedAt,
            [FromServices] CalendarService svc,
            [FromServices] OutlookCalendarWritebackGateway outlookWriteback,
            [FromServices] ICurrentUserService currentUser,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var claims = httpContext.User;
            var mcpTool = claims.FindFirst("mcp_tool")?.Value;
            var mcpClientIdValue = claims.FindFirst("mcp_client_id")?.Value;
            if (!string.Equals(mcpTool, "update_event", StringComparison.Ordinal)
                || !Guid.TryParse(mcpClientIdValue, out var mcpClientId)
                || mcpClientId == Guid.Empty)
            {
                return Results.Json(
                    ApiResponse<string>.Error(40302, "PATCH requires a valid MCP update_event scoped token."),
                    statusCode: StatusCodes.Status403Forbidden);
            }
            if (clientOperationId is not { } operationId || operationId == Guid.Empty)
                return Results.BadRequest(ApiResponse<string>.Error(02009, "clientOperationId is required."));

            string? normalizedRecurrenceId = null;
            var effectiveScope = scope;
            try
            {
                var patch = PatchEventRequest.Parse(body);
                normalizedRecurrenceId = EventFieldValidator.NormalizeRecurrenceId(recurrenceId);
                var bodyRecurrenceId = EventFieldValidator.NormalizeRecurrenceId(patch.GetRecurrenceId());
                if (normalizedRecurrenceId is not null && bodyRecurrenceId is not null
                    && !string.Equals(normalizedRecurrenceId, bodyRecurrenceId, StringComparison.Ordinal))
                    throw new DomainException(02009, "RecurrenceId 与查询参数不一致。");
                normalizedRecurrenceId ??= bodyRecurrenceId;
                if (string.Equals(scope, "instance", StringComparison.OrdinalIgnoreCase)
                    || (string.IsNullOrWhiteSpace(scope)
                        && normalizedRecurrenceId is not null
                        && originalEventId is not null))
                    effectiveScope = "this";
                var requestHash = OutlookCalendarWritebackGateway.ComputePatchRequestHash(
                    currentUser.UserId!.Value,
                    id,
                    scope,
                    originalEventId,
                    normalizedRecurrenceId,
                    expectedEtag,
                    expectedUpdatedAt,
                    patch);

                var outlookResult = await outlookWriteback.PatchAsync(
                    currentUser.UserId!.Value, id, patch, scope, normalizedRecurrenceId,
                    originalEventId, operationId, mcpClientId, expectedEtag, expectedUpdatedAt, ct);
                if (outlookResult is not null)
                    return MapOutlookWriteResult(
                        outlookResult, created: false, httpContext: httpContext);

                var localResult = await svc.PatchEventWithOperationAsync(
                    id,
                    patch,
                    effectiveScope,
                    normalizedRecurrenceId,
                    originalEventId,
                    expectedUpdatedAt,
                    operationId,
                    requestHash,
                    ct);
                return MapOutlookWriteResult(
                    localResult, created: false, httpContext: httpContext);
            }
            catch (DbUpdateConcurrencyException)
            {
                var latestEventId = originalEventId is { } originalId
                    && originalId != Guid.Empty && originalId != id
                        ? originalId
                        : id;
                EventResponse? latestEvent = null;
                try
                {
                    latestEvent = await svc.GetEventAsync(
                        latestEventId,
                        string.Equals(effectiveScope, "this", StringComparison.OrdinalIgnoreCase)
                            ? normalizedRecurrenceId
                            : null,
                        ct);
                }
                catch (DomainException)
                {
                    // The addressed row may have been removed while the caller was editing.
                }
                return MapOutlookWriteResult(
                    new OutlookWriteResult(
                        "conflict",
                        LatestEvent: latestEvent,
                        LatestEtag: latestEvent?.OutlookEtag,
                        ErrorCode: "CONFLICT",
                        ErrorMessage: "The event changed after it was read. Refresh and retry the update.",
                        ClientOperationId: operationId,
                        UserMessage: "日程已在读取后发生变化，请刷新后重试。",
                        NoChangesApplied: true),
                    created: false,
                    httpContext: httpContext);
            }
            catch (DomainException ex)
            {
                return MapOutlookValidationError(ex, operationId);
            }
        })
        .Accepts<PatchEventRequest>("application/json")
        .Produces<ApiResponse<EventResponse>>(200)
        .Produces<ApiResponse<OutlookWriteResult>>(400)
        .Produces<ApiResponse<OutlookWriteResult>>(403)
        .Produces<ApiResponse<OutlookWriteResult>>(404)
        .Produces<ApiResponse<OutlookWriteResult>>(409)
        .Produces<ApiResponse<OutlookWriteResult>>(429)
        .Produces<ApiResponse<OutlookWriteResult>>(502)
        .Produces<ApiResponse<OutlookWriteResult>>(504)
        .Produces(401)
        .Produces<ApiResponse<string>>(500);

        group.MapPut("/events/{id:guid}", async (
            Guid id, [FromBody] UpdateEventRequest req,
            [FromQuery] string? scope,
            [FromQuery] string? recurrenceId,
            [FromQuery] Guid? originalEventId,
            [FromQuery] Guid? clientOperationId,
            [FromQuery] string? expectedEtag,
            [FromQuery] DateTimeOffset? expectedUpdatedAt,
            [FromServices] CalendarService svc,
            [FromServices] OutlookCalendarWritebackGateway outlookWriteback,
            [FromServices] ICurrentUserService currentUser,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var operationId = clientOperationId is { } requested && requested != Guid.Empty
                ? requested
                : Guid.NewGuid();
            try
            {
                var normalizedRecurrenceId = EventFieldValidator.NormalizeRecurrenceId(recurrenceId);
                var bodyRecurrenceId = EventFieldValidator.NormalizeRecurrenceId(req.RecurrenceId);
                if (normalizedRecurrenceId is not null && bodyRecurrenceId is not null
                    && normalizedRecurrenceId != bodyRecurrenceId)
                    throw new DomainException(02009, "RecurrenceId 与查询参数不一致");
                req = req with { RecurrenceId = normalizedRecurrenceId ?? bodyRecurrenceId };

                var outlookResult = await outlookWriteback.UpdateAsync(
                    currentUser.UserId!.Value,
                    id,
                    req,
                    scope,
                    normalizedRecurrenceId,
                    originalEventId,
                    operationId,
                    expectedEtag,
                    ct);
                if (outlookResult is not null)
                    return MapOutlookWriteResult(
                        outlookResult, created: false, httpContext: httpContext);

                return Results.Ok(ApiResponse<EventResponse>.Ok(
                    await svc.UpdateEventAsync(id, req, scope, originalEventId, expectedUpdatedAt, ct)));
            }
            catch (DbUpdateConcurrencyException)
            {
                return Results.Conflict(ApiResponse<string>.Error(02098, "日程已在读取后发生变化，请刷新后重试。"));
            }
            catch (DomainException ex)
            {
                return MapOutlookValidationError(ex, operationId);
            }
        })
        .Produces<ApiResponse<EventResponse>>(200)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<OutlookWriteResult>>(403)
        .Produces<ApiResponse<OutlookWriteResult>>(404)
        .Produces<ApiResponse<OutlookWriteResult>>(409)
        .Produces<ApiResponse<OutlookWriteResult>>(429)
        .Produces<ApiResponse<OutlookWriteResult>>(502)
        .Produces<ApiResponse<OutlookWriteResult>>(504)
        .Produces(401)
        .Produces<ApiResponse<OutlookWriteResult>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/events/{id:guid}", async (
            Guid id,
            [FromQuery] string? scope,
            [FromQuery] string? recurrenceId,
            [FromQuery] Guid? originalEventId,
            [FromQuery] Guid? clientOperationId,
            [FromQuery] string? expectedEtag,
            [FromServices] CalendarService svc,
            [FromServices] OutlookCalendarWritebackGateway outlookWriteback,
            [FromServices] ICurrentUserService currentUser,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var operationId = clientOperationId is { } requested && requested != Guid.Empty
                ? requested
                : Guid.NewGuid();
            try
            {
                var normalizedRecurrenceId = EventFieldValidator.NormalizeRecurrenceId(recurrenceId);
                var outlookResult = await outlookWriteback.DeleteAsync(
                    currentUser.UserId!.Value,
                    id,
                    scope,
                    normalizedRecurrenceId,
                    originalEventId,
                    operationId,
                    expectedEtag,
                    ct);
                if (outlookResult is not null)
                    return MapOutlookOperationResult(outlookResult, httpContext);

                await svc.DeleteEventAsync(id, scope, normalizedRecurrenceId, originalEventId, ct);
                return Results.Ok(ApiResponse<OutlookWriteResult>.Ok(new OutlookWriteResult(
                    "deleted",
                    ClientOperationId: operationId,
                    UserMessage: "已删除。",
                    NoChangesApplied: false)));
            }
            catch (DbUpdateConcurrencyException)
            {
                return Results.Conflict(ApiResponse<OutlookWriteResult>.Error(02098, "日程已在读取后发生变化，请刷新后重试。"));
            }
            catch (DomainException ex)
            {
                return MapOutlookValidationError(ex, operationId);
            }
        })
        .Produces<ApiResponse<OutlookWriteResult>>(200)
        .Produces<ApiResponse<OutlookWriteResult>>(400)
        .Produces<ApiResponse<OutlookWriteResult>>(403)
        .Produces<ApiResponse<OutlookWriteResult>>(404)
        .Produces<ApiResponse<OutlookWriteResult>>(409)
        .Produces<ApiResponse<OutlookWriteResult>>(429)
        .Produces<ApiResponse<OutlookWriteResult>>(502)
        .Produces<ApiResponse<OutlookWriteResult>>(504)
        .Produces(401)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/events/{id:guid}/restore", async (
            Guid id,
            [FromBody] CalendarRestoreRequest? req,
            [FromServices] CalendarRecycleBinService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarOperationResult>.Ok(await svc.RestoreAsync("event", id, req ?? new CalendarRestoreRequest(), ct))))
        .Produces<ApiResponse<CalendarOperationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/events/batch-delete", async (
            [FromBody] BatchIdsRequest req,
            [FromServices] CalendarDeleteService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarOperationResult>.Ok(await svc.BatchDeleteEventsAsync(req.Ids, ct))))
        .Produces<ApiResponse<CalendarOperationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/events/{eventId:guid}/attachments/{attachmentId}/download", async (
            Guid eventId,
            string attachmentId,
            [FromServices] EventAttachmentService svc,
            [FromServices] ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            if (currentUser.UserId is not { } userId)
                return Results.NotFound();

            try
            {
                var download = await svc.DownloadOutlookAttachmentAsync(userId, eventId, attachmentId, ct);
                return download is null
                    ? Results.NotFound()
                    : Results.File(download.Content, download.ContentType, download.FileName);
            }
            catch (OutlookReauthenticationRequiredException)
            {
                return Results.Conflict(ApiResponse<string>.Error(02009, "Outlook 连接需要重新授权。"));
            }
        })
        // 附件 content-type 由 Graph 侧决定，无法静态枚举；这里标注通用二进制。
        .Produces<byte[]>(200, "application/octet-stream")
        .Produces(404)
        .Produces<ApiResponse<string>>(409)
        .Produces<ApiResponse<string>>(400)
        .Produces(401)
        .Produces<ApiResponse<string>>(500);

        // Tasks
        group.MapGet("/tasks", async (
            HttpRequest request,
            [FromQuery] bool? inbox,
            [FromQuery] string? search,
            [FromQuery] Guid? calendarId,
            [FromQuery] string[]? status,
            [FromQuery] int? priority,
            [FromQuery] DateTimeOffset? plannedFrom,
            [FromQuery] DateTimeOffset? plannedTo,
            [FromQuery] DateTimeOffset? dueFrom,
            [FromQuery] DateTimeOffset? dueTo,
            [FromQuery] Guid? taskBookId,
            [FromQuery] bool? withoutTaskBook,
            [FromQuery] bool? dueToday,
            [FromQuery] bool? plannedToday,
            [FromQuery] string? sortBy,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            [FromServices] CalendarService svc,
            CancellationToken ct) =>
        {
            // R04：REST 多选只认重复 status。未声明的旧 statuses 参数单独出现时继续按
            // 未知参数忽略（兼容对照），但与 status 同时出现必须整单拒绝，不能静默选一个。
            if (request.Query.ContainsKey("status") && request.Query.ContainsKey("statuses"))
            {
                throw new DomainException(
                    CalendarService.InvalidTaskStatusErrorCode,
                    "status 与 statuses 不能同时提供；REST 多选请重复 status 参数。");
            }

            if (string.IsNullOrWhiteSpace(search) && calendarId is null && !request.Query.ContainsKey("status") && priority is null
                && plannedFrom is null && plannedTo is null && dueFrom is null && dueTo is null
                && taskBookId is null && withoutTaskBook is null && dueToday is null && plannedToday is null
                && sortBy is null && page is null && pageSize is null)
            {
                return Results.Ok(ApiResponse<List<TaskResponse>>.Ok(await svc.GetTasksAsync(inbox, ct)));
            }

            var result = await svc.GetTasksPagedAsync(
                inbox,
                search,
                calendarId,
                status,
                priority,
                plannedFrom,
                plannedTo,
                dueFrom,
                dueTo,
                taskBookId,
                page ?? 1,
                pageSize ?? 50,
                ct,
                sortBy: sortBy,
                withoutTaskBook: withoutTaskBook == true,
                dueToday: dueToday == true,
                plannedToday: plannedToday == true);
            return Results.Ok(ApiResponse<PagedResult<TaskResponse>>.Ok(result));
        })
        // 双形态 200：同 /events，标注 PagedResult<TaskResponse>（规范形态）。
        .Produces<ApiResponse<PagedResult<TaskResponse>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/tasks/{id:guid}", async (
            Guid id,
            [FromServices] CalendarService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<TaskResponse>.Ok(await svc.GetTaskAsync(id, ct))))
        .Produces<ApiResponse<TaskResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/tasks", async (
            [FromBody] CreateTaskRequest req,
            [FromServices] CalendarService svc, CancellationToken ct) =>
            Results.Created("/api/v1/calendar/tasks",
                ApiResponse<TaskResponse>.Ok(await svc.CreateTaskAsync(req, ct))))
        .Produces<ApiResponse<TaskResponse>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/tasks/{id:guid}/move", async (
            Guid id, [FromBody] MoveTaskRequest req,
            [FromServices] CalendarService svc, CancellationToken ct) =>
        {
            await svc.MoveTaskAsync(id, req, ct);
            return Results.Ok(ApiResponse<string>.Ok("已移动"));
        })
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/tasks/{id:guid}/plan", async (
            Guid id,
            [FromBody] PlanTaskRequest req,
            [FromServices] CalendarService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<TaskResponse>.Ok(await svc.PlanTaskAsync(id, req, ct))))
        .Produces<ApiResponse<TaskResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/tasks/{id:guid}/segments", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<TaskExecutionSegmentResponse>>.Ok(
                await svc.ListSegmentsAsync(id, ct))))
        .Produces<ApiResponse<IReadOnlyList<TaskExecutionSegmentResponse>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/tasks/{id:guid}/segments", async (
            Guid id,
            [FromBody] CreateTaskExecutionSegmentRequest req,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
        {
            var result = await svc.CreateSegmentAsync(id, req, ct);
            return Results.Created($"/api/v1/calendar/tasks/{id}/segments/{result.Id}",
                ApiResponse<TaskExecutionSegmentResponse>.Ok(result));
        })
        .Produces<ApiResponse<TaskExecutionSegmentResponse>>(201)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/tasks/{taskId:guid}/segments/{segmentId:guid}", async (
            Guid taskId,
            Guid segmentId,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
        {
            await svc.DeleteSegmentAsync(taskId, segmentId, ct);
            return Results.Ok(ApiResponse<string>.Ok("deleted"));
        })
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // 任务计时（工单 03 D2.1）：开始 / 暂停 / 结束 + 查询累计时长。
        // 段本身仍走上面的 /segments 端点（手工计划段），这里只覆盖「真在跑」的计时语义。
        group.MapPost("/tasks/{id:guid}/timer/start", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<TaskExecutionSegmentResponse>.Ok(
                await svc.StartTimerAsync(id, ct))))
        .Produces<ApiResponse<TaskExecutionSegmentResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/tasks/{id:guid}/timer/pause", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<TaskExecutionSegmentResponse>.Ok(
                await svc.PauseTimerAsync(id, ct))))
        .Produces<ApiResponse<TaskExecutionSegmentResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/tasks/{id:guid}/timer/stop", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<TaskExecutionSegmentResponse>.Ok(
                await svc.StopTimerAsync(id, ct))))
        .Produces<ApiResponse<TaskExecutionSegmentResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/tasks/{id:guid}/timer", async (
            Guid id,
            [FromServices] PlanningModelService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<TaskTimerStateResponse>.Ok(
                await svc.GetTimerStateAsync(id, ct))))
        .Produces<ApiResponse<TaskTimerStateResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPut("/tasks/{id:guid}", async (
            Guid id, [FromBody] UpdateTaskRequest req,
            [FromServices] CalendarService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<TaskResponse>.Ok(await svc.UpdateTaskAsync(id, req, ct))))
        .Produces<ApiResponse<TaskResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/tasks/{id:guid}", async (
            Guid id,
            [FromServices] CalendarDeleteService svc, CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarOperationResult>.Ok(await svc.DeleteTaskAsync(id, ct))))
        .Produces<ApiResponse<CalendarOperationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/tasks/{id:guid}/restore", async (
            Guid id,
            [FromBody] CalendarRestoreRequest? req,
            [FromServices] CalendarRecycleBinService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarOperationResult>.Ok(await svc.RestoreAsync("task", id, req ?? new CalendarRestoreRequest(), ct))))
        .Produces<ApiResponse<CalendarOperationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/tasks/batch-delete", async (
            [FromBody] BatchIdsRequest req,
            [FromServices] CalendarDeleteService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarOperationResult>.Ok(await svc.BatchDeleteTasksAsync(req.Ids, ct))))
        .Produces<ApiResponse<CalendarOperationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/tasks/batch-update", async (
            [FromBody] BatchTaskUpdateRequest req,
            [FromServices] CalendarService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarOperationResult>.Ok(await svc.BatchUpdateTasksAsync(req, ct))))
        .Produces<ApiResponse<CalendarOperationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // Recycle bin
        group.MapGet("/recycle-bin", async (
            [FromQuery] string? type,
            [FromQuery] string? search,
            [FromQuery] DateTimeOffset? deletedFrom,
            [FromQuery] DateTimeOffset? deletedTo,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            [FromServices] CalendarRecycleBinService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<PagedResult<CalendarRecycleBinItem>>.Ok(
                await svc.ListAsync(type, search, deletedFrom, deletedTo, page ?? 1, pageSize ?? 50, ct))))
        .Produces<ApiResponse<PagedResult<CalendarRecycleBinItem>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/recycle-bin/{type}/{id:guid}/restore-preview", async (
            string type,
            Guid id,
            [FromServices] CalendarRecycleBinService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarRestorePreviewResponse>.Ok(await svc.PreviewRestoreAsync(type, id, ct))))
        .Produces<ApiResponse<CalendarRestorePreviewResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/recycle-bin/{type}/{id:guid}/restore", async (
            string type,
            Guid id,
            [FromBody] CalendarRestoreRequest? req,
            [FromServices] CalendarRecycleBinService svc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<CalendarOperationResult>.Ok(await svc.RestoreAsync(type, id, req ?? new CalendarRestoreRequest(), ct))))
        .Produces<ApiResponse<CalendarOperationResult>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // Scheduling
        group.MapPost("/schedule", async (
            [FromBody] ScheduleRequest req,
            [FromServices] SchedulingEngine engine,
            [FromServices] ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            var solutions = await engine.GeneratePlansAsync(
                currentUser.UserId!.Value, req.TaskIds, ct);
            return Results.Ok(ApiResponse<List<ScheduleSolution>>.Ok(solutions));
        })
        .Produces<ApiResponse<List<ScheduleSolution>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // ICS
        group.MapPost("/import-ics", async (
            HttpRequest request,
            [FromServices] OutlookIcsService outlookIcsService,
            [FromServices] CalendarService calendarService,
            CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
                return Results.BadRequest(ApiResponse<string>.Error(400, "需要 multipart/form-data"));

            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null)
                return Results.BadRequest(ApiResponse<string>.Error(400, "缺少文件字段"));

            var calendarIdStr = form.TryGetValue("calendarId", out var cidVal) ? cidVal.ToString() : null;
            Guid? targetCalendarId = null;
            if (Guid.TryParse(calendarIdStr, out var cid))
                targetCalendarId = cid;

            using var reader = new StreamReader(file.OpenReadStream());
            var icsContent = await reader.ReadToEndAsync(ct);
            var report = await calendarService.ImportOutlookIcsAsync(icsContent, targetCalendarId, outlookIcsService, ct);

            return Results.Ok(ApiResponse<ImportReport>.Ok(report));
        })
        .Produces<ApiResponse<ImportReport>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/export-ics", async (
            [FromQuery] DateTimeOffset? start,
            [FromQuery] DateTimeOffset? end,
            [FromQuery] string? ids,
            [FromServices] CalendarService svc,
            [FromServices] IcsService icsService,
            CancellationToken ct) =>
        {
            var entities = await svc.GetEventEntitiesAsync(
                start ?? DateTimeOffset.MinValue,
                end ?? DateTimeOffset.MaxValue, ct);

            if (!string.IsNullOrEmpty(ids))
            {
                var idSet = new HashSet<Guid>();
                foreach (var part in ids.Split(','))
                {
                    if (Guid.TryParse(part.Trim(), out var g))
                        idSet.Add(g);
                }
                entities = entities.Where(e => idSet.Contains(e.Id)).ToList();
            }

            var icsContent = icsService.ExportEvents(entities);
            return Results.File(
                System.Text.Encoding.UTF8.GetBytes(icsContent),
                "text/calendar",
                "pim-events.ics");
        })
        .Produces<byte[]>(200, "text/calendar")
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // Outlook (rewired to new lightweight chain)
        group.MapGet("/outlook/settings", async (
            [FromServices] PimDbContext db,
            [FromServices] ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            var connection = await db.Set<OutlookConnectionEntity>()
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == userId, ct);
            return Results.Ok(ApiResponse<OutlookSettingsResponse>.Ok(MapSettings(connection)));
        })
        .Produces<ApiResponse<OutlookSettingsResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPut("/outlook/settings", async (
            [FromBody] UpdateOutlookClientIdRequest req,
            [FromServices] PimDbContext db,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            var connection = await db.Set<OutlookConnectionEntity>()
                .FirstOrDefaultAsync(c => c.UserId == userId, ct);
            if (connection is null)
            {
                connection = new OutlookConnectionEntity { UserId = userId };
                db.Set<OutlookConnectionEntity>().Add(connection);
            }

            connection.ClientId = req.ClientId.ToString("D");
            connection.TenantId = "common";
            connection.Authority = "https://login.microsoftonline.com/common";
            connection.Scopes = "Calendars.ReadWrite offline_access User.Read openid profile";
            connection.Provider = "outlook";
            connection.Status = string.IsNullOrWhiteSpace(connection.Status) ? "not-connected" : connection.Status;
            connection.TokenHealth = string.IsNullOrWhiteSpace(connection.TokenHealth) ? "missing" : connection.TokenHealth;
            connection.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(ct);
            return Results.Ok(ApiResponse<OutlookSettingsResponse>.Ok(MapSettings(connection)));
        })
        .Produces<ApiResponse<OutlookSettingsResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/outlook/device-code", async (
            [FromServices] PimDbContext db,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] OutlookAuthorizationSessionRunner runner,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            var connection = await db.Set<OutlookConnectionEntity>()
                .FirstOrDefaultAsync(c => c.UserId == userId, ct)
                ?? throw new DomainException(02005, "Outlook is not connected.");
            if (string.IsNullOrWhiteSpace(connection.ClientId))
                throw new DomainException(02005, "Microsoft Client ID is not configured.");

            var session = new OutlookAuthorizationSessionEntity
            {
                UserId = userId,
                ConnectionId = connection.Id,
                Status = "starting"
            };
            db.Set<OutlookAuthorizationSessionEntity>().Add(session);
            await db.SaveChangesAsync(ct);

            var result = await runner.StartAsync(session.Id, userId, ct);
            return Results.Ok(ApiResponse<OutlookAuthorizationSessionResponse>.Ok(ToSessionResponse(result)));
        })
        .Produces<ApiResponse<OutlookAuthorizationSessionResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/outlook/device-code/poll", async (
            [FromBody] OutlookAuthorizationSessionRequest req,
            [FromServices] PimDbContext db,
            [FromServices] ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            var session = await db.Set<OutlookAuthorizationSessionEntity>()
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == req.SessionId && s.UserId == userId, ct);
            if (session is null)
                return Results.NotFound(ApiResponse<string>.Error(404, "Session not found."));

            return Results.Ok(ApiResponse<OutlookAuthorizationSessionResponse>.Ok(ToSessionResponse(session)));
        })
        .Produces<ApiResponse<OutlookAuthorizationSessionResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/outlook/device-code/{sessionId:guid}/cancel", async (
            Guid sessionId,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] OutlookAuthorizationSessionRunner runner,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            try
            {
                await runner.CancelAsync(sessionId, userId, ct);
            }
            catch (InvalidOperationException)
            {
                return Results.NotFound(ApiResponse<string>.Error(404, "Session not found."));
            }
            return Results.Ok(ApiResponse<string>.Ok("已取消"));
        })
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/outlook/check", async (
            [FromServices] PimDbContext db,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] GraphCalendarClient graph,
            [FromServices] OutlookCalendarSyncService syncSvc,
            [FromServices] TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            var connection = await db.Set<OutlookConnectionEntity>()
                .FirstOrDefaultAsync(c => c.UserId == userId, ct);
            if (connection is null)
                return Results.Ok(ApiResponse<OutlookSettingsResponse>.Ok(MapSettings(null)));

            try
            {
                var me = await graph.GetMeAsync(connection.Id, ct);
                await syncSvc.DiscoverAsync(userId, ct);
                connection.Status = "connected";
                connection.TokenHealth = "healthy";
                connection.LastError = null;
            }
            catch (OutlookReauthenticationRequiredException)
            {
                connection.Status = "reauth-required";
                connection.TokenHealth = "interaction-required";
            }
            catch (GraphRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                connection.Status = "reauth-required";
                connection.TokenHealth = "interaction-required";
            }

            connection.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(ct);
            return Results.Ok(ApiResponse<OutlookSettingsResponse>.Ok(MapSettings(connection)));
        })
        .Produces<ApiResponse<OutlookSettingsResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/outlook/calendars/discover", async (
            [FromServices] ICurrentUserService currentUser,
            [FromServices] OutlookCalendarSyncService syncSvc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<OutlookCalendarBindingResponse>>.Ok(
                await syncSvc.DiscoverAsync(currentUser.UserId!.Value, ct))))
        .Produces<ApiResponse<IReadOnlyList<OutlookCalendarBindingResponse>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        // Read-only listing of the stored bindings. Discovery is a manual action that hits Graph;
        // this one only reads the database, so the sync page can refresh remote_state
        // (e.g. a calendar that automatic sync just marked 缺失) without triggering a discovery.
        group.MapGet("/outlook/calendars", async (
            [FromServices] ICurrentUserService currentUser,
            [FromServices] OutlookCalendarSyncService syncSvc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<OutlookCalendarBindingResponse>>.Ok(
                await syncSvc.ListCalendarsAsync(currentUser.UserId!.Value, ct))))
        .Produces<ApiResponse<IReadOnlyList<OutlookCalendarBindingResponse>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPut("/outlook/calendars/selection", async (
            [FromBody] UpdateCalendarSelectionRequest req,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] OutlookCalendarSyncService syncSvc,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            await syncSvc.SetSelectionAsync(userId, req.SelectedBindingIds, ct);
            var bindings = await syncSvc.ListCalendarsAsync(userId, ct);
            return Results.Ok(ApiResponse<IReadOnlyList<OutlookCalendarBindingResponse>>.Ok(bindings));
        })
        .Produces<ApiResponse<IReadOnlyList<OutlookCalendarBindingResponse>>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/outlook/sync", async (
            [FromBody] OutlookSyncRequest req,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] OutlookCalendarSyncService syncSvc,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<OutlookSyncBatchResponse>.Ok(
                await syncSvc.SyncAsync(currentUser.UserId!.Value, req, ct))))
        .Produces<ApiResponse<OutlookSyncBatchResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/outlook/sync/{batchId:guid}/cancel", async (
            Guid batchId,
            [FromServices] PimDbContext db,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            var batch = await db.Set<OutlookSyncBatchEntity>()
                .FirstOrDefaultAsync(b => b.Id == batchId && b.UserId == userId && b.Status == "running", ct);
            if (batch is null)
                return Results.NotFound(ApiResponse<string>.Error(404, "Batch not found or not running."));

            batch.CancelRequested = true;
            batch.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(ct);
            return Results.Ok(ApiResponse<string>.Ok("已取消"));
        })
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(404)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/outlook/sync/batches", async (
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            [FromServices] PimDbContext db,
            [FromServices] ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            var query = db.Set<OutlookSyncBatchEntity>()
                .AsNoTracking()
                .Where(b => b.UserId == userId)
                .OrderByDescending(b => b.StartedAt);

            var p = Math.Max(1, page ?? 1);
            var ps = Math.Clamp(pageSize ?? 20, 1, 100);
            var total = await query.CountAsync(ct);
            var items = await query
                .Skip((p - 1) * ps)
                .Take(ps)
                .ToListAsync(ct);

            return Results.Ok(ApiResponse<OutlookSyncBatchesResponse>.Ok(new OutlookSyncBatchesResponse(
                items.Select(MapBatch).ToList(), total, p, ps)));
        })
        .Produces<ApiResponse<OutlookSyncBatchesResponse>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/outlook/events/writeback", async (
            [FromBody] OutlookWriteRequest req,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] OutlookEventWriteService writeSvc,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            try
            {
                var result = await writeSvc.ExecuteAsync(currentUser.UserId!.Value, req, ct);
                return MapLegacyOutlookWriteResult(result, httpContext);
            }
            catch (DomainException ex)
            {
                return MapOutlookValidationError(ex, req.ClientOperationId);
            }
            catch (HttpRequestException)
            {
                return MapProviderUnavailable(ProviderUnavailable(req.ClientOperationId));
            }
        })
        .Produces<ApiResponse<OutlookWriteResult>>(200)
        .Produces<ApiResponse<OutlookWriteResult>>(400)
        .Produces<ApiResponse<OutlookWriteResult>>(403)
        .Produces<ApiResponse<OutlookWriteResult>>(404)
        .Produces<ApiResponse<OutlookWriteResult>>(409)
        .Produces<ApiResponse<OutlookWriteResult>>(429)
        .Produces<ApiResponse<OutlookWriteResult>>(502)
        .Produces<ApiResponse<OutlookWriteResult>>(504)
        .Produces(401)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/outlook/events/{clientOperationId:guid}/undo", async (
            Guid clientOperationId,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] OutlookEventWriteService writeSvc,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            try
            {
                var result = await writeSvc.UndoAsync(
                    currentUser.UserId!.Value, clientOperationId, ct);
                return MapOutlookOperationResult(result, httpContext);
            }
            catch (DomainException ex)
            {
                return MapOutlookValidationError(ex, clientOperationId);
            }
            catch (HttpRequestException)
            {
                return MapProviderUnavailable(ProviderUnavailable(clientOperationId));
            }
        })
        .Produces<ApiResponse<OutlookWriteResult>>(200)
        .Produces<ApiResponse<OutlookWriteResult>>(400)
        .Produces<ApiResponse<OutlookWriteResult>>(403)
        .Produces<ApiResponse<OutlookWriteResult>>(404)
        .Produces<ApiResponse<OutlookWriteResult>>(409)
        .Produces<ApiResponse<OutlookWriteResult>>(429)
        .Produces<ApiResponse<OutlookWriteResult>>(502)
        .Produces<ApiResponse<OutlookWriteResult>>(504)
        .Produces(401)
        .Produces<ApiResponse<string>>(500);

        group.MapPost("/outlook/disconnect", async (
            [FromServices] PimDbContext db,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            var connection = await db.Set<OutlookConnectionEntity>()
                .FirstOrDefaultAsync(c => c.UserId == userId, ct);
            if (connection is not null)
            {
                // Request cancellation of running non-writeback sync batches
                var runningBatches = await db.Set<OutlookSyncBatchEntity>()
                    .Where(b => b.UserId == userId && b.Status == "running" && b.Mode != "writeback")
                    .ToListAsync(ct);
                var now = timeProvider.GetUtcNow();
                foreach (var batch in runningBatches)
                {
                    batch.CancelRequested = true;
                    batch.UpdatedAt = now;
                }

                // Clear encrypted cache
                connection.AccessTokenEncrypted = [];
                connection.MsalCacheEncrypted = null;
                connection.RefreshTokenEncrypted = null;
                connection.Status = "not-connected";
                connection.TokenHealth = "missing";
                connection.HomeAccountId = null;
                connection.AccountDisplayName = null;
                connection.AccountLoginHint = null;
                connection.LastSyncedAt = null;
                connection.LastError = null;
                connection.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
            }

            return Results.Ok(ApiResponse<string>.Ok("已断开"));
        })
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapGet("/outlook/local-data/preview", async (
            [FromServices] PimDbContext db,
            [FromServices] ICurrentUserService currentUser,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            var connection = await db.Set<OutlookConnectionEntity>()
                .FirstOrDefaultAsync(c => c.UserId == userId, ct);
            if (connection is null)
                return Results.Ok(ApiResponse<OutlookLocalDataPreview>.Ok(new(0, 0, 0)));

            var bindingCount = await db.Set<OutlookCalendarBindingEntity>()
                .CountAsync(b => b.ConnectionId == connection.Id, ct);
            var calendarCount = await db.Set<OutlookCalendarBindingEntity>()
                .Where(b => b.ConnectionId == connection.Id)
                .Join(db.Set<CalendarEntity>().IgnoreQueryFilters(),
                    b => b.PimCalendarId, c => c.Id,
                    (_, c) => c)
                .CountAsync(c => c.DeletedAt == null, ct);
            var eventCount = await db.Set<OutlookCalendarBindingEntity>()
                .Where(b => b.ConnectionId == connection.Id)
                .Join(db.Set<EventEntity>().IgnoreQueryFilters(),
                    b => b.PimCalendarId, e => e.CalendarId,
                    (_, e) => e)
                .CountAsync(e => e.DeletedAt == null && e.Source.StartsWith("outlook"), ct);

            return Results.Ok(ApiResponse<OutlookLocalDataPreview>.Ok(
                new OutlookLocalDataPreview(bindingCount, calendarCount, eventCount)));
        })
        .Produces<ApiResponse<OutlookLocalDataPreview>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);

        group.MapDelete("/outlook/local-data", async (
            [FromServices] PimDbContext db,
            [FromServices] ICurrentUserService currentUser,
            [FromServices] TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            var userId = currentUser.UserId!.Value;
            var connection = await db.Set<OutlookConnectionEntity>()
                .FirstOrDefaultAsync(c => c.UserId == userId, ct);
            if (connection is null)
                return Results.Ok(ApiResponse<string>.Ok("无本地数据"));

            var now = timeProvider.GetUtcNow();

            // Soft-delete Microsoft events
            var msEvents = await db.Set<EventEntity>()
                .IgnoreQueryFilters()
                .Where(e => e.Calendar.UserId == userId && e.Source.StartsWith("outlook"))
                .ToListAsync(ct);
            foreach (var e in msEvents)
            {
                e.DeletedAt = now;
                e.UpdatedAt = now;
            }

            // Soft-delete outlook-sourced calendars
            var msCalendars = await db.Set<CalendarEntity>()
                .IgnoreQueryFilters()
                .Where(c => c.UserId == userId && c.Source == "outlook")
                .ToListAsync(ct);
            foreach (var c in msCalendars)
            {
                c.DeletedAt = now;
                c.UpdatedAt = now;
            }

            // Remove bindings
            var bindings = await db.Set<OutlookCalendarBindingEntity>()
                .Where(b => b.ConnectionId == connection.Id)
                .ToListAsync(ct);
            db.Set<OutlookCalendarBindingEntity>().RemoveRange(bindings);

            // Clear encrypted cache (leave connection row disconnected)
            connection.AccessTokenEncrypted = [];
            connection.MsalCacheEncrypted = null;
            connection.RefreshTokenEncrypted = null;
            connection.Status = "not-connected";
            connection.TokenHealth = "missing";
            connection.HomeAccountId = null;
            connection.UpdatedAt = now;

            await db.SaveChangesAsync(ct);
            return Results.Ok(ApiResponse<string>.Ok("已清理"));
        })
        .Produces<ApiResponse<string>>(200)
        .Produces(401)
        .Produces<ApiResponse<string>>(400)
        .Produces<ApiResponse<string>>(500);
    }

    private static IResult MapOutlookWriteResult(
        OutlookWriteResult result, bool created, HttpContext httpContext)
    {
        AddOutlookBatchCorrelationHeader(httpContext, result);
        if (result.Status is not ("created" or "updated"))
            return MapOutlookOperationResult(result, httpContext);

        if (result.Event is null)
            return Results.Json(
                ApiResponse<OutlookWriteResult>.Error(02099, "Outlook 写回完成，但缺少事件回执。"),
                statusCode: StatusCodes.Status502BadGateway);

        var response = ApiResponse<EventResponse>.Ok(result.Event);
        return created && !result.Replayed
            ? Results.Created($"/api/v1/calendar/events/{result.Event.Id}", response)
            : Results.Ok(response);
    }

    private static IResult MapOutlookOperationResult(
        OutlookWriteResult result, HttpContext? httpContext = null)
    {
        if (httpContext is not null)
            AddOutlookBatchCorrelationHeader(httpContext, result);

        if (result.Status is "conflict" or "reauth-required")
            return Results.Conflict(ApiResponse<OutlookWriteResult>.Ok(result));
        if (result.Status == "invalid-request")
            return MapOutlookError(result, StatusCodes.Status400BadRequest);
        if (result.Status == "forbidden")
            return MapOutlookError(result, StatusCodes.Status403Forbidden);
        if (result.Status == "not-found")
            return MapOutlookError(result, StatusCodes.Status404NotFound);
        // Pre-write target resolution failed before any Graph write: surface the
        // provider's own retry semantics instead of collapsing throttle/timeout
        // into the generic 502 used when a remote write outcome is unknown.
        if (result.NoChangesApplied && result.ErrorCode == "PROVIDER_RATE_LIMITED")
            return MapOutlookError(result, StatusCodes.Status429TooManyRequests);
        if (result.NoChangesApplied && result.ErrorCode == "PROVIDER_TIMEOUT")
            return MapOutlookError(result, StatusCodes.Status504GatewayTimeout);
        if (result.Status is "error" or "unknown")
            return MapOutlookError(result, StatusCodes.Status502BadGateway);
        return Results.Ok(ApiResponse<OutlookWriteResult>.Ok(result));
    }

    private static IResult MapLegacyOutlookWriteResult(
        OutlookWriteResult result, HttpContext httpContext)
        => MapOutlookOperationResult(result, httpContext);

    private static void AddOutlookBatchCorrelationHeader(
        HttpContext httpContext, OutlookWriteResult result)
    {
        if (result.OutlookSyncBatchId is { } batchId)
            httpContext.Response.Headers["X-Pim-Outlook-Sync-Batch-Id"] = batchId.ToString("D");
    }

    private static IResult MapProviderUnavailable(OutlookWriteResult result)
        => MapOutlookError(result, StatusCodes.Status502BadGateway);

    private static IResult MapOutlookValidationError(DomainException ex, Guid clientOperationId)
        => MapOutlookError(
            new OutlookWriteResult(
                "invalid-request",
                ErrorCode: "INVALID_REQUEST",
                ErrorMessage: ex.Message,
                ClientOperationId: clientOperationId == Guid.Empty ? null : clientOperationId,
                UserMessage: ex.Message,
                NoChangesApplied: true),
            StatusCodes.Status400BadRequest);

    private static IResult MapOutlookError(OutlookWriteResult result, int statusCode)
        => Results.Json(
            new ApiResponse<OutlookWriteResult>(
                02099,
                result.UserMessage ?? result.ErrorMessage ?? "Outlook 写回失败。",
                result,
                DateTimeOffset.UtcNow),
            statusCode: statusCode);

    private static OutlookWriteResult ProviderUnavailable(Guid clientOperationId)
        => new(
            "error",
            ErrorCode: "PROVIDER_UNAVAILABLE",
            ErrorMessage: "Outlook 服务暂时不可用，请使用同一 clientOperationId 稍后重试。",
            ClientOperationId: clientOperationId == Guid.Empty ? null : clientOperationId,
            UserMessage: "Outlook 服务暂时不可用，请使用同一 clientOperationId 稍后重试。",
            NoChangesApplied: false);

    private static OutlookSettingsResponse MapSettings(OutlookConnectionEntity? connection)
    {
        if (connection is null || string.IsNullOrWhiteSpace(connection.ClientId))
            return new OutlookSettingsResponse("outlook", "common", null,
                "Calendars.ReadWrite offline_access User.Read openid profile",
                "not-connected", "missing", null, null, "not-configured");

        var uiStatus = connection.Status switch
        {
            "not-connected" => "failed",
            "waiting-for-user" => "waiting-auth",
            "connected" => "connected",
            "reauth-required" => "reauth-required",
            "failed" => "failed",
            _ => "failed"
        };

        return new OutlookSettingsResponse(
            connection.Provider,
            connection.TenantId,
            connection.ClientId,
            connection.Scopes,
            connection.Status,
            connection.TokenHealth,
            connection.LastSyncedAt,
            connection.LastError,
            uiStatus);
    }

    private static OutlookAuthorizationSessionResponse ToSessionResponse(OutlookAuthorizationSessionEntity s) =>
        new(s.Id, s.Status, s.VerificationUri, s.UserCode, s.ExpiresAt,
            s.AccountDisplayName, s.AccountLoginHint, s.ErrorCode, s.ErrorMessage, null);

    private static OutlookSyncBatchResponse MapBatch(OutlookSyncBatchEntity b)
    {
        var steps = string.IsNullOrEmpty(b.StepsJson) || b.StepsJson == "[]"
            ? Array.Empty<OutlookSyncStep>()
            : JsonSerializer.Deserialize<OutlookSyncStep[]>(b.StepsJson) ?? Array.Empty<OutlookSyncStep>();

        return new OutlookSyncBatchResponse(
            b.Id, b.Provider, b.Status, b.ReadCount, b.CreatedCount, b.UpdatedCount,
            b.ConflictCount, b.ConfirmationCount, b.FailureCount,
            steps, b.ErrorSummary, b.StartedAt, b.FinishedAt,
            b.Mode, b.RequestedWindowStart, b.RequestedWindowEnd,
            b.PerCalendarJson, b.CancelRequested);
    }

    public async Task InitializeAsync(IServiceProvider serviceProvider)
    {
        try
        {
            await serviceProvider.GetRequiredService<OutlookAuthorizationSessionRunner>()
                .FailInterruptedSessionsAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            serviceProvider.GetService<ILogger<CalendarModule>>()?.LogWarning(
                exception,
                "Microsoft authorization session cleanup was skipped because the database is unavailable.");
        }

        // Mark interrupted sync batches
        try
        {
            using var scope = serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var timeProvider = scope.ServiceProvider.GetRequiredService<TimeProvider>();
            var now = timeProvider.GetUtcNow();
            var running = await db.Set<OutlookSyncBatchEntity>()
                .Where(b => b.Status == "running")
                .ToListAsync(CancellationToken.None);
            foreach (var batch in running)
            {
                batch.Status = "interrupted";
                batch.FinishedAt = now;
                batch.UpdatedAt = now;
            }

            if (running.Count > 0)
                await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            serviceProvider.GetService<ILogger<CalendarModule>>()?.LogWarning(
                exception,
                "Interrupted batch cleanup was skipped because the database is unavailable.");
        }

        var logger = serviceProvider.GetService<ILogger<CalendarModule>>();
        try
        {
            serviceProvider.GetService<IRecurringJobManager>()?.AddOrUpdate<RestoredReminderDeliveryJob>(
                RestoredReminderDeliveryJob.RecurringId, job => job.RunAsync(CancellationToken.None), Cron.Minutely);
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Failed to schedule restored reminder delivery.");
        }

        // Schedule recurring job
        try
        {
            var jobClient = serviceProvider.GetService<IBackgroundJobClient>();
            var recurringJobs = serviceProvider.GetService<IRecurringJobManager>();
            if (jobClient is null || recurringJobs is null)
            {
                logger?.LogWarning(
                    "Background job infrastructure is not available; scheduled sync is disabled.");
            }
            else
            {
                jobClient.Enqueue<OutlookCalendarSyncJob>(j => j.RunAllAsync());
                recurringJobs.AddOrUpdate<OutlookCalendarSyncJob>(
                    "outlook-calendar-sync",
                    j => j.RunAllAsync(),
                    "*/5 * * * *");
            }
        }
        catch (Exception exception)
        {
            serviceProvider.GetService<ILogger<CalendarModule>>()?.LogWarning(
                exception,
                "Failed to schedule the recurring outlook sync job.");
        }
    }
}

/// <summary>契约注解用：习惯删除响应（与原匿名对象 JSON 等价）。</summary>
public sealed record DeletedHabitResponse(Guid Id);

/// <summary>契约注解用：Outlook 同步批次分页列表（与原匿名对象 JSON 等价：camelCase 属性、同字段同序）。</summary>
public sealed record OutlookSyncBatchesResponse(
    IReadOnlyList<OutlookSyncBatchResponse> Items,
    int Total,
    int Page,
    int PageSize);

public static class CalendarEndpointPaths
{
    public const string Root = "/api/v1/calendar";
    public const string RecycleBin = "/api/v1/calendar/recycle-bin";
    public const string EventBatchDelete = "/api/v1/calendar/events/batch-delete";
    public const string TaskBatchUpdate = "/api/v1/calendar/tasks/batch-update";
    public const string TaskBatchDelete = "/api/v1/calendar/tasks/batch-delete";
    public const string ImportIcs = "/api/v1/calendar/import-ics";
    public const string ExportIcs = "/api/v1/calendar/export-ics";
    public const string CalendarLayers = "/api/v1/calendar/layers";
    public const string DataCenterQuery = "/api/v1/calendar/data-center/query";
    public const string DataCenterBatchPreview = "/api/v1/calendar/data-center/batch/preview";
    public const string DataCenterBatchRequestConfirmation = "/api/v1/calendar/data-center/batch/request-confirmation";
    public const string DataCenterBatchExecute = "/api/v1/calendar/data-center/batch/execute";
    public const string DataCenterAuditExport = "/api/v1/calendar/data-center/audit/export";
    public const string DataCenterRestorePreview = "/api/v1/calendar/data-center/restore/preview";
    public const string DataCenterRestoreRequestConfirmation = "/api/v1/calendar/data-center/restore/request-confirmation";
    public const string OutlookSettings = "/api/v1/calendar/outlook/settings";
    public const string OutlookDeviceCode = "/api/v1/calendar/outlook/device-code";
    public const string OutlookDeviceCodePoll = "/api/v1/calendar/outlook/device-code/poll";
    public const string OutlookSync = "/api/v1/calendar/outlook/sync";
    public const string OutlookSyncBatches = "/api/v1/calendar/outlook/sync/batches";
    public const string OutlookCheck = "/api/v1/calendar/outlook/check";
    public const string OutlookCalendars = "/api/v1/calendar/outlook/calendars";
    public const string OutlookCalendarsDiscover = "/api/v1/calendar/outlook/calendars/discover";
    public const string OutlookCalendarsSelection = "/api/v1/calendar/outlook/calendars/selection";
    public const string OutlookEventsWriteback = "/api/v1/calendar/outlook/events/writeback";
    public const string OutlookEventsUndo = "/api/v1/calendar/outlook/events/{clientOperationId}/undo";
    public const string OutlookDisconnect = "/api/v1/calendar/outlook/disconnect";
    public const string OutlookLocalDataPreview = "/api/v1/calendar/outlook/local-data/preview";
    public const string OutlookLocalDataDelete = "/api/v1/calendar/outlook/local-data";
    public const string Reports = "/api/v1/calendar/reports";
    public const string GenerateReport = "/api/v1/calendar/reports/generate";
    public const string RequestReportSuggestionAction = "/api/v1/calendar/reports/suggestions/{id}/request-action";

    public static string TaskPlan(string id) => $"{Root}/tasks/{id}/plan";
    public static string EventAttachmentDownload(Guid eventId, string attachmentId) =>
        $"{Root}/events/{eventId}/attachments/{attachmentId}/download";
    public static string RecycleRestorePreview(string type, string id) => $"{RecycleBin}/{type}/{id}/restore-preview";
    public static string RecycleRestore(string type, string id) => $"{RecycleBin}/{type}/{id}/restore";
    public static string OutlookDeviceCodeCancel(Guid sessionId) => $"{OutlookDeviceCode}/{sessionId}/cancel";
    public static string OutlookSyncCancel(Guid batchId) => $"{OutlookSync}/{batchId}/cancel";
}
