using Microsoft.Extensions.Logging;
using Pim.Core.Exceptions;

namespace Pim.Module.Files.Services;

/// <summary>
/// Q04：下载、缩略图和预览直链会经服务端 302 或 JSON 交给浏览器；
/// 远程来源必须是 HTTPS，内置存储允许同源相对地址。日志与错误不包含签名查询串。
/// </summary>
public static class FileLinkSecurity
{
    public const int InsecureLinkCode = 5347;

    public static string EnsureSecure(
        string? rawUrl,
        string providerKey,
        string linkPhase,
        bool allowRelative,
        ILogger? logger = null)
    {
        var validation = ProviderUrlSecurity.Validate(rawUrl, allowRelative);
        if (validation.IsSecure)
        {
            return rawUrl!;
        }

        logger?.LogWarning(
            "Cloud file link rejected before returning to browser: provider={ProviderKey} phase={LinkPhase} host={Host} reason={Reason}",
            providerKey,
            linkPhase,
            validation.Host ?? "<invalid>",
            validation.Reason);

        throw new DomainException(
            InsecureLinkCode,
            $"网盘返回的{linkPhase}地址必须使用 HTTPS 或同源相对地址（{providerKey}）：{validation.Reason}。已阻止跳转。");
    }
}
