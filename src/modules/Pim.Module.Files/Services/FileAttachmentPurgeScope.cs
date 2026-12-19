using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Data;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Local;

namespace Pim.Module.Files.Services;

/// <summary>Resolve an AI handle and its remaining consumers before unlinking any bytes.</summary>
internal sealed class FileAttachmentPurgeScope(PimDbContext db, FileProviderEntity provider,
    IReadOnlyList<FileProviderEntity> connected, string objectKey, IReadOnlyCollection<Guid> purgingLogIds)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record CalendarAttachment(string? Kind, string? Id);
    private FileItemEntity? _item;

    // A null result releases only the caller's references. The file is still in use.
    public async Task<LocalAttachmentEvidence?> InspectAsync(CancellationToken ct)
    {
        var logs = db.AiRequestLogs.Where(log => log.UserId == provider.UserId).Select(log => log.Id);
        var images = db.AiCallImages.Where(row => row.ObjectKey == objectKey && logs.Contains(row.LogId))
            .Select(row => new { row.LogId, row.ProviderId, row.ProviderKey, row.Sha256 });
        var audio = db.AiCallAudio.Where(row => row.ObjectKey == objectKey && logs.Contains(row.LogId))
            .Select(row => new { row.LogId, row.ProviderId, row.ProviderKey, row.Sha256 });
        var handles = await images.Concat(audio).ToListAsync(ct);
        var targets = handles.Where(row => purgingLogIds.Contains(row.LogId) && row.ProviderId == provider.Id
            && string.Equals(row.ProviderKey, provider.Provider, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (targets.Length == 0)
            throw new DomainException(40901, "无法通过本篇笔记的调用记录核实附件归属，请刷新后重试");
        if (handles.Any(row => !purgingLogIds.Contains(row.LogId) && ReferencesAccount(row.ProviderId, row.ProviderKey)))
            return null;
        if (await UsedByQuickNoteAsync(ct)) return null;

        var items = db.Set<FileItemEntity>();
        var matches = db.Database.IsNpgsql() && provider.Provider == LocalFileProvider.Key
            ? items.FromSqlInterpolated($"""
                SELECT * FROM file_items
                WHERE provider_id = {provider.Id} AND external_file_id = {objectKey}
                FOR UPDATE
                """)
            : items.Where(row => row.ProviderId == provider.Id && row.ExternalFileId == objectKey);
        _item = await matches.SingleOrDefaultAsync(ct);
        if (_item is { ItemType: not "file" })
            throw new DomainException(40901, "笔记附件的文件索引指向目录，无法安全清理");
        if (_item is not null && await UsedByCalendarAsync(_item.Id, ct)) return null;

        var hashes = targets.Select(row => row.Sha256).Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (hashes.Length > 1)
            throw new DomainException(40901, "同一笔记附件的内容摘要不一致，请核对原件后重试");
        return new LocalAttachmentEvidence(hashes.SingleOrDefault()?.ToLowerInvariant(), _item is not null);
    }

    private bool ReferencesAccount(Guid? accountId, string? key) =>
        FileAttachmentStore.ReadCandidates(connected, accountId, key).Any(row => row.Id == provider.Id);

    private async Task<bool> UsedByQuickNoteAsync(CancellationToken ct)
    {
        var attachments = ModuleRows("Pim.Module.QuickNotes.Entities.QuickNoteAttachmentEntity");
        if (attachments is null) return false;
        var matches = await attachments.Where(row => EF.Property<Guid>(row, "UserId") == provider.UserId
                && EF.Property<string>(row, "ObjectKey") == objectKey)
            .Select(row => new
            {
                AccountId = EF.Property<Guid?>(row, "StorageAccountId"),
                ProviderKey = EF.Property<string>(row, "StorageProvider")
            }).ToListAsync(ct);
        return matches.Any(row => ReferencesAccount(row.AccountId, row.ProviderKey));
    }

    private async Task<bool> UsedByCalendarAsync(Guid itemId, CancellationToken ct)
    {
        var events = ModuleRows("Pim.Module.Calendar.Entities.EventEntity");
        var calendars = ModuleRows("Pim.Module.Calendar.Entities.CalendarEntity");
        if (events is null || calendars is null) return false;

        // Recycled calendars and events may be restored. pimFile IDs are file_items.id,
        // not provider handles, and Outlook attachment IDs live in a different namespace.
        var owned = calendars.IgnoreQueryFilters().Where(row => EF.Property<Guid>(row, "UserId") == provider.UserId)
            .Select(row => EF.Property<Guid>(row, "Id"));
        var references = events.IgnoreQueryFilters().Where(row => owned.Contains(EF.Property<Guid>(row, "CalendarId")))
            .Select(row => EF.Property<string>(row, "AttachmentReferencesJson"))
            .Where(json => json != "[]").AsAsyncEnumerable();
        await foreach (var json in references.WithCancellation(ct))
        {
            try
            {
                var attachments = JsonSerializer.Deserialize<CalendarAttachment[]>(json, Json) ?? throw new JsonException();
                if (attachments.Any(link => link is not null && string.Equals(link.Kind, "pimFile", StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParse(link.Id, out var id) && id == itemId)) return true;
            }
            catch (JsonException)
            {
                throw new DomainException(40901, "日程附件记录异常，无法核实笔记附件是否仍被引用");
            }
        }
        return false;
    }

    // Calendar depends on Files. Read the optional modules through the registered EF model
    // so both SQL and in-memory queries use their actual mappings without a project cycle.
    private IQueryable<object>? ModuleRows(string typeName)
    {
        var entity = db.Model.FindEntityType(typeName);
        if (entity is null) return null;
        var set = typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!.MakeGenericMethod(entity.ClrType);
        return (IQueryable<object>)set.Invoke(db, null)!;
    }

    public async Task DeleteIndexAsync(CancellationToken ct)
    {
        if (_item is not { } item) return;
        // Both file_index_jobs.version_id and file_items.current_version_id are RESTRICT.
        // Break them before deleting versions, then let the file's other dependents cascade.
        var jobs = await db.Set<FileIndexJobEntity>().Where(job => job.FileItemId == item.Id).ToListAsync(ct);
        db.RemoveRange(jobs);
        item.CurrentVersionId = null;
        await db.SaveChangesAsync(ct);

        var versions = await db.Set<FileVersionEntity>().Where(version => version.FileItemId == item.Id).ToListAsync(ct);
        if (versions.Count > 0)
        {
            db.RemoveRange(versions);
            await db.SaveChangesAsync(ct);
        }
        db.Remove(item);
        await db.SaveChangesAsync(ct);
    }
}
