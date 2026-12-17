namespace Pim.Module.Files.Services;

internal sealed record ProviderUrlValidation(
    bool IsSecure,
    string? Host,
    string? Reason);

/// <summary>
/// 云盘预授权 URL 的统一出站规则：绝对地址必须 HTTPS 且不能携带 userinfo；
/// 只有内置存储允许同源相对地址。错误/日志只保留主机名，不包含签名查询串。
/// </summary>
internal static class ProviderUrlSecurity
{
    public static ProviderUrlValidation Validate(string? rawUrl, bool allowRelative)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return new ProviderUrlValidation(false, null, "地址为空");
        }

        if (allowRelative && IsSameOriginRelative(rawUrl))
        {
            return new ProviderUrlValidation(true, "same-origin", null);
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            return new ProviderUrlValidation(false, null, "地址格式无效");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return new ProviderUrlValidation(false, uri.Host, "地址包含账号或密码");
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return new ProviderUrlValidation(false, uri.Host, "必须使用 HTTPS");
        }

        return new ProviderUrlValidation(true, uri.Host, null);
    }

    /// <summary>
    /// 只接受真正的同源相对路径。浏览器把 <c>//host</c> 和 <c>/\host</c> 都当作
    /// 协议相对地址（会跳到外部主机），因此两者都必须拒绝。
    /// </summary>
    private static bool IsSameOriginRelative(string rawUrl)
        => rawUrl.Length > 1
            && rawUrl[0] == '/'
            && rawUrl[1] is not '/' and not '\\';
}
