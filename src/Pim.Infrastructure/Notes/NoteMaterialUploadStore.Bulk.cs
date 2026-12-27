using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    // Only ids, generation stamps and the request digest survive. Titles, paths, contents and
    // preview bodies are not retained in receipts after the user permanently purges a note.
    internal sealed record BulkRecycleWork(string Kind, Guid Id, Dictionary<Guid, DateTimeOffset> Notes);
    private sealed record StoredBulkAttempt(string? Action, string? RequestHash,
        NativeNoteBulkReceiptDto Receipt, BulkRecycleWork[] Pending);

    private static string AttemptKey(Guid operationId, Guid attemptId) => $"{Key(operationId)}/{Key(attemptId)}";

    internal async Task<NativeNoteBulkReceiptDto> ExecuteBulkAsync(Guid userId,
        NativeNoteBulkExecuteRequest request, CancellationToken ct)
    {
        var key = AttemptKey(request.OperationId, request.AttemptId);
        if (request.Action is not ("move" or "recycle") || string.IsNullOrWhiteSpace(request.PreviewToken))
            throw Invalid("请先预览移动或回收范围");
        var selection = new NativeNoteBulkPreviewRequest(request.Action, request.Items,
            NormalizeParent(request.TargetFolderId));
        var normalized = NormalizeBulkItems(selection);
        var hash = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(new
        {
            request.Action, selection.TargetFolderId, request.PreviewToken, normalized
        }, Json));

        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (ledger.BulkAttempts.TryGetValue(key, out var saved))
        {
            if (saved.RequestHash is not null && !string.Equals(saved.RequestHash, hash, StringComparison.Ordinal))
                throw Conflict("该尝试标识已经绑定其他请求，请查询原回执");
            return saved.Receipt;
        }
        var preview = await BuildBulkPreviewAsync(userId, ledger, selection, ct);
        RequireRetryableRoots(ledger, request, preview);
        var results = new List<NativeNoteBulkResultDto>();
        var pending = new List<BulkRecycleWork>();
        var stale = !string.Equals(preview.PreviewToken, request.PreviewToken, StringComparison.Ordinal) ||
            (!preview.CanSubmit && !preview.Items.All(item =>
                item.Status == NativeNoteBulkPreviewStatus.recording));
        foreach (var root in preview.Items)
        {
            ct.ThrowIfCancellationRequested();
            if (stale)
            {
                results.Add(new(root.Kind, root.Id, NativeNoteBulkResultStatus.failed,
                    "范围或目标已变化，请查看最新清单后再次确认"));
                continue;
            }
            if (root.Status == NativeNoteBulkPreviewStatus.recording)
            {
                results.Add(new(root.Kind, root.Id, NativeNoteBulkResultStatus.failed,
                    "正在录音，请在录音设备上停止并保存后重试"));
                continue;
            }
            if (root.Status == NativeNoteBulkPreviewStatus.unchanged)
            {
                results.Add(new(root.Kind, root.Id, NativeNoteBulkResultStatus.unchanged, "原地保留"));
                continue;
            }
            if (request.Action == "move")
            {
                MoveBulkRoot(ledger, root, selection.TargetFolderId);
                results.Add(new(root.Kind, root.Id, NativeNoteBulkResultStatus.succeeded));
                continue;
            }
            var work = StageBulkRecycle(ledger, root);
            if (work.Notes.Count > 0) pending.Add(work);
            results.Add(new(root.Kind, root.Id, work.Notes.Count == 0
                ? NativeNoteBulkResultStatus.succeeded : NativeNoteBulkResultStatus.processing));
        }

        var status = stale ? NativeNoteBulkReceiptStatus.stale : pending.Count > 0
            ? NativeNoteBulkReceiptStatus.processing : NativeNoteBulkReceiptStatus.completed;
        var receipt = new NativeNoteBulkReceiptDto(request.OperationId, request.AttemptId,
            status, results, _clock.GetUtcNow());
        ledger.BulkAttempts.Add(key, new(request.Action, hash, receipt, pending.ToArray()));
        // Commit the scope check, complete subtrees, per-root results and queue-stop work in
        // one atomic ledger replacement. A disconnect cannot leave a mutation without a receipt.
        await SaveLedgerAsync(userId, ledger, ct);
        return receipt;
    }

    private static void RequireRetryableRoots(Ledger ledger, NativeNoteBulkExecuteRequest request,
        NativeNoteBulkPreviewDto preview)
    {
        var previous = ledger.BulkAttempts.Values.Where(attempt =>
            attempt.Receipt.OperationId == request.OperationId && attempt.Action is not null).ToArray();
        if (previous.Any(attempt => attempt.Action != request.Action))
            throw Conflict("逻辑操作标识已用于另一类操作");
        if (previous.Any(attempt => attempt.Receipt.Status == NativeNoteBulkReceiptStatus.processing))
            throw Conflict("原尝试仍在处理，请先查询原回执");
        var completed = previous.Where(attempt =>
                attempt.Receipt.Status == NativeNoteBulkReceiptStatus.completed)
            .SelectMany(attempt => attempt.Receipt.Items).ToArray();
        if (completed.Length == 0) return;
        var retryable = completed.Where(item => item.Status == NativeNoteBulkResultStatus.failed)
            .Select(item => (item.Kind, item.Id)).ToHashSet();
        retryable.ExceptWith(completed.Where(item => item.Status is
                NativeNoteBulkResultStatus.succeeded or NativeNoteBulkResultStatus.unchanged)
            .Select(item => (item.Kind, item.Id)));
        if (preview.Items.Any(item => !retryable.Contains((item.Kind, item.Id))))
            throw Conflict("同一次操作只能重试明确未完成的项目");
    }

    private void MoveBulkRoot(Ledger ledger, NativeNoteBulkPreviewItemDto root, Guid? target)
    {
        if (root.Kind == "note")
        {
            ledger.NoteFolders[Key(root.Id)] = target ?? Guid.Empty;
            return;
        }
        var folder = ledger.Folders[Key(root.Id)];
        ledger.Folders[Key(root.Id)] = folder with
        {
            ParentFolderId = target,
            Name = root.NewName ?? folder.Name,
            UpdatedAt = NextFolderUpdateAt(folder.UpdatedAt)
        };
    }

    private BulkRecycleWork StageBulkRecycle(Ledger ledger, NativeNoteBulkPreviewItemDto root)
    {
        var notes = root.Members.Where(member => member.Kind == "note").ToList();
        if (root.Kind == "note") notes.Add(new("note", root.Id, root.Name, root.Path));
        var generations = new Dictionary<Guid, DateTimeOffset>();
        foreach (var note in notes)
        {
            var deletedAt = NextLifecycleTime(ledger, note.Id);
            StageNoteDeletion(ledger, new(note.Id, note.Name, deletedAt, ledger.Heads[Key(note.Id)]));
            generations.Add(note.Id, deletedAt);
        }
        if (root.Kind == "folder")
        {
            var ids = root.Members.Where(member => member.Kind == "folder")
                .Select(member => member.Id).Append(root.Id).ToHashSet();
            var assignments = notes.ToDictionary(note => Key(note.Id),
                note => ledger.NoteFolders[Key(note.Id)], StringComparer.Ordinal);
            // All active members are already tombstoned in this transaction. Previously recycled
            // notes must not be swept back into the library when this group is restored.
            StageFolderDeletion(ledger, root.Id, ids, assignments, pending: false);
        }
        return new(root.Kind, root.Id, generations);
    }

    internal async Task<NativeNoteBulkReceiptDto> ReadBulkReceiptAsync(Guid userId, Guid operationId,
        Guid attemptId, bool closeIfMissing, CancellationToken ct)
    {
        var key = AttemptKey(operationId, attemptId);
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (ledger.BulkAttempts.TryGetValue(key, out var existing)) return existing.Receipt;
        if (!closeIfMissing) throw new DomainException(40401, "暂未查到该次回执，请继续核实");
        // The same account lock serializes this fence with execution. If a request arrives
        // later it must return the closed receipt without applying any part of its payload.
        var receipt = new NativeNoteBulkReceiptDto(operationId, attemptId,
            NativeNoteBulkReceiptStatus.closed, [], _clock.GetUtcNow());
        ledger.BulkAttempts.Add(key, new(null, null, receipt, []));
        await SaveLedgerAsync(userId, ledger, ct);
        return receipt;
    }

    internal async Task<IReadOnlyList<NativeNoteBulkReceiptDto>> PendingBulkReceiptsAsync(
        Guid userId, CancellationToken ct)
    {
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        return ledger.BulkAttempts.Values.Where(attempt => attempt.Pending.Length > 0)
            .Select(attempt => attempt.Receipt).ToArray();
    }

    internal async Task<NativeNoteBulkReceiptDto> ResumeBulkRecycleAsync(Guid userId,
        NativeNoteBulkReceiptDto receipt, Func<BulkRecycleWork, Task<bool>> stopQueued, CancellationToken ct)
    {
        // Never hold transaction.lock while entering the task stores or the advisory lock.
        // Re-read pending work after entering this gate: a concurrent recovery may have finished.
        await using var gate = await LockAsync(userId, ct, "bulk-recycle.lock");
        var key = AttemptKey(receipt.OperationId, receipt.AttemptId);
        StoredBulkAttempt attempt;
        await using (var lease = await LockAsync(userId, ct))
            attempt = (await LoadLedgerAsync(userId, ct)).BulkAttempts[key];
        if (attempt.Pending.Length == 0) return attempt.Receipt;
        var done = new HashSet<(string Kind, Guid Id)>();
        foreach (var work in attempt.Pending)
            if (await stopQueued(work)) done.Add((work.Kind, work.Id));
        if (done.Count == 0) return attempt.Receipt;
        var remaining = attempt.Pending.Where(item => !done.Contains((item.Kind, item.Id))).ToArray();
        var updated = attempt.Receipt with
        {
            Status = remaining.Length == 0 ? NativeNoteBulkReceiptStatus.completed
                : NativeNoteBulkReceiptStatus.processing,
            Items = attempt.Receipt.Items.Select(item => done.Contains((item.Kind, item.Id))
                ? item with { Status = NativeNoteBulkResultStatus.succeeded } : item).ToArray()
        };
        await using var finish = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        ledger.BulkAttempts[key] = attempt with { Receipt = updated, Pending = remaining };
        await SaveLedgerAsync(userId, ledger, ct);
        return updated;
    }
}
