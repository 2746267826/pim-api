using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Pim.Api.Infrastructure.Ops;
using Pim.Core.Http;
using Pim.Module.Mcp.Services;
using Xunit;

namespace Pim.UnitTests.Mcp;

/// <summary>
/// Regression tests for the in-process dispatcher against a REAL minimal-API pipeline:
/// JSON body binding (IHttpRequestBodyDetectionFeature), IHttpContextAccessor identity,
/// query/header passthrough, content-type routing and redirect handling.
/// </summary>
public sealed class McpInProcessClientTests
{
    private sealed record EchoRequest(string? Title, string? Status);

    private static (McpInProcessClient Client, IServiceProvider RootServices) CreateClient(
        Action<WebApplication> configure,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication();
        builder.Services.AddHttpContextAccessor();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        configure(app);

        var tail = new ApplicationBuilder(app.Services);
        tail.Properties["__EndpointRouteBuilder"] = app;
        tail.UseEndpoints(_ => { });
        var tailPipeline = tail.Build();
        app.Use(_ => tailPipeline);
        var inner = ((IApplicationBuilder)app).Build();
        var outer = new ApplicationBuilder(app.Services);
        outer.Properties["__GlobalEndpointRouteBuilder"] = app;
        outer.UseRouting();
        outer.Run(inner);
        var pipeline = outer.Build();

        var dispatcher = new McpInProcessDispatcher();
        dispatcher.Initialize(pipeline, app.Services);
        return (new McpInProcessClient(dispatcher, httpContextAccessor: httpContextAccessor), app.Services);
    }

    [Fact]
    public async Task HttpCaller_PropagatesSourceAndKeepsHttpsScheme()
    {
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        accessor.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        var (client, _) = CreateClient(
            app => app.MapGet("/api/v1/source", (HttpContext ctx) => Results.Ok(new
            {
                scheme = ctx.Request.Scheme,
                remote = ctx.Connection.RemoteIpAddress?.ToString(),
                source = ctx.Features.Get<IMcpInProcessRequestFeature>()?.Source,
                rateKey = OpsIpHelper.GetClientIp(ctx),
            })),
            accessor);

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/source");
        var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("https", body.RootElement.GetProperty("scheme").GetString());
        Assert.Equal("203.0.113.10", body.RootElement.GetProperty("remote").GetString());
        var source = body.RootElement.GetProperty("source");
        Assert.Equal(McpInProcessSource.HttpKind, source.GetProperty("kind").GetString());
        Assert.Equal("203.0.113.10", source.GetProperty("callerAddress").GetString());
        // 与真实调用方的直连请求共用同一限流桶，不能靠 MCP 通道多拿一份并发额度。
        Assert.Equal("203.0.113.10", body.RootElement.GetProperty("rateKey").GetString());
    }

    [Fact]
    public async Task StdioCaller_UsesDistinctSourceKeyAndNoLoopbackAddress()
    {
        var (client, _) = CreateClient(
            app => app.MapGet("/api/v1/source", (HttpContext ctx) => Results.Ok(new
            {
                scheme = ctx.Request.Scheme,
                remote = ctx.Connection.RemoteIpAddress?.ToString(),
                source = ctx.Features.Get<IMcpInProcessRequestFeature>()?.Source,
                rateKey = OpsIpHelper.GetClientIp(ctx),
            })));

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/v1/source"),
            CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("https", body.RootElement.GetProperty("scheme").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("remote").ValueKind);
        Assert.Equal(McpInProcessSource.StdioKind, body.RootElement.GetProperty("source").GetProperty("kind").GetString());
        Assert.Equal("mcp:stdio", body.RootElement.GetProperty("rateKey").GetString());
        Assert.NotEqual("127.0.0.1", body.RootElement.GetProperty("rateKey").GetString());
    }

    [Fact]
    public void InProcessRateLimitKey_IsIsolatedFromRealLoopback()
    {
        var httpContext = new DefaultHttpContext();
        var callerContext = new DefaultHttpContext();
        callerContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.7");
        httpContext.Features.Set<IMcpInProcessRequestFeature>(
            new McpInProcessRequestFeature(
                McpInProcessSource.FromHttpContext(callerContext)));

        Assert.Equal("198.51.100.7", OpsIpHelper.GetClientIp(httpContext));

        var loopbackContext = new DefaultHttpContext();
        loopbackContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.Equal("127.0.0.1", OpsIpHelper.GetClientIp(loopbackContext));
        Assert.NotEqual(OpsIpHelper.GetClientIp(loopbackContext), OpsIpHelper.GetClientIp(httpContext));
    }

    [Fact]
    public async Task PostJsonBody_BindsIntoMinimalApiParameter()
    {
        var (client, _) = CreateClient(app => app.MapPost("/api/v1/echo", (EchoRequest req) =>
            Results.Ok(new { title = req.Title, status = req.Status })));

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/echo")
        {
            Content = new StringContent("""{"title":"t1","status":"pending"}""", Encoding.UTF8, "application/json"),
        };
        var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("t1", body.RootElement.GetProperty("title").GetString());
        Assert.Equal("pending", body.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task CurrentUserService_SeesAmbientHttpContext()
    {
        var (client, rootServices) = CreateClient(app =>
        {
            app.MapGet("/api/v1/identity", ([Microsoft.AspNetCore.Mvc.FromServices] IHttpContextAccessor accessor) =>
            {
                // Same lookup as CurrentUserService — must see the in-flight request.
                var userId = accessor.HttpContext?.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
                return Results.Ok(new { userId = userId ?? "anonymous" });
            });
        });

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/identity");
        var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("anonymous", body.RootElement.GetProperty("userId").GetString());
    }

    [Fact]
    public async Task QueryAndHeaders_PassThrough()
    {
        var (client, _) = CreateClient(app => app.MapGet("/api/v1/query", (HttpContext ctx) =>
            Results.Ok(new { q = ctx.Request.Query["q"].ToString(), custom = ctx.Request.Headers["X-Custom"].ToString() })));

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/query?q=hello");
        request.Headers.TryAddWithoutValidation("X-Custom", "value-42");
        var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("hello", body.RootElement.GetProperty("q").GetString());
        Assert.Equal("value-42", body.RootElement.GetProperty("custom").GetString());
    }

    [Fact]
    public async Task ContentType_IsRoutedToContentHeaders()
    {
        var (client, _) = CreateClient(app => app.MapGet("/api/v1/text", () => Results.Text("plain", "text/plain")));

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/text");
        var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/plain", response.Content.Headers.ContentType?.ToString());
    }

    [Fact]
    public async Task Redirect_FollowsInProcess()
    {
        var (client, _) = CreateClient(app =>
        {
            app.MapGet("/api/v1/old", () => Results.Redirect("/api/v1/new", permanent: false));
            app.MapGet("/api/v1/new", () => Results.Ok(new { moved = true }));
        });

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/old");
        var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("moved").GetBoolean());
    }

    /// <summary>
    /// 跨域 302（如附件直链跳到 OneDrive 内容域）时，客户端**不应**跟随——
    /// 跟随会把预授权直链当作跳转目标去请求，且最终响应里携带的是目标站点的头，
    /// 使 get_quick_note_attachment_meta 之类的「dump 全部响应头」工具把 OneDrive
    /// 临时凭证链接暴露给 agent。这里锁定「跨域不跟随、保留 302 与 Location 供调用方判断」。
    /// </summary>
    [Fact]
    public async Task CrossOriginRedirect_IsNotFollowed()
    {
        var (client, _) = CreateClient(app =>
            app.MapGet("/api/v1/file", () => Results.Redirect(
                "https://my.microsoftpersonalcontent.com/dl?tempauth=SECRET", permanent: false)));

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/file");
        var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.NotNull(response.Headers.Location);
    }

    [Fact]
    public async Task PostRedirect_ReplaysBodyWithNewContent()
    {
        var (client, _) = CreateClient(app =>
        {
            app.MapPost("/api/v1/move", async (EchoRequest req) => Results.Redirect("/api/v1/land", permanent: true, preserveMethod: true));
            app.MapPost("/api/v1/land", (EchoRequest req) => Results.Ok(new { title = req.Title }));
        });

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/move")
        {
            Content = new StringContent("""{"title":"replayed","status":"x"}""", Encoding.UTF8, "application/json"),
        };
        var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("replayed", body.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Fallback_Returns404LikeRealHost()
    {
        var (client, _) = CreateClient(app => app.MapGet("/api/v1/known", () => Results.Ok()));

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/unknown");
        var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
