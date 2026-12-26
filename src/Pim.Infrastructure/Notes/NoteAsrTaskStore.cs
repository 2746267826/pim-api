using System.Text.Json;
using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

/// <summary>Task intents/checkpoints share the material store's persistent local-filesystem deployment boundary.</summary>
public sealed class NoteAsrTaskStore(IOptions<NoteMaterialUploadOptions> options,
    NoteMaterialUploadStore? materials = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal NoteMaterialUploadStore Materials { get; } = materials ?? new(options);
    // Test seam for the evidence/checkpoint failure window. Production leaves this null.
    internal Func<NoteAsrState, Exception?>? CheckpointWriteFailureForTests { get; set; }
    private string Root => Path.Combine(Path.GetFullPath(options.Value.StorageRoot), "asr-tasks");
    private string Folder(Guid owner)
    {
        if (owner == Guid.Empty) throw new DomainException(40101, "请先登录");
        return Path.Combine(Root, owner.ToString("D"));
    }
    private string FilePath(Guid owner, Guid id)
    {
        if (id == Guid.Empty) throw new DomainException(40001, "任务标识无效");
        return Path.Combine(Folder(owner), id.ToString("D") + ".json");
    }
    private string ChainPath(Guid owner, Guid versionId) =>
        Path.Combine(Folder(owner), "chains", versionId.ToString("D") + ".json");
    internal async Task<NoteAsrState> CreateAsync(Guid owner, StartNoteAsrRequest request,
        NoteMaterialVersionDto version, List<NoteAsrStep> steps, NoteAsrRouteConsent? route,
        string? executionMode, int samplesPerCall, CancellationToken ct, NoteAsrSegmentRetry? segmentRetry = null)
    {
        await using var lease = await LockAsync(owner, ct);
        await using var lifecycle = await Materials.LockActiveNoteAsync(owner, version.Upload.NoteId, ct);
        var hash = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(request, Json));
        var path = FilePath(owner, request.TaskId);
        var initial = request.ParentTaskId is null;
        var chained = initial
            ? await TryReadInitialUnlockedAsync(owner, request.VersionId, ct)
            : null;
        if (chained is not null && chained.Request.TaskId != request.TaskId)
        {
            if (File.Exists(path))
            {
                var collision = await ReadAsync(owner, request.TaskId, ct);
                if (collision.Fingerprint != hash)
                    throw new DomainException(40901, "任务标识已绑定另一份输入；原任务保留");
            }
            if (!SameInitialRequest(chained.Request, request))
                throw new DomainException(40901,
                    $"同一材料版本已有转写任务 {chained.Request.TaskId:D}；请使用原任务或显式重跑");
            return chained;
        }
        if (File.Exists(path))
        {
            var existing = await ReadAsync(owner, request.TaskId, ct);
            if (existing.Fingerprint != hash) throw new DomainException(40901, "任务标识已绑定另一份输入；原任务保留");
            if (initial) await WriteChainUnlockedAsync(owner, request.VersionId,
                request.TaskId, ct);
            return existing;
        }
        NoteAsrState? source = null;
        NoteAsrStep? sourceStep = null;
        if (segmentRetry is not null)
        {
            source = await ReadAsync(owner, request.ParentTaskId!.Value, ct);
            if (source.NoteId != version.Upload.NoteId || source.Request.VersionId != request.VersionId ||
                source.InputSha256 != NoteMaterialManifestValidator.Hash(version.InputJson) ||
                source.ManifestSha256 != NoteMaterialManifestValidator.Hash(version.ManifestJson) ||
                source.SegmentRetry is not null || segmentRetry.SourceIndex < 0 ||
                segmentRetry.SourceIndex >= source.Steps.Count)
                throw new DomainException(40901, "单片重转与原任务的固定材料不一致");
            sourceStep = source.Steps[segmentRetry.SourceIndex];
            if (sourceStep.SegmentRetryTaskId is { } previousId && File.Exists(FilePath(owner, previousId)))
            {
                var previous = await ReadAsync(owner, previousId, ct);
                var status = previous.Steps[0].Current.Status;
                if (status == "Unknown" || !previous.StopRequested &&
                    (status is "Queued" or "Running" || AwaitingRoutedCommit(previous)) ||
                    status == "Succeeded" && sourceStep.ProjectedSegmentRetryTaskId != previousId &&
                    sourceStep.ExecutionEpoch == previous.SourceExecutionEpoch)
                    throw new DomainException(40901, "本片已有重转任务，请先核对原任务");
            }
            var recorded = source.SegmentOperations.TryGetValue(request.TaskId, out var reserved);
            if (recorded && reserved != segmentRetry.Fingerprint)
                throw new DomainException(40901, "操作标识已绑定另一片段操作");
            if ((source.Revision != segmentRetry.SourceRevision &&
                 !(recorded && sourceStep.SegmentRetryTaskId == request.TaskId)) || sourceStep.NoContentMarked ||
                !(sourceStep.Current.Status == "Succeeded" || sourceStep.AwaitingExplicitRetranscription) ||
                sourceStep.PendingTranscript is not null)
                throw new DomainException(40901, "片段已变化或已有待采用结果，请刷新后重新确认");
            if (sourceStep.Samples <= 0 || sourceStep.Samples > samplesPerCall)
                throw new DomainException(40901, "所选目标不支持原片段的固定音频长度");
            steps = [NoteAsrStep.ForSegmentRetry(sourceStep)];
        }
        var files = Directory.GetFiles(Folder(owner), "*.json");
        if (files.Length >= 200) throw new DomainException(41301, "转写任务数量达到200，请联系管理员归档后继续");
        var active = 0;
        foreach (var file in files)
        {
            var task = await ReadAsync(owner, Guid.Parse(Path.GetFileNameWithoutExtension(file)), ct);
            if (Active(task)) active++;
        }
        if (active >= 10) throw new DomainException(41301, "本账号待处理转写任务已达10个，请等待或停止部分任务");
        var state = new NoteAsrState { Owner = owner, Request = request, Fingerprint = hash,
            NoteId = version.Upload.NoteId, InputSha256 = NoteMaterialManifestValidator.Hash(version.InputJson),
            ManifestSha256 = NoteMaterialManifestValidator.Hash(version.ManifestJson), Steps = steps,
            Route = route?.Route, RouteConfigRevision = route?.ConfigRevision ?? Guid.Empty,
            RouteConsentVersion = route?.ConsentVersion ?? "", ExecutionMode = executionMode,
            ParentTaskId = request.ParentTaskId, ReprocessReason = request.ReprocessReason,
            SamplesPerCall = samplesPerCall, SegmentRetry = segmentRetry,
            SourceExecutionEpoch = sourceStep?.ExecutionEpoch, SourceSamplesPerCall = source?.SamplesPerCall };
        if (segmentRetry is null && request.ParentTaskId is { } parentTaskId)
        {
            var parent = await ReadAsync(owner, parentTaskId, ct);
            if (parent.NoteId != state.NoteId || parent.Request.VersionId != request.VersionId ||
                parent.InputSha256 != state.InputSha256 || parent.ManifestSha256 != state.ManifestSha256)
                throw new DomainException(40901, "派生任务与父任务的固定材料不一致");
            InheritNoContentDispositions(parent, state);
        }
        if (source is not null && sourceStep is not null)
        {
            source.SegmentOperations[request.TaskId] = segmentRetry!.Fingerprint;
            sourceStep.SegmentRetryTaskId = request.TaskId;
            await SaveCheckpointLockedAsync(source, ct);
        }
        await SaveAsync(state, ct);
        if (initial) await WriteChainUnlockedAsync(owner, request.VersionId, request.TaskId, ct);
        return state;
    }

    private static void InheritNoContentDispositions(NoteAsrState parent, NoteAsrState child)
    {
        foreach (var target in child.Steps)
        {
            NoteAsrStep? source = null;
            if (target.Index >= 0 && target.Index < parent.Steps.Count &&
                parent.Steps[target.Index].SameAudio(target))
            {
                source = parent.Steps[target.Index];
            }
            else
            {
                var matches = parent.Steps.Where(step => step.SameAudio(target)).Take(2).ToArray();
                if (matches.Length == 1) source = matches[0];
            }

            if (source is not { NoContentMarked: true })
                continue;

            if (!target.NoContentMarked)
                target.Attempts.Add(new NoteAsrAttempt { Status = "NoContent" });
            target.NoContentMarked = true;
            target.NoContentOperationId = source.NoContentOperationId;
            target.NoContentOriginTaskId = source.NoContentOriginTaskId ?? parent.Request.TaskId;
            target.NoContentOriginOperationId = source.NoContentOriginOperationId ?? source.NoContentOperationId;
            target.LastDispositionOperationId = source.LastDispositionOperationId;
            target.NoContentPreviousTranscript = source.NoContentPreviousTranscript;
            target.NoContentPreviousEvidenceId = source.NoContentPreviousEvidenceId;
            target.NoContentPreviousLogId = source.NoContentPreviousLogId;
            target.NoContentPreviousStatus = source.NoContentPreviousStatus;
            target.NoContentPreviousError = source.NoContentPreviousError;
            target.NoContentPreviousTranscriptManuallyModified =
                source.NoContentPreviousTranscriptManuallyModified;
            target.DisplayedTranscript = source.NoContentPreviousTranscript;
            target.DisplayedEvidenceId = source.NoContentPreviousEvidenceId;
            target.DisplayedLogId = source.NoContentPreviousLogId;
            target.DisplayedReceiptKind = source.DisplayedReceiptKind;
            target.DisplayedProviderHandle = source.DisplayedProviderHandle;
            target.DisplayedCoverageJson = source.DisplayedCoverageJson;
            target.AwaitingExplicitRetranscription = false;
            target.ExecutionEpoch = source.ExecutionEpoch;
            target.Current.Status = "NoContent";
            target.Current.ErrorMessage = null;
        }

        child.CompletionAcknowledged = child.Steps.All(step =>
            step.Current.Status is "Succeeded" or "NoContent");
    }

    internal Task<NoteAsrState> CreateAsync(Guid owner, StartNoteAsrRequest request,
        NoteMaterialVersionDto version, List<NoteAsrStep> steps, CancellationToken ct) =>
        CreateAsync(owner, request, version, steps, null, null, NoteAsrPlan.SamplesPerCall, ct);
    internal async Task<bool> IsCurrentSegmentRetryAsync(NoteAsrState child, CancellationToken ct)
    {
        if (child.SegmentRetry is not { } binding) return true;
        if (child.Request.ParentTaskId is not { } parentId || child.Steps.Count != 1) return false;
        var source = await ReadAsync(child.Owner, parentId, ct);
        if (binding.SourceIndex < 0 || binding.SourceIndex >= source.Steps.Count) return false;
        var step = source.Steps[binding.SourceIndex];
        return source.Request.VersionId == child.Request.VersionId && source.InputSha256 == child.InputSha256 &&
            source.ManifestSha256 == child.ManifestSha256 && step.SameAudio(child.Steps[0]) &&
            step.SegmentRetryTaskId == child.Request.TaskId && step.ExecutionEpoch == child.SourceExecutionEpoch &&
            !step.NoContentMarked;
    }

    internal async Task<NoteAsrState> ReadAsync(Guid owner, Guid id, CancellationToken ct)
    {
        var path = FilePath(owner, id);
        if (!File.Exists(path)) throw new DomainException(40401, "转写任务不存在");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var state = await JsonSerializer.DeserializeAsync<NoteAsrState>(stream, Json, ct) ?? throw new InvalidDataException("Invalid ASR task");
        if (state.SchemaVersion != 1 || state.Owner != owner || state.Request.TaskId != id) throw new InvalidDataException("Invalid ASR task identity");
        return state;
    }

    /// <summary>
    /// Resolves the one initial paid chain for an owner/version. Explicit reprocess children keep
    /// their parent task id and never become the chain head.
    /// </summary>
    internal async Task<NoteAsrState?> TryReadInitialForVersionAsync(Guid owner, Guid versionId,
        CancellationToken ct)
    {
        if (versionId == Guid.Empty) throw new DomainException(40001, "材料版本标识无效");
        await using var lease = await LockAsync(owner, ct);
        return await TryReadInitialUnlockedAsync(owner, versionId, ct);
    }

    internal async Task<bool> IsCanonicalInitialAsync(Guid owner, Guid taskId, Guid versionId,
        CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        return await IsCanonicalInitialUnlockedAsync(owner, taskId, versionId, ct);
    }

    internal async Task<bool> IsCanonicalInitialUnlockedAsync(Guid owner, Guid taskId,
        Guid versionId, CancellationToken ct)
    {
        var initial = await TryReadInitialUnlockedAsync(owner, versionId, ct);
        return initial?.Request.TaskId == taskId;
    }

    private async Task<NoteAsrState?> TryReadInitialUnlockedAsync(Guid owner, Guid versionId,
        CancellationToken ct)
    {
        var path = ChainPath(owner, versionId);
        if (File.Exists(path))
        {
            var chain = await ReadChainAsync(path, owner, ct);
            if (chain is not null)
            {
                try
                {
                    var state = await ReadAsync(owner, chain.TaskId, ct);
                    if (state.Request.VersionId == versionId && state.Request.ParentTaskId is null)
                        return state;
                }
                catch (DomainException error) when (error.ErrorCode == 40401)
                {
                }
            }
        }

        var existing = await FindInitialUnlockedAsync(owner, versionId, ct);
        if (existing is null) return null;
        await WriteChainUnlockedAsync(owner, versionId, existing.Request.TaskId, ct);
        return existing;
    }

    private async Task<NoteAsrState?> FindInitialUnlockedAsync(Guid owner, Guid versionId,
        CancellationToken ct)
    {
        if (!Directory.Exists(Folder(owner))) return null;
        NoteAsrState? earliest = null;
        foreach (var path in Directory.EnumerateFiles(Folder(owner), "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id))
                continue;
            var state = await ReadAsync(owner, id, ct);
            if (state.Request.VersionId != versionId || state.Request.ParentTaskId is not null)
                continue;
            if (earliest is null || state.CreatedAt < earliest.CreatedAt ||
                state.CreatedAt == earliest.CreatedAt && state.Request.TaskId.CompareTo(earliest.Request.TaskId) < 0)
                earliest = state;
        }
        return earliest;
    }

    internal static bool SameInitialRequest(StartNoteAsrRequest left, StartNoteAsrRequest right) =>
        left.VersionId == right.VersionId &&
        left.ExpectedUserId == right.ExpectedUserId &&
        string.Equals(left.Language, right.Language, StringComparison.Ordinal) &&
        Equals(left.Consent, right.Consent) &&
        Equals(left.Route, right.Route) &&
        left.ParentTaskId is null && right.ParentTaskId is null &&
        string.Equals(left.ReprocessReason, right.ReprocessReason, StringComparison.Ordinal);

    private async Task WriteChainUnlockedAsync(Guid owner, Guid versionId, Guid taskId,
        CancellationToken ct)
    {
        var path = ChainPath(owner, versionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, new AsrChain(taskId), Json, ct);
                await stream.FlushAsync(ct);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static async Task<AsrChain?> ReadChainAsync(string path, Guid owner,
        CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var chain = await JsonSerializer.DeserializeAsync<AsrChain>(stream, Json, ct);
        return chain is { TaskId: var taskId } && taskId != Guid.Empty ? chain : null;
    }

    private sealed record AsrChain(Guid TaskId);
    internal async Task<NoteAsrState> UpdateAsync(Guid owner, Guid id, Action<NoteAsrState> update, CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        return await UpdateLockedAsync(owner, id, update, ct);
    }
    internal async Task<NoteAsrState> UpdateLockedAsync(Guid owner, Guid id,
        Action<NoteAsrState> update, CancellationToken ct)
    {
        var state = await ReadAsync(owner, id, ct);
        await using var lifecycle = await Materials.LockActiveNoteAsync(owner, state.NoteId, ct);
        update(state);
        return await SaveCheckpointLockedAsync(state, ct);
    }

    // Recycle itself must still be able to stop an existing task. Never accept a caller's
    // snapshot here: the owner lock and a fresh read exclude a writer racing permanent purge.
    internal async Task<NoteAsrState> StopLockedAsync(Guid owner, Guid id, CancellationToken ct)
    {
        var state = await ReadAsync(owner, id, ct);
        if (state.StopRequested) return state;
        state.StopRequested = true;
        return await SaveCheckpointLockedAsync(state, ct);
    }

    // The caller holds the task lock and, for result writes, the note lifecycle lock.
    internal async Task<NoteAsrState> SaveCheckpointLockedAsync(NoteAsrState state, CancellationToken ct)
    {
        state.Revision = Guid.NewGuid(); state.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync(state, ct); return state;
    }
    internal async Task<NoteAsrState> ReadLockedAsync(Guid owner, Guid id, CancellationToken ct)
    {
        return await WithLockAsync(owner, token => ReadAsync(owner, id, token), ct);
    }
    /// <summary>
    /// Holds the same owner-scoped checkpoint lock across a file read and the caller's durable
    /// compare-and-swap. This prevents a stop committed in the file from racing a retry/claim CAS.
    /// </summary>
    internal async Task<T> WithLockAsync<T>(Guid owner, Func<CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        return await action(ct);
    }
    internal IEnumerable<(Guid Owner, Guid Id)> Enumerate(Guid? owner = null)
    {
        if (!Directory.Exists(Root)) yield break;
        var folders = owner.HasValue ? new[] { Folder(owner.Value) } : Directory.EnumerateDirectories(Root);
        foreach (var folder in folders)
            if (Guid.TryParseExact(Path.GetFileName(folder), "D", out var user) && Directory.Exists(folder))
                foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var id)) yield return (user, id);
    }
    internal FileStream? TryRunLease(Guid owner, Guid id)
    {
        Directory.CreateDirectory(Folder(owner));
        try { return new(FilePath(owner, id) + ".running", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
    internal FileStream? TryStepLease(Guid owner, Guid id, int stepIndex)
    {
        if (stepIndex < 0) throw new ArgumentOutOfRangeException(nameof(stepIndex));
        Directory.CreateDirectory(Folder(owner));
        var path = FilePath(owner, id) + $".step-{stepIndex:D6}.running";
        try { return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
    internal static bool CloudPipeline(NoteAsrState state) =>
        state.ExecutionMode != NoteAsrExecutionMode.Batch &&
        state.Route is null or NoteAsrRoute.CloudAsr or NoteAsrRoute.CloudMultimodal;
    internal static bool Active(NoteAsrState state) => CloudPipeline(state) &&
        (state.Route is null || state.AttemptId is not null) &&
        (state.Steps.Any(x => x.Current.Status == "Running" ||
             !state.StopRequested && x.Current.Status == "Queued") ||
         AwaitingRoutedCommit(state));

    internal async Task<IReadOnlyList<Guid>> ListForNoteAsync(Guid owner, Guid noteId,
        CancellationToken ct)
    {
        if (noteId == Guid.Empty) throw new DomainException(40001, "笔记标识无效");
        await using var ownerLease = await LockAsync(owner, ct);
        if (!Directory.Exists(Folder(owner))) return [];

        var result = new List<Guid>();
        foreach (var path in Directory.EnumerateFiles(Folder(owner), "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id)) continue;
            var state = await ReadAsync(owner, id, ct);
            if (state.NoteId == noteId) result.Add(id);
        }

        return result;
    }

    internal async Task<IReadOnlyList<Guid>> DeleteForNoteAsync(Guid owner, Guid noteId,
        CancellationToken ct)
    {
        if (noteId == Guid.Empty) throw new DomainException(40001, "笔记标识无效");
        await using var ownerLease = await LockAsync(owner, ct);
        if (!Directory.Exists(Folder(owner))) return [];

        var matching = new List<(Guid Id, string Path)>();
        foreach (var path in Directory.EnumerateFiles(Folder(owner), "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var id)) continue;
            var state = await ReadAsync(owner, id, ct);
            if (state.NoteId == noteId) matching.Add((id, path));
        }
        var runLeases = new List<FileStream>();
        var stepLeases = new List<FileStream>();
        try
        {
            foreach (var item in matching)
            {
                var lease = TryRunLease(owner, item.Id);
                if (lease is null)
                    throw new DomainException(40901, "笔记的转写任务正在执行，请等待任务结束或停止后重试永久删除");
                runLeases.Add(lease);
            }

            foreach (var item in matching)
            {
                var state = await ReadAsync(owner, item.Id, ct);
                for (var stepIndex = 0; stepIndex < state.Steps.Count; stepIndex++)
                {
                    var lease = TryStepLease(owner, item.Id, stepIndex);
                    if (lease is null)
                        throw new DomainException(40901, "笔记的转写分片正在执行，请等待分片结束或停止后重试永久删除");
                    stepLeases.Add(lease);
                }
            }

            foreach (var item in matching) File.Delete(item.Path);
        }
        finally
        {
            foreach (var lease in runLeases) await lease.DisposeAsync();
            foreach (var lease in stepLeases) await lease.DisposeAsync();
        }

        foreach (var item in matching)
        {
            var running = item.Path + ".running";
            if (File.Exists(running)) File.Delete(running);
            foreach (var stepLease in Directory.EnumerateFiles(Folder(owner),
                         Path.GetFileName(item.Path) + ".step-*.running"))
                File.Delete(stepLease);
        }

        return matching.Select(item => item.Id).ToArray();
    }
    internal static NoteAsrStep? RecoverableRoutedStep(NoteAsrState state) =>
        state.Route is not null &&
        NoteAsrRoute.IsCloud(state.Route) &&
        state.AttemptId is not null &&
        state.ExecutionMode != NoteAsrExecutionMode.Batch &&
        !state.StopRequested &&
        !state.CompletionAcknowledged
            ? state.Steps.FirstOrDefault(x =>
                !x.NoContentMarked && !x.AwaitingExplicitRetranscription &&
                (x.Current.Status is "Succeeded" or "Incomplete") &&
                (x.Current.Status != "Succeeded" || x.Current.EvidenceId is null))
            : null;
    internal static bool AwaitingRoutedCommit(NoteAsrState state) =>
        RecoverableRoutedStep(state) is not null;
    internal static NoteAsrTaskDto Describe(NoteAsrState state,
        Guid? canonicalInitialTaskId = null)
    {
        var done = state.Steps.Where(x => x.Current.Status is "Succeeded" or "NoContent").ToArray();
        var noContent = state.Steps.Count(x => x.Current.Status == "NoContent");
        var failed = state.Steps.Count(x => x.Current.Status is not ("Queued" or "Running" or "Succeeded" or "NoContent"));
        var complete = done.Length == state.Steps.Count &&
            (state.Route is null || state.CompletionAcknowledged);
        var phase = complete ? "Succeeded" : state.StopRequested ? "Stopped"
            : state.Steps.Any(x => x.Current.Status == "Running") ? "Running"
            : state.Steps.Any(x => x.Current.Status == "Queued") ? "Queued"
            : AwaitingRoutedCommit(state) ? "Running" : "NeedsAttention";
        return new(state.Request.TaskId, state.Revision, state.NoteId, state.Request.VersionId, state.InputSha256,
            state.ManifestSha256, phase, state.Request.Language, state.Request.Consent, state.CreatedAt, state.UpdatedAt,
            state.Steps.Count, done.Length, failed, state.Steps.Sum(x => x.Samples), done.Sum(x => x.Samples),
            NoteAsrPlan.SampleRate, state.StopRequested,
            IsCanonicalInitial: canonicalInitialTaskId == state.Request.TaskId,
            Route: state.Route, AttemptId: state.AttemptId,
            RouteConfigRevision: state.RouteConfigRevision, RouteConsentVersion: state.RouteConsentVersion,
            ExecutionMode: state.ExecutionMode,
            CanonicalInitialTaskId: canonicalInitialTaskId, NoContentSegments: noContent,
            SourceSegmentIndex: state.SegmentRetry?.SourceIndex);
    }
    private async Task SaveAsync(NoteAsrState state, CancellationToken ct)
    {
        if (CheckpointWriteFailureForTests?.Invoke(state) is { } injected) throw injected;
        var path = FilePath(state.Owner, state.Request.TaskId); var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { await JsonSerializer.SerializeAsync(stream, state, Json, ct); await stream.FlushAsync(ct); stream.Flush(true); }
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private async Task<FileStream> LockAsync(Guid owner, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder(owner));
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new(Path.Combine(Folder(owner), "tasks.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { await Task.Delay(50, ct); }
        }
    }
}
