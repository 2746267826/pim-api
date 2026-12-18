using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Http;

namespace Pim.Module.Mcp.Services;

/// <summary>
/// In-process HTTP dispatcher: forwards <see cref="HttpRequestMessage"/> through the
/// Pim.Api request pipeline (same process, same DI scopes, same middleware chain —
/// including JWT auth and <c>McpScopedTokenMiddleware</c>). No sockets, no second
/// token round-trip. Registered once per app; the pipeline is captured by the host
/// bootstrap after all endpoints are mapped (see <c>McpServerBootstrap</c>).
/// </summary>
public sealed class McpInProcessDispatcher : HttpMessageHandler
{
    private RequestDelegate? _pipeline;
    private IServiceProvider? _rootServices;

    private sealed class RequestBodyDetectionFeature(bool canHaveBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody { get; } = canHaveBody;
    }

    /// <summary>Captured once by the host bootstrap after the full pipeline is built.</summary>
    public void Initialize(RequestDelegate pipeline, IServiceProvider rootServices)
    {
        _pipeline = pipeline;
        _rootServices = rootServices;
    }

    public bool IsInitialized => _pipeline is not null;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (_pipeline is null || _rootServices is null)
            throw new InvalidOperationException("McpInProcessDispatcher is not initialized (MCP bootstrap did not run).");

        using var scope = _rootServices.CreateScope();
        var context = new DefaultHttpContext();
        context.RequestServices = scope.ServiceProvider;
        // Q04：进程内调用不经过网络，也没有可降级的传输；标记为 HTTPS 免得
        // 生产环境的明文门禁把 MCP 工具自身对 /api/v1/* 的调用拒绝。
        // 来源另行标记：HTTP 入口传播真实客户端地址，stdio 入口用独立来源键；
        // 不再把所有调用伪装成 127.0.0.1，也不共用回环限流桶。
        var source = request.Options.TryGetValue(McpInProcessRequestOptions.Source, out var marked)
            ? marked
            : McpInProcessSource.Stdio();
        context.Features.Set<IMcpInProcessRequestFeature>(
            new McpInProcessRequestFeature(source));
        if (source.CallerAddress is { } caller
            && IPAddress.TryParse(caller, out var callerAddress))
        {
            context.Connection.RemoteIpAddress = callerAddress;
        }
        context.Request.Scheme = Uri.UriSchemeHttps;
        context.Request.Method = request.Method.Method;
        // The server normally registers this feature; without it the JSON body binder in
        // RequestDelegateFactory skips reading the request body entirely.
        context.Features.Set<IHttpRequestBodyDetectionFeature>(
            new RequestBodyDetectionFeature(canHaveBody: request.Content is not null));

        var uri = request.RequestUri
            ?? throw new InvalidOperationException("In-process MCP requests must carry an absolute request URI.");
        context.Request.Path = uri.AbsolutePath;
        context.Request.QueryString = QueryString.FromUriComponent(uri.Query);

        foreach (var header in request.Headers)
        {
            if (header.Value is null)
                continue;
            context.Request.Headers[header.Key] = header.Value.ToArray();
        }

        if (request.Content is not null)
        {
            foreach (var contentHeader in request.Content.Headers)
            {
                if (contentHeader.Value is null)
                    continue;
                context.Request.Headers[contentHeader.Key] = contentHeader.Value.ToArray();
            }

            // Buffer the body once: ReadAsStreamAsync on buffered content types hands back the
            // content's own stream, and disposing it would break HttpClient's later content
            // buffering ("Cannot access a closed Stream").
            var bodyBytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            context.Request.Body = new MemoryStream(bodyBytes, writable: false);
            context.Request.ContentLength = bodyBytes.Length;
        }
        else
        {
            context.Request.Body = Stream.Null;
        }

        using var responseBody = new MemoryStream();
        context.Response.Body = responseBody;
        context.Response.StatusCode = StatusCodes.Status200OK;

        // The server's HttpContextFactory normally populates IHttpContextAccessor for the
        // ambient request; in-process dispatch must do it explicitly or ICurrentUserService
        // (and any auth-derived logic) sees no user ("未登录").
        var accessor = scope.ServiceProvider.GetService<IHttpContextAccessor>();
        var previousContext = accessor?.HttpContext;
        if (accessor is not null)
            accessor.HttpContext = context;
        try
        {
            await _pipeline(context);
        }
        finally
        {
            if (accessor is not null)
                accessor.HttpContext = previousContext;
        }

        var response = new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode);
        // Copy the buffered body out before the MemoryStream is disposed by the using block.
        response.Content = new ByteArrayContent(responseBody.ToArray());
        foreach (var header in context.Response.Headers)
        {
            var values = header.Value.ToArray();
            // Content headers must live on response.Content so content-type sniffing works.
            if (IsContentHeader(header.Key))
                response.Content.Headers.TryAddWithoutValidation(header.Key, values);
            else
                response.Headers.TryAddWithoutValidation(header.Key, values);
        }
        if (context.Response.ContentLength is { } length)
            response.Content.Headers.ContentLength = length;

        return response;
    }

    private static bool IsContentHeader(string name)
        => name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Content-Disposition", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Content-Encoding", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Content-Language", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Content-Location", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Content-Range", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Allow", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Expires", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Last-Modified", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Typed wrapper over the shared in-process <see cref="HttpClient"/> so tool execution
/// stays testable and the dispatcher is created exactly once.
/// </summary>
public sealed class McpInProcessClient
{
    private const int MaxRedirects = 10;
    private readonly HttpClient _client;
    private readonly IHttpContextAccessor? _httpContextAccessor;

    public McpInProcessClient(
        McpInProcessDispatcher dispatcher,
        TimeSpan? timeout = null,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _client = new HttpClient(dispatcher, disposeHandler: false)
        {
            BaseAddress = new Uri("http://pim-in-process", UriKind.Absolute),
            Timeout = timeout ?? TimeSpan.FromSeconds(60),
        };
        _httpContextAccessor = httpContextAccessor;
    }

    /// <summary>
    /// Sends a request following redirects like httpx (the Python reference followed them by
    /// default). Redirect handling lives in HttpClientHandler, which custom handlers replace,
    /// so it is re-implemented here: up to <see cref="MaxRedirects"/> hops, POST→GET on
    /// 301/302/303, headers re-sent on same-origin hops (Authorization dropped cross-origin).
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var current = request;
        var baseAddress = _client.BaseAddress ?? throw new InvalidOperationException("BaseAddress is required for in-process dispatch.");
        var source = McpInProcessSource.FromHttpContext(_httpContextAccessor?.HttpContext);
        current.Options.Set(McpInProcessRequestOptions.Source, source);

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            var response = await _client.SendAsync(current, ct);
            var status = (int)response.StatusCode;
            if (status < 300 || status >= 400 || response.Headers.Location is not { } location)
                return response;

            if (hop == MaxRedirects)
                return response;

            var nextUri = location.IsAbsoluteUri
                ? location
                : new Uri(baseAddress, location);

            // 跨域 302 不跟随：附件直链会跳到网盘内容域（带 tempauth 的预授权 URL）。
            // 跟随它有两个问题：一是把预授权链接当成跳转目标去请求（凭据离开本服务），
            // 二是「dump 全部响应头」的工具（get_quick_note_attachment_meta）会把目标站点的
            // 头信息当成 PIM 的响应返回，可能把该链接暴露给 agent。
            // 保留 302 + Location 让调用方自行决定，是更安全的默认。
            var sameOriginRedirect = string.Equals(
                baseAddress.GetLeftPart(UriPartial.Authority),
                nextUri.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase);
            if (!sameOriginRedirect)
            {
                return response;
            }

            var nextMethod = current.Method;
            if (status == 303 || (current.Method == HttpMethod.Post && status is 301 or 302))
                nextMethod = HttpMethod.Get;

            var next = new HttpRequestMessage(nextMethod, nextUri);
            next.Options.Set(McpInProcessRequestOptions.Source, source);
            if (current.Content is not null)
            {
                if (nextMethod == current.Method)
                {
                    // Buffer before replay: stream/multipart content cannot be read twice
                    // (httpx parity — it buffers request content for redirects).
                    var bytes = await current.Content.ReadAsByteArrayAsync(ct);
                    var replayed = new ByteArrayContent(bytes);
                    foreach (var contentHeader in current.Content.Headers)
                        replayed.Headers.TryAddWithoutValidation(contentHeader.Key, contentHeader.Value);
                    next.Content = replayed;
                }
                current.Content.Dispose();
            }

            foreach (var header in current.Headers)
            {
                next.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            current = next;
        }

        throw new InvalidOperationException("Unreachable: redirect loop bounded by MaxRedirects.");
    }
}
