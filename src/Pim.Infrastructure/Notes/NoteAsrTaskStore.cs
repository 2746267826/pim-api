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
    private string TranscriptEditHistoryPath(Guid owner, Guid noteId) =>
        Path.Combine(Folder(owner), "transcript-edit-history", noteId.ToString("D") + ".json");
    internal async Task<NoteAsrState> CreateAsync(Guid owner, StartNoteAsrRequest request,
        NoteMaterialVersionDto version, List<NoteAsrStep> steps, NoteAsrRouteConsent? route,
        string? executionMode, int samplesPerCall, CancellationToken ct,
        NoteAsrSegmentRetry? segmentRetry = null, string recordingScope = "all_recordings")
    {
        if (recordingScope is not ("all_recordings" or "new_recordings"))
            throw new DomainException(40001, "录音处理范围无效");
        await using var lease = await LockAsync(owner, ct);
        await using var lifecycle = await Materials.LockActiveNoteAsync(owner, version.Upload.NoteId, ct);
        var hash = Fingerprint(request, recordingScope);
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
            if (!SameInitialRequest(chained.Request, request) ||
                !string.Equals(chained.RecordingScope, recordingScope, StringComparison.Ordinal))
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
            SourceExecutionEpoch = sourceStep?.ExecutionEpoch, SourceSamplesPerCall = source?.SamplesPerCall,
            RecordingScope = recordingScope, DirectBaseVersionId = version.Upload.BaseVersionId };
        if (source is not null)
            state.Speakers = source.Speakers.Select(CloneSpeaker).ToList();
        state.PlanIdentity = NoteAsrPlan.TaskPlanIdentity(state);
        if (segmentRetry is null && request.ParentTaskId is null &&
            recordingScope == "new_recordings")
            await ReuseFromDirectBaseAsync(owner, version, state, ct);
        if (segmentRetry is null && request.ParentTaskId is { } parentTaskId)
        {
            var parent = await ReadAsync(owner, parentTaskId, ct);
            if (parent.NoteId != state.NoteId || parent.Request.VersionId != request.VersionId ||
                parent.InputSha256 != state.InputSha256 || parent.ManifestSha256 != state.ManifestSha256)
                throw new DomainException(40901, "派生任务与父任务的固定材料不一致");
            InheritNoContentDispositions(parent, state);
            state.Speakers = parent.Speakers.Select(CloneSpeaker).ToList();
        }
        state.Speakers = (await ReadSpeakersLockedAsync(owner, state.NoteId, ct))
            .Select(CloneSpeaker).ToList();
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

    internal static string Fingerprint(StartNoteAsrRequest request, string recordingScope)
    {
        var serialized = JsonSerializer.Serialize(request, Json);
        if (recordingScope == "all_recordings")
            return NoteMaterialManifestValidator.Hash(serialized);
        return NoteMaterialManifestValidator.Hash(serialized + "|recordingScope:" + recordingScope);
    }

    private async Task ReuseFromDirectBaseAsync(Guid owner, NoteMaterialVersionDto version,
        NoteAsrState target, CancellationToken ct)
    {
        if (version.Upload.BaseVersionId is not { } baseVersionId) return;
        var source = await TryReadInitialUnlockedAsync(owner, baseVersionId, ct);
        if (source is null || source.NoteId != version.Upload.NoteId ||
            source.Request.VersionId != baseVersionId ||
            !string.Equals(NoteAsrPlan.TaskPlanIdentity(source), target.PlanIdentity,
                StringComparison.Ordinal))
            return;

        var sourceSteps = source.Steps;
        var matchedAny = false;
        foreach (var targetStep in target.Steps)
        {
            var matches = sourceSteps.Where(step =>
                NoteAsrPlan.SameReuseAudioPlan(step, targetStep)).Take(2).ToArray();
            if (matches.Length != 1) continue;
            var sourceStep = matches[0];
            if (sourceStep.NoContentMarked)
            {
                CopyNoContentDisposition(source, sourceStep, targetStep);
                targetStep.ReusedFromBaseVersion = true;
                matchedAny = true;
                continue;
            }
            if (sourceStep.Current.Status != "Succeeded" ||
                sourceStep.AwaitingExplicitRetranscription || sourceStep.PendingTranscript is not null ||
                sourceStep.SegmentRetryTaskId is not null ||
                sourceStep.ProjectedSegmentRetryTaskId is not null ||
                sourceStep.AdoptedSegmentRetryTaskId is not null ||
                sourceStep.DisplayedTranscript is null)
                continue;
            var sourceEvidenceId = sourceStep.DisplayedEvidenceId ?? sourceStep.Current.EvidenceId;
            var sourceLogId = sourceStep.DisplayedLogId ?? sourceStep.Current.LogId;
            if (sourceEvidenceId is null && sourceLogId is null) continue;

            var stepIdentity = NoteAsrPlan.ReuseStepIdentity(sourceStep);
            var sourceMachineTranscript = sourceStep.MachineTranscript ?? sourceStep.DisplayedTranscript;
            targetStep.ReusedFrom = new NoteAsrSegmentReuse(
                source.Request.TaskId, source.Request.VersionId, source.Revision, sourceStep.Index,
                stepIdentity, NoteMaterialManifestValidator.Hash(sourceStep.DisplayedTranscript),
                sourceStep.Current.RequestId, sourceEvidenceId, sourceLogId,
                sourceStep.DisplayedReceiptKind, sourceStep.DisplayedProviderHandle,
                sourceStep.TranscriptManuallyModified,
                NoteMaterialManifestValidator.Hash(sourceMachineTranscript),
                sourceStep.Index,
                NoteMaterialManifestValidator.Hash(sourceStep.DisplayedTranscript));
            targetStep.ReusedFromBaseVersion = true;
            targetStep.DisplayedTranscript = sourceStep.DisplayedTranscript;
            targetStep.MachineTranscript = sourceMachineTranscript;
            targetStep.TranscriptManuallyModified = sourceStep.TranscriptManuallyModified;
            targetStep.DisplayedEvidenceId = sourceEvidenceId;
            targetStep.DisplayedLogId = sourceLogId;
            targetStep.DisplayedReceiptKind = sourceStep.DisplayedReceiptKind;
            targetStep.DisplayedProviderHandle = sourceStep.DisplayedProviderHandle;
            targetStep.DisplayedCoverageJson = sourceStep.DisplayedCoverageJson;
            targetStep.Current.Status = "Succeeded";
            targetStep.Current.ErrorMessage = null;
            targetStep.Current.LogId = null;
            targetStep.Current.EvidenceId = null;
            matchedAny = true;
        }

        if (!matchedAny) return;
        target.ReuseSourceTaskId = source.Request.TaskId;
        target.ReuseSourceTaskRevision = source.Revision;
        target.CompletionAcknowledged = target.Steps.All(step =>
            step.Current.Status is "Succeeded" or "NoContent");
    }

    private static void CopyNoContentDisposition(NoteAsrState source, NoteAsrStep sourceStep,
        NoteAsrStep targetStep)
    {
        if (!targetStep.NoContentMarked)
            targetStep.Attempts.Add(new NoteAsrAttempt { Status = "NoContent" });
        targetStep.NoContentMarked = true;
        targetStep.NoContentOperationId = sourceStep.NoContentOperationId;
        targetStep.NoContentOriginTaskId = sourceStep.NoContentOriginTaskId ?? source.Request.TaskId;
        targetStep.NoContentOriginOperationId = sourceStep.NoContentOriginOperationId ??
            sourceStep.NoContentOperationId;
        targetStep.LastDispositionOperationId = sourceStep.LastDispositionOperationId;
        targetStep.NoContentPreviousTranscript = sourceStep.NoContentPreviousTranscript;
        targetStep.NoContentPreviousEvidenceId = sourceStep.NoContentPreviousEvidenceId;
        targetStep.NoContentPreviousLogId = sourceStep.NoContentPreviousLogId;
        targetStep.NoContentPreviousStatus = sourceStep.NoContentPreviousStatus;
        targetStep.NoContentPreviousError = sourceStep.NoContentPreviousError;
        targetStep.NoContentPreviousTranscriptManuallyModified =
            sourceStep.NoContentPreviousTranscriptManuallyModified;
        targetStep.DisplayedTranscript = sourceStep.NoContentPreviousTranscript;
        targetStep.DisplayedEvidenceId = sourceStep.NoContentPreviousEvidenceId;
        targetStep.DisplayedLogId = sourceStep.NoContentPreviousLogId;
        targetStep.DisplayedReceiptKind = sourceStep.DisplayedReceiptKind;
        targetStep.DisplayedProviderHandle = sourceStep.DisplayedProviderHandle;
        targetStep.DisplayedCoverageJson = sourceStep.DisplayedCoverageJson;
        targetStep.AwaitingExplicitRetranscription = false;
        targetStep.ExecutionEpoch = sourceStep.ExecutionEpoch;
        targetStep.Current.Status = "NoContent";
        targetStep.Current.ErrorMessage = null;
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
            target.TranscriptManuallyModified =
                source.NoContentPreviousTranscriptManuallyModified;
            target.NoContentPreviousTranscriptManuallyCleared =
                source.NoContentPreviousTranscriptManuallyCleared;
            target.NoContentPreviousTranscriptState = source.NoContentPreviousTranscriptState is { } snapshot
                ? NoteAsrTranscriptProjection.CloneSnapshot(snapshot) : null;
            target.NoContentPreviousTranscriptSentences = NoteAsrTranscriptProjection.Clone(
                source.NoContentPreviousTranscriptSentences);
            target.NoContentPreviousSentenceTimelineIssue = source.NoContentPreviousSentenceTimelineIssue;
            target.NoContentPreviousSpeakerManuallyModified = source.NoContentPreviousSpeakerManuallyModified;
            if (target.NoContentPreviousTranscriptState is { } restoredSnapshot)
                NoteAsrTranscriptProjection.Restore(target, restoredSnapshot);
            else
            {
                target.DisplayedTranscript = source.NoContentPreviousTranscript;
                target.TranscriptManuallyCleared = source.NoContentPreviousTranscriptManuallyCleared;
                target.TranscriptSentences = NoteAsrTranscriptProjection.Clone(
                    source.NoContentPreviousTranscriptSentences);
                target.MachineTranscriptSentences = NoteAsrTranscriptProjection.Clone(
                    source.NoContentPreviousTranscriptSentences);
                target.SentenceTimelineIssue = source.NoContentPreviousSentenceTimelineIssue;
                target.SpeakerManuallyModified = source.NoContentPreviousSpeakerManuallyModified;
                target.DisplayedEvidenceId = source.NoContentPreviousEvidenceId;
                target.DisplayedLogId = source.NoContentPreviousLogId;
                target.DisplayedReceiptKind = source.DisplayedReceiptKind;
                target.DisplayedProviderHandle = source.DisplayedProviderHandle;
                target.DisplayedCoverageJson = source.DisplayedCoverageJson;
            }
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
        var previous = await ReadAsync(state.Owner, state.Request.TaskId, ct);
        var changedSegments = previous.Steps.Join(state.Steps, oldStep => oldStep.Index,
                newStep => newStep.Index,
                (oldStep, newStep) => (oldStep, newStep))
            .Where(pair => NoteAsrTranscriptProjection.ResultIdentity(pair.oldStep) !=
                NoteAsrTranscriptProjection.ResultIdentity(pair.newStep))
            .Select(pair => pair.newStep.Index)
            .ToHashSet();
        var resultIdentities = state.Steps.Where(step => changedSegments.Contains(step.Index))
            .ToDictionary(step => step.Index, NoteAsrTranscriptProjection.ResultIdentity);

        state.Revision = Guid.NewGuid();
        state.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync(state, ct);
        if (changedSegments.Count > 0)
            await InvalidateTranscriptEditHistoryLockedAsync(state.Owner, state.NoteId,
                state.Request.TaskId, changedSegments, resultIdentities, ct);
        return state;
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
        return await ListForNoteLockedAsync(owner, noteId, ct);
    }

    internal async Task<IReadOnlyList<Guid>> ListForNoteLockedAsync(Guid owner, Guid noteId,
        CancellationToken ct)
    {
        if (noteId == Guid.Empty) throw new DomainException(40001, "笔记标识无效");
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

    internal async Task<NoteAsrTranscriptEditHistory> ReadTranscriptEditHistoryLockedAsync(
        Guid owner, Guid noteId, CancellationToken ct)
    {
        if (noteId == Guid.Empty) throw new DomainException(40001, "笔记标识无效");
        var path = TranscriptEditHistoryPath(owner, noteId);
        if (!File.Exists(path)) return new() { Owner = owner, NoteId = noteId };
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var history = await JsonSerializer.DeserializeAsync<NoteAsrTranscriptEditHistory>(stream, Json, ct)
            ?? throw new InvalidDataException("Invalid transcript edit history");
        if (history.SchemaVersion != 1 || history.Owner != owner || history.NoteId != noteId)
            throw new InvalidDataException("Invalid transcript edit history identity");
        return history;
    }

    internal async Task SaveTranscriptEditHistoryLockedAsync(NoteAsrTranscriptEditHistory history,
        CancellationToken ct)
    {
        if (history.NoteId == Guid.Empty) throw new DomainException(40001, "笔记标识无效");
        history.Revision = Guid.NewGuid();
        history.UpdatedAt = DateTimeOffset.UtcNow;
        var path = TranscriptEditHistoryPath(history.Owner, history.NoteId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, history, Json, ct);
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

    private async Task InvalidateTranscriptEditHistoryLockedAsync(Guid owner, Guid noteId,
        Guid taskId, IReadOnlySet<int> segmentIndexes,
        IReadOnlyDictionary<int, string> resultIdentities, CancellationToken ct)
    {
        var history = await ReadTranscriptEditHistoryLockedAsync(owner, noteId, ct);
        var removedEntryIds = history.UndoStack.Concat(history.RedoStack)
            .Where(entry => entry.TaskId == taskId && segmentIndexes.Contains(entry.SegmentIndex))
            .Select(entry => entry.Id).ToHashSet();
        var pendingToRemove = history.Pending.Where(pending =>
        {
            var entry = pending.Entry ?? history.UndoStack.Concat(history.RedoStack)
                .SingleOrDefault(candidate => candidate.Id == pending.EntryId);
            return entry is not null && entry.TaskId == taskId && segmentIndexes.Contains(entry.SegmentIndex) &&
                resultIdentities.TryGetValue(entry.SegmentIndex, out var resultIdentity) &&
                !string.Equals(entry.ResultIdentity, resultIdentity, StringComparison.Ordinal);
        }).ToArray();
        if (removedEntryIds.Count == 0 && pendingToRemove.Length == 0) return;

        history.UndoStack.RemoveAll(entry => removedEntryIds.Contains(entry.Id));
        history.RedoStack.RemoveAll(entry => removedEntryIds.Contains(entry.Id));
        foreach (var pending in pendingToRemove) history.Pending.Remove(pending);
        await SaveTranscriptEditHistoryLockedAsync(history, ct);
    }

    internal async Task<IReadOnlyList<NoteAsrSpeaker>> ReadSpeakersAsync(Guid owner, Guid noteId,
        CancellationToken ct)
    {
        await using var lease = await LockAsync(owner, ct);
        return await ReadSpeakersLockedAsync(owner, noteId, ct);
    }

    internal Task<(Guid Revision, IReadOnlyList<NoteAsrSpeaker> Speakers,
        IReadOnlyDictionary<Guid, int> SentenceCounts)> ReadSpeakerUsageAsync(Guid owner,
        Guid noteId, CancellationToken ct) => WithLockAsync(owner,
        lockedCt => ReadSpeakerUsageLockedAsync(owner, noteId, lockedCt), ct);

    internal async Task<(Guid Revision, IReadOnlyList<NoteAsrSpeaker> Speakers,
        IReadOnlyDictionary<Guid, int> SentenceCounts)> ReadSpeakerUsageLockedAsync(Guid owner,
        Guid noteId, CancellationToken ct)
    {
        var registry = await ReadSpeakerRegistryLockedAsync(owner, noteId, ct);
        var speakers = registry.Speakers;
        var counts = new Dictionary<Guid, HashSet<string>>();
        if (!Directory.Exists(Folder(owner)))
            return (registry.Revision, speakers, new Dictionary<Guid, int>());

        foreach (var taskPath in Directory.EnumerateFiles(Folder(owner), "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(taskPath), "D", out var taskId))
                continue;
            var state = await ReadAsync(owner, taskId, ct);
            if (state.NoteId != noteId) continue;

            foreach (var step in state.Steps)
            {
                Add(step.TranscriptSentences, "current");
                Add(step.PendingTranscriptSentences, "pending");
                Add(step.NoContentPreviousTranscriptSentences, "no-content");
                if (step.NoContentPreviousTranscriptState is not { } snapshot) continue;
                Add(snapshot.TranscriptSentences, "snapshot-current");
                Add(snapshot.MachineTranscriptSentences, "snapshot-machine");
                Add(snapshot.PendingTranscriptSentences, "snapshot-pending");

                void Add(IEnumerable<NoteAsrTranscriptSentence> sentences, string source)
                {
                    var ordinal = 0;
                    foreach (var sentence in sentences)
                    {
                        ordinal++;
                        if (sentence.SpeakerId is not { } id) continue;
                        var canonical = NoteAsrTranscriptProjection.ResolveSpeakerId(speakers, id);
                        if (!counts.TryGetValue(canonical, out var sentenceIds))
                        {
                            sentenceIds = [];
                            counts.Add(canonical, sentenceIds);
                        }
                        var sentenceKey = string.IsNullOrWhiteSpace(sentence.Id)
                            ? $"{state.Request.TaskId:D}:{step.Index}:{source}:{ordinal}"
                            : sentence.Id;
                        sentenceIds.Add(sentenceKey);
                    }
                }
            }
        }

        return (registry.Revision, speakers,
            counts.ToDictionary(item => item.Key, item => item.Value.Count));
    }

    internal async Task<IReadOnlyList<NoteAsrSpeaker>> ReadSpeakersLockedAsync(Guid owner, Guid noteId,
        CancellationToken ct) => (await ReadSpeakerRegistryLockedAsync(owner, noteId, ct)).Speakers;

    internal async Task<NoteAsrSpeakerRegistry> ReadSpeakerRegistryLockedAsync(Guid owner,
        Guid noteId, CancellationToken ct)
    {
        if (noteId == Guid.Empty) throw new DomainException(40001, "笔记标识无效");
        var path = SpeakerRegistryPath(owner, noteId);
        if (File.Exists(path))
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                var legacySpeakers = document.RootElement.Deserialize<List<NoteAsrSpeaker>>(Json) ?? [];
                var migrated = new NoteAsrSpeakerRegistry
                {
                    Owner = owner, NoteId = noteId, Revision = Guid.NewGuid(),
                    Speakers = NormalizeSpeakers(legacySpeakers)
                };
                await SaveSpeakerRegistryLockedAsync(migrated, ct);
                return migrated;
            }

            var stored = document.RootElement.Deserialize<NoteAsrSpeakerRegistry>(Json)
                ?? throw new InvalidDataException("Invalid note speaker registry");
            if (stored.SchemaVersion != 1 || stored.Owner != owner || stored.NoteId != noteId)
                throw new InvalidDataException("Invalid note speaker registry identity");
            stored.Speakers = NormalizeSpeakers(stored.Speakers);
            if (stored.Revision == Guid.Empty)
                await SaveSpeakerRegistryLockedAsync(stored, ct);
            return stored;
        }

        var imported = new Dictionary<Guid, (NoteAsrSpeaker Speaker, DateTimeOffset UpdatedAt)>();
        if (Directory.Exists(Folder(owner)))
        {
            foreach (var taskPath in Directory.EnumerateFiles(Folder(owner), "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(taskPath), "D", out var taskId))
                    continue;
                var state = await ReadAsync(owner, taskId, ct);
                if (state.NoteId != noteId) continue;
                foreach (var speaker in state.Speakers)
                    if (speaker.Id != Guid.Empty &&
                        (!imported.TryGetValue(speaker.Id, out var prior) || state.UpdatedAt >= prior.UpdatedAt))
                        imported[speaker.Id] = (CloneSpeaker(speaker), state.UpdatedAt);
            }
        }

        var registry = new NoteAsrSpeakerRegistry
        {
            Owner = owner, NoteId = noteId, Revision = Guid.NewGuid(),
            Speakers = NormalizeSpeakers(imported.Values.Select(item => item.Speaker))
        };
        await SaveSpeakerRegistryLockedAsync(registry, ct);
        return registry;
    }

    internal async Task SaveSpeakerRegistryLockedAsync(NoteAsrSpeakerRegistry registry,
        CancellationToken ct, bool updateSpeakerRevision = true)
    {
        if (registry.Owner == Guid.Empty || registry.NoteId == Guid.Empty)
            throw new DomainException(40001, "说话人名册标识无效");
        registry.SchemaVersion = 1;
        if (updateSpeakerRevision || registry.Revision == Guid.Empty)
            registry.Revision = Guid.NewGuid();
        registry.UpdatedAt = DateTimeOffset.UtcNow;
        registry.Speakers = NormalizeSpeakers(registry.Speakers);
        var path = SpeakerRegistryPath(registry.Owner, registry.NoteId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, registry, Json, ct);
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

    private string SpeakerRegistryPath(Guid owner, Guid noteId) =>
        Path.Combine(Folder(owner), "speakers", noteId.ToString("D") + ".json");

    private static List<NoteAsrSpeaker> NormalizeSpeakers(IEnumerable<NoteAsrSpeaker> speakers) =>
        speakers.Where(speaker => speaker.Id != Guid.Empty && !string.IsNullOrWhiteSpace(speaker.Name))
            .GroupBy(speaker => speaker.Id).Select(group => CloneSpeaker(group.Last())).ToList();

    private static NoteAsrSpeaker CloneSpeaker(NoteAsrSpeaker speaker) => new()
    {
        Id = speaker.Id, Name = speaker.Name, MergedIntoSpeakerId = speaker.MergedIntoSpeakerId
    };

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
        try
        {
            foreach (var item in matching)
            {
                var lease = TryRunLease(owner, item.Id);
                if (lease is null)
                    throw new DomainException(40901, "笔记的转写任务正在执行，请等待任务结束或停止后重试永久删除");
                runLeases.Add(lease);
            }

            foreach (var item in matching) File.Delete(item.Path);
        }
        finally
        {
            foreach (var lease in runLeases) await lease.DisposeAsync();
        }

        foreach (var item in matching)
        {
            var running = item.Path + ".running";
            if (File.Exists(running)) File.Delete(running);
        }
        var speakerRegistry = SpeakerRegistryPath(owner, noteId);
        if (File.Exists(speakerRegistry)) File.Delete(speakerRegistry);
        var transcriptEditHistory = TranscriptEditHistoryPath(owner, noteId);
        if (File.Exists(transcriptEditHistory)) File.Delete(transcriptEditHistory);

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

internal sealed class NoteAsrSpeakerRegistry
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Owner { get; set; }
    public Guid NoteId { get; set; }
    public Guid Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<NoteAsrSpeaker> Speakers { get; set; } = [];
    public Dictionary<Guid, string> OperationReceipts { get; set; } = [];
    public Dictionary<Guid, Guid> OperationSpeakerIds { get; set; } = [];
}

internal sealed class NoteAsrTranscriptEditHistory
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Owner { get; set; }
    public Guid NoteId { get; set; }
    public Guid Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<NoteAsrTranscriptEditHistoryEntry> UndoStack { get; set; } = [];
    public List<NoteAsrTranscriptEditHistoryEntry> RedoStack { get; set; } = [];
    public List<NoteAsrTranscriptEditHistoryPending> Pending { get; set; } = [];
    public Dictionary<Guid, string> OperationReceipts { get; set; } = [];
}

internal sealed class NoteAsrTranscriptEditHistoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Kind { get; set; } = "transcript";
    public Guid TaskId { get; set; }
    public int SegmentIndex { get; set; }
    public string? SentenceId { get; set; }
    public Guid? EditSessionId { get; set; }
    public string ResultIdentity { get; set; } = "";
    public NoteAsrTranscriptEditValue? Before { get; set; }
    public NoteAsrTranscriptEditValue? After { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid LastOperationId { get; set; }
    public Guid? BeforeVersionId { get; set; }
    public Guid? AfterVersionId { get; set; }
}

internal sealed class NoteAsrTranscriptEditHistoryPending
{
    public Guid OperationId { get; set; }
    public string Fingerprint { get; set; } = "";
    public string Action { get; set; } = "edit";
    public NoteAsrTranscriptEditHistoryEntry? Entry { get; set; }
    public Guid? EntryId { get; set; }
    public Guid? CoalesceEntryId { get; set; }
    public Guid? ExpectedVersionId { get; set; }
    public Guid? TargetVersionId { get; set; }
    public string? MaterialFingerprint { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
