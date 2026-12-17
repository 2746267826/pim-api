using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Pim.Api.Infrastructure.OpenApi;

/// <summary>
/// R04：GET /api/v1/calendar/tasks 的 <c>status</c> 是重复查询参数（OR 集合）。
/// Swashbuckle can infer the array shape from <c>string[]</c>, but not the four-value
/// element enum from the runtime validator. This operation filter records the real contract:
/// <c>style=form, explode=true</c> with the same TaskStatuses whitelist the service uses.
/// </summary>
public sealed class TaskStatusQueryOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (!string.Equals(context.ApiDescription.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                context.ApiDescription.RelativePath?.TrimEnd('/'),
                "api/v1/calendar/tasks",
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        OpenApiParameter? QueryParameter(string name) => operation.Parameters?
            .FirstOrDefault(p => p.In == ParameterLocation.Query && p.Name == name);

        if (QueryParameter("sortBy") is { } sortBy)
        {
            sortBy.Description = "due 按截止升序、优先级降序，priority 反转两个键的先后；截止空值后置，最后按 ID 升序。省略时沿用旧排序。";
            sortBy.Schema.Enum = [new OpenApiString(TaskListSort.Due), new OpenApiString(TaskListSort.Priority)];
        }
        if (QueryParameter("taskBookId") is { } taskBookId)
            taskBookId.Description = "筛选独立任务本。任务未关联独立本时，兼容当前账号有效的旧任务簿 ID。";
        if (QueryParameter("withoutTaskBook") is { } withoutTaskBook)
            withoutTaskBook.Description = "为 true 时只返回未指定任务本的任务，与 taskBookId 互斥。";
        if (QueryParameter("dueToday") is { } dueToday)
            dueToday.Description = "为 true 时筛选截止在当前上海业务日 [04:00, 次日 04:00) 内的任务。";
        if (QueryParameter("plannedToday") is { } plannedToday)
            plannedToday.Description = "为 true 时筛选有效计划段与上海业务日 [04:00, 次日 04:00) 相交的任务，兼容历史主计划。";

        var status = QueryParameter("status");
        if (status is null)
            return;

        status.Description =
            "任务状态筛选。重复该参数表示 OR 集合（例如 status=NEEDS-ACTION&status=IN-PROCESS）；"
            + "逗号分隔不合法。空值/省略表示不筛选，重复状态去重，任意非法值整单 400（02057）。"
            + "Repeat status to filter by multiple statuses (OR). Comma-separated values are rejected; "
            + "empty/omitted means no status filter; duplicates are ignored; any invalid value fails the whole request with 400 (02057).";
        status.Style = ParameterStyle.Form;
        status.Explode = true;
        status.Schema = new OpenApiSchema
        {
            Type = "array",
            Items = new OpenApiSchema
            {
                Type = "string",
                Enum = TaskStatuses.All
                    .Select(value => (IOpenApiAny)new OpenApiString(value))
                    .ToList(),
            },
        };
    }
}
