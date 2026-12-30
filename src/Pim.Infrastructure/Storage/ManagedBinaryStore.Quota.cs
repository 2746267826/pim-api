using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Notes;

namespace Pim.Infrastructure.Storage;

public sealed partial class ManagedBinaryStore
{
    private static readonly JsonSerializerOptions StorageJson = new(JsonSerializerDefaults.Web);
    private sealed record QuotaReceipt(Guid ActorId, DateTimeOffset AppliedAt, StorageQuotaChange Change);
    private sealed record QuotaLedger(List<QuotaReceipt> Changes);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private NoteMaterialUploadOptions? _notes = noteOptions?.Value;

    // Standalone stores and the DI registration must see the same legacy root before the first upload.
    internal ManagedBinaryStore UseNoteStorage(NoteMaterialUploadOptions notes)
    {
        _notes ??= notes;
        return this;
    }

    private string QuotaPath(Guid userId)
    {
        var path = Path.Combine(AccountDirectory(userId), "storage-quota.json");
        CheckPath(path);
        return path;
    }

    private async Task<QuotaLedger> ReadQuotaAsync(Guid userId, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(QuotaPath(userId));
            var ledger = await JsonSerializer.DeserializeAsync<QuotaLedger>(stream, StorageJson, ct);
            if (ledger?.Changes is not { Count: > 0 } changes)
                throw new InvalidDataException("Invalid account quota ledger");
            var operations = new HashSet<Guid>();
            for (var index = 0; index < changes.Count; index++)
            {
                var receipt = changes[index];
                var change = receipt?.Change;
                if (receipt is null || receipt.ActorId == Guid.Empty || receipt.AppliedAt == default ||
                    change is null || change.OperationId == Guid.Empty || !operations.Add(change.OperationId) ||
                    change.ExpectedRevision != index || change.ExpectedQuotaBytes is <= 0 ||
                    change.ExpectedUsedBytes < 0 || change.ExpectedReservedBytes < 0 ||
                    change.ExpectedObjectCount < 0 || change.ExpectedObjectQuota <= 0 ||
                    change.QuotaBytes is <= 0 || change.Unlimited != (change.QuotaBytes is null))
                    throw new InvalidDataException("Invalid account quota receipt");
            }
            return ledger;
        }
        catch (FileNotFoundException) { return new([]); }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new DomainException(50301, "存储额度记录暂时无法读取，请核对服务器存储后重试");
        }
    }

    private long? EffectiveQuota(QuotaLedger ledger) => ledger.Changes.Count == 0
        ? _options.MaxUserBytes : ledger.Changes[^1].Change.QuotaBytes;

    public async Task<long?> GetQuotaBytesAsync(Guid userId, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        return EffectiveQuota(await ReadQuotaAsync(userId, ct));
    }

    public async Task<AccountStorageUsage> GetAccountUsageAsync(Guid userId,
        IReadOnlyDictionary<string, StorageObjectKind>? fileKinds = null, CancellationToken ct = default)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await ReadQuotaAsync(userId, ct);
        var inventory = await InventoryAsync(userId, fileKinds, ct);
        return inventory.Snapshot(EffectiveQuota(ledger), _options.MaxUserObjects, ledger.Changes.Count, _clock.GetUtcNow());
    }

    public async Task<StorageQuotaResult> ManageQuotaAsync(Guid userId, Guid actorId, Guid? operationId,
        StorageQuotaChange? change, Func<CancellationToken, Task> authorize, CancellationToken ct = default,
        IReadOnlyDictionary<string, StorageObjectKind>? fileKinds = null)
    {
        await using var lease = await LockAsync(userId, ct);
        await authorize(ct);
        var ledger = await ReadQuotaAsync(userId, ct);
        var inventory = await InventoryAsync(userId, fileKinds, ct);
        var snapshot = inventory.Snapshot(EffectiveQuota(ledger), _options.MaxUserObjects,
            ledger.Changes.Count, _clock.GetUtcNow());
        var id = change?.OperationId ?? operationId;
        var receipt = id is null ? null : ledger.Changes.Find(item => item.Change.OperationId == id);
        if (receipt is not null && (receipt.ActorId != actorId || change is not null && receipt.Change != change))
            throw new DomainException(40901, "操作编号已用于其他额度变更，请刷新后确认");
        if (change is null || receipt is not null)
        {
            await authorize(ct);
            return new(snapshot, id is null ? null : receipt is not null);
        }
        if (change.OperationId == Guid.Empty || change.QuotaBytes is <= 0 ||
            change.Unlimited != (change.QuotaBytes is null))
            throw new DomainException(40001, "请指定正数存储额度或明确选择不限制账号额度");
        if (snapshot.VerificationIssue is not null)
            throw new DomainException(40901, "旧材料待核对，请重新核对后再修改额度");
        if (snapshot.Revision != change.ExpectedRevision || snapshot.QuotaBytes != change.ExpectedQuotaBytes ||
            snapshot.UsedBytes != change.ExpectedUsedBytes || snapshot.ReservedBytes != change.ExpectedReservedBytes ||
            snapshot.ObjectCount != change.ExpectedObjectCount || snapshot.ObjectQuota != change.ExpectedObjectQuota)
            throw new DomainException(40901, "当前额度、用量或预留已变化，请重新核对并确认");
        if (change.QuotaBytes is long quota && quota - snapshot.UsedBytes < snapshot.ReservedBytes && !change.ConfirmPause)
            throw new DomainException(40901, "额度低于已用和预留总量，请确认新增空间分配暂停");

        // One fsync + atomic rename publishes the revision, the idempotency receipt and its audit data together.
        var now = _clock.GetUtcNow();
        ledger.Changes.Add(new(actorId, now, change));
        var path = QuotaPath(userId);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(output, ledger, StorageJson, ct);
                await output.FlushAsync(ct);
                output.Flush(true);
            }
            await authorize(ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        catch (IOException error) when (ManagedBinaryStore.IsDiskFull(error))
        {
            throw ManagedBinaryStore.DiskFull();
        }
        finally { File.Delete(temp); }
        return new(snapshot with { QuotaBytes = change.QuotaBytes, Revision = ledger.Changes.Count, RefreshedAt = now }, true);
    }

    private async Task<StorageInventory> InventoryAsync(Guid userId,
        IReadOnlyDictionary<string, StorageObjectKind>? fileKinds, CancellationToken ct)
    {
        var inventory = new StorageInventory();
        var root = AccountDirectory(userId);
        try
        {
            foreach (var path in Objects(userId))
            {
                ct.ThrowIfCancellationRequested();
                var length = new FileInfo(path).Length;
                var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
                if (parts.Length != 3 || !Guid.TryParseExact(parts[1], "D", out var collection))
                {
                    inventory.Count(StorageObjectKind.Other, length);
                    continue;
                }
                var key = Path.GetFileNameWithoutExtension(path);
                switch (parts[0])
                {
                    case NoteParts:
                        if (!inventory.NoteParts.TryGetValue(collection, out var stored))
                            inventory.NoteParts.Add(collection, stored = new(StringComparer.Ordinal));
                        stored.Add(key, length);
                        break;
                    case Uploads when key == UploadKey:
                        inventory.Uploads.Add(collection, length);
                        inventory.Count(StorageObjectKind.Transfer, length);
                        break;
                    case Files:
                        var kind = fileKinds?.GetValueOrDefault(collection.ToString("D") + "/" + key, StorageObjectKind.Other);
                        inventory.Count(kind ?? StorageObjectKind.File, length);
                        break;
                    case Shares:
                        inventory.Count(StorageObjectKind.Share, length);
                        break;
                    default:
                        inventory.Count(StorageObjectKind.Other, length);
                        break;
                }
            }
            foreach (var path in TemporaryObjects(userId))
            {
                ct.ThrowIfCancellationRequested();
                inventory.Count(StorageObjectKind.Transfer, new FileInfo(path).Length, countObject: false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            inventory.VerificationIssue ??= "内置存储有部分对象无法读取，已核实用量为下界，请检查服务器存储权限后重试";
        }
        var now = _clock.GetUtcNow();
        try { await ReadPendingUploadsAsync(userId, inventory, now, ct); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            inventory.VerificationIssue ??= "传输暂存记录待核对，已核实用量为下界，请检查上传记录后重试";
        }
        if (_notes is not null)
            await NoteMaterialUploadStore.MeasureStorageAsync(_notes, this, userId, inventory, now, ct);
        foreach (var orphan in inventory.NoteParts.Values)
            foreach (var length in orphan.Values) inventory.Count(StorageObjectKind.Other, length);
        return inventory;
    }

    private IEnumerable<string> TemporaryObjects(Guid userId)
    {
        var account = AccountDirectory(userId);
        foreach (var scope in new[] { Files, NoteParts, Shares })
        {
            var path = Path.Combine(account, scope);
            CheckPath(path);
            if (!Directory.Exists(path)) continue;
            foreach (var temp in Directory.EnumerateFiles(path, "*.tmp",
                         new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
            {
                CheckPath(temp);
                yield return temp;
            }
        }
    }

    private async Task ReadPendingUploadsAsync(Guid userId, StorageInventory inventory, DateTimeOffset now, CancellationToken ct)
    {
        var directory = Path.Combine(AccountDirectory(userId), "uploads");
        CheckPath(directory);
        if (!Directory.Exists(directory)) return;
        foreach (var session in Directory.EnumerateDirectories(directory))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(session), "D", out var id))
            {
                inventory.VerificationIssue ??= "传输暂存记录待核对，发现无法关联到上传会话的目录，请核对后重试";
                continue;
            }
            var path = Path.Combine(session, "state.json");
            CheckPath(path);
            if (!File.Exists(path)) continue;
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var state = await JsonSerializer.DeserializeAsync<LocalUploadState>(input, StorageJson, ct)
                ?? throw new InvalidDataException("Invalid local upload state");
            if (state.Expires <= now.ToUnixTimeSeconds() || state.SealedHash is not null ||
                state.CompletedId is not null || state.Total is not long total) continue;
            var received = inventory.Uploads.GetValueOrDefault(id);
            if (total < received || total <= 0) throw new InvalidDataException("Invalid local upload reservation");
            inventory.Reserve(inventory.UploadReservations, id, total - received);
        }
    }

    private async Task CheckAllocationAsync(Guid userId, StorageInventory inventory, long additionalBytes,
        CancellationToken ct, long temporaryBytes = 0, long reservationToConsume = 0)
    {
        if (additionalBytes <= 0) return;
        if (inventory.VerificationIssue is not null)
            throw new DomainException(50301, "旧材料待核对，暂时无法分配新空间，请核对后重试");
        var ledger = await ReadQuotaAsync(userId, ct);
        var snapshot = inventory.Snapshot(EffectiveQuota(ledger), _options.MaxUserObjects,
            ledger.Changes.Count, _clock.GetUtcNow());
        if (snapshot.QuotaBytes is not long quota) return;
        var existingBytes = Math.Max(0, snapshot.UsedBytes - temporaryBytes);
        var existingReservations = Math.Max(0, snapshot.ReservedBytes - reservationToConsume);
        var available = Math.Max(0, quota - existingBytes - existingReservations);
        if (additionalBytes > available)
            throw new DomainException(41301, "内置存储账号额度不足，已收材料保留，请释放空间或联系管理员调整额度");
    }

    public async Task ReserveUploadAsync(Guid userId, Guid uploadId, long total,
        Func<Task> publishState, CancellationToken ct)
    {
        await using var lease = await LockAsync(userId, ct);
        var inventory = await InventoryAsync(userId, null, ct);
        if (total <= 0 || total < inventory.Uploads.GetValueOrDefault(uploadId))
            throw new DomainException(40001, "上传总大小无效或小于已接收内容");
        var received = inventory.Uploads.GetValueOrDefault(uploadId);
        var requestedReservation = total - received;
        var currentReservation = inventory.UploadReservations.GetValueOrDefault(uploadId);
        await CheckAllocationAsync(userId, inventory, requestedReservation - currentReservation, ct);
        await publishState();
    }

    internal async Task CommitNoteLedgerAsync(Guid userId, Func<Task> publishLedger,
        CancellationToken ct, Guid? reserveVersion = null, long requestedBytes = 0)
    {
        await using var lease = await LockAsync(userId, ct);
        if (reserveVersion is Guid version)
        {
            var inventory = await InventoryAsync(userId, null, ct);
            await CheckAllocationAsync(userId, inventory,
                requestedBytes - inventory.NoteReservations.GetValueOrDefault(version), ct);
        }
        await publishLedger();
    }
}
