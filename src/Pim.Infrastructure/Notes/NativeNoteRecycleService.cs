using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Core.Operations;
using Pim.Core.Storage;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Storage;

namespace Pim.Infrastructure.Notes;

/// <summary>
/// Domain service for the native-note part of the unified recycle bin. Soft deletion
/// only flips the note's ledger state; original materials, ASR checkpoints and derived
/// artifacts stay readable until an explicit permanent purge.
/// </summary>
public sealed class NativeNoteRecycleService(
    PimDbContext db,
    NoteMaterialUploadStore materials,
    NoteDerivedStore derived,
    NoteAsrTaskStore asr,
    IAuditLogService audit,
    IFileAttachmentStore? attachments = null,
    ILogger<NativeNoteRecycleService>? logger = null,
    NoteProcessingStore? processing = null,
    IEnumerable<INotePurgeContributor>? purgeContributors = null,
    NoteProcessingService? processingService = null,
    NoteMcpOperationStore? mcpOperations = null,
    ManagedBinaryStore? responseContentStore = null)
{
    private const string AsrSourceType = "native-note-asr-task";
    private const string DerivedSourceType = "native-note-derived-task";
    private const string BatchSourceType = "note-asr-batch";
    private const string NoteDomain = "note";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan PurgeLease = TimeSpan.FromMinutes(5);
    private static readonly string[] TerminalBatchStatuses =
        ["Deleted", "Completed", "Failed", "Expired", "Cancelled"];

    public Task<IReadOnlyList<NativeNoteDeletedItem>> ListDeletedAsync(Guid owner,
        CancellationToken ct = default) => materials.ListDeletedAsync(owner, ct);

    public async Task ResumePendingFolderDeletesAsync(Guid owner,
        CancellationToken ct = default)
    {
        foreach (var receipt in await materials.PendingBulkReceiptsAsync(owner, ct))
            await ResumeBulkAsync(owner, receipt, ct);
        var pendingFolders = (await materials.ListDeletedFoldersAsync(owner, ct))
            .Where(folder => folder.Pending)
            .Select(folder => folder.FolderId)
            .ToArray();
        foreach (var folderId in pendingFolders)
        {
            try
            {
                await SoftDeleteFolderAsync(owner, folderId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                logger?.LogWarning(error,
                    "Unable to resume pending native-note folder deletion {FolderId}", folderId);
            }
        }
    }

    public async Task<NativeNoteBulkReceiptDto> ExecuteBulkAsync(Guid owner,
        NativeNoteBulkExecuteRequest request, CancellationToken ct = default)
    {
        var receipt = await materials.ExecuteBulkAsync(owner, request, ct);
        foreach (var item in receipt.Items.Where(item =>
                     item.Status == NativeNoteBulkResultStatus.failed))
            logger?.LogWarning(
                "Native note bulk {Action} failed for {OwnerId} operation {OperationId} attempt {AttemptId} {Kind} {RootId}: {Reason}",
                request.Action, owner, request.OperationId, request.AttemptId, item.Kind, item.Id, item.Message);
        return await ResumeBulkAsync(owner, receipt, ct);
    }

    public async Task<NativeNoteBulkReceiptDto> GetBulkReceiptAsync(Guid owner,
        Guid operationId, Guid attemptId, bool closeIfMissing, CancellationToken ct = default)
    {
        try
        {
            var receipt = await materials.ReadBulkReceiptAsync(owner, operationId, attemptId,
                closeIfMissing, ct);
            return await ResumeBulkAsync(owner, receipt, ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger?.LogWarning(
                "Native note receipt lookup failed for {OwnerId} operation {OperationId} attempt {AttemptId} ({FailureType})",
                owner, operationId, attemptId, error.GetType().Name);
            throw;
        }
    }

    private Task<NativeNoteBulkReceiptDto> ResumeBulkAsync(Guid owner,
        NativeNoteBulkReceiptDto receipt, CancellationToken ct)
    {
        if (receipt.Status != NativeNoteBulkReceiptStatus.processing) return Task.FromResult(receipt);
        return materials.ResumeBulkRecycleAsync(owner, receipt, async work =>
        {
            try
            {
                foreach (var (noteId, deletedAt) in work.Notes)
                {
                    await AdvisoryLock.RunAsync(db, LockKey(owner, noteId), async () =>
                    {
                        // A restore or purge may have won after the ledger commit. Never stop
                        // new work belonging to a later generation of a restored note.
                        var deleted = await materials.GetDeletedAsync(owner, noteId, ct);
                        if (deleted?.DeletedAt == deletedAt) await StopQueuedWorkAsync(owner, noteId, ct);
                        var correlation = $"{receipt.OperationId:N}/{receipt.AttemptId:N}";
                        await AuditSoftDeleteAsync(owner, noteId, correlation, ct);
                        return true;
                    }, ct);
                }
                return true;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger?.LogWarning(
                    "Pending note recycle for {OwnerId} operation {OperationId} attempt {AttemptId} {Kind} {RootId} ({FailureType})",
                    owner, receipt.OperationId, receipt.AttemptId, work.Kind, work.Id, error.GetType().Name);
                db.ChangeTracker.Clear();
                return false;
            }
        }, ct);
    }

    public async Task<NativeNoteFolderRecycleDto> SoftDeleteFolderAsync(Guid owner,
        Guid folderId, CancellationToken ct = default,
        string? expectedPreviewToken = null)
    {
        var folder = await materials.DeleteFolderTreeAsync(owner, folderId, ct,
            expectedPreviewToken);
        var noteIds = await materials.GetDeletedFolderNoteIdsAsync(owner, folderId,
            folder.DeletedAt, ct);
        foreach (var noteId in noteIds)
        {
            try
            {
                await SoftDeleteAsync(owner, noteId, ct);
            }
            catch (DomainException error) when (error.ErrorCode == 40401)
            {
                // A note permanently deleted after the folder snapshot no longer has work to stop.
            }
        }
        return await materials.CompleteFolderDeleteAsync(owner, folderId,
            folder.DeletedAt, ct);
    }

    public Task<NativeNoteFolderRestorePreviewDto> GetFolderRestorePreviewAsync(
        Guid owner, Guid folderId, DateTimeOffset expectedDeletedAt,
        CancellationToken ct = default) =>
        materials.GetFolderRestorePreviewAsync(owner, folderId, expectedDeletedAt, ct);

    public Task<IReadOnlyList<Guid>> GetFolderNoteIdsAsync(
        Guid owner, Guid folderId, CancellationToken ct = default) =>
        materials.GetFolderNoteIdsAsync(owner, folderId, ct);

    public async Task<NativeNoteFolderRecycleDto> RestoreFolderAsync(Guid owner,
        Guid folderId, DateTimeOffset expectedDeletedAt, bool confirmRootFallback,
        CancellationToken ct = default, string? expectedRestoredName = null)
    {
        NativeNoteFolderRestorePreviewDto preview;
        try
        {
            preview = await materials.GetFolderRestorePreviewAsync(owner, folderId,
                expectedDeletedAt, ct);
        }
        catch (DomainException error) when (error.ErrorCode == 40401)
        {
            // A retry after a successful restore reaches the active folder. Let the store
            // return its idempotent result while still rejecting a purged folder.
            return await RestoreFolderTreeAndMarkNotesAsync(owner, folderId,
                expectedDeletedAt, confirmRootFallback, ct, expectedRestoredName);
        }
        if (preview.ParentMissing && !confirmRootFallback)
            throw new DomainException(40901, "原上级目录已不存在，请确认恢复到根目录");
        if (!preview.ParentMissing && confirmRootFallback)
            throw new DomainException(40901, "原上级目录状态已变化，请刷新恢复预览后重试");
        var proposedName = preview.ProposedName ?? preview.Name;
        if (preview.NameWillChange && expectedRestoredName is null)
            throw new DomainException(40901, "目标目录名称冲突，请确认恢复后名称");
        if (expectedRestoredName is not null &&
            !string.Equals(expectedRestoredName, proposedName, StringComparison.Ordinal))
            throw new DomainException(40901, "目标目录名称已变化，请刷新预览后重新确认");

        var noteIds = await materials.GetDeletedFolderNoteIdsAsync(owner, folderId,
            expectedDeletedAt, ct);
        var deleted = (await materials.ListDeletedAsync(owner, ct))
            .Where(item => noteIds.Contains(item.NoteId))
            .ToDictionary(item => item.NoteId, item => item.DeletedAt);
        foreach (var noteId in noteIds)
        {
            try
            {
                await RestoreFolderNoteAsync(owner, noteId,
                    deleted.GetValueOrDefault(noteId), ct);
            }
            catch (DomainException error) when (error.ErrorCode == 40401)
            {
                // Permanently purged notes are intentionally omitted from the restored tree.
            }
        }
        return await RestoreFolderTreeAndMarkNotesAsync(owner, folderId,
            expectedDeletedAt, confirmRootFallback, ct, expectedRestoredName);
    }

    private async Task<NativeNoteFolderRecycleDto> RestoreFolderTreeAndMarkNotesAsync(
        Guid owner, Guid folderId, DateTimeOffset expectedDeletedAt,
        bool confirmRootFallback, CancellationToken ct, string? expectedRestoredName)
    {
        var restored = await materials.RestoreFolderTreeAsync(owner, folderId,
            expectedDeletedAt, confirmRootFallback, ct, expectedRestoredName);
        if (processingService is null) return restored;

        // Processing writes require an active note and active parent folders. Mark only
        // after the folder tree has been made active, including the idempotent retry path.
        foreach (var noteId in await materials.GetFolderNoteIdsAsync(owner, folderId, ct))
        {
            await AdvisoryLock.RunAsync(db, LockKey(owner, noteId), async () =>
            {
                if (await IsActiveNoteAsync(owner, noteId, ct))
                    await processingService.MarkRestoredAsync(owner, noteId, ct);
                return true;
            }, ct);
        }
        return restored;
    }

    public async Task<bool> PurgeFolderAsync(Guid owner, Guid folderId,
        DateTimeOffset expectedDeletedAt, CancellationToken ct = default)
    {
        var folder = (await materials.ListDeletedFoldersAsync(owner, ct))
            .FirstOrDefault(item => item.FolderId == folderId);
        if (folder?.Pending == true)
            throw new DomainException(40901,
                "文件夹删除仍在完成，请稍后刷新回收站再永久删除");

        var noteIds = await materials.GetDeletedFolderNoteIdsAsync(owner, folderId,
            expectedDeletedAt, ct);
        var deleted = (await materials.ListDeletedAsync(owner, ct))
            .Where(item => noteIds.Contains(item.NoteId))
            .ToDictionary(item => item.NoteId, item => item.DeletedAt);
        foreach (var noteId in noteIds)
        {
            if (deleted.TryGetValue(noteId, out var deletedAt))
                await PurgeAsync(owner, noteId, deletedAt, ct);
        }
        return await materials.PurgeFolderTreeAsync(owner, folderId,
            expectedDeletedAt, ct);
    }

    public Task<NativeNoteDeletedItem> SoftDeleteAsync(Guid owner, Guid noteId,
        CancellationToken ct = default)
        => SoftDeleteAsync(owner, noteId, null, ct);

    internal Task<NativeNoteDeletedItem> SoftDeleteAsync(Guid owner, Guid noteId,
        Guid? expectedRevision, CancellationToken ct)
        => AdvisoryLock.RunAsync(
            db,
            LockKey(owner, noteId),
            () => SoftDeleteCoreAsync(owner, noteId, expectedRevision, ct),
            ct);

    private async Task<NativeNoteDeletedItem> SoftDeleteCoreAsync(Guid owner, Guid noteId,
        Guid? expectedRevision, CancellationToken ct)
    {
        var before = await materials.GetMcpSnapshotAsync(owner, noteId, 1, ct);
        var deleted = await materials.SoftDeleteAsync(owner, noteId, expectedRevision, ct);
        if (!string.Equals(before.Status, "Recycled", StringComparison.Ordinal))
            await AuditSoftDeleteAsync(owner, noteId, null, ct);
        await StopQueuedWorkAsync(owner, noteId, ct);
        return deleted;
    }

    private async Task AuditSoftDeleteAsync(Guid owner, Guid noteId, string? correlation, CancellationToken ct)
    {
        const string action = "recycle_bin.note.soft_delete";
        var resource = noteId.ToString("D");
        if (correlation is not null && await db.AuditLogs.AsNoTracking().AnyAsync(row =>
            row.UserId == owner && row.Action == action && row.ResourceId == resource &&
            row.CorrelationId == correlation, ct)) return;
        audit.Enqueue(new CreateAuditLogRequest(
            owner, AuditActorType.User, action, "native_note", resource, "recycle-bin",
            AuditResult.Success, null, null, correlation,
            new Dictionary<string, string> { ["retained"] = "materials,asr,derived" }, null, null));
        await db.SaveChangesAsync(ct);
    }

    private async Task StopQueuedWorkAsync(Guid owner, Guid noteId, CancellationToken ct)
    {
        if (processingService is not null)
        {
            var versionIds = await materials.ListNoteVersionIdsAsync(owner, noteId, ct);
            await processingService.StopForRecycleAsync(owner, noteId, versionIds, ct);
        }

        foreach (var contributor in purgeContributors ?? [])
            await contributor.StopQueuedAsync(owner, noteId, ct);
    }

    public Task<NativeNoteRecycleResult> RestoreAsync(Guid owner, Guid noteId,
        DateTimeOffset? expectedDeletedAt = null,
        CancellationToken ct = default)
        => RestoreAsync(owner, noteId, expectedDeletedAt, null, ct,
            preserveFolderAssignment: false);

    internal Task<NativeNoteRecycleResult> RestoreAsync(Guid owner, Guid noteId,
        DateTimeOffset? expectedDeletedAt, Guid? expectedRevision, CancellationToken ct)
        => RestoreAsync(owner, noteId, expectedDeletedAt, expectedRevision, ct,
            preserveFolderAssignment: false);

    private Task<NativeNoteRecycleResult> RestoreFolderNoteAsync(Guid owner, Guid noteId,
        DateTimeOffset? expectedDeletedAt, CancellationToken ct)
        => RestoreAsync(owner, noteId, expectedDeletedAt, null, ct,
            preserveFolderAssignment: true);

    private Task<NativeNoteRecycleResult> RestoreAsync(Guid owner, Guid noteId,
        DateTimeOffset? expectedDeletedAt, Guid? expectedRevision, CancellationToken ct,
        bool preserveFolderAssignment)
        => AdvisoryLock.RunAsync(
            db,
            LockKey(owner, noteId),
            () => RestoreCoreAsync(owner, noteId, expectedDeletedAt, expectedRevision,
                preserveFolderAssignment, ct),
            ct);

    private async Task<NativeNoteRecycleResult> RestoreCoreAsync(Guid owner, Guid noteId,
        DateTimeOffset? expectedDeletedAt,
        Guid? expectedRevision,
        bool preserveFolderAssignment,
        CancellationToken ct)
    {
        var deleted = await materials.GetDeletedAsync(owner, noteId, expectedRevision, ct);
        if (deleted is null)
        {
            if (!await IsActiveNoteAsync(owner, noteId, ct))
                throw new DomainException(40401, "笔记不存在或已永久删除");

            if (!preserveFolderAssignment)
                await materials.DetachRestoredNoteFromDeletedFolderAsync(owner, noteId, ct);
            if (processingService is not null && !preserveFolderAssignment)
                await processingService.MarkRestoredAsync(owner, noteId, ct);
            return new NativeNoteRecycleResult(noteId, "笔记", false, "笔记已在笔记库中，无需重复恢复");
        }

        // A purge worker may have claimed the intent but not yet marked the ledger. Refuse
        // to restore while its lease is live; an expired lease is reclaimed conditionally
        // so that worker cannot renew or complete after the restore wins.
        EnsureExpectedDeletedAt(deleted.DeletedAt, expectedDeletedAt);
        if (await materials.IsPurgeStartedAsync(owner, noteId, ct))
            throw new DomainException(40901, "笔记的永久删除已开始，不能恢复；请重试永久删除");
        await FenceRestoreAgainstActivePurgeAsync(owner, noteId, deleted.DeletedAt, ct);
        // A crash can leave the ledger recycled before its queue stops are durable.
        // Finish those stops while the note still rejects new work, then publish Active.
        await StopQueuedWorkAsync(owner, noteId, ct);
        var restored = await materials.RestoreSoftDeletedAsync(
            owner, noteId, deleted.DeletedAt, expectedRevision,
            preserveFolderAssignment, ct);
        if (!restored)
        {
            if (!await IsActiveNoteAsync(owner, noteId, ct))
                throw new DomainException(40401, "笔记不存在或已永久删除");
        }
        else
        {
            audit.Enqueue(new CreateAuditLogRequest(
                owner,
                AuditActorType.User,
                "recycle_bin.note.restore",
                "native_note",
                noteId.ToString("D"),
                "recycle-bin",
                AuditResult.Success,
                null,
                null,
                null,
                null,
                null,
                null));
            await db.SaveChangesAsync(ct);
        }

        await AbandonPendingIntentAsync(owner, noteId, deleted.DeletedAt, ct);
        if (processingService is not null && !preserveFolderAssignment)
            await processingService.MarkRestoredAsync(owner, noteId, ct);

        return new NativeNoteRecycleResult(
            noteId,
            deleted.Title,
            restored,
            restored ? "笔记已恢复到笔记库" : "笔记已在笔记库中，无需重复恢复");
    }

    public Task<NativeNotePurgeResult> PurgeAsync(Guid owner, Guid noteId,
        DateTimeOffset? expectedDeletedAt = null,
        CancellationToken ct = default, Guid? mcpRequestId = null)
        => PurgeCoreAsync(owner, noteId, expectedDeletedAt, ct, mcpRequestId);

    public async Task<bool> CanResumeMcpPurgeAsync(Guid owner, Guid noteId,
        DateTimeOffset expectedDeletedAt, bool requireCommitted, CancellationToken ct)
    {
        var intent = await FindIntentAsync(owner, noteId, expectedDeletedAt, ct);
        if (intent is null) return !requireCommitted;
        if (intent.Phase is RecycleBinPurgePhases.DbCommitted or
            RecycleBinPurgePhases.Completed)
            return true;
        if (requireCommitted || intent.Phase != RecycleBinPurgePhases.Pending)
            return false;
        return intent.LeaseToken is null || intent.LeaseExpiresAt <= DateTimeOffset.UtcNow;
    }

    private async Task<NativeNotePurgeResult> PurgeCoreAsync(Guid owner, Guid noteId,
        DateTimeOffset? expectedDeletedAt,
        CancellationToken ct, Guid? mcpRequestId)
    {
        var deleted = await materials.GetDeletedAsync(owner, noteId, ct);
        if (deleted is not null)
            EnsureExpectedDeletedAt(deleted.DeletedAt, expectedDeletedAt);

        var generationAt = deleted?.DeletedAt ?? expectedDeletedAt;
        var existing = generationAt.HasValue
            ? await FindIntentAsync(owner, noteId, generationAt.Value, ct)
            : await FindLatestIntentAsync(owner, noteId, ct);

        if (deleted is null)
        {
            // Only a restore holding the note lock may abandon its own generation.
            // This lookup may race a newer recycle and must never revoke its lease.
            if (await IsActiveNoteAsync(owner, noteId, ct))
                throw new DomainException(40901, "笔记已在笔记库中，不能永久删除；请刷新回收站后重试");

            if (existing is { Phase: RecycleBinPurgePhases.Completed })
            {
                await PurgeMcpResponsesAsync(owner, noteId, mcpRequestId, ct);
                return NoWorkPurgeResult;
            }

            if (existing is { Phase: RecycleBinPurgePhases.DbCommitted } &&
                mcpRequestId.HasValue)
            {
                var committed = await ClaimCommittedIntentAsync(owner, noteId, existing.Id,
                    expectedDeletedAt ?? existing.ExpectedDeletedAt, ct);
                if (committed.Phase == RecycleBinPurgePhases.Completed)
                {
                    await PurgeMcpResponsesAsync(owner, noteId, mcpRequestId, ct);
                    return NoWorkPurgeResult;
                }
                var committedLease = committed.LeaseToken
                    ?? throw new DomainException(40901, "笔记永久清理租约缺失，请刷新后重试");
                var committedDeletedAt = committed.ExpectedDeletedAt
                    ?? throw new DomainException(40901, "笔记永久清理代次缺失，请刷新后重试");
                await materials.CompletePurgeAsync(owner, noteId, committedDeletedAt, ct);
                await MarkCompletedAsync(committed.Id, committedLease, ct);
                await PurgeMcpResponsesAsync(owner, noteId, mcpRequestId, ct);
                return Result(committed);
            }

            throw new DomainException(40401, "笔记不存在或已永久删除");
        }

        if (existing is { Phase: RecycleBinPurgePhases.Abandoned })
            throw new DomainException(40901, "该笔记此前的一次永久清理已取消，请刷新回收站后重新确认");
        if (existing is { Phase: RecycleBinPurgePhases.Completed })
        {
            await materials.CompletePurgeAsync(owner, noteId, deleted.DeletedAt, ct);
            await PurgeMcpResponsesAsync(owner, noteId, mcpRequestId, ct);
            return Result(existing);
        }

        var intent = await ClaimIntentAsync(
            owner,
            noteId,
            deleted.DeletedAt,
            deleted.Title,
            ct);
        if (intent.Phase == RecycleBinPurgePhases.Completed)
        {
            await materials.CompletePurgeAsync(owner, noteId, deleted.DeletedAt, ct);
            await PurgeMcpResponsesAsync(owner, noteId, mcpRequestId, ct);
            return NoWorkPurgeResult;
        }
        var leaseToken = intent.LeaseToken
            ?? throw new DomainException(40901, "笔记永久清理租约缺失，请刷新后重试");

        try
        {
            var effectiveExpected = deleted.DeletedAt;
            if (intent.Phase == RecycleBinPurgePhases.DbCommitted)
            {
                await RenewIntentLeaseAsync(intent.Id, leaseToken, ct);
                await materials.CompletePurgeAsync(owner, noteId, effectiveExpected, ct);
                await MarkCompletedAsync(intent.Id, leaseToken, ct);
                await PurgeMcpResponsesAsync(owner, noteId, mcpRequestId, ct);
                return Result(intent);
            }

            var purgeStarted = deleted is not null
                && await materials.IsPurgeStartedAsync(owner, noteId, ct);
            var recovery = deleted is null || purgeStarted;

            // Discovery is best effort on retry: the first attempt may already have deleted
            // task files. The durable id sets in the intent are the cleanup handles that keep
            // the PostgreSQL rows discoverable in that case.
            var discoveredAsrTaskIds = await asr.ListForNoteAsync(owner, noteId, ct);
            var discoveredDerivedTasks = await derived.ListTasksAsync(owner, noteId, ct);
            var asrTaskIds = UnionIds(discoveredAsrTaskIds, ReadIds(intent.AsrTaskIdsJson));
            var derivedTaskIds = UnionIds(
                discoveredDerivedTasks.Select(task => task.Request.TaskId),
                ReadIds(intent.DerivedTaskIdsJson));
            var asrTaskIdSet = asrTaskIds.ToArray();
            var attempts = await db.NoteAsrAttempts
                .Where(row => row.OwnerId == owner
                    && (row.NoteId == noteId || asrTaskIdSet.Contains(row.TaskId)))
                .ToListAsync(ct);
            if (!recovery && attempts.Any(row => row.State == "Leased"
                    || (row.State == "Queued" && !row.StopRequested)))
                throw new DomainException(40901, "笔记的转写执行快照仍在进行，请等待任务结束或停止后重试永久删除");
            var attemptIds = attempts.Select(row => row.Id).ToArray();
            var now = DateTimeOffset.UtcNow;
            var leases = attemptIds.Length == 0
                ? new List<NoteAsrLeaseEntity>()
                : await db.NoteAsrLeases
                    .Where(row => row.OwnerId == owner && attemptIds.Contains(row.AttemptId))
                    .ToListAsync(ct);
            if (!recovery && leases.Any(row => row.Status == "Active" && row.ExpiresAt > now))
                throw new DomainException(40901, "笔记的转写租约仍有效，请等待任务结束或停止后重试永久删除");
            var receipts = attemptIds.Length == 0
                ? new List<NoteAsrAckReceiptEntity>()
                : await db.NoteAsrAckReceipts
                    .Where(row => row.OwnerId == owner && attemptIds.Contains(row.AttemptId))
                    .ToListAsync(ct);
            var evidence = attemptIds.Length == 0 && asrTaskIdSet.Length == 0
                ? new List<NoteAsrSegmentEvidenceEntity>()
                : await db.NoteAsrSegmentEvidence
                    .Where(row => row.OwnerId == owner
                        && (attemptIds.Contains(row.AttemptId)
                            || asrTaskIdSet.Contains(row.TaskId)))
                    .ToListAsync(ct);
            var batchJobs = await db.NoteAsrBatchJobs
                .Where(row => row.OwnerId == owner
                    && (asrTaskIdSet.Contains(row.TaskId)
                        || (row.AttemptId.HasValue && attemptIds.Contains(row.AttemptId.Value))))
                .ToListAsync(ct);
            if (!recovery && batchJobs.Any(row => !TerminalBatchStatuses.Contains(row.Status)))
                throw new DomainException(40901, "笔记的 Batch 任务仍在进行，请等待任务结束或取消后重试永久删除");

            // A recycle stop can leave the last in-flight step marked Running. Its worker
            // owns the run lease until the provider has returned, even after StopRequested.
            // Check before deleting attachments as well as at the eventual task file delete.
            foreach (var taskId in discoveredAsrTaskIds)
            {
                using var runner = asr.TryRunLease(owner, taskId);
                var state = await asr.ReadAsync(owner, taskId, ct);
                if (runner is null || !recovery && !state.StopRequested && NoteAsrTaskStore.Active(state))
                    throw new DomainException(40901, "笔记的转写任务正在执行，请等待任务结束或停止后重试永久删除");
            }
            foreach (var task in discoveredDerivedTasks)
            {
                using var runner = derived.TryRunLease(owner, task.Request.TaskId);
                if (runner is null || !recovery && NoteDerivedStore.IsActive(task))
                    throw new DomainException(40901, "笔记的派生任务正在执行，请等待任务结束或停止后重试永久删除");
            }

            // Refresh the lease before the potentially slow inventory/contributor work.
            await RenewIntentLeaseAsync(intent.Id, leaseToken, ct);
            var savedLogIds = ReadIds(intent.AiLogIdsJson);
            if (purgeContributors is not null)
            {
                foreach (var contributor in purgeContributors)
                    savedLogIds.UnionWith((await contributor.StagePurgeAsync(owner, noteId, ct)).AiLogIds);
            }

            // ASR and derived task ids occupy independent namespaces. Revalidate even saved
            // handles: an interrupted purge from an older build may have mixed the two sets.
            var asrSourceIds = asrTaskIds.Select(id => id.ToString("D")).ToArray();
            var derivedSourceIds = derivedTaskIds.Select(id => id.ToString("D")).ToArray();
            var batchSourceIds = batchJobs.Select(batch => batch.Id.ToString("D")).ToArray();
            var inventory = await db.AiRequestLogs
                .Where(log => log.UserId == owner && (
                    (log.SourceObjectType == AsrSourceType && asrSourceIds.Contains(log.SourceObjectId)) ||
                    (log.SourceObjectType == DerivedSourceType && derivedSourceIds.Contains(log.SourceObjectId)) ||
                    (log.SourceObjectType == BatchSourceType && batchSourceIds.Contains(log.SourceObjectId)) ||
                    (log.SourceObjectType != AsrSourceType && log.SourceObjectType != DerivedSourceType &&
                        savedLogIds.Contains(log.Id))))
                .Select(log => new { log.Id, log.Status, log.ExecutionExpiresAt })
                .ToListAsync(ct);
            if (inventory.Any(log => log.Status == "running" && log.ExecutionExpiresAt > now))
                throw new DomainException(40901, "笔记的模型调用仍在进行，请等待调用结束后重试永久删除");
            var logIdSet = inventory.Select(log => log.Id).ToArray();
            var images = logIdSet.Length == 0
                ? new List<AiCallImageEntity>()
                : await db.AiCallImages.Where(row => logIdSet.Contains(row.LogId)).ToListAsync(ct);
            var audio = logIdSet.Length == 0
                ? new List<AiCallAudioEntity>()
                : await db.AiCallAudio.Where(row => logIdSet.Contains(row.LogId)).ToListAsync(ct);
            var references = AttachmentReferences(images, audio);

            // Two notes can consume the same handle. Serialize their reference checks
            // until the first note's attachment rows have actually been removed in SQL.
            await using var attachmentLock = references.Count == 0
                ? null : await materials.LockAttachmentPurgeAsync(owner, ct);
            // Check the entire inventory before marking the note or committing staged
            // suggestions. An unsupported source must leave the note restorable.
            foreach (var reference in references)
                await PermanentAttachments.ValidatePurgeAsync(owner, reference, logIdSet, ct);

            // Persist inventory and every cleanup handle before any destructive step. If the
            // PostgreSQL commit below rolls back, the retry still knows which task/log rows
            // belonged to the note even though their files have already been deleted.
            var materialVersionCount = await materials.CountVersionsForNoteAsync(owner, noteId, ct);
            intent.AsrTaskIdsJson = WriteIds(asrTaskIds);
            intent.DerivedTaskIdsJson = WriteIds(derivedTaskIds);
            intent.AiLogIdsJson = WriteIds(logIdSet);
            intent.MaterialVersions = Math.Max(
                intent.MaterialVersions,
                materialVersionCount);
            intent.AsrTasks = Math.Max(intent.AsrTasks, asrTaskIds.Count);
            intent.DerivedTasks = Math.Max(intent.DerivedTasks, derivedTaskIds.Count);
            intent.AiCalls = logIdSet.Length;
            intent.UpdatedAt = now;

            // Mark the ledger before committing staged deletions. If a restore won the race,
            // this mark fails and SaveChanges never commits partial contributor deletes.
            await AssertIntentLeaseAsync(intent.Id, leaseToken, ct);
            if (deleted is not null)
                await materials.MarkPurgeStartedAsync(owner, noteId, effectiveExpected, ct);
            await db.SaveChangesAsync(ct);

            // Destructive filesystem work can take longer than one lease window. Renew after
            // the inventory commit and re-check the token again before the final PostgreSQL
            // commit, whose intent update is itself fenced by the LeaseToken concurrency token.
            await RenewIntentLeaseAsync(intent.Id, leaseToken, ct);
            var logs = logIdSet.Length == 0
                ? new List<AiRequestLogEntity>()
                : await db.AiRequestLogs
                    .Where(log => log.UserId == owner && logIdSet.Contains(log.Id))
                    .ToListAsync(ct);
            // Recheck under each provider's own lock when retiring the actual object.
            foreach (var reference in references)
                await PermanentAttachments.PurgeAsync(owner, reference, logIdSet, ct);

            await asr.DeleteForNoteAsync(owner, noteId, ct);
            await derived.DeleteNoteAsync(owner, noteId, ct);
            if (processing is not null)
                await processing.DeleteForNoteAsync(owner, noteId, ct);

            db.NoteAsrSegmentEvidence.RemoveRange(evidence);
            if (attempts.Count > 0)
            {
                db.NoteAsrAckReceipts.RemoveRange(receipts);
                db.NoteAsrLeases.RemoveRange(leases);
                db.NoteAsrAttempts.RemoveRange(attempts);
            }
            if (batchJobs.Count > 0)
                db.NoteAsrBatchJobs.RemoveRange(batchJobs);

            if (logIdSet.Length > 0)
            {
                var jobs = await db.AiAsrJobs
                    .Where(row => row.OwnerId == owner && logIdSet.Contains(row.LogId))
                    .ToListAsync(ct);
                var observations = await db.AiAsrTransportObservations
                    .Where(row => logIdSet.Contains(row.LogId))
                    .ToListAsync(ct);
                db.AiAsrTransportObservations.RemoveRange(observations);
                db.AiAsrJobs.RemoveRange(jobs);
                db.AiCallImages.RemoveRange(images);
                db.AiCallAudio.RemoveRange(audio);
                foreach (var log in logs)
                {
                    await AiResponseContentAudit.DeleteAsync(responseContentStore, log, ct);
                    AiRequestContentPurger.ClearLog(log, DateTimeOffset.UtcNow,
                        "native_note_permanently_deleted");
                }
            }

            // The material ledger keeps the tombstone until PostgreSQL commits below.
            // Refuse a missing tombstone here: recovery without a current generation is
            // indistinguishable from an old request racing a restore.
            var materialResult = await materials.PurgeDeletedAsync(
                owner, noteId, effectiveExpected, ct: ct);
            var finalCounts = new NativeNotePurgeCounts(
                Math.Max(intent.MaterialVersions, materialResult.MaterialVersions),
                Math.Max(intent.AsrTasks, asrTaskIds.Count),
                Math.Max(intent.DerivedTasks, derivedTaskIds.Count),
                Math.Max(intent.AiCalls, logIdSet.Length),
                Math.Max(intent.AiImages, images.Count),
                Math.Max(intent.AiAudio, audio.Count));

            audit.Enqueue(new CreateAuditLogRequest(
                owner,
                AuditActorType.System,
                "recycle_bin.note.purge",
                "native_note",
                noteId.ToString("D"),
                "recycle-bin",
                AuditResult.Success,
                null,
                null,
                null,
                new Dictionary<string, string>
                {
                    ["materialVersions"] = finalCounts.MaterialVersions.ToString(),
                    ["asrTasks"] = finalCounts.AsrTasks.ToString(),
                    ["derivedTasks"] = finalCounts.DerivedTasks.ToString(),
                    ["asrAttempts"] = attempts.Count.ToString(),
                    ["asrLeases"] = leases.Count.ToString(),
                    ["asrAckReceipts"] = receipts.Count.ToString(),
                    ["asrSegmentEvidence"] = evidence.Count.ToString(),
                    ["asrBatchJobs"] = batchJobs.Count.ToString(),
                    ["aiCalls"] = finalCounts.AiCalls.ToString(),
                    ["aiImages"] = finalCounts.AiImages.ToString(),
                    ["aiAudio"] = finalCounts.AiAudio.ToString()
                },
                null,
                null));

            intent.Phase = RecycleBinPurgePhases.DbCommitted;
            intent.MaterialVersions = finalCounts.MaterialVersions;
            intent.AsrTasks = finalCounts.AsrTasks;
            intent.DerivedTasks = finalCounts.DerivedTasks;
            intent.AiCalls = finalCounts.AiCalls;
            intent.AiImages = finalCounts.AiImages;
            intent.AiAudio = finalCounts.AiAudio;
            intent.LastError = null;
            intent.UpdatedAt = DateTimeOffset.UtcNow;
            await AssertIntentLeaseAsync(intent.Id, leaseToken, ct);
            // One SaveChanges is the PostgreSQL commit: deleted rows, audit row and the
            // durable "database committed" phase either all land or all roll back.
            await db.SaveChangesAsync(ct);

            await materials.CompletePurgeAsync(owner, noteId, effectiveExpected, ct);
            await MarkCompletedAsync(intent.Id, leaseToken, ct);
            await PurgeMcpResponsesAsync(owner, noteId, mcpRequestId, ct);

            logger?.LogInformation(
                "Native note permanently deleted: note {NoteId}, materials {MaterialVersions}, asr {AsrTasks}, derived {DerivedTasks}",
                noteId,
                finalCounts.MaterialVersions,
                finalCounts.AsrTasks,
                finalCounts.DerivedTasks);
            return Result(intent);
        }
        catch (DbUpdateConcurrencyException error)
        {
            db.ChangeTracker.Clear();
            await ReleaseIntentAsync(intent.Id, leaseToken, error.Message, CancellationToken.None);
            throw new DomainException(40901, "该笔记的永久清理租约已变化，请刷新后重试");
        }
        catch (Exception error)
        {
            // The failed attempt may have left tracked deletes in memory. A real request
            // would dispose them; clear them here so releasing the lease cannot commit a
            // partial purge.
            db.ChangeTracker.Clear();
            await ReleaseIntentAsync(
                intent.Id, leaseToken, error.Message, CancellationToken.None);
            throw;
        }
    }

    private IPermanentFileAttachmentStore PermanentAttachments =>
        attachments as IPermanentFileAttachmentStore
        ?? throw new DomainException(50301, "笔记附件永久清理服务暂不可用，请稍后重试");

    private Task PurgeMcpResponsesAsync(Guid owner, Guid noteId, Guid? exceptRequestId,
        CancellationToken ct)
        => mcpOperations is null
            ? Task.CompletedTask
            : mcpOperations.PurgeNoteResponsesAsync(owner, noteId, exceptRequestId, ct);

    private static HashSet<FileAttachmentRef> AttachmentReferences(
        List<AiCallImageEntity> images, List<AiCallAudioEntity> audio)
    {
        // AI calls describe inputs before storing them. Only an entirely empty handle
        // means there is no stored object. An incomplete binding cannot authorize deletion.
        var handles = images.Select(row => (row.ObjectKey, row.ProviderKey, row.ProviderId))
            .Concat(audio.Select(row => (row.ObjectKey, row.ProviderKey, row.ProviderId)));
        var references = new HashSet<FileAttachmentRef>();
        foreach (var (key, provider, account) in handles)
        {
            if (key is null && provider is null && account is null) continue;
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(provider)
                || account is null || account == Guid.Empty)
                throw new DomainException(40901, "笔记附件缺少原文件账号或条目标识，无法核实永久清理范围");
            references.Add(new FileAttachmentRef(key, provider, account));
        }
        return references;
    }

    private Task<RecycleBinPurgeIntentEntity?> FindIntentAsync(
        Guid owner, Guid noteId, DateTimeOffset deletionAt, CancellationToken ct)
    {
        var generation = GenerationKey(deletionAt);
        return db.RecycleBinPurgeIntents
            .AsNoTracking()
            .SingleOrDefaultAsync(row =>
                row.UserId == owner
                && row.Domain == NoteDomain
                && row.ItemId == noteId
                && row.Generation == generation, ct);
    }

    private Task<RecycleBinPurgeIntentEntity?> FindLatestIntentAsync(
        Guid owner, Guid noteId, CancellationToken ct) =>
        db.RecycleBinPurgeIntents
            .AsNoTracking()
            .Where(row => row.UserId == owner
                && row.Domain == NoteDomain
                && row.ItemId == noteId)
            .OrderByDescending(row => row.CreatedAt)
            .FirstOrDefaultAsync(ct);

    internal Task<RecycleBinPurgeIntentEntity> ClaimIntentAsync(
        Guid owner, Guid noteId, DateTimeOffset deletionAt, string title,
        CancellationToken ct)
    {
        var generation = GenerationKey(deletionAt);
        return AdvisoryLock.RunAsync(
            db,
            LockKey(owner, noteId),
            async () =>
            {
                var now = DateTimeOffset.UtcNow;
                var current = await materials.GetDeletedAsync(owner, noteId, ct);
                if (current is null || current.DeletedAt != deletionAt)
                    throw new DomainException(40901, "笔记已恢复或状态已变化，不能继续永久清理");

                var intent = await db.RecycleBinPurgeIntents.SingleOrDefaultAsync(row =>
                    row.UserId == owner
                    && row.Domain == NoteDomain
                    && row.ItemId == noteId
                    && row.Generation == generation, ct);
                if (intent is null)
                {
                    intent = new RecycleBinPurgeIntentEntity
                    {
                        UserId = owner,
                        Domain = NoteDomain,
                        ItemId = noteId,
                        Generation = generation,
                        ExpectedDeletedAt = deletionAt,
                        Title = title,
                        Phase = RecycleBinPurgePhases.Pending,
                        AttemptCount = 1,
                        LeaseToken = Guid.NewGuid(),
                        LeaseExpiresAt = now.Add(PurgeLease),
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    db.RecycleBinPurgeIntents.Add(intent);
                    await db.SaveChangesAsync(ct);
                    return intent;
                }

                if (intent.Phase == RecycleBinPurgePhases.Completed)
                    return intent;
                if (intent.Phase == RecycleBinPurgePhases.Abandoned)
                    throw new DomainException(40901, "该笔记此前的永久清理意图已废弃，请刷新回收站后重新确认");
                // A db_committed intent no longer owns destructive work: completion only
                // removes the ledger tombstone and marks the intent done. Let the retry take
                // the lease immediately instead of waiting for a crashed attempt to expire.
                if (intent.Phase != RecycleBinPurgePhases.DbCommitted
                    && intent.LeaseToken.HasValue
                    && (intent.LeaseExpiresAt is null || intent.LeaseExpiresAt > now))
                    throw new DomainException(40901, "该笔记的永久清理正在进行，请稍后重试");

                if (intent.Phase != RecycleBinPurgePhases.DbCommitted)
                    intent.Phase = RecycleBinPurgePhases.Pending;
                intent.AttemptCount++;
                intent.LeaseToken = Guid.NewGuid();
                intent.LeaseExpiresAt = now.Add(PurgeLease);
                intent.UpdatedAt = now;
                intent.LastError = null;
                if (string.IsNullOrWhiteSpace(intent.Title)) intent.Title = title;
                intent.ExpectedDeletedAt ??= deletionAt;
                await db.SaveChangesAsync(ct);
                return intent;
            },
            ct);
    }

    private Task<RecycleBinPurgeIntentEntity> ClaimCommittedIntentAsync(
        Guid owner, Guid noteId, Guid intentId, DateTimeOffset? expectedDeletedAt,
        CancellationToken ct)
        => AdvisoryLock.RunAsync(
            db,
            LockKey(owner, noteId),
            async () =>
            {
                var intent = await db.RecycleBinPurgeIntents.SingleOrDefaultAsync(row =>
                    row.Id == intentId && row.UserId == owner &&
                    row.Domain == NoteDomain && row.ItemId == noteId, ct)
                    ?? throw new DomainException(40901, "笔记永久清理意图不存在，请刷新后重试");
                if (intent.Phase == RecycleBinPurgePhases.Completed) return intent;
                if (intent.Phase != RecycleBinPurgePhases.DbCommitted ||
                    intent.ExpectedDeletedAt is not { } committedDeletedAt ||
                    expectedDeletedAt is not { } requestedDeletedAt ||
                    committedDeletedAt != requestedDeletedAt)
                    throw new DomainException(40901,
                        "笔记永久清理代次已变化，不能恢复当前 requestId");

                var now = DateTimeOffset.UtcNow;
                intent.AttemptCount++;
                intent.LeaseToken = Guid.NewGuid();
                intent.LeaseExpiresAt = now.Add(PurgeLease);
                intent.UpdatedAt = now;
                intent.LastError = null;
                await db.SaveChangesAsync(ct);
                return intent;
            },
            ct);

    private static HashSet<Guid> UnionIds(IEnumerable<Guid> first, IEnumerable<Guid> second)
    {
        var result = new HashSet<Guid>(first);
        result.UnionWith(second);
        return result;
    }

    private static HashSet<Guid> ReadIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<Guid[]>(json, Json) is { } ids
                ? [.. ids]
                : [];
        }
        catch (JsonException)
        {
            // Corrupt intent metadata must not make an otherwise recoverable purge
            // permanently undeletable. Current discovery still covers live files.
            return [];
        }
    }

    private static string WriteIds(IEnumerable<Guid> ids) =>
        JsonSerializer.Serialize(
            ids.Distinct().OrderBy(id => id).Select(id => id.ToString("D")).ToArray(),
            Json);

    internal async Task RenewIntentLeaseAsync(
        Guid intentId, Guid leaseToken, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (db.Database.IsRelational())
        {
            var updated = await db.RecycleBinPurgeIntents
                .Where(row => row.Id == intentId
                    && row.LeaseToken == leaseToken
                    && row.Phase != RecycleBinPurgePhases.Completed
                    && row.Phase != RecycleBinPurgePhases.Abandoned)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.LeaseExpiresAt, now.Add(PurgeLease))
                    .SetProperty(row => row.UpdatedAt, now), ct);
            if (updated == 0)
                throw new DomainException(40901, "笔记永久清理租约已变化，请刷新后重试");
            return;
        }

        var intent = await db.RecycleBinPurgeIntents
            .SingleOrDefaultAsync(row => row.Id == intentId, ct)
            ?? throw new DomainException(40901, "笔记永久清理意图不存在，请刷新后重试");
        if (intent.LeaseToken != leaseToken
            || intent.Phase is RecycleBinPurgePhases.Completed
                or RecycleBinPurgePhases.Abandoned)
            throw new DomainException(40901, "笔记永久清理租约已变化，请刷新后重试");
        intent.LeaseExpiresAt = now.Add(PurgeLease);
        intent.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    internal async Task AssertIntentLeaseAsync(
        Guid intentId, Guid leaseToken, CancellationToken ct)
    {
        var intent = await db.RecycleBinPurgeIntents.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == intentId, ct)
            ?? throw new DomainException(40901, "笔记永久清理意图不存在，请刷新后重试");
        if (intent.LeaseToken != leaseToken
            || intent.Phase is RecycleBinPurgePhases.Completed
                or RecycleBinPurgePhases.Abandoned
            || intent.LeaseExpiresAt is null
            || intent.LeaseExpiresAt <= DateTimeOffset.UtcNow)
            throw new DomainException(40901, "笔记永久清理租约已变化或已过期，请刷新后重试");
    }

    internal async Task MarkCompletedAsync(
        Guid intentId, Guid leaseToken, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (db.Database.IsRelational())
        {
            var updated = await db.RecycleBinPurgeIntents
                .Where(row => row.Id == intentId
                    && row.LeaseToken == leaseToken
                    && row.Phase != RecycleBinPurgePhases.Completed
                    && row.Phase != RecycleBinPurgePhases.Abandoned)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Phase, RecycleBinPurgePhases.Completed)
                    .SetProperty(row => row.LeaseToken, (Guid?)null)
                    .SetProperty(row => row.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(row => row.UpdatedAt, now)
                    .SetProperty(row => row.CompletedAt, (DateTimeOffset?)now), ct);
            db.ChangeTracker.Clear();
            if (updated == 0)
            {
                var current = await db.RecycleBinPurgeIntents.AsNoTracking()
                    .SingleOrDefaultAsync(row => row.Id == intentId, ct);
                if (current?.Phase == RecycleBinPurgePhases.Completed)
                    return;
                throw new DomainException(40901, "笔记永久清理租约已变化，未覆盖新的处理回执");
            }

            return;
        }

        var intent = await db.RecycleBinPurgeIntents
            .SingleOrDefaultAsync(row => row.Id == intentId, ct)
            ?? throw new DomainException(40901, "笔记永久清理意图不存在，请刷新后重试");
        if (intent.Phase == RecycleBinPurgePhases.Completed)
            return;
        if (intent.Phase == RecycleBinPurgePhases.Abandoned
            || intent.LeaseToken != leaseToken)
            throw new DomainException(40901, "笔记永久清理租约已变化，未覆盖新的处理回执");
        intent.Phase = RecycleBinPurgePhases.Completed;
        intent.LeaseToken = null;
        intent.LeaseExpiresAt = null;
        intent.UpdatedAt = now;
        intent.CompletedAt = now;
        await db.SaveChangesAsync(ct);
    }

    internal async Task ReleaseIntentAsync(
        Guid intentId, Guid leaseToken, string error, CancellationToken ct)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var lastError = error.Length > 2000 ? error[..2000] : error;
            if (db.Database.IsRelational())
            {
                await db.RecycleBinPurgeIntents
                    .Where(row => row.Id == intentId
                        && row.LeaseToken == leaseToken
                        && row.Phase != RecycleBinPurgePhases.Completed
                        && row.Phase != RecycleBinPurgePhases.Abandoned)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(row => row.LeaseToken, (Guid?)null)
                        .SetProperty(row => row.LeaseExpiresAt, (DateTimeOffset?)null)
                        .SetProperty(row => row.LastError, lastError)
                        .SetProperty(row => row.UpdatedAt, now), ct);
                return;
            }

            var intent = await db.RecycleBinPurgeIntents
                .SingleOrDefaultAsync(row => row.Id == intentId, ct);
            if (intent is null
                || intent.Phase == RecycleBinPurgePhases.Completed
                || intent.Phase == RecycleBinPurgePhases.Abandoned
                || intent.LeaseToken != leaseToken)
                return;
            intent.LeaseToken = null;
            intent.LeaseExpiresAt = null;
            intent.LastError = lastError;
            intent.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception releaseError)
        {
            logger?.LogWarning(
                releaseError,
                "Unable to release native-note purge lease for intent {IntentId}",
                intentId);
        }
    }

    private async Task<bool> IsActiveNoteAsync(
        Guid owner, Guid noteId, CancellationToken ct)
    {
        try
        {
            // An in-progress first upload has a lifecycle but no published head.
            var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, ct);
            return snapshot.Status == "Active";
        }
        catch (DomainException error) when (error.ErrorCode == 40401)
        {
            return false;
        }
    }

    private async Task FenceRestoreAgainstActivePurgeAsync(
        Guid owner, Guid noteId, DateTimeOffset deletionAt, CancellationToken ct)
    {
        var intent = await FindIntentAsync(owner, noteId, deletionAt, ct);
        if (intent is null || intent.Phase == RecycleBinPurgePhases.Abandoned)
            return;
        if (intent.Phase is RecycleBinPurgePhases.Completed
            or RecycleBinPurgePhases.DbCommitted)
            throw new DomainException(40901, "笔记的永久删除已提交，不能恢复");
        if (!intent.LeaseToken.HasValue)
            return;

        var now = DateTimeOffset.UtcNow;
        if (intent.LeaseExpiresAt is null || intent.LeaseExpiresAt > now)
            throw new DomainException(40901, "笔记的永久清理正在进行，请稍后重试恢复");

        // Reclaim only the exact expired lease we observed. A concurrent renewal or a new
        // claim must make this conditional update fail instead of clearing a live token.
        if (db.Database.IsRelational())
        {
            var cleared = await db.RecycleBinPurgeIntents
                .Where(row => row.Id == intent.Id
                    && row.Phase == RecycleBinPurgePhases.Pending
                    && row.LeaseToken == intent.LeaseToken
                    && row.LeaseExpiresAt != null
                    && row.LeaseExpiresAt <= now)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.LeaseToken, (Guid?)null)
                    .SetProperty(row => row.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(row => row.LastError, "恢复已回收过期清理租约")
                    .SetProperty(row => row.UpdatedAt, now), ct);
            if (cleared > 0)
                return;

            var current = await FindIntentAsync(owner, noteId, deletionAt, ct);
            if (current is null
                or { Phase: RecycleBinPurgePhases.Abandoned }
                or { Phase: RecycleBinPurgePhases.Pending, LeaseToken: null })
                return;
            throw new DomainException(40901, "笔记永久清理状态已变化，请刷新后重试恢复");
        }

        var tracked = await db.RecycleBinPurgeIntents
            .SingleOrDefaultAsync(row => row.Id == intent.Id, ct);
        if (tracked is null || tracked.Phase == RecycleBinPurgePhases.Abandoned)
            return;
        if (tracked.Phase is RecycleBinPurgePhases.Completed
            or RecycleBinPurgePhases.DbCommitted)
            throw new DomainException(40901, "笔记的永久删除已提交，不能恢复");
        if (tracked.LeaseToken != intent.LeaseToken
            || tracked.LeaseExpiresAt is null
            || tracked.LeaseExpiresAt > now)
            throw new DomainException(40901, "笔记永久清理状态已变化，请刷新后重试恢复");
        tracked.LeaseToken = null;
        tracked.LeaseExpiresAt = null;
        tracked.LastError = "恢复已回收过期清理租约";
        tracked.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    private async Task AbandonPendingIntentAsync(
        Guid owner, Guid noteId, DateTimeOffset deletionAt, CancellationToken ct)
    {
        try
        {
            var generation = GenerationKey(deletionAt);
            var query = db.RecycleBinPurgeIntents.Where(row =>
                row.UserId == owner
                && row.Domain == NoteDomain
                && row.ItemId == noteId
                && row.Generation == generation
                && row.LeaseToken == null
                && row.Phase == RecycleBinPurgePhases.Pending);

            var now = DateTimeOffset.UtcNow;
            const string reason = "笔记已恢复；旧永久清理意图已废弃";
            if (db.Database.IsRelational())
            {
                await query.ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Phase, RecycleBinPurgePhases.Abandoned)
                    .SetProperty(row => row.LeaseToken, (Guid?)null)
                    .SetProperty(row => row.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(row => row.LastError, reason)
                    .SetProperty(row => row.UpdatedAt, now), ct);
                return;
            }

            var intents = await query.ToListAsync(ct);
            if (intents.Count == 0) return;
            foreach (var intent in intents)
            {
                intent.Phase = RecycleBinPurgePhases.Abandoned;
                intent.LeaseToken = null;
                intent.LeaseExpiresAt = null;
                intent.LastError = reason;
                intent.UpdatedAt = now;
            }
            await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            // Restore has already removed the tombstone. The active-note guard in purge
            // still fails closed if this diagnostic cleanup cannot be written.
            logger?.LogWarning(
                error,
                "Unable to abandon stale native-note purge intents for note {NoteId}",
                noteId);
        }
    }

    private static string GenerationKey(DateTimeOffset deletionAt) =>
        RecycleBinPurgeGenerations.FromDeletedAt(deletionAt);

    private static NativeNotePurgeResult Result(RecycleBinPurgeIntentEntity intent) =>
        new(
            intent.MaterialVersions,
            intent.AsrTasks,
            intent.DerivedTasks,
            intent.AiCalls,
            intent.AiImages,
            intent.AiAudio);

    // A completed intent means the destructive work is already done. Reporting zero
    // work lets the unified service answer "already purged" without pretending this
    // request deleted anything again.
    private static readonly NativeNotePurgeResult NoWorkPurgeResult = new(0, 0, 0, 0, 0, 0);

    private sealed record NativeNotePurgeCounts(
        int MaterialVersions,
        int AsrTasks,
        int DerivedTasks,
        int AiCalls,
        int AiImages,
        int AiAudio);

    private static long LockKey(Guid owner, Guid noteId)
    {
        var ownerBytes = owner.ToByteArray();
        var noteBytes = noteId.ToByteArray();
        return BitConverter.ToInt64(ownerBytes, 0)
            ^ BitConverter.ToInt64(ownerBytes, 8)
            ^ BitConverter.ToInt64(noteBytes, 0)
            ^ BitConverter.ToInt64(noteBytes, 8);
    }

    private static void EnsureExpectedDeletedAt(DateTimeOffset actual, DateTimeOffset? expected)
    {
        if (expected.HasValue && expected.Value != actual)
            throw new DomainException(40901, "笔记状态已变化，请刷新回收站后重试");
    }
}
