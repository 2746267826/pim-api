using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Storage;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Abstractions;
using Pim.Module.Files.Providers.Local;

namespace Pim.Module.Files.Services;

public sealed record StorageSnapshotDto(
    Guid ProviderId,
    string Provider,
    string AccountName,
    string MeasurementScope,
    long? UsedBytes,
    long? QuotaBytes,
    long? RemainingBytes,
    long? ReservedBytes,
    long? AllocatableBytes,
    int? ObjectCount,
    int? ObjectQuota,
    DateTimeOffset? RefreshedAt,
    StorageUsageBreakdown? Breakdown,
    string State,
    string? VerificationIssue,
    long? OverLimitBytes,
    long? DriveBytes,
    long? TrashBytes,
    string? QuotaState);

public sealed record AccountStorageAdminDto(Guid UserId, string AccountName, AccountStorageUsage Usage);
public sealed record StorageQuotaOperationDto(AccountStorageUsage Usage, bool OperationApplied);

/// <summary>Last confirmed snapshots are isolated to one PIM user and one provider account.</summary>
public sealed class FileProviderStorageSnapshotCache
{
    private readonly ConcurrentDictionary<StorageSnapshotKey, StorageSnapshotDto> _snapshots = new();

    public bool TryGet(Guid userId, Guid providerId, string identity, out StorageSnapshotDto snapshot) =>
        _snapshots.TryGetValue(new(userId, providerId, identity), out snapshot!);

    public void Set(Guid userId, Guid providerId, string identity, StorageSnapshotDto snapshot) =>
        _snapshots[new(userId, providerId, identity)] = snapshot;

    private readonly record struct StorageSnapshotKey(Guid UserId, Guid ProviderId, string Identity);
}

public sealed class FileProviderStorageService(PimDbContext db, ICurrentUserService currentUser,
    ManagedBinaryStore binaries, LocalFileStore localFiles, IFileProviderFactory providers,
    FileProviderTokenService tokens, FileProviderStorageSnapshotCache cache,
    ILogger<FileProviderStorageService> logger)
{
    public async Task<StorageSnapshotDto> GetAsync(Guid providerId, CancellationToken ct = default)
    {
        var userId = CurrentUserId();
        var provider = await OwnedAsync(userId, providerId, ct);
        var identity = Identity(provider);
        try
        {
            if (provider.Provider == LocalFileProvider.Key)
            {
                var usage = await GetLocalUsageAsync(userId, providerId, ct);
                var snapshot = LocalSnapshot(providerId, provider.AccountName, usage);
                if (usage.VerificationIssue is null)
                {
                    cache.Set(userId, providerId, identity, snapshot);
                    return snapshot;
                }
                if (cache.TryGet(userId, providerId, identity, out var previous))
                    return previous with
                    {
                        State = "stale",
                        VerificationIssue = usage.VerificationIssue,
                        RemainingBytes = null,
                        AllocatableBytes = null
                    };
                return snapshot;
            }

            if (provider.Status != "connected")
                throw new DomainException(5321, "文件来源授权尚未连接，请先重新连接后刷新容量");
            var context = new FileProviderContext(provider.Id, userId, provider.Provider, provider.ClientId,
                provider.DriveId, provider.AccountId, tokenCt => tokens.GetAccessTokenAsync(provider.Id, tokenCt));
            var storage = providers.Get(provider.Provider).CreateStorageReader(context);
            if (storage is null)
                throw new DomainException(5323, "该文件来源不支持容量查询");
            var remote = await storage.ReadStorageAsync(context, ct);
            var remaining = remote.RemainingBytes ?? (remote.UsedBytes is long used && remote.QuotaBytes is long quota
                ? Math.Max(0, quota - used) : null);
            var remoteSnapshot = new StorageSnapshotDto(providerId, provider.Provider,
                provider.AccountName ?? provider.Provider, remote.MeasurementScope, remote.UsedBytes,
                remote.QuotaBytes, remaining, null, null, null, null, DateTimeOffset.UtcNow, null,
                "connected", null, OverLimit(remote.UsedBytes, remote.QuotaBytes),
                remote.DriveBytes, remote.TrashBytes, remote.QuotaState);
            cache.Set(userId, providerId, identity, remoteSnapshot);
            return remoteSnapshot;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning(error,
                "Storage capacity refresh failed for provider {ProviderId} and user {UserId} ({ProviderKey})",
                provider.Id, userId, provider.Provider);
            if (cache.TryGet(userId, providerId, identity, out var previous))
                return previous with { State = "stale", VerificationIssue = ErrorMessage(error) };
            return new(providerId, provider.Provider, provider.AccountName ?? provider.Provider,
                DefaultScope(provider.Provider), null, null, null, null, null, null, null, null, null,
                "error", ErrorMessage(error), null, null, null, null);
        }
    }

    public async Task<AccountStorageAdminDto> GetAdminAsync(Guid targetUserId, CancellationToken ct)
    {
        var actorId = CurrentUserId();
        await EnsureActiveAdminAsync(actorId, ct);
        var target = await FindTargetAsync(targetUserId, ct);
        var usage = await GetLocalUsageAsync(targetUserId, LocalFileProvider.IdFor(targetUserId), ct);
        await EnsureActiveAdminAsync(actorId, ct);
        return new(targetUserId, target.DisplayName ?? target.Username ?? target.Email, usage);
    }

    public async Task<StorageQuotaOperationDto> ChangeAdminAsync(Guid targetUserId,
        StorageQuotaChange change, CancellationToken ct)
    {
        var actorId = CurrentUserId();
        await EnsureActiveAdminAsync(actorId, ct);
        _ = await FindTargetAsync(targetUserId, ct);
        await EnsureActiveAdminAsync(actorId, ct);
        var result = await localFiles.TransactionAsync(targetUserId, LocalFileProvider.IdFor(targetUserId),
            entries => binaries.ManageQuotaAsync(targetUserId, actorId, change.OperationId, change,
                async token =>
                {
                    await EnsureActiveAdminAsync(actorId, token);
                    _ = await FindTargetAsync(targetUserId, token);
                }, ct, LocalKinds(entries, LocalFileProvider.IdFor(targetUserId))), false, ct);
        return new(result.Usage, result.OperationApplied == true);
    }

    public async Task<StorageQuotaOperationDto> GetAdminOperationAsync(Guid targetUserId, Guid operationId,
        CancellationToken ct)
    {
        var actorId = CurrentUserId();
        await EnsureActiveAdminAsync(actorId, ct);
        _ = await FindTargetAsync(targetUserId, ct);
        var result = await localFiles.TransactionAsync(targetUserId, LocalFileProvider.IdFor(targetUserId),
            entries => binaries.ManageQuotaAsync(targetUserId, actorId, operationId, null,
                token => EnsureActiveAdminAsync(actorId, token), ct,
                LocalKinds(entries, LocalFileProvider.IdFor(targetUserId))), false, ct);
        return new(result.Usage, result.OperationApplied == true);
    }

    private async Task EnsureActiveAdminAsync(Guid actorId, CancellationToken ct)
    {
        var activeAdmin = await db.Users.AsNoTracking().AnyAsync(user => user.Id == actorId && user.IsActive
            && user.Role == AdminBootstrap.AdminRole, ct);
        if (!activeAdmin) throw new DomainException(40301, "管理员权限已失效，请重新登录后重试");
    }

    private async Task<(string? DisplayName, string? Username, string Email)> FindTargetAsync(
        Guid targetUserId, CancellationToken ct)
    {
        var target = await db.Users.AsNoTracking().Where(user => user.Id == targetUserId)
            .Select(user => new { user.DisplayName, user.Username, user.Email })
            .SingleOrDefaultAsync(ct);
        if (target is null) throw new DomainException(40401, "目标账号不存在");
        return (target.DisplayName, target.Username, target.Email);
    }

    private async Task<AccountStorageUsage> GetLocalUsageAsync(Guid userId, Guid providerId, CancellationToken ct)
    {
        try
        {
            return await localFiles.TransactionAsync(userId, providerId,
                entries => binaries.GetAccountUsageAsync(userId, LocalKinds(entries, providerId), ct), false, ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                     InvalidDataException or DomainException)
        {
            var lowerBound = await binaries.GetAccountUsageAsync(userId, new Dictionary<string, StorageObjectKind>(), ct);
            return lowerBound with
            {
                VerificationIssue = lowerBound.VerificationIssue ??
                    "内置文件目录索引无法读取，已核实用量为下界，请修复目录索引后重试"
            };
        }
    }

    private static IReadOnlyDictionary<string, StorageObjectKind> LocalKinds(
        IReadOnlyDictionary<string, LocalFileEntry> entries, Guid providerId) => entries.Values
        .Where(entry => !entry.IsFolder && entry.BlobKey is not null)
            .GroupBy(entry => entry.BlobKey!, StringComparer.Ordinal)
            .ToDictionary(group => providerId.ToString("D") + "/" + group.Key, group =>
            {
                var references = group.ToArray();
                if (references.All(entry => entry.Trashed)) return StorageObjectKind.Recycled;
                return references.Length > 1 ? StorageObjectKind.Shared : StorageObjectKind.File;
            }, StringComparer.Ordinal);

    private async Task<FileProviderEntity> OwnedAsync(Guid userId, Guid providerId, CancellationToken ct) =>
        await db.Set<FileProviderEntity>().AsNoTracking()
            .SingleOrDefaultAsync(provider => provider.Id == providerId && provider.UserId == userId, ct)
        ?? throw new DomainException(5104, "文件来源不存在");

    private Guid CurrentUserId() => currentUser.UserId ?? throw new DomainException(40101, "请先登录");

    private static StorageSnapshotDto LocalSnapshot(Guid providerId, string? accountName, AccountStorageUsage usage) =>
        new(providerId, LocalFileProvider.Key, accountName ?? "内置存储（服务器）", "pim-server-account",
            usage.UsedBytes, usage.QuotaBytes, usage.RemainingBytes, usage.ReservedBytes, usage.AllocatableBytes,
            usage.ObjectCount, usage.ObjectQuota, usage.RefreshedAt, usage.Breakdown,
            usage.VerificationIssue is null ? "connected" : "incomplete", usage.VerificationIssue,
            OverLimit(usage.UsedBytes, usage.QuotaBytes), null, null, null);

    private static long? OverLimit(long? used, long? quota) =>
        used is long usedValue && quota is long quotaValue ? Math.Max(0, usedValue - quotaValue) : null;

    private static string DefaultScope(string provider) => provider switch
    {
        LocalFileProvider.Key => "pim-server-account",
        "google" => "google-account",
        "onedrive" => "onedrive-drive",
        _ => "provider-account"
    };

    private static string ErrorMessage(Exception error) => error switch
    {
        DomainException domain => domain.Message,
        _ => "容量刷新失败，保留上次确认数据；请检查网络和授权后重试"
    };

    private static string Identity(FileProviderEntity provider) =>
        string.Join("|", provider.Provider, provider.ClientId ?? string.Empty,
            provider.DriveId ?? string.Empty, provider.AccountId ?? string.Empty);
}
