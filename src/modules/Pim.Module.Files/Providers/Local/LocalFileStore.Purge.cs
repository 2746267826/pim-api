using Pim.Core.Exceptions;
using Pim.Infrastructure.Storage;

namespace Pim.Module.Files.Providers.Local;

// This stamp lives in the catalog, outside the database transaction that can roll back
// after the first physical delete. It also binds retries to the originally verified scope.
public sealed record LocalFilePurgeStamp(Guid ItemId, DateTimeOffset DeletedAt, string ScopeHash);

public sealed partial class LocalFileStore
{
    public Task<HashSet<string>> GetPendingPurgeIdsAsync(Guid userId, Guid providerId,
        CancellationToken ct = default) =>
        TransactionAsync(userId, providerId, entries => Task.FromResult(entries.Values
            .Where(entry => entry.PendingPurge is not null)
            .Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal)), false, ct);

    public Task<IReadOnlyList<string>> PurgeTrashedAsync(Guid userId, Guid providerId, string id,
        CancellationToken ct = default) =>
        PurgeTrashedAsync(userId, providerId, id, static (_, _) => Task.CompletedTask, ct);

    public Task<IReadOnlyList<string>> PurgeTrashedAsync(Guid userId, Guid providerId, string id,
        Func<IReadOnlyList<string>, CancellationToken, Task> deleteBlobs,
        CancellationToken ct = default) =>
        PurgeCoreAsync(userId, providerId, id, null, deleteBlobs, ct);

    /// <summary>
    /// Validate the exact source members and their business references under files.lock.
    /// Keep the marked handles until the caller's metadata and receipts have committed.
    /// </summary>
    public Task<IReadOnlyList<string>> StagePurgeAsync(Guid userId, Guid providerId, string id,
        Func<IReadOnlyList<LocalFileEntry>, CancellationToken, Task<LocalFilePurgeStamp>> validate,
        CancellationToken ct = default) =>
        PurgeCoreAsync(userId, providerId, id, validate, async (keys, token) =>
        {
            foreach (var key in keys)
                await Binaries.DeleteAsync(userId, ManagedBinaryStore.Files, providerId, key, token);
        }, ct);

    private Task<IReadOnlyList<string>> PurgeCoreAsync(Guid userId, Guid providerId, string id,
        Func<IReadOnlyList<LocalFileEntry>, CancellationToken, Task<LocalFilePurgeStamp>>? validate,
        Func<IReadOnlyList<string>, CancellationToken, Task> deleteBlobs, CancellationToken ct) =>
        TransactionAsync<IReadOnlyList<string>>(userId, providerId, async entries =>
        {
            if (id == RootId) throw new DomainException(5337, "不能永久删除内置存储根目录");
            if (!entries.TryGetValue(id, out var item))
            {
                if (validate is null) return [];
                throw new DomainException(40901, "内置存储中缺少回收项，无法核实清理范围");
            }

            var ids = PurgeMembers(entries, item);
            var members = ids.Select(key => entries[key]).ToArray();
            var stamp = validate is null
                ? new LocalFilePurgeStamp(Guid.Empty, item.ModifiedAt, item.Id)
                : await validate(members, ct);
            if (members.Any(entry => entry.PendingPurge != item.PendingPurge)
                || item.PendingPurge is not null && item.PendingPurge != stamp
                || entries.Values.Any(entry => entry.PendingPurge == stamp && !ids.Contains(entry.Id)))
                throw new DomainException(40901, "待清理的文件范围已变化，请核实原回收组");

            var referenced = await ReferencedBlobsAsync(userId,
                entries.Values.Where(entry => !ids.Contains(entry.Id)), ct);
            var keys = members.Where(entry => entry.BlobKey is not null)
                .Select(entry => entry.BlobKey!)
                .Except(referenced, StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();

            // This checkpoint must precede the first unlink. Reopening after an I/O error,
            // cancellation or database rollback must never expose a partly deleted tree.
            if (item.PendingPurge is null)
            {
                foreach (var member in members)
                    entries[member.Id] = member with { PendingPurge = stamp };
                await SaveCatalogAsync(userId, entries, ct);
            }
            await deleteBlobs(keys, ct);
            if (validate is null)
            {
                RemovePurgeMembers(entries, ids);
                await SaveCatalogAsync(userId, entries, ct);
            }
            return keys;
        }, false, ct);

    private async Task<HashSet<string>> ReferencedBlobsAsync(Guid userId,
        IEnumerable<LocalFileEntry> retained, CancellationToken ct)
    {
        var referenced = retained.Where(entry => entry.BlobKey is not null)
            .Select(entry => entry.BlobKey!)
            .ToHashSet(StringComparer.Ordinal);
        await LocalFileGrants.AddPendingUploadReferencesAsync(
            Binaries, userId, referenced, _clock.GetUtcNow(), ct);
        return referenced;
    }

    /// <summary>Only a committed receipt for this root and generation may retire its handles.</summary>
    public Task CompletePurgeAsync(Guid userId, Guid providerId, Guid itemId, DateTimeOffset deletedAt,
        CancellationToken ct = default) =>
        TransactionAsync(userId, providerId, async entries =>
        {
            var ids = entries.Values
                .Where(entry => entry.PendingPurge is { } stamp
                    && stamp.ItemId == itemId && stamp.DeletedAt == deletedAt)
                .Select(entry => entry.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (ids.Count == 0) return false;
            RemovePurgeMembers(entries, ids);
            await SaveCatalogAsync(userId, entries, ct);
            return true;
        }, false, ct);

    private Task SaveCatalogAsync(Guid userId, Dictionary<string, LocalFileEntry> entries, CancellationToken ct) =>
        SaveJsonAsync(Path.Combine(Binaries.AccountDirectory(userId), "files-catalog.json"), entries, ct);

    private static HashSet<string> PurgeMembers(
        IReadOnlyDictionary<string, LocalFileEntry> entries, LocalFileEntry root)
    {
        if (!root.Trashed) throw new DomainException(40901, "文件不在回收站，不能永久删除");
        if (root.IsFolder && !Guid.TryParseExact(root.TrashGroup, "N", out _))
            throw new DomainException(5341, "内置文件夹缺少可核实的删除组标识，无法安全清理子项");

        var children = entries.Values.ToLookup(entry => entry.ParentId, StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        var queue = new Queue<LocalFileEntry>();
        queue.Enqueue(root);
        while (queue.TryDequeue(out var parent))
        {
            foreach (var child in children[parent.Id])
            {
                if (!child.Trashed || !parent.IsFolder || child.Id == RootId)
                    throw new DomainException(40901, "文件目录存在未回收或异常的子项，请核实后重试");
                // An earlier, independent deletion retains its own entire subtree.
                if (child.TrashGroup != root.TrashGroup) continue;
                if (!ids.Add(child.Id)) throw new InvalidDataException("Invalid local file hierarchy");
                queue.Enqueue(child);
            }
        }
        if (root.TrashGroup is not null && entries.Values.Any(entry =>
                entry.TrashGroup == root.TrashGroup && !ids.Contains(entry.Id)))
            throw new DomainException(40901, "请选择完整的回收组，从同次回收的上级文件夹清理");
        return ids;
    }

    private static void RemovePurgeMembers(Dictionary<string, LocalFileEntry> entries, IReadOnlySet<string> ids)
    {
        if (ids.Contains(RootId) || ids.Any(key => !entries[key].Trashed))
            throw new DomainException(40901, "待清理条目已变化，请核实回收组");
        var detached = entries.Values.Where(entry => entry.ParentId is not null
            && ids.Contains(entry.ParentId) && !ids.Contains(entry.Id)).ToArray();
        foreach (var child in detached)
        {
            if (!child.Trashed) throw new DomainException(40901, "文件目录内仍有未回收条目");
            entries[child.Id] = child with { TrashPath = PathOf(entries, child), ParentId = null };
        }
        foreach (var key in ids) entries.Remove(key);
    }
}
