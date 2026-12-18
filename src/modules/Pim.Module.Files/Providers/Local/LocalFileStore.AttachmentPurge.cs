using Pim.Core.Exceptions;
using Pim.Infrastructure.Storage;

namespace Pim.Module.Files.Providers.Local;

internal sealed record LocalAttachmentEvidence(string? Sha256, bool Indexed);

internal interface ILocalAttachmentPurger
{
    Task<LocalFilePurgeStamp?> StageAttachmentPurgeAsync(string id,
        Func<CancellationToken, Task<LocalAttachmentEvidence?>> inspect, bool validateOnly, CancellationToken ct);
    Task CompleteAttachmentPurgeAsync(string id, LocalFilePurgeStamp stamp, CancellationToken ct);
}

public sealed partial class LocalFileStore
{
    // AI attachments can be live or already trashed. Their stable handle authorizes one
    // file only, even if a containing folder was subsequently moved to the recycle bin.
    internal Task<LocalFilePurgeStamp?> StageAttachmentPurgeAsync(Guid userId, Guid providerId, string id,
        Func<CancellationToken, Task<LocalAttachmentEvidence?>> inspect, bool validateOnly, CancellationToken ct) =>
        TransactionAsync<LocalFilePurgeStamp?>(userId, providerId, async entries =>
        {
            if (!Guid.TryParseExact(id, "N", out var handle) || handle.ToString("N") != id || handle == Guid.Empty)
                throw new DomainException(40901, "笔记附件的内置存储标识无效，请核对原始记录");

            var evidence = await inspect(ct);
            entries.TryGetValue(id, out var item);
            if (evidence is null)
            {
                if (item?.PendingPurge is not null)
                    throw new DomainException(40901, "清理中的笔记附件出现其他引用，请核实后重试");
                return null;
            }

            // Both AI stores persist a SHA-256 before uploading. It pins the bytes even
            // when a file was edited in place or a retry follows catalog retirement.
            if (evidence.Sha256 is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit))
                throw new DomainException(40901, "调用记录缺少有效的笔记附件内容摘要，无法核实原件与清理结果");
            var blobPath = Binaries.ObjectPath(userId, ManagedBinaryStore.Files, providerId, digest);
            if (item is null)
            {
                // A retry after catalog retirement must still be able to verify local state.
                // Do not mistake an unavailable catalog or a stranded exclusive blob for success.
                if (evidence.Indexed || !File.Exists(Path.Combine(Binaries.AccountDirectory(userId), "files-catalog.json"))
                    || BlobExists(blobPath) && !await IsSharedAsync(entries, id, userId, digest, ct))
                    throw new DomainException(40901, "内置存储缺少笔记附件目录项，无法核实文件与索引的清理结果");
                return null;
            }

            if (item.Id != id || item.IsFolder || item.BlobKey is null || entries.Values.Any(row => row.ParentId == id))
                throw new DomainException(40901, "笔记附件的内置存储条目异常，请核对后重试");
            if (item.BlobKey != digest)
                throw new DomainException(40901, "内置存储中的笔记附件内容已变化，请核对原件后重试");

            var stamp = AttachmentStamp(item);
            if (item.PendingPurge is not null && (!item.Trashed || item.PendingPurge != stamp))
                throw new DomainException(40901, "笔记附件已在其他文件清理任务中，请在该任务完成后重试");
            if (validateOnly) return null;

            var shared = await IsSharedAsync(entries, id, userId, digest, ct);
            if (item.PendingPurge is null)
            {
                entries[id] = item with { Trashed = true, PendingPurge = stamp };
                await SaveCatalogAsync(userId, entries, ct);
            }

            if (!shared)
                await Binaries.DeleteAsync(userId, ManagedBinaryStore.Files, providerId, digest, ct);
            return stamp;
        }, false, ct);

    // Only retire this exact handle after the corresponding file_items transaction commits.
    internal Task CompleteAttachmentPurgeAsync(Guid userId, Guid providerId, string id,
        LocalFilePurgeStamp stamp, CancellationToken ct) =>
        TransactionAsync(userId, providerId, async entries =>
        {
            if (!entries.TryGetValue(id, out var item))
            {
                if (!File.Exists(Path.Combine(Binaries.AccountDirectory(userId), "files-catalog.json")))
                    throw new DomainException(40901, "笔记附件的内置存储目录不可用，请检查存储后重试");
                return false;
            }
            if (!item.Trashed || item.Id != id || item.BlobKey is null
                || item.PendingPurge != stamp || AttachmentStamp(item) != stamp)
                throw new DomainException(40901, "笔记附件的清理状态已变化，请核实后重试");
            // A second purge may have retired the last other handle while the database
            // transaction committed. Recheck any surviving blob under files.lock.
            if (BlobExists(Binaries.ObjectPath(userId, ManagedBinaryStore.Files, providerId, item.BlobKey))
                && !await IsSharedAsync(entries, id, userId, item.BlobKey, ct))
                await Binaries.DeleteAsync(userId, ManagedBinaryStore.Files, providerId, item.BlobKey, ct);
            entries.Remove(id);
            await SaveCatalogAsync(userId, entries, ct);
            return true;
        }, false, ct);

    private static LocalFilePurgeStamp AttachmentStamp(LocalFileEntry item) =>
        new(Guid.Empty, item.ModifiedAt, $"attachment/{item.Id}/{item.BlobKey}");

    private async Task<bool> IsSharedAsync(Dictionary<string, LocalFileEntry> entries, string id,
        Guid userId, string digest, CancellationToken ct)
    {
        var referenced = await ReferencedBlobsAsync(userId,
            entries.Where(pair => pair.Key != id).Select(pair => pair.Value), ct);
        return referenced.Contains(digest);
    }

    private static bool BlobExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
