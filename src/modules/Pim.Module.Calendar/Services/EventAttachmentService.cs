using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Local;
using Pim.Module.Files.Services;

namespace Pim.Module.Calendar.Services;

public sealed record EventAttachmentDownload(Stream Content, string ContentType, string FileName);

public sealed class EventAttachmentService
{
    private readonly PimDbContext _db;
    private readonly GraphCalendarClient? _graph;
    private readonly LocalFileStore? _localFiles;

    public EventAttachmentService(PimDbContext db, GraphCalendarClient? graph = null, LocalFileStore? localFiles = null)
    {
        _db = db;
        _graph = graph;
        _localFiles = localFiles;
    }

    public async Task<IReadOnlyList<EventAttachmentReferenceDto>> GetOutlookAttachmentReferencesAsync(
        Guid connectionId,
        string calendarId,
        string eventId,
        CancellationToken ct)
    {
        var graph = _graph ?? throw new InvalidOperationException(
            "A Graph client is required to load Outlook attachment metadata.");
        var references = new List<EventAttachmentReferenceDto>();

        await foreach (var page in graph.GetEventAttachmentsAsync(connectionId, calendarId, eventId, ct))
        {
            foreach (var item in page.Items)
            {
                if (!IsFileAttachment(item) || ReadBool(item, "isInline"))
                    continue;

                var id = ReadString(item, "id");
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                references.Add(new EventAttachmentReferenceDto(
                    "outlook",
                    id,
                    ReadString(item, "name") ?? id,
                    ReadString(item, "contentType"),
                    ReadLong(item, "size"),
                    true));
            }
        }

        return references;
    }

    public Task ValidatePimFileReferenceAsync(
        Guid userId,
        EventAttachmentReferenceDto reference,
        CancellationToken ct)
        => ValidateNewPimFilesAsync(userId, [reference], null, ct);

    internal Task ValidateNewPimFilesAsync(Guid userId, IReadOnlyList<EventAttachmentReferenceDto> references,
        string? originalJson, CancellationToken ct)
    {
        var files = new Dictionary<Guid, EventAttachmentReferenceDto>();
        CollectNewFiles(files, references, originalJson);
        return CheckFilesAsync(userId, files, ct);
    }

    // 批量同步和写回也会合并附件 JSON。逐条按实际写入的日程判定新增引用，不能把主项的
    // 失效旧引用当成新建例外已有的关联，也不能把另一条日程的旧引用当成本条的授权。
    internal async Task SaveEventChangesAsync(Guid userId, CancellationToken ct)
    {
        var originals = new Dictionary<Guid, string>();
        var files = new Dictionary<Guid, EventAttachmentReferenceDto>();
        var changedEvents = _db.ChangeTracker.Entries<EventEntity>()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToArray();
        foreach (var entry in changedEvents)
        {
            var property = entry.Property(e => e.AttachmentReferencesJson);
            string? original = null;
            if (entry.State == EntityState.Modified && property.IsModified)
            {
                original = property.OriginalValue;
                originals.Add(entry.Entity.Id, original);
            }
            else if (entry.State != EntityState.Added || entry.Entity.AttachmentReferencesJson == "[]")
            {
                continue;
            }
            CollectNewFiles(files, EventFieldCodec.DeserializeAttachments(entry.Entity.AttachmentReferencesJson), original);
        }

        if (!_db.Database.IsNpgsql() || files.Count == 0 && originals.Count == 0)
        {
            await CheckFilesAsync(userId, files, ct);
            await _db.SaveChangesAsync(ct);
            return;
        }

        if (_db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Calendar attachment saves must own the PostgreSQL transaction.");

        var hasOtherPendingWrites = _db.ChangeTracker.Entries()
            .Any(entry => entry.Entity is not EventEntity
                && entry.State is (EntityState.Added or EntityState.Modified or EntityState.Deleted));
        var eventWrites = CaptureEventWrites(changedEvents);
        var attempt = 0;
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            attempt++;
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            if (attempt > 1 && !hasOtherPendingWrites
                && await EventWritesArePersistedAsync(userId, eventWrites, ct))
            {
                // A transient error can arrive after PostgreSQL committed but before the
                // acknowledgement reached this process. Replaying the same Added/Modified
                // entities would either duplicate an insert or reject our own attachment
                // snapshot as stale. Treat a matching durable event write as the commit.
                await transaction.CommitAsync(ct);
                _db.ChangeTracker.AcceptAllChanges();
                return;
            }

            var candidates = files.Count == 0
                ? new Dictionary<Guid, FileIdentity>()
                : await ReadActiveAsync(_db.Set<FileItemEntity>(), files.Keys.ToArray(), userId, ct);
            foreach (var (id, reference) in files)
                if (!candidates.ContainsKey(id)) throw Unavailable(reference);

            foreach (var key in candidates.Values
                         .Select(item => FileRecycleLock.KeyFor(userId, item.ProviderId))
                         .Distinct().Order())
                await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", ct);

            async Task SaveWithinLocksAsync()
            {
                await LockActiveFilesAsync(userId, files, candidates, ct);
                await CheckAttachmentSnapshotsAsync(userId, originals, ct);
                await _db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
                eventWrites = CaptureEventWrites(changedEvents);
                await transaction.CommitAsync(ct);
                _db.ChangeTracker.AcceptAllChanges();
            }

            var localFiles = candidates.Values.Where(item => item.Provider == LocalFileProvider.Key).ToArray();
            if (localFiles.Length == 0)
            {
                await SaveWithinLocksAsync();
                return;
            }

            if (_localFiles is null)
                throw Unavailable(localFiles[0].Id, files);

            // 本地存储先持有 files.lock 改目录、再写 file_items。和 AI 附件清理及
            // 文件回收共用 advisory key，保持 advisory -> files.lock -> 行锁的顺序。
            // 数据库事务必须在 files.lock 回调退出前提交，避免目录状态先变化而日程提交尚未完成。
            var accountId = LocalFileProvider.IdFor(userId);
            await _localFiles.TransactionAsync(userId, accountId, async entries =>
            {
                var liveIds = entries.Values
                    .Where(entry => !entry.IsFolder && !entry.Trashed && entry.PendingPurge is null)
                    .Select(entry => entry.Id)
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var item in localFiles)
                    if (item.ProviderId != accountId || !liveIds.Contains(item.ExternalFileId))
                        throw Unavailable(item.Id, files);

                await SaveWithinLocksAsync();
                return true;
            }, write: false, ct);
        });
    }

    private sealed record PersistedProperty(string Name, object? Value);

    private sealed record EventWriteSnapshot(Guid Id, EntityState State, IReadOnlyList<PersistedProperty> Properties);

    private static EventWriteSnapshot[] CaptureEventWrites(IEnumerable<EntityEntry<EventEntity>> entries)
        => entries.Select(entry => new EventWriteSnapshot(
            entry.Entity.Id,
            entry.State,
            entry.Properties
                .Where(property => entry.State == EntityState.Added || property.IsModified)
                .Where(property => property.Metadata.Name != nameof(EventEntity.Id))
                .Select(property => new PersistedProperty(property.Metadata.Name, property.CurrentValue))
                .ToArray()))
            .ToArray();

    private async Task<bool> EventWritesArePersistedAsync(
        Guid userId, IReadOnlyList<EventWriteSnapshot> writes, CancellationToken ct)
    {
        if (writes.Count == 0) return false;

        var ids = writes.Select(write => write.Id).ToArray();
        var rows = await _db.Set<EventEntity>().IgnoreQueryFilters().AsNoTracking()
            .Where(evt => ids.Contains(evt.Id) && evt.Calendar.UserId == userId)
            .ToDictionaryAsync(evt => evt.Id, ct);

        foreach (var write in writes)
        {
            if (write.State == EntityState.Deleted)
            {
                if (rows.ContainsKey(write.Id)) return false;
                continue;
            }

            if (!rows.TryGetValue(write.Id, out var row)) return false;
            var rowEntry = _db.Entry(row);
            foreach (var property in write.Properties)
                if (!PersistedValuesMatch(property.Name, property.Value, rowEntry.Property(property.Name).CurrentValue))
                    return false;
        }

        return true;
    }

    private static bool PersistedValuesMatch(string propertyName, object? expected, object? actual)
    {
        if (expected is null || actual is null) return expected is null && actual is null;
        if (propertyName.EndsWith("Json", StringComparison.Ordinal)
            && expected is string expectedJson && actual is string actualJson)
            return JsonNode.DeepEquals(JsonNode.Parse(expectedJson), JsonNode.Parse(actualJson));
        if (expected is DateTimeOffset expectedTime && actual is DateTimeOffset actualTime)
            return Math.Abs(expectedTime.UtcDateTime.Ticks - actualTime.UtcDateTime.Ticks) <= 10;
        return Equals(expected, actual);
    }

    private static void CollectNewFiles(Dictionary<Guid, EventAttachmentReferenceDto> files,
        IReadOnlyList<EventAttachmentReferenceDto> references, string? originalJson)
    {
        static bool IsPimFile(EventAttachmentReferenceDto item) =>
            string.Equals(item.Kind, "pimFile", StringComparison.OrdinalIgnoreCase);

        var previous = EventFieldCodec.DeserializeAttachments(originalJson).Where(IsPimFile).ToArray();
        var oldIds = previous.Select(item => Guid.TryParse(item.Id, out var id) ? id : (Guid?)null).ToHashSet();
        foreach (var reference in references.Where(IsPimFile))
        {
            if (!Guid.TryParse(reference.Id, out var id))
            {
                if (previous.Contains(reference)) continue;
                throw new DomainException(02009, $"新增附件“{reference.Name}”的文件标识无效。");
            }
            if (!oldIds.Contains(id)) files.TryAdd(id, reference);
        }
    }

    private sealed record FileIdentity(Guid Id, Guid ProviderId, string Provider, string ExternalFileId);

    private static DomainException Unavailable(EventAttachmentReferenceDto reference) =>
        new(02009, $"新增附件“{reference.Name}”的文件已不可用或正在变更，请刷新后重试。");

    private DomainException Unavailable(Guid id, Dictionary<Guid, EventAttachmentReferenceDto> files) =>
        Unavailable(files[id]);

    private async Task LockActiveFilesAsync(Guid userId, Dictionary<Guid, EventAttachmentReferenceDto> files,
        Dictionary<Guid, FileIdentity> candidates, CancellationToken ct)
    {
        if (files.Count == 0) return;
        var providerIds = candidates.Values.Select(item => item.ProviderId).Distinct().Order().ToArray();
        var providers = await _db.Set<FileProviderEntity>().FromSqlInterpolated($"""
            SELECT * FROM file_providers
            WHERE id = ANY({providerIds}) AND user_id = {userId} AND status = 'connected'
            ORDER BY id FOR SHARE SKIP LOCKED
            """).IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(provider => provider.Id, ct);
        foreach (var candidate in candidates.Values)
        {
            if (!providers.TryGetValue(candidate.ProviderId, out var provider)
                || !string.Equals(provider.Provider, candidate.Provider, StringComparison.Ordinal))
                throw Unavailable(candidate.Id, files);
        }

        var ids = files.Keys.ToArray();
        var lockedRows = await _db.Set<FileItemEntity>().FromSqlInterpolated($"""
            SELECT f.* FROM file_items AS f
            JOIN file_providers AS p ON p.id = f.provider_id
            WHERE f.id = ANY({ids}) AND f.is_deleted = false AND f.deleted_at IS NULL
                AND f.item_type = 'file' AND p.user_id = {userId} AND p.status = 'connected'
            ORDER BY f.id FOR SHARE OF f SKIP LOCKED
            """).IgnoreQueryFilters().AsNoTracking().ToListAsync(ct);
        var locked = new Dictionary<Guid, FileIdentity>();
        foreach (var item in lockedRows)
        {
            if (!providers.TryGetValue(item.ProviderId, out var provider))
                continue;
            locked.Add(item.Id, new FileIdentity(item.Id, item.ProviderId, provider.Provider, item.ExternalFileId));
        }
        foreach (var candidate in candidates.Values)
            if (!locked.TryGetValue(candidate.Id, out var current) || current != candidate)
                throw Unavailable(candidate.Id, files);
    }

    private static Task<Dictionary<Guid, FileIdentity>> ReadActiveAsync(IQueryable<FileItemEntity> query,
        Guid[] ids, Guid userId, CancellationToken ct) => query
            .Where(item => ids.Contains(item.Id) && !item.IsDeleted && item.DeletedAt == null
                && item.ItemType == "file" && item.Provider != null
                && item.Provider.UserId == userId && item.Provider.Status == "connected")
            .Select(item => new FileIdentity(item.Id, item.ProviderId, item.Provider!.Provider, item.ExternalFileId))
            .ToDictionaryAsync(item => item.Id, ct);

    private async Task CheckFilesAsync(Guid userId, Dictionary<Guid, EventAttachmentReferenceDto> files,
        CancellationToken ct)
    {
        if (files.Count == 0) return;
        var ids = files.Keys.ToArray();
        var candidates = await ReadActiveAsync(_db.Set<FileItemEntity>(), ids, userId, ct);
        foreach (var id in ids)
            if (!candidates.ContainsKey(id)) throw Unavailable(files[id]);

        var local = candidates.Values.Where(item => item.Provider == LocalFileProvider.Key).ToArray();
        if (local.Length == 0) return;
        if (_localFiles is null) throw Unavailable(local[0].Id, files);

        var accountId = LocalFileProvider.IdFor(userId);
        var live = await _localFiles.TransactionAsync(userId, accountId, entries => Task.FromResult(
            entries.Values.Where(entry => !entry.IsFolder && !entry.Trashed && entry.PendingPurge is null)
                .Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal)), write: false, ct);
        foreach (var item in local)
            if (item.ProviderId != accountId || !live.Contains(item.ExternalFileId))
                throw Unavailable(item.Id, files);
    }

    private async Task CheckAttachmentSnapshotsAsync(Guid userId, Dictionary<Guid, string> originals,
        CancellationToken ct)
    {
        if (originals.Count == 0) return;
        // Graph 返回前可能有其他写入解除了关联。锁住被改写的日程并比较原始 JSON，
        // 防止旧快照将已解除、甚至已清理的文件重新关联。jsonb 会调整键顺序和空白。
        var ids = originals.Keys.ToArray();
        var rows = await _db.Set<EventEntity>().FromSqlInterpolated($"""
            SELECT e.* FROM events AS e JOIN calendars AS c ON c.id = e.calendar_id
            WHERE e.id = ANY({ids}) AND c.user_id = {userId}
            ORDER BY e.id FOR NO KEY UPDATE OF e
            """).IgnoreQueryFilters().AsNoTracking().ToListAsync(ct);
        if (rows.Count != ids.Length || rows.Any(row => !JsonNode.DeepEquals(
                JsonNode.Parse(originals[row.Id]), JsonNode.Parse(row.AttachmentReferencesJson))))
            throw new DomainException(40901, "日程附件已变化，请刷新后重试。");
    }

    public async Task<EventAttachmentDownload?> DownloadOutlookAttachmentAsync(
        Guid userId,
        Guid eventId,
        string attachmentId,
        CancellationToken ct)
    {
        var graph = _graph ?? throw new InvalidOperationException(
            "A Graph client is required to download Outlook attachments.");
        var eventEntity = await _db.Set<Entities.EventEntity>()
            .Include(item => item.Calendar)
            .FirstOrDefaultAsync(item => item.Id == eventId
                && item.DeletedAt == null
                && item.Calendar.UserId == userId
                && item.OutlookConnectionId != null
                && item.OutlookCalendarBindingId != null
                && item.OutlookEventId != null
                && item.Source.StartsWith("outlook"), ct);

        if (eventEntity is null || string.IsNullOrWhiteSpace(eventEntity.OutlookEventId))
            return null;

        var connection = await _db.Set<Entities.OutlookConnectionEntity>()
            .FirstOrDefaultAsync(item => item.Id == eventEntity.OutlookConnectionId
                && item.UserId == userId
                && item.Status == "connected", ct);
        if (connection is null)
            return null;

        var binding = await _db.Set<Entities.OutlookCalendarBindingEntity>()
            .FirstOrDefaultAsync(item => item.Id == eventEntity.OutlookCalendarBindingId
                && item.ConnectionId == connection.Id
                && item.IsSelected
                && item.RemoteState == "active", ct);
        if (binding is null)
            return null;

        var reference = EventFieldCodec.DeserializeAttachments(eventEntity.AttachmentReferencesJson)
            .FirstOrDefault(item => item.CanDownload
                && string.Equals(item.Kind, "outlook", StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.Id, attachmentId, StringComparison.Ordinal));
        if (reference is null)
            return null;

        GraphBinaryContent content;
        try
        {
            content = await graph.DownloadEventAttachmentAsync(
                connection.Id, binding.GraphCalendarId, eventEntity.OutlookEventId, attachmentId, ct);
        }
        catch (GraphRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (OutlookReauthenticationRequiredException)
        {
            // The connection was already verified to belong to this user: record
            // the reauthentication requirement with safe, token-free state, then
            // surface a caller-visible 409 at the HTTP layer.
            await PersistReauthenticationRequiredAsync(connection);
            throw;
        }
        catch (GraphRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            // A transient retry sequence (e.g. 503, 503, 401) can exhaust the
            // read budget on the final 401, surfacing a GraphRequestException
            // instead of OutlookReauthenticationRequiredException. Treat it the
            // same way: safe state persistence plus a caller-visible 409.
            await PersistReauthenticationRequiredAsync(connection);
            throw new OutlookReauthenticationRequiredException("graph-unauthorized", ex);
        }

        return new EventAttachmentDownload(
            content.Content,
            content.ContentType,
            GraphBinaryContent.SanitizeFileName(reference.Name));
    }

    private async Task PersistReauthenticationRequiredAsync(Entities.OutlookConnectionEntity connection)
    {
        connection.Status = "reauth-required";
        connection.TokenHealth = "interaction-required";
        connection.LastError = "Outlook 连接需要重新授权。";
        connection.Version = checked(connection.Version + 1);
        connection.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A concurrent request already persisted a newer connection state
            // (e.g. reconnected); this stale context must not overwrite it. The
            // reauthentication business exception still propagates unchanged.
        }
    }

    private static bool IsFileAttachment(JsonElement item)
        => string.Equals(
            ReadString(item, "@odata.type"),
            "#microsoft.graph.fileAttachment",
            StringComparison.OrdinalIgnoreCase);

    private static string? ReadString(JsonElement item, string property)
        => item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadBool(JsonElement item, string property)
        => item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static long? ReadLong(JsonElement item, string property)
        => item.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var result)
                ? result
                : null;
}
