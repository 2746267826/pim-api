using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pim.Api.Endpoints;
using Pim.Core.Common;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;

namespace Pim.Api.Middleware;

/// <summary>
/// Q01 / e377：初始化入口必须在最小 API 解析正文之前先判断库是否已非空。
/// 否则库非空后的损坏 JSON、字段类型错误和空请求体会在绑定阶段抛
/// <see cref="BadHttpRequestException"/>，绕过 handler 的 404，落进全局 40000 信封。
///
/// <para>
/// 本中间件只作用于 <c>POST /api/setup/initialize</c>：
/// 库非空直接 404；空库的绑定失败返回与业务失败相同的 40010 短文案，且不记录解析细节。
/// 关闭判断必须先于限流：库已非空时即使同一限流分区配额耗尽，也返回 404。
/// 限流仍由后续 <c>UseRateLimiter</c> 执行，最终并发首管由服务层锁内复核兜底。
/// </para>
/// </summary>
public sealed class FirstAdminSetupMiddleware
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly RequestDelegate _next;

    public FirstAdminSetupMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsInitializeRequest(context))
        {
            await _next(context);
            return;
        }

        var db = context.RequestServices.GetRequiredService<PimDbContext>();
        if (await db.Users.IgnoreQueryFilters().AnyAsync(context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        try
        {
            await _next(context);
        }
        catch (BadHttpRequestException) when (!context.Response.HasStarted)
        {
            // 抢首管时另一个进程可能刚完成初始化；正文解析失败也要以最终库状态为准。
            if (await db.Users.IgnoreQueryFilters().AnyAsync(context.RequestAborted))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            var response = ApiResponse<string>.Error(
                FirstAdminSetupErrors.InvalidCode,
                FirstAdminSetupErrors.InvalidMessage);
            await context.Response.WriteAsync(JsonSerializer.Serialize(response, JsonOptions));
        }
    }

    private static bool IsInitializeRequest(HttpContext context)
        => HttpMethods.IsPost(context.Request.Method)
           && string.Equals(
               context.Request.Path.Value?.TrimEnd('/'),
               SetupEndpoints.InitializePath,
               StringComparison.OrdinalIgnoreCase);
}
