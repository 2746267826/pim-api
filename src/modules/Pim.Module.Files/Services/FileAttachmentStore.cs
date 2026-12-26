using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Pim.Core.Exceptions;
using Pim.Core.Storage;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Abstractions;
using Pim.Module.Files.Providers.Google;
using Pim.Module.Files.Providers.Local;

namespace Pim.Module.Files.Services;

/// <summary>
/// <see cref="IFileAttachmentStore"/> 的通用实现（工单 05 / F1、F2）：
/// 附件按约定目录 <c>/PIM/{objectKey}</c> 存入用户的**默认账号**（≤4MB 简单上传），
/// 返回远端条目 id + 账号句柄作为后续读/删的定位；内容读取瞬态经过，不落盘。
///
/// 普通读取优先使用记录的账号。原绑定缺失或已断开时可按来源回退，
/// 永久清理也按同一规则保护仍可读取的引用。固定材料只使用原账号。
/// </summary>
public sealed class FileAttachmentStore(
    PimDbContext db,
    FileProviderSessionFactory sessions,
    ILogger<FileAttachmentStore>? logger = null,
    FileProviderSyncGate? syncGate = null,
    GoogleDriveClient? google = null,
    FileProviderTokenService? tokens = null) : IFileAttachmentStore, IBoundedFileAttachmentStore, IPermanentFileAttachmentStore
{
    /// <summary>附件在网盘中的根目录（与用户文件树区分开）。</summary>
    public const string AttachmentRoot = "/PIM";

    public async Task<FileAttachmentRef> StoreAsync(
        Guid userId,
        string objectKey,
        Stream content,
        string contentType,
        long sizeBytes,
        CancellationToken ct = default) =>
        await StoreAsync(userId, objectKey, content, contentType, sizeBytes,
            FileContentService.MaxSaveBytes, ct);

    public async Task<FileAttachmentRef> StoreAsync(
        Guid userId,
        string objectKey,
        Stream content,
        string contentType,
        long sizeBytes,
        long maxBytes,
        CancellationToken ct = default)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var provider = await LoadDefaultProviderAsync(userId, ct);
        var session = await sessions.OpenAsync(provider, ct);

        // 边读边计数：不能先全量读进内存再判上限，否则超大请求会在检查前吃光内存。
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw new DomainException(
                    5331,
                    $"附件超过 {maxBytes / 1024 / 1024}MB，请使用网盘客户端");
            }

            buffer.Write(chunk, 0, read);
        }

        // 附件目录（/PIM/...）不属于用户同步的文件树，因此这里只有路径、没有目录 id：
        // provider 自行决定用哪套坐标（Graph 按路径上传并自动补建目录，
        // Drive 按路径逐段解析/补建后再按父 id 上传）。
        var drivePath = AttachmentPath(objectKey);
        var lastSlash = drivePath.LastIndexOf('/');
        var fileName = lastSlash < 0 ? drivePath : drivePath[(lastSlash + 1)..];
        var directoryPath = lastSlash <= 0 ? "/" : drivePath[..lastSlash];
        var externalId = await session.Writer.CreateFileAsync(
            new RemoteFolderRef(null, directoryPath), fileName, buffer.ToArray(), contentType, ct);
        logger?.LogInformation(
            "Attachment stored: user {UserId}, account {ProviderId}, bytes {Bytes}",
            userId, provider.Id, buffer.Length);
        return new FileAttachmentRef(externalId, provider.Provider, provider.Id);
    }

    public async Task<Stream> OpenReadAsync(
        Guid userId,
        FileAttachmentRef reference,
        CancellationToken ct = default) =>
        await OpenReadAsync(userId, reference, FileContentService.MaxSaveBytes, ct);

    public async Task<Stream> OpenReadAsync(
        Guid userId,
        FileAttachmentRef reference,
        long maxBytes,
        CancellationToken ct = default)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        foreach (var provider in await CandidateProvidersAsync(
                     userId, reference, ct, fallbackForUnavailableBinding: true))
        {
            var session = await sessions.OpenAsync(provider, ct);
            try
            {
                var downloaded = await session.Content.DownloadSmallAsync(
                    reference.ObjectKey, maxBytes, ct);
                if (downloaded is not null)
                {
                    if (reference.RequireExactAccount)
                        await ValidateReferenceAsync(userId, reference, ct);
                    return new MemoryStream(downloaded.Bytes);
                }
            }
            catch (ProviderItemNotFoundException)
            {
                // 这个账号里没有该句柄，继续试下一个
            }
            catch (ProviderContentTooLargeException)
            {
                throw new DomainException(4006, "附件超过可读取大小上限");
            }
        }

        throw new DomainException(4006, "附件不存在");
    }

    /// <summary>
    /// 预授权直链。只对**真正免密**的直链返回 URL：
    /// Google 的 <c>webContentLink</c> 依赖浏览器持有对应 Google 账号的 Cookie，
    /// 在 <c>&lt;img&gt;</c> 这类内联场景会拿到登录页/403 —— 附件宁可走服务端代理
    /// （≤4MB，可靠），也不给一个时灵时不灵的链接。
    /// </summary>
    public async Task<string?> GetDirectLinkAsync(
        Guid userId,
        FileAttachmentRef reference,
        CancellationToken ct = default)
    {
        foreach (var provider in (await CandidateProvidersAsync(userId, reference, ct))
                     .Where(row => !string.Equals(row.Provider, "google", StringComparison.OrdinalIgnoreCase)))
        {
            var session = await sessions.OpenAsync(provider, ct);
            var link = await session.Content.GetDownloadUrlAsync(reference.ObjectKey, ct);
            if (link is not null)
            {
                return FileLinkSecurity.EnsureSecure(
                    link,
                    provider.Provider,
                    "附件直链",
                    allowRelative: string.Equals(provider.Provider, "local", StringComparison.OrdinalIgnoreCase),
                    logger);
            }
        }

        return null;
    }

    public async Task DeleteAsync(Guid userId, FileAttachmentRef reference, CancellationToken ct = default)
    {
        var candidates = await CandidateProvidersAsync(userId, reference, ct);
        if (candidates.Count == 0)
            throw new DomainException(40901, "附件原始存储账号当前不可用，无法确认删除结果");

        var deleted = false;
        foreach (var provider in candidates)
        {
            var session = await sessions.OpenAsync(provider, ct);
            try
            {
                // provider 实现把「远端已不存在」视为成功，不报错
                await session.Writer.DeleteItemAsync(reference.ObjectKey, ct);
                deleted = true;
            }
            catch (ProviderItemNotFoundException)
            {
                // Strict callers still verify the result on this same account.
            }

            if (reference.RequireExactAccount)
            {
                if (!await IsDeletedAsync(provider, session, reference.ObjectKey, ct))
                    throw new DomainException(40901, "原账号中的附件仍可用，无法确认删除结果");
                // The account may have disconnected while the provider call was in flight.
                await ValidateReferenceAsync(userId, reference, ct);
            }
        }

        if (deleted)
        {
            logger?.LogInformation("Attachment deleted: user {UserId}, object {ObjectKey}", userId, reference.ObjectKey);
        }
    }

    private async Task<bool> IsDeletedAsync(FileProviderEntity provider, IFileProviderSession session,
        string objectKey, CancellationToken ct)
    {
        // Google Drive still returns trashed items by ID. RemoteItem omits that flag.
        if (string.Equals(provider.Provider, GoogleFileProvider.Key, StringComparison.OrdinalIgnoreCase)
            && google is not null && tokens is not null)
        {
            var token = await tokens.GetAccessTokenAsync(provider.Id, ct);
            var file = await google.GetFileAsync(token, objectKey, ct);
            return file is null || (file.Id == objectKey && file.Trashed);
        }

        return await session.Content.GetItemAsync(objectKey, ct) is null;
    }

    public Task ValidateReferenceAsync(Guid userId, FileAttachmentRef reference, CancellationToken ct = default) =>
        RequireConnectedProviderAsync(userId, reference, ct);

    private async Task<FileProviderEntity> RequireConnectedProviderAsync(
        Guid userId, FileAttachmentRef reference, CancellationToken ct)
    {
        if (userId == Guid.Empty || reference.ProviderId is not { } providerId || providerId == Guid.Empty ||
            string.IsNullOrWhiteSpace(reference.ProviderKey) || string.IsNullOrWhiteSpace(reference.ObjectKey))
            throw new DomainException(40901, "附件缺少原始存储账号或对象标识，无法核实来源");

        var provider = await db.Set<FileProviderEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == providerId && x.UserId == userId && x.Status == "connected", ct);
        if (provider is null || !string.Equals(provider.Provider, reference.ProviderKey, StringComparison.OrdinalIgnoreCase))
            throw new DomainException(40901, "附件的原始存储账号与当前用户或来源不匹配");
        return provider;
    }

    public Task ValidatePurgeAsync(Guid userId, FileAttachmentRef reference,
        IReadOnlyCollection<Guid> purgingLogIds, CancellationToken ct = default) =>
        ProcessPurgeAsync(userId, reference, purgingLogIds, validateOnly: true, ct);

    public Task PurgeAsync(Guid userId, FileAttachmentRef reference,
        IReadOnlyCollection<Guid> purgingLogIds, CancellationToken ct = default) =>
        ProcessPurgeAsync(userId, reference, purgingLogIds, validateOnly: false, ct);

    private async Task ProcessPurgeAsync(Guid userId, FileAttachmentRef reference,
        IReadOnlyCollection<Guid> purgingLogIds, bool validateOnly, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (userId == Guid.Empty || db.CurrentUserId is { } current && current != userId)
            throw new DomainException(40301, "笔记附件的所属用户不匹配");
        if (reference.ProviderId is not { } providerId || providerId == Guid.Empty
            || string.IsNullOrWhiteSpace(reference.ProviderKey) || string.IsNullOrWhiteSpace(reference.ObjectKey))
            throw new DomainException(40901, "笔记附件缺少原文件账号或条目标识，无法核实永久清理范围");

        var gateHeld = false;
        try
        {
            // AdvisoryLock clears its tracker on every attempt. The caller still needs its
            // tracked note intent, log rows and attachment handles for the final commit.
            await using var files = new PimDbContext((DbContextOptions<PimDbContext>)db.GetService<IDbContextOptions>());
            // Account lookup for deletion is exact. The other connected IDs are only
            // needed to decide whether a legacy reader can fall back to this account.
            var connected = await files.Set<FileProviderEntity>().AsNoTracking()
                .Where(row => row.UserId == userId && row.Status == "connected")
                .Select(row => new FileProviderEntity
                {
                    Id = row.Id, UserId = row.UserId, Provider = row.Provider, Status = row.Status
                }).ToListAsync(ct);
            var provider = connected.SingleOrDefault(row => row.Id == providerId);
            if (provider is null)
                throw new DomainException(5322, "笔记附件的原文件账号已断开或授权失效，请重新连接原账号后重试");
            if (!string.Equals(provider.Provider, reference.ProviderKey, StringComparison.OrdinalIgnoreCase))
                throw new DomainException(40901, "笔记附件的原账号与文件来源不匹配，请核实绑定后重试");

            FileAttachmentPurgeScope CreateScope() => new(files, provider, connected, reference.ObjectKey, purgingLogIds);
            if (provider.Provider != LocalFileProvider.Key)
            {
                if (await CreateScope().InspectAsync(ct) is null) return;
                // Both cloud writers move items to source trash and can treat 404 as success.
                // Neither that response nor an absent sync row proves permanent removal.
                var source = provider.Provider switch
                {
                    "onedrive" => "OneDrive",
                    "google" => "Google Drive",
                    _ => "外部文件来源"
                };
                throw new DomainException(40901,
                    $"{source} 尚未提供笔记附件的永久清理回执，无法确认清理，已保留笔记和附件记录");
            }

            if (provider.Id != LocalFileProvider.IdFor(userId)
                || await sessions.OpenAsync(provider, ct) is not ILocalAttachmentPurger local)
                throw new DomainException(40901, "无法核实笔记附件的内置存储账号，请核对来源后重试");
            if (syncGate is not null)
            {
                gateHeld = syncGate.TryEnter(providerId);
                if (!gateHeld) throw new DomainException(5335, "附件所在的文件账号正在同步或清理，请稍后重试");
            }

            var stamp = await AdvisoryLock.RunAsync(files, FileRecycleLock.KeyFor(userId, provider.Id), async () =>
            {
                var scope = CreateScope();
                var staged = await local.StageAttachmentPurgeAsync(
                    reference.ObjectKey, scope.InspectAsync, validateOnly, ct);
                if (staged is not null) await scope.DeleteIndexAsync(ct);
                return staged;
            }, ct);
            if (stamp is not null)
                await local.CompleteAttachmentPurgeAsync(reference.ObjectKey, stamp, ct);
        }
        catch (Exception error) when (error is DbException or DbUpdateException or RetryLimitExceededException or TimeoutException)
        {
            throw new DomainException(50301, "笔记附件的引用核对或文件索引清理未能提交，请稍后重试");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or ProviderCapabilityNotSupportedException)
        {
            throw new DomainException(50301, "内置存储的笔记附件目录或文件读写失败，请检查存储后重试");
        }
        finally
        {
            if (gateHeld) syncGate!.Exit(providerId);
        }
    }

    /// <summary>objectKey（<c>quick-notes/{userId}/{id}/{name}</c>）映射为网盘路径 <c>/PIM/{objectKey}</c>。</summary>
    public static string AttachmentPath(string objectKey)
        => AttachmentRoot + "/" + objectKey.TrimStart('/');

    private async Task<FileProviderEntity> LoadDefaultProviderAsync(Guid userId, CancellationToken ct)
        => await FileProviderLookup.FindDefaultAsync(db, userId, ct: ct)
           ?? throw new DomainException(5320, "尚未绑定网盘账号，附件功能不可用");

    /// <summary>
    /// 固定材料在实际读删时重新解析原账号，避免预检后失效的绑定触发回退。
    /// </summary>
    private async Task<IReadOnlyList<FileProviderEntity>> CandidateProvidersAsync(
        Guid userId,
        FileAttachmentRef reference,
        CancellationToken ct,
        bool fallbackForUnavailableBinding = false)
    {
        if (reference.RequireExactAccount)
            return [await RequireConnectedProviderAsync(userId, reference, ct)];

        var query = db.Set<FileProviderEntity>().Where(row => row.UserId == userId && row.Status == "connected");
        if (!fallbackForUnavailableBinding && reference.ProviderId is { } accountId)
            query = query.Where(row => row.Id == accountId);
        var connected = await query
            .OrderByDescending(row => row.IsDefault)
            .ThenBy(row => row.CreatedAt)
            .ToListAsync(ct);

        return ReadCandidates(connected, reference.ProviderId, reference.ProviderKey);
    }

    internal static IReadOnlyList<FileProviderEntity> ReadCandidates(
        IReadOnlyList<FileProviderEntity> connected, Guid? accountId, string? providerKey)
    {
        if (accountId is { } id && connected.FirstOrDefault(row => row.Id == id) is { } exact)
            return [exact];

        // Missing bindings and pre-account handles both fall back to the connected
        // accounts of this provider. An empty provider name can match any account.
        return connected.Where(row => string.IsNullOrWhiteSpace(providerKey)
            || string.Equals(row.Provider, providerKey, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
