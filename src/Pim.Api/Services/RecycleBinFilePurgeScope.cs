using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Local;
using Pim.Module.QuickNotes.Entities;

namespace Pim.Api.Services;

/// <summary>Cross-check the catalog under files.lock before authorizing the first unlink.</summary>
internal sealed class RecycleBinFilePurgeScope(PimDbContext db, Guid owner, FileItemEntity root)
{
    public List<FileItemEntity> MetadataRows { get; } = [];

    public async Task<LocalFilePurgeStamp> ValidateAsync(
        IReadOnlyList<LocalFileEntry> members, CancellationToken ct)
    {
        var catalog = members.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        var externalIds = catalog.Keys.ToArray();
        var candidates = await LoadCandidatesAsync(externalIds, ct);

        // TrashGroup and DeleteGroupId are minted independently. The stable external
        // handles join the groups, including catalog members not yet indexed by sync.
        foreach (var row in candidates)
        {
            if (!row.IsDeleted) throw ScopeChanged();
            if (catalog.TryGetValue(row.ExternalFileId, out var entry))
            {
                if (row.DeleteGroupId != root.DeleteGroupId || row.ItemType != (entry.IsFolder ? "folder" : "file"))
                    throw ScopeChanged();
                MetadataRows.Add(row);
                continue;
            }

            // An extra indexed member of this group means the source and index disagree.
            // An independently trashed child keeps its deletion generation and original path.
            if (row.DeleteGroupId is not null && row.DeleteGroupId == root.DeleteGroupId)
                throw ScopeChanged();
            row.ParentExternalFileId = null;
        }
        if (!MetadataRows.Any(row => row.Id == root.Id && row.ExternalFileId == root.ExternalFileId
            && (row.DeletedAt ?? row.ModifiedAt) == (root.DeletedAt ?? root.ModifiedAt)))
            throw ScopeChanged();

        await CheckReferencesAsync(externalIds, ct);
        var scope = new
        {
            root.ProviderId,
            root.DeleteGroupId,
            Source = members.OrderBy(entry => entry.Id, StringComparer.Ordinal)
                .Select(entry => new { entry.Id, entry.TrashGroup, entry.BlobKey }),
            Index = MetadataRows.OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.ExternalFileId, DeletedAt = (row.DeletedAt ?? row.ModifiedAt).UtcTicks })
        };
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(scope));
        return new LocalFilePurgeStamp(root.Id, root.DeletedAt ?? root.ModifiedAt, Convert.ToHexString(hash));
    }

    private async Task<List<FileItemEntity>> LoadCandidatesAsync(string[] externalIds, CancellationToken ct)
    {
        var items = db.Set<FileItemEntity>();
        // Synchronization can update file_items without taking the recycle advisory lock.
        // Keep the verified rows locked through version cleanup, deletion and receipt commit.
        var candidates = db.Database.IsNpgsql()
            ? items.FromSqlInterpolated($"""
                SELECT * FROM file_items
                WHERE provider_id = {root.ProviderId}
                    AND (external_file_id = ANY({externalIds}) OR parent_external_file_id = ANY({externalIds})
                        OR delete_group_id = {root.DeleteGroupId})
                FOR UPDATE
                """)
            : items.Where(row => row.ProviderId == root.ProviderId
                && (externalIds.Contains(row.ExternalFileId)
                    || row.ParentExternalFileId != null && externalIds.Contains(row.ParentExternalFileId)
                    || row.DeleteGroupId != null && row.DeleteGroupId == root.DeleteGroupId));
        return await candidates.Where(row => row.Provider != null && row.Provider.UserId == owner
            && row.Provider.Provider == LocalFileProvider.Key).ToListAsync(ct);
    }

    private async Task CheckReferencesAsync(string[] externalIds, CancellationToken ct)
    {
        var providerId = root.ProviderId;
        var logs = db.AiRequestLogs.Where(log => log.UserId == owner).Select(log => log.Id);
        // Legacy references can lack an account ID. FileAttachmentStore resolves those
        // by case-insensitive provider name, or searches all accounts for an empty name.
        if (await db.AiCallImages.AnyAsync(image => logs.Contains(image.LogId)
            && image.ObjectKey != null && externalIds.Contains(image.ObjectKey)
            && (image.ProviderId == providerId || image.ProviderId == null
                && (string.IsNullOrWhiteSpace(image.ProviderKey) || image.ProviderKey.ToLower() == LocalFileProvider.Key)), ct))
            throw new DomainException(40901, "回收项中的文件仍被 AI 调用图片引用，请先解除引用再清理");
        if (await db.AiCallAudio.AnyAsync(audio => logs.Contains(audio.LogId)
            && audio.ObjectKey != null && externalIds.Contains(audio.ObjectKey)
            && (audio.ProviderId == providerId || audio.ProviderId == null
                && (string.IsNullOrWhiteSpace(audio.ProviderKey) || audio.ProviderKey.ToLower() == LocalFileProvider.Key)), ct))
            throw new DomainException(40901, "回收项中的文件仍被 AI 语音转写音频引用，请先解除引用再清理");
        if (db.Model.FindEntityType(typeof(QuickNoteAttachmentEntity)) is not null
            && await db.Set<QuickNoteAttachmentEntity>().AnyAsync(attachment => attachment.UserId == owner
                && attachment.DeletedAt == null && externalIds.Contains(attachment.ObjectKey)
                && (attachment.StorageAccountId == providerId || attachment.StorageAccountId == null
                    && (string.IsNullOrWhiteSpace(attachment.StorageProvider)
                        || attachment.StorageProvider.ToLower() == LocalFileProvider.Key)), ct))
            throw new DomainException(40901, "回收项中的文件仍被速记附件引用，请先解除引用再清理");

        // A calendar pimFile reference uses the indexed item's UUID, not its provider handle.
        var itemIds = MetadataRows.Select(row => row.Id).ToHashSet();
        var attachments = db.Set<EventEntity>().IgnoreQueryFilters()
            .Where(row => row.Calendar.UserId == owner && row.AttachmentReferencesJson != "[]")
            .Select(row => row.AttachmentReferencesJson).AsAsyncEnumerable();
        await foreach (var json in attachments.WithCancellation(ct))
        {
            if (EventFieldCodec.DeserializeAttachments(json).Any(reference =>
                string.Equals(reference.Kind, "pimFile", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(reference.Id, out var id) && itemIds.Contains(id)))
                throw new DomainException(40901, "回收项中的文件仍被日程附件引用，请先解除引用再清理");
        }
    }

    private static DomainException ScopeChanged() =>
        new(40901, "内置文件回收组与文件索引不一致，请核实清理范围后重试");
}
