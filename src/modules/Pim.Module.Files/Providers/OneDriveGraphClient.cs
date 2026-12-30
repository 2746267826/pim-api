using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Pim.Module.Files.Providers.Abstractions;

namespace Pim.Module.Files.Providers;

/// <summary>
/// Microsoft Graph 原始 HTTP 客户端（device-code 授权 + delta 读取）。
/// 错误统一抛 OneDriveGraphException；429 附带 Retry-After。请求/响应均不落日志。
/// </summary>
public sealed class OneDriveGraphClient : IOneDriveGraphClient
{
    /// <summary>
    /// 本客户端使用的**命名** HttpClient。注册方必须用这个名字配置超时等策略，
    /// 因为 <see cref="OneDriveGraphClient"/> 通过 <c>IHttpClientFactory.CreateClient(Name)</c>
    /// 取客户端，而不是构造函数注入 <c>HttpClient</c>。
    /// </summary>
    public const string HttpClientName = "onedrive-graph";

    /// <summary>
    /// **关闭自动跳转**的命名 HttpClient。
    ///
    /// 取内容直链时要看到 302 的 <c>Location</c>，但默认的 <see cref="HttpClientHandler"/>
    /// 会自动跟随跳转（<c>AllowAutoRedirect=true</c>）：302 会被一路跟随到 CDN，
    /// 调用方拿到的是 CDN 的 200、<c>Location</c> 恒为 null。
    /// 这不能靠改共享的 <see cref="HttpClientName"/> 客户端实现——<c>DownloadSmallAsync</c>
    /// 等内容出口依赖自动跟随把内容取回来，关掉会直接打断它们。
    /// 因此单列一个客户端名，只给「只看 302、不取内容」的路径使用。
    /// </summary>
    public const string NoRedirectHttpClientName = "onedrive-graph-no-redirect";
    /// <summary>Microsoft Graph 的默认基址（全球版 v1.0）。</summary>
    public const string DefaultGraphBaseUrl = "https://graph.microsoft.com/v1.0";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string _tenant;
    private readonly string _graphBaseUrl;

    public OneDriveGraphClient(IHttpClientFactory httpClientFactory, IConfiguration? configuration = null)
    {
        _httpClientFactory = httpClientFactory;
        _tenant = configuration?["Files:OneDrive:Tenant"] is { Length: > 0 } tenant
            ? tenant
            : OneDriveAuth.DefaultTenant;
        // 仅用于本地/测试环境把请求指向自建的假 Graph 服务（真实 HTTP 栈验证）。
        // 默认值是官方基址；配置不改变任何安全属性——主机白名单仍按**实际基址**推导，
        // 见 AllowedGraphHosts：允许的主机永远只包含「配置的 Graph 基址主机」与登录域名，
        // 因此把基址指向别处并不会顺带放行任意主机。
        _graphBaseUrl = configuration?["Files:OneDrive:GraphBaseUrl"] is { Length: > 0 } configured
            ? configured.TrimEnd('/')
            : DefaultGraphBaseUrl;
    }

    /// <summary>当前生效的 Graph 基址。</summary>
    public string GraphBaseUrl => _graphBaseUrl;

    public async Task<OneDriveDeviceCodeStart> RequestDeviceCodeAsync(string clientId, CancellationToken ct = default)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["scope"] = OneDriveAuth.Scopes,
        });
        using var response = await Http.PostAsync(TokenEndpoint("devicecode"), content, ct);
        var json = await ReadJsonAsync(response, ct);

        return new OneDriveDeviceCodeStart(
            ReadRequiredString(json, "device_code"),
            ReadRequiredString(json, "user_code"),
            ReadString(json, "verification_uri", "https://www.microsoft.com/link"),
            ReadInt(json, "expires_in", 900));
    }

    public async Task<OneDriveTokenResult> PollDeviceCodeAsync(string clientId, string deviceCode, CancellationToken ct = default)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["client_id"] = clientId,
            ["device_code"] = deviceCode,
        });
        using var response = await Http.PostAsync(TokenEndpoint("token"), content, ct);
        var json = await ReadJsonAsync(response, ct);

        return new OneDriveTokenResult(
            ReadRequiredString(json, "access_token"),
            ReadNullableString(json, "refresh_token"),
            ReadInt(json, "expires_in", 3600),
            ReadNullableString(json, "scope"));
    }

    public async Task<OneDriveTokenResult> RefreshAsync(string clientId, string refreshToken, CancellationToken ct = default)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = clientId,
            ["refresh_token"] = refreshToken,
            ["scope"] = OneDriveAuth.Scopes,
        });
        using var response = await Http.PostAsync(TokenEndpoint("token"), content, ct);
        var json = await ReadJsonAsync(response, ct);

        return new OneDriveTokenResult(
            ReadRequiredString(json, "access_token"),
            ReadNullableString(json, "refresh_token"),
            ReadInt(json, "expires_in", 3600),
            ReadNullableString(json, "scope"));
    }

    public async Task<OneDriveDriveInfo> GetDriveAsync(string accessToken, CancellationToken ct = default)
    {
        var json = await GetGraphJsonAsync($"{GraphBaseUrl}/me/drive", accessToken, ct);
        json.TryGetProperty("quota", out var quota);
        return new OneDriveDriveInfo(
            ReadRequiredString(json, "id"),
            ReadString(json, "driveType", "unknown"),
            RemoteStorageUsage.ReadBytes(quota, "used"),
            RemoteStorageUsage.ReadBytes(quota, "total"),
            RemoteStorageUsage.ReadBytes(quota, "remaining"),
            RemoteStorageUsage.ReadBytes(quota, "deleted"),
            quota.ValueKind == JsonValueKind.Object ? ReadNullableString(quota, "state") : null);
    }

    public async Task<OneDriveAccountInfo> GetMeAsync(string accessToken, CancellationToken ct = default)
    {
        var json = await GetGraphJsonAsync($"{GraphBaseUrl}/me", accessToken, ct);
        return new OneDriveAccountInfo(
            ReadString(json, "id", ""),
            ReadNullableString(json, "displayName"));
    }

    public async Task<OneDriveDeltaPage> GetDeltaPageAsync(string accessToken, string url, CancellationToken ct = default)
    {
        var json = await GetGraphJsonAsync(ResolveGraphUrl(url), accessToken, ct);

        var items = new List<OneDriveDeltaItem>();
        if (json.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray())
            {
                items.Add(ReadDeltaItem(entry));
            }
        }

        return new OneDriveDeltaPage(
            items,
            ReadNullableString(json, "@odata.nextLink"),
            ReadNullableString(json, "@odata.deltaLink"));
    }

    /// <summary>
    /// 取条目的预授权下载直链（`@microsoft.graph.downloadUrl`）。
    ///
    /// **请求形状**（issue #342）：必须用**不带 `$select`** 的完整条目请求。
    /// 曾用的 `?$select=id,@microsoft.graph.downloadUrl` 看似是官方文档示例，
    /// 但对该账号（OneDrive 个人版）实测会被微软**静默丢弃注解**——HTTP 200、
    /// 响应里只有 `@odata.context / @odata.etag / id`，于是下游抛「暂未返回下载直链」
    /// 并被兜底映射成 400，所有文件都下不了。实测：去掉 `id` 或去掉整个 `$select` 均正常，
    /// 普通属性（如 `webUrl`）与 `id` 同选则不受影响。
    ///
    /// **兜底**：注解仍缺失时，改问 `/content` 并**不跟随跳转**、只取 `Location` 头。
    /// 这样依然拿的是微软预授权地址（零字节搬运，内容不经过 PIM 服务器），
    /// 与「内容/链接一律微软直连」的硬约束一致。
    /// </summary>
    public async Task<string?> GetDownloadUrlAsync(string accessToken, string itemId, CancellationToken ct = default)
    {
        var escaped = Uri.EscapeDataString(itemId);
        var json = await GetGraphJsonAsync($"{GraphBaseUrl}/drive/items/{escaped}", accessToken, ct);
        var annotation = ReadNullableString(json, "@microsoft.graph.downloadUrl");
        if (!string.IsNullOrEmpty(annotation))
        {
            return annotation;
        }

        // 目录没有 /content：探测它只会拿到 404，进而被 RemoteItemExistsAsync 误判成
        // 「文件已从 OneDrive 删除」，把删除/恢复流程搞乱（删除目录时会走这里）。
        // 因此只在确认是**文件**（带 file facet）时才做兜底。
        var isFile = json.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object;
        if (!isFile)
        {
            return null;
        }

        return await GetContentLocationAsync(accessToken, escaped, ct);
    }

    /// <summary>
    /// 向 `/content` 发起请求但**不跟随 302**，只取 `Location`（预授权直链）。
    /// 用 <see cref="HttpCompletionOption.ResponseHeadersRead"/> 避免把响应体读进内存，
    /// 这是「内容不经服务器搬运」的关键：只读响应头，零字节下载。
    /// </summary>
    private async Task<string?> GetContentLocationAsync(string accessToken, string escapedItemId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{GraphBaseUrl}/drive/items/{escapedItemId}/content");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        // 必须用**关闭自动跳转**的客户端，否则 302 会被跟随到 CDN，
        // Location 被消费掉、这里恒为 null（复审 Important）。
        using var response = await NoRedirectHttp.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Found)
        {
            // 复用既有错误映射（404/429 透传、其余 502），让上层的归属/敏感路径闸门语义不变
            throw CreateGraphException(response, string.Empty);
        }

        return response.Headers.Location?.ToString();
    }

    public async Task<string?> GetThumbnailUrlAsync(string accessToken, string itemId, string size, CancellationToken ct = default)
    {
        try
        {
            var json = await GetGraphJsonAsync(
                $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}/thumbnails/0/{Uri.EscapeDataString(size)}",
                accessToken, ct);
            return ReadNullableString(json, "url");
        }
        catch (OneDriveGraphException exception) when (exception.StatusCode is 404 or 400)
        {
            // 该类型不支持缩略图属正常情况
            return null;
        }
    }

    public async Task<string?> GetPreviewUrlAsync(string accessToken, string itemId, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}/preview");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request, ct);
        var json = await ReadJsonAsync(response, ct);
        return ReadNullableString(json, "getUrl");
    }

    public async Task<OneDriveSmallContent?> DownloadSmallAsync(string accessToken, string itemId, long maxBytes, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}/content");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        // ResponseHeadersRead：默认的 ResponseContentRead 会在返回前把整个响应体缓冲进内存，
        // 于是「上限检查」形同虚设——没有 Content-Length 的 chunked 响应可以先把内存吃光
        // 再被拒绝（复审 I-9）。改为拿到响应头就返回，边读边计数。
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw CreateGraphException(response, body);
        }

        var declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength is { } length && length > maxBytes)
        {
            throw new OneDriveContentTooLargeException(length);
        }

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw new OneDriveContentTooLargeException(buffer.Length + read);
            }

            buffer.Write(chunk, 0, read);
        }

        return new OneDriveSmallContent(buffer.ToArray(), response.Content.Headers.ContentType?.ToString());
    }

    public async Task PutSmallContentAsync(string accessToken, string itemId, byte[] bytes, string contentType, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}/content");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw CreateGraphException(response, body);
        }
    }

    public async Task<string> PatchItemAsync(string accessToken, string itemId, string? newName, string? newParentId, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>();
        if (newName is not null) body["name"] = newName;
        if (newParentId is not null)
        {
            body["parentReference"] = new Dictionary<string, object> { ["id"] = newParentId };
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request, ct);
        var json = await ReadJsonAsync(response, ct);
        return ReadRequiredString(json, "id");
    }

    public async Task DeleteItemAsync(string accessToken, string itemId, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw CreateGraphException(response, body);
        }
    }

    public async Task<string> PutNewFileByPathAsync(string accessToken, string itemPath, byte[] bytes, string contentType, CancellationToken ct = default)
    {
        var normalized = itemPath.TrimStart('/');
        // conflictBehavior=rename：简单上传的默认冲突行为是 **replace**，不显式指定就会静默覆盖
        // 同名文件（REQ-12 / AC-12.2 明令禁止）。
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"{GraphBaseUrl}/drive/root:/{Uri.EscapeDataString(normalized)}:/content?@microsoft.graph.conflictBehavior=rename");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var response = await Http.SendAsync(request, ct);
        var json = await ReadJsonAsync(response, ct);
        return ReadRequiredString(json, "id");
    }

    /// <summary>
    /// 创建上传会话（REQ-14）。请求体固定 `@microsoft.graph.conflictBehavior = rename`：
    /// 与简单上传同理，覆盖同名文件是明令禁止的（REQ-12）。
    /// 注意 <c>itemPath</c> 用 `:/content` 形态的路径寻址，路径本身可能含非 ASCII，需转义。
    /// </summary>
    public async Task<OneDriveUploadSession> CreateUploadSessionAsync(
        string accessToken,
        string itemPath,
        string fileName,
        CancellationToken ct = default)
    {
        var normalized = itemPath.TrimStart('/');
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{GraphBaseUrl}/drive/root:/{Uri.EscapeDataString(normalized)}:/createUploadSession");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = JsonContent.Create(new
        {
            item = new Dictionary<string, object>
            {
                ["@microsoft.graph.conflictBehavior"] = "rename",
                ["name"] = fileName,
            },
        });

        using var response = await Http.SendAsync(request, ct);
        var json = await ReadJsonAsync(response, ct);
        var uploadUrl = ReadRequiredString(json, "uploadUrl");
        var expiration = ReadNullableString(json, "expirationDateTime");
        return new OneDriveUploadSession(
            uploadUrl,
            expiration is not null && DateTimeOffset.TryParse(expiration, out var parsed) ? parsed : null);
    }

    /// <summary>
    /// 按路径回读条目（REQ-14 登记上传结果用）。路径不存在时返回 null。
    /// 这里刻意**不带 $select**：issue #342 的教训是 `$select` 组合可能让服务端静默丢字段。
    /// </summary>
    public async Task<OneDrivePathItem?> GetItemByPathAsync(
        string accessToken,
        string itemPath,
        CancellationToken ct = default)
    {
        var normalized = itemPath.TrimStart('/');
        try
        {
            var json = await GetGraphJsonAsync(
                $"{GraphBaseUrl}/drive/root:/{Uri.EscapeDataString(normalized)}",
                accessToken, ct);
            return new OneDrivePathItem(
                ReadRequiredString(json, "id"),
                ReadString(json, "name", normalized),
                ReadNullableString(json, "size") is { } size && long.TryParse(size, out var parsed) ? parsed : ReadNullableLong(json, "size"),
                ReadNullableString(json, "file") ?? ReadMimeType(json),
                ReadParentPath(json),
                ReadIsFolder(json),
                ReadParentId(json));
        }
        catch (OneDriveGraphException exception) when (exception.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>目录判定：Graph 用 <c>folder</c> facet，盘根用 <c>root</c> facet。</summary>
    private static bool ReadIsFolder(JsonElement json)
        => json.TryGetProperty("folder", out _) || json.TryGetProperty("root", out _);

    private static string? ReadMimeType(JsonElement json)
        => json.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object
            ? ReadNullableString(file, "mimeType")
            : null;

    /// <summary>
    /// 按 id 回读条目（REQ-14 登记上传结果；id 来自上传完成响应，是权威标识）。
    /// 不存在返回 null。
    /// </summary>
    public async Task<OneDrivePathItem?> GetItemByIdAsync(
        string accessToken,
        string itemId,
        CancellationToken ct = default)
    {
        try
        {
            var json = await GetGraphJsonAsync(
                $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}",
                accessToken, ct);
            return new OneDrivePathItem(
                ReadRequiredString(json, "id"),
                ReadString(json, "name", itemId),
                ReadNullableLong(json, "size"),
                ReadMimeType(json),
                ReadParentPath(json),
                ReadIsFolder(json),
                ReadParentId(json));
        }
        catch (OneDriveGraphException exception) when (exception.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>读取 parentReference.id（用于核对条目确实落在声明的父目录下）。</summary>
    private static string? ReadParentId(JsonElement json)
        => json.TryGetProperty("parentReference", out var parent) && parent.ValueKind == JsonValueKind.Object
            ? ReadNullableString(parent, "id")
            : null;

    /// <summary>读取 parentReference.path（用于把条目定位回目录树）。</summary>
    private static string? ReadParentPath(JsonElement json)
    {
        if (!json.TryGetProperty("parentReference", out var parent) || parent.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var raw = ReadNullableString(parent, "path");
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        // Graph 形如 "/drive/root:/文档"，取冒号后的部分；根目录是 "/drive/root:"
        var marker = "/drive/root:";
        if (raw.StartsWith(marker, StringComparison.Ordinal))
        {
            var relative = raw[marker.Length..];
            return relative.Length == 0 ? "/" : relative;
        }

        return null;
    }

    /// <summary>
    /// 新建文件夹（REQ-15），返回新条目的 driveItem id。
    ///
    /// 端点必须是**父目录的 children** 形态：
    /// <list type="bullet">
    ///   <item>根目录：<c>POST /drive/root/children</c>；</item>
    ///   <item>子目录：<c>POST /drive/root:/{parent}:/children</c>。</item>
    /// </list>
    /// 缺 `:/children` 的形态（<c>POST /drive/root:/{parent}</c>）在真实账号上实测为
    /// **400 invalidRequest**，即「新建文件夹」必然失败——本条曾因此被打回（F-1），
    /// 故形态由 <c>OneDriveCreateFolderRealHttpTests</c> 对着真实 HTTP 守住。
    ///
    /// 冲突行为固定 `conflictBehavior = rename`：同名时由 Graph 自动改名为「名称 1」
    /// 而不是覆盖（REQ-12 / AC-12.2）。自动改名后**最终名称以服务端为准**，
    /// 调用方必须回读登记（见 <c>OneDriveWriteService.CreateFolderAsync</c>）。
    /// </summary>
    public async Task<string> CreateFolderAsync(
        string accessToken,
        string folderPath,
        string name,
        CancellationToken ct = default)
    {
        var normalized = folderPath.Trim().Trim('/');
        var endpoint = normalized.Length == 0
            ? $"{GraphBaseUrl}/drive/root/children"
            : $"{GraphBaseUrl}/drive/root:/{Uri.EscapeDataString(normalized)}:/children";

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        // 冲突行为用正式 instance attribute（带 @microsoft.graph. 前缀）：
        // 验收方现场实测的正是该形态（重名 → 201 自动改名为「名称 1」）。
        // 与 CreateUploadSessionAsync 的写法保持一致。
        request.Content = JsonContent.Create(new Dictionary<string, object>
        {
            ["name"] = name,
            ["folder"] = new { },
            // 同名时自动改名而不是覆盖（REQ-12 / AC-12.2）
            ["@microsoft.graph.conflictBehavior"] = "rename",
        });

        using var response = await Http.SendAsync(request, ct);
        var json = await ReadJsonAsync(response, ct);
        return ReadRequiredString(json, "id");
    }

    /// <summary>
    /// 生成分享链接（REQ-21）。个人版可用的 <c>scope</c> 为 <c>anonymous</c>；
    /// <c>expirationDateTime</c> 仅在调用方要求时才带上（V2 未验证前不假设平台支持）。
    /// </summary>
    public async Task<OneDriveShareLink> CreateShareLinkAsync(
        string accessToken,
        string itemId,
        OneDriveSharePermission permission,
        DateTimeOffset? expiration,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>
        {
            ["type"] = permission == OneDriveSharePermission.Edit ? "edit" : "view",
            ["scope"] = "anonymous",
        };
        if (expiration is { } expires)
        {
            body["expirationDateTime"] = expires.ToUniversalTime().ToString("o");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}/createLink");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = JsonContent.Create(body);

        using var response = await Http.SendAsync(request, ct);
        var json = await ReadJsonAsync(response, ct);
        return ReadShareLink(json);
    }

    /// <summary>撤销分享权限（REQ-21：就地撤销 / 我的分享撤销）。</summary>
    public async Task RevokeSharePermissionAsync(
        string accessToken,
        string itemId,
        string permissionId,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}/permissions/{Uri.EscapeDataString(permissionId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await Http.SendAsync(request, ct);
        // 404：权限已不存在，视为撤销成功（幂等）
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw CreateGraphException(response, string.Empty);
        }
    }

    /// <summary>列出条目的分享权限（REQ-21「我的分享」）。</summary>
    public async Task<IReadOnlyList<OneDriveShareLink>> ListSharePermissionsAsync(
        string accessToken,
        string itemId,
        CancellationToken ct = default)
    {
        var json = await GetGraphJsonAsync(
            $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}/permissions",
            accessToken, ct);

        var links = new List<OneDriveShareLink>();
        if (json.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray())
            {
                // 只保留「链接型」权限：个人版还会返回直接授予的权限项，那些没有 link 属性
                if (entry.TryGetProperty("link", out var link) && link.ValueKind == JsonValueKind.Object)
                {
                    links.Add(ReadShareLink(entry));
                }
            }
        }

        return links;
    }

    private static OneDriveShareLink ReadShareLink(JsonElement json)
    {
        var permissionId = ReadNullableString(json, "id");
        if (json.TryGetProperty("link", out var link) && link.ValueKind == JsonValueKind.Object)
        {
            return new OneDriveShareLink(
                ReadNullableString(link, "webUrl") ?? string.Empty,
                ReadNullableString(link, "type") ?? "view",
                permissionId,
                ReadNullableDateTimeOffset(json, "expirationDateTime"));
        }

        return new OneDriveShareLink(
            ReadNullableString(json, "webUrl") ?? string.Empty,
            "view",
            permissionId,
            ReadNullableDateTimeOffset(json, "expirationDateTime"));
    }

    private static DateTimeOffset? ReadNullableDateTimeOffset(JsonElement json, string propertyName)
        => json.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(property.GetString(), out var value)
                ? value
                : null;

    public async Task<string?> GetItemWebUrlAsync(string accessToken, string itemId, CancellationToken ct = default)
    {
        var json = await GetGraphJsonAsync(
            $"{GraphBaseUrl}/drive/items/{Uri.EscapeDataString(itemId)}?$select=id,webUrl",
            accessToken, ct);
        return ReadNullableString(json, "webUrl");
    }

    private HttpClient Http => _httpClientFactory.CreateClient(HttpClientName);

    /// <summary>只看响应头、不跟随跳转的客户端（取 302 Location 专用）。</summary>
    private HttpClient NoRedirectHttp => _httpClientFactory.CreateClient(NoRedirectHttpClientName);

    private string TokenEndpoint(string segment)
        => $"https://login.microsoftonline.com/{Uri.EscapeDataString(_tenant)}/oauth2/v2.0/{segment}";

    /// <summary>
    /// 只允许把 Bearer token 发往 Microsoft Graph 自己的主机。
    ///
    /// <c>@odata.nextLink</c> / <c>@odata.deltaLink</c> 是**服务器返回值**，且 deltaLink 会落库、
    /// 下轮同步再从库里读出来用。若不加校验，任何能影响该字段的路径（被篡改的响应、
    /// 被写入的游标、恶意测试替身）都能让后续请求把用户 token 带给任意主机。
    /// 这里对绝对 URL 做主机白名单校验，相对路径仍按 Graph 基址拼接。
    /// </summary>
    internal string ResolveGraphUrl(string url)
    {
        // 相对形式（含只有 query 的 "?$deltatoken=..."）按 Graph 基址拼接。
        // 注意 Uri.TryCreate 会把 "?x=1" 解析成绝对 URI（无主机），必须显式识别这种形态。
        if (string.IsNullOrEmpty(url) || url.StartsWith('/') || url.StartsWith('?'))
        {
            return GraphBaseUrl + (url.StartsWith('/') ? url : "/" + url);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var absolute) || string.IsNullOrEmpty(absolute.Host))
        {
            return GraphBaseUrl + "/" + url;
        }

        if (!string.Equals(absolute.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !AllowedGraphHosts.Contains(absolute.Host))
        {
            throw new OneDriveGraphException(
                0, null, $"Graph URL 主机不被允许：{absolute.Host}（可能被篡改的同步游标）");
        }

        return absolute.ToString();
    }

    /// <summary>
    /// 允许携带 token 的目标主机：**配置的 Graph 基址主机** + 登录域名。
    ///
    /// 由实际基址推导（而不是写死 graph.microsoft.com）是为了让本地假 Graph 服务也能被覆盖到，
    /// 同时不削弱安全属性：白名单仍然只有「一个内容主机 + 一个登录主机」，
    /// 攻击者域依然进不来（既有用例 `GetDeltaPage_WithUntrustedAbsoluteCursor_DoesNotSendRequest` 继续守着这一点）。
    /// </summary>
    private HashSet<string> AllowedGraphHosts => _allowedGraphHosts ??=
    [
        new Uri(_graphBaseUrl).Host,
        "login.microsoftonline.com",
    ];

    private HashSet<string>? _allowedGraphHosts;

    private async Task<JsonElement> GetGraphJsonAsync(string url, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await Http.SendAsync(request, ct);
        return await ReadJsonAsync(response, ct);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw CreateGraphException(response, body);
        }

        try
        {
            return JsonSerializer.Deserialize<JsonElement>(body, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new OneDriveGraphException(
                (int)response.StatusCode,
                null,
                $"Graph 响应不是有效 JSON：{exception.Message}");
        }
    }

    private static OneDriveGraphException CreateGraphException(HttpResponseMessage response, string body)
    {
        int? retryAfter = null;
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            retryAfter = Math.Max(1, (int)Math.Ceiling(delta.TotalSeconds));
        }
        else if (response.Headers.TryGetValues("Retry-After", out var values)
                 && int.TryParse(values.FirstOrDefault(), out var parsed))
        {
            retryAfter = parsed;
        }

        string detail = body.Length > 300 ? body[..300] : body;
        return new OneDriveGraphException(
            (int)response.StatusCode,
            retryAfter,
            $"Graph {(int)response.StatusCode}：{detail}");
    }

    private static OneDriveDeltaItem ReadDeltaItem(JsonElement entry)
    {
        var isRemoved = entry.TryGetProperty("@removed", out _);
        var isFolder = entry.TryGetProperty("folder", out _) || entry.TryGetProperty("root", out _);
        string? parentPath = null;
        string? parentId = null;
        if (entry.TryGetProperty("parentReference", out var parent)
            && parent.ValueKind == JsonValueKind.Object)
        {
            parentId = ReadNullableString(parent, "id");
            parentPath = ReadNullableString(parent, "path");
        }

        return new OneDriveDeltaItem(
            ReadRequiredString(entry, "id"),
            parentId,
            parentPath,
            ReadString(entry, "name", ""),
            isFolder,
            isRemoved,
            ReadNullableLong(entry, "size"),
            entry.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object
                ? ReadNullableString(file, "mimeType")
                : null,
            ReadNullableString(entry, "ctag"),
            ParseTimestamp(ReadNullableString(entry, "lastModifiedDateTime")));
    }

    private static DateTimeOffset ParseTimestamp(string? value)
        => DateTimeOffset.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : DateTimeOffset.UnixEpoch;

    private static string ReadRequiredString(JsonElement json, string propertyName)
    {
        if (json.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String)
        {
            var value = property.GetString();
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        throw new OneDriveGraphException(0, null, $"Graph 响应缺少字段 {propertyName}");
    }

    private static string ReadString(JsonElement json, string propertyName, string fallback)
        => json.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? fallback
            : fallback;

    private static string? ReadNullableString(JsonElement json, string propertyName)
        => json.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static long? ReadNullableLong(JsonElement json, string propertyName)
        => json.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt64(out var value)
            ? value
            : null;

    private static int ReadInt(JsonElement json, string propertyName, int fallback)
        => json.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out var value)
            ? value
            : fallback;
}
