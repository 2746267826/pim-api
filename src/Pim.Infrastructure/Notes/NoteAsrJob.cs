using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Text.RegularExpressions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Notes;

public sealed class NoteAsrDispatchJob(NoteAsrTaskStore tasks, NoteAsrService asr,
    NoteMaterialUploadStore materials, IBackgroundJobClient jobs,
    ILogger<NoteAsrDispatchJob> logger, NoteAsrBatchService? batches = null)
{
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken ct)
    {
        foreach (var (owner, id) in tasks.Enumerate())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var state = await tasks.ReadAsync(owner, id, ct);
                if (state.Request.ParentTaskId is null &&
                    !await tasks.IsCanonicalInitialAsync(owner, id, state.Request.VersionId, ct))
                {
                    // A lease claimed before canonical enforcement may still be alive. Revoke it
                    // before skipping so renew/read/ack cannot keep the duplicate running.
                    await asr.RevokeNonCanonicalLeaseAsync(owner, state, ct);
                    continue;
                }
                if (await materials.GetMcpNoteStatusAsync(owner, state.NoteId, ct) != "Active")
                    continue;
                if (state.Route is not null)
                    state = await asr.EnsureAttemptForOwnerAsync(owner, id,
                        state.Request.VersionId, ct);
                if (state.SegmentRetry is not null)
                {
                    await asr.ProjectSegmentRetryAsync(owner, state, ct);
                    if (state.ExecutionMode == NoteAsrExecutionMode.Batch && batches is not null)
                    {
                        using var batchLease = tasks.TryRunLease(owner, id);
                        if (batchLease is not null) await batches.DispatchSegmentRetryAsync(owner, state, ct);
                        continue;
                    }
                }
                if (!NoteAsrTaskStore.Active(state)) continue;
                using var lease = tasks.TryRunLease(owner, id);
                if (lease is null) continue;
                foreach (var stepIndex in NoteAsrStepScheduler.DispatchableStepIndices(state))
                    jobs.Enqueue<NoteAsrJob>(job => job.RunStepAsync(owner, id, stepIndex,
                        CancellationToken.None));
            }
            catch (Exception error) when (error is IOException or DomainException or JsonException)
            { logger.LogWarning("An ASR checkpoint could not be dispatched ({ErrorType}); other tasks continue", error.GetType().Name); }
        }
    }
}

public sealed class NoteAsrJob(NoteAsrTaskStore tasks, NoteMaterialUploadStore materials,
    PimDbContext db, AiAsrCallService calls, AiTextCallGate? gate = null)
{
    private const int AdaptiveCallAllowance = 128;
    internal Func<CancellationToken, Task>? BeforeProviderCallForTests { get; set; }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex TimedTranscriptLine = new(
        @"^(?<start>\d+(?:\.\d+)?)\s*[-–—]\s*(?<end>\d+(?:\.\d+)?)(?<rest>\s*\|.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(Guid owner, Guid id, CancellationToken ct)
    {
        using var taskLease = tasks.TryRunLease(owner, id);
        if (taskLease is null) return;
        var initial = await tasks.ReadAsync(owner, id, ct);
        if (!await EnsureCanonicalAsync(owner, id, initial, ct)) return;
        foreach (var stepIndex in NoteAsrStepScheduler.DispatchableStepIndices(initial))
            await RunStepAsync(owner, id, stepIndex, ct);
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task RunStepAsync(Guid owner, Guid id, int stepIndex, CancellationToken ct)
    {
        var initial = await tasks.ReadAsync(owner, id, ct);
        if (!await EnsureCanonicalAsync(owner, id, initial, ct)) return;
        var scheduler = new NoteAsrStepScheduler(tasks, db);
        var claim = await scheduler.TryClaimAsync(owner, id, stepIndex, ct);
        if (claim is null) return;

        try
        {
            var claimedState = await tasks.ReadAsync(owner, id, ct);
            await RunLockedAsync(owner, id, stepIndex, claim, claimedState, ct);
        }
        catch (DomainException error) when (error.ErrorCode == 40901)
        {
            var currentState = await tasks.ReadAsync(owner, id, ct);
            if (await materials.GetMcpNoteStatusAsync(owner, currentState.NoteId, ct) == "Recycled")
                await tasks.WithLockAsync(owner, token => tasks.StopLockedAsync(owner, id, token), ct);
            else
                throw;
        }
        finally
        {
            await scheduler.ReleaseAsync(claim, CancellationToken.None);
        }
    }

    private async Task RunLockedAsync(Guid owner, Guid id, int stepIndex,
        NoteAsrStepClaim claim, NoteAsrState initial, CancellationToken ct)
    {
        for (var processed = 0; processed < 64; processed++)
        {
            ct.ThrowIfCancellationRequested();
            var state = await tasks.ReadAsync(owner, id, ct);
            // Re-check every pass: a task may stop being the canonical initial chain while this
            // worker is running, and the job must never keep spending on a duplicate.
            if (!await EnsureCanonicalAsync(owner, id, state, ct)) return;
            if (await materials.GetMcpNoteStatusAsync(owner, state.NoteId, ct) == "Recycled")
            {
                await tasks.WithLockAsync(owner, token => tasks.StopLockedAsync(owner, id, token), ct);
                return;
            }
            if (!NoteAsrTaskStore.CloudPipeline(state)) return;
            if (!ClaimMatches(state, claim.Snapshot)) return;
            if (stepIndex < 0 || stepIndex >= state.Steps.Count) return;
            var step = state.Steps[stepIndex];
            if (step.NoContentMarked || step.AwaitingExplicitRetranscription) return;
            if (state.Route is not null && state.AttemptId is null) return;
            NoteAsrAttemptEntity? attemptSnapshot = null;
            if (state.AttemptId is { } routedAttempt)
            {
                attemptSnapshot = await db.NoteAsrAttempts.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == routedAttempt && x.OwnerId == owner, ct);
                if (attemptSnapshot is null || !AttemptIdentityMatches(attemptSnapshot, owner, id, state)) return;
            }
            if (state.AttemptId is { } routedAttemptId && await db.NoteAsrBatchJobs.AsNoTracking()
                    .AnyAsync(x => x.OwnerId == owner && x.AttemptId == routedAttemptId, ct))
                return;
            // Batch submission is an explicit provider operation. A single-segment child keeps
            // its selected Batch target and waits for the Batch submitter instead of silently
            // falling back to a realtime multimodal call.
            if (state.ExecutionMode == NoteAsrExecutionMode.Batch)
                return;
            if (state.SegmentRetry is not null && state.Steps[0].Current.Status == "Queued" &&
                !await tasks.IsCurrentSegmentRetryAsync(state, ct))
            {
                await tasks.UpdateAsync(owner, id, current =>
                {
                    if (current.Steps[0].Current.Status == "Queued")
                        current.Steps[0].Current.Status = "Cancelled";
                }, ct);
                return;
            }
            if (step.Current.Status is not ("Queued" or "Running") &&
                !(state.Route is not null && step.Current.Status == "Incomplete") &&
                !(state.Route is not null && step.Current.Status == "Succeeded" && step.Current.EvidenceId is null))
                return;
            var requestId = step.Current.RequestId;
            var execution = NoteAsrStepExecutionSnapshot.Create(state, claim.Snapshot, step);
            await AiCallRecovery.RecoverExpiredAsync(db, ct);
            var receipt = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(
                x => x.UserId == owner && x.ClientRequestId == requestId, ct);
            var stopRequested = state.StopRequested || attemptSnapshot?.StopRequested == true;
            if (receipt is not null)
            {
                if (receipt.Purpose != "ai.asr-call" ||
                    receipt.SourceObjectType != "native-note-asr-task" ||
                    receipt.SourceObjectId != id.ToString())
                {
                    await MarkAsync("Blocked", "请求标识已被另一条调用占用，请核对记录后明确恢复", true);
                    return;
                }
                var recoverAdaptiveSuccess = attemptSnapshot is not null &&
                    receipt.Status == "succeeded";
                if (!recoverAdaptiveSuccess && receipt.Status is not ("queued" or "running"))
                {
                    var recovered = AiCallAudit.Result(receipt, true);
                    await RecordAsync(recovered, providerDispatchStarted: receipt.Status != "blocked");
                    if (recovered.Status is AiRequestStatus.Running or AiRequestStatus.Blocked) return;
                    continue;
                }
            }
            if (receipt?.Status == "running") return;
            if (stopRequested && attemptSnapshot is null)
            {
                if (receipt?.Status == "queued")
                    await calls.CancelQueuedForOwnerAsync(owner, id, requestId, ct);
                await MarkAsync("Cancelled", receipt is null
                    ? "任务已停止，此片没有发送记录"
                    : "任务已停止，此片未继续发送服务商请求", false);
                return;
            }
            if (stopRequested && attemptSnapshot is not null &&
                receipt?.Status is null or "queued")
            {
                if (receipt?.Status == "queued")
                    await calls.CancelQueuedForOwnerAsync(owner, id, requestId, ct);
                var stoppedStatus = attemptSnapshot.State == "Failed" ? "Blocked" : "Cancelled";
                await MarkAsync(stoppedStatus,
                    attemptSnapshot.State == "Failed"
                        ? "ASR 执行快照已处于终态，任务停止后不会重新派发"
                        : "任务已停止，此片未继续发送服务商请求", false);
                return;
            }
            if (attemptSnapshot is not null && !stopRequested)
            {
                if (!CanDispatchAttempt(attemptSnapshot, owner, id, state)) return;
                if (!await EnsureCloudConsentAsync(owner, attemptSnapshot, ct)) return;
            }
            if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == owner && x.IsActive, ct))
            {
                await MarkAsync("Blocked", "发起账号已停用，任务已停止", true);
                return;
            }
            try
            {
                var version = await materials.GetAsync(owner, state.Request.VersionId, ct);
                if (NoteMaterialManifestValidator.Hash(version.InputJson) != state.InputSha256 ||
                    NoteMaterialManifestValidator.Hash(version.ManifestJson) != state.ManifestSha256)
                    throw new DomainException(40901, "固定材料已改变，任务已停止");
                if (state.AttemptId is not null)
                {
                    var usedCalls = await db.AiRequestLogs.AsNoTracking().CountAsync(x => x.UserId == owner &&
                        x.Purpose == "ai.asr-call" && x.SourceObjectType == "native-note-asr-task" &&
                        x.SourceObjectId == id.ToString(), ct);
                    var remaining = checked(state.Steps.Count + AdaptiveCallAllowance - usedCalls);
                    if (remaining <= 0)
                    {
                        await MarkAsync("Unknown", "自动分片重试总调用预算已用尽，请核对调用记录后人工处理", true);
                        return;
                    }
                    var adaptive = await RunAdaptiveAsync(owner, id, state, step,
                        Math.Min(NoteAsrAdaptiveOptions.Default.MaxCalls, remaining), execution, ct);
                    var latest = await tasks.ReadAsync(owner, id, ct);
                    if (!ExecutionMatches(latest, execution)) return;
                    if (adaptive.Status == NoteAsrAdaptiveRunStatus.Succeeded)
                    {
                        await RecordAdaptiveSuccessAsync(owner, id, state, step, adaptive,
                            execution, ct);
                        continue;
                    }
                    await RecordAdaptiveFailureAsync(owner, id, state.AttemptId!.Value, step, adaptive,
                        execution, ct);
                    return;
                }
                var sourceSpans = NoteAsrPlan.ToSourceSpans(step);
                NoteAsrProviderAudio providerAudio;
                try
                {
                    providerAudio = await NoteAsrProviderAudioReader.ReadAsync(owner,
                        state.Request.VersionId, step, materials,
                        NoteAsrPlan.BudgetOrDefault(state.SamplesPerCall), ct,
                        preserveOriginalOgg: state.Route is not null);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) when (error is IOException or InvalidDataException or
                    UnauthorizedAccessException)
                {
                    await MarkAsync("Blocked",
                        "本地音频输入读取失败，未发送至转写服务；请核对材料后显式重试", true);
                    return;
                }
                var bytes = providerAudio.Bytes;
                var providerAudioFormat = providerAudio.Format;
                var decoderVersion = providerAudio.DecoderVersion;
                var providerAudioSha256 = Sha256(bytes);
                await tasks.UpdateAsync(owner, id, current =>
                {
                    if (!ExecutionMatches(current, execution))
                        throw new StaleExecutionException();
                    var currentStep = current.Steps[step.Index];
                    if (currentStep.ProviderAudioSha256 is { } oldHash && oldHash != providerAudioSha256)
                        throw new DomainException(40901, "固定原件重建的 Provider 音频摘要发生变化，本片未发送");
                    if (currentStep.DecoderVersion is { } oldDecoder && oldDecoder != decoderVersion)
                        throw new DomainException(40901, "固定原件重建的 Provider 音频解码器版本发生变化，本片未发送");
                    if (currentStep.ProviderAudioFormat is { } oldFormat &&
                        oldFormat != providerAudioFormat)
                        throw new DomainException(40901, "固定原件重建的 Provider 音频格式发生变化，本片未发送");
                    currentStep.ProviderAudioFormat = providerAudioFormat;
                    currentStep.ProviderAudioSha256 = providerAudioSha256;
                    currentStep.DecoderVersion = decoderVersion;
                    currentStep.Current.ProviderAudioFormat = providerAudioFormat;
                    currentStep.Current.ProviderAudioSha256 = providerAudioSha256;
                    currentStep.Current.DecoderVersion = decoderVersion;
                }, ct);
                execution = execution with
                {
                    ProviderAudioFormat = providerAudioFormat,
                    ProviderAudioSha256 = providerAudioSha256,
                    DecoderVersion = decoderVersion
                };
                if ((await tasks.ReadAsync(owner, id, ct)).StopRequested)
                {
                    await MarkAsync("Cancelled", "任务已停止，此片未发送", false);
                    return;
                }
                var consent = state.Request.Consent
                    ?? throw new DomainException(40901, "云端 ASR 缺少已确认的模型目标");
                var request = new AiAsrCallRequest(requestId, owner,
                    new(NoteAsrProviderAudioReader.FileName($"segment-{step.Index + 1:D5}", providerAudioFormat),
                        providerAudioFormat, Convert.ToBase64String(bytes)),
                    consent, state.Request.Language, consent.ModelId);
                var audioProvenance = new NoteAsrAudioCallProvenance(state.Request.VersionId,
                    state.InputSha256, step.Index, step.RecordingOffset, step.TimelineOffset,
                    step.SourceOffset, step.Samples, providerAudioFormat,
                    providerAudioSha256, decoderVersion, sourceSpans);
                if (BeforeProviderCallForTests is { } beforeProviderCall) await beforeProviderCall(ct);
                if (state.AttemptId is { } currentAttemptId)
                {
                    var currentAttempt = await db.NoteAsrAttempts.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == currentAttemptId && x.OwnerId == owner, ct)
                        ?? throw new DomainException(40901, "ASR 执行快照不存在");
                    // Last-moment guard: the route consent observed at loop entry may have drifted
                    // while this worker read the material. Refuse before any provider call.
                    await NoteAsrRouteConsentGuard.RequireCurrentForCloudAttemptAsync(
                        db, owner, currentAttempt, ct);
                }
                await materials.EnsureVersionNoteActiveAsync(owner, state.Request.VersionId, ct);
                var providerDispatchStarted = false;
                var admissionAcquired = 0;
                using var callCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var stopMonitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var stopMonitor = WatchForStopAsync(owner, id, callCancellation,
                    () => Volatile.Read(ref admissionAcquired) != 0, stopMonitorCancellation.Token);
                try
                {
                    var result = await calls.CallForOwnerAsync(owner, request, id, callCancellation.Token,
                        (token, dispatch) =>
                        {
                            // AcquireAsync has returned at this point. Stop cancellation is now
                            // handled by DispatchIfActiveAsync, which rejects before the wire send.
                            Interlocked.Exchange(ref admissionAcquired, 1);
                            return DispatchIfActiveAsync(owner, execution, token, () =>
                            {
                                providerDispatchStarted = true;
                                return dispatch();
                            });
                        },
                        audioProvenance);
                    await RecordAsync(result, providerDispatchStarted);
                    if (result.Status is AiRequestStatus.Running or AiRequestStatus.Blocked) return;
                }
                catch (OperationCanceledException) when (callCancellation.IsCancellationRequested &&
                    !ct.IsCancellationRequested && !providerDispatchStarted)
                {
                    var current = await tasks.ReadAsync(owner, id, CancellationToken.None);
                    if (!current.StopRequested) throw;
                    await calls.CancelQueuedForOwnerAsync(owner, id, requestId, CancellationToken.None);
                    await MarkAsync("Cancelled", "任务已停止，此片未发送", false);
                    return;
                }
                finally
                {
                    stopMonitorCancellation.Cancel();
                    try { await stopMonitor; }
                    catch (OperationCanceledException) when (stopMonitorCancellation.IsCancellationRequested) { }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (StaleExecutionException) { return; }
            catch (DomainException error)
            {
                if (error.ErrorCode == 50302)
                {
                    await MarkAsync("Queued", error.Message, false);
                    return;
                }
                await MarkAsync(error.ErrorCode == 50301 ? "Unknown" : "Blocked",
                    error.ErrorCode == 50301 ? "调用结果未确认保存，请核对调用记录后明确重试" : error.Message, true);
                return;
            }
            catch (Exception error) when (error is IOException or DbUpdateException)
            {
                await MarkAsync("Unknown", "材料或检查点读写中断，请核对调用记录；任务已停止", true);
                return;
            }

            async Task RecordAsync(AiTextCallResultDto result, bool providerDispatchStarted)
            {
                try
                {
                    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var completedAfterNoContent = false;
                    await tasks.WithLockAsync(owner, async lockedCt =>
                    {
                        var current = await tasks.ReadAsync(owner, id, lockedCt);
                        if (step.Index < 0 || step.Index >= current.Steps.Count)
                            throw new StaleExecutionException();
                        var currentStep = current.Steps[step.Index];
                        var isCurrentExecution = ExecutionMatches(current, execution) &&
                            currentStep.Current.RequestId == requestId;
                        var isLateNoContentReceipt = currentStep.NoContentPendingRequestIds.Contains(requestId);
                        if (!isCurrentExecution && !isLateNoContentReceipt)
                            throw new StaleExecutionException();
                        await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
                        current = await tasks.ReadAsync(owner, id, lockedCt);
                        if (step.Index < 0 || step.Index >= current.Steps.Count)
                            throw new StaleExecutionException();
                        currentStep = current.Steps[step.Index];
                        isCurrentExecution = ExecutionMatches(current, execution) &&
                            currentStep.Current.RequestId == requestId;
                        isLateNoContentReceipt = currentStep.NoContentPendingRequestIds.Contains(requestId);
                        if (!isCurrentExecution && !isLateNoContentReceipt)
                            throw new StaleExecutionException();
                        if (isCurrentExecution &&
                            !await AttemptMatchesAsync(owner, current, execution, allowStopped: true, lockedCt))
                            throw new StaleExecutionException();
                        var attempt = isCurrentExecution
                            ? currentStep.Current
                            : currentStep.Attempts.FirstOrDefault(x => x.RequestId == requestId);
                        if (attempt is null) throw new StaleExecutionException();
                        completedAfterNoContent = !isCurrentExecution;
                        var cancelledBeforeSend = isCurrentExecution && result.Status == AiRequestStatus.Blocked &&
                            !providerDispatchStarted && current.StopRequested;
                        attempt.LogId = result.LogId;
                        attempt.Status = cancelledBeforeSend ? "Cancelled" : result.Status.ToString();
                        attempt.ErrorMessage = cancelledBeforeSend
                            ? "任务已停止，此片未发送" : result.ErrorMessage;
                        if (completedAfterNoContent && result.Status != AiRequestStatus.Running)
                            currentStep.NoContentPendingRequestIds.Remove(requestId);
                        if (isCurrentExecution && result.Status == AiRequestStatus.Succeeded)
                        {
                            var transcript = result.ResponseText ?? "";
                            var coverage = MimoTranscriptParser.CreateCoverageJson(transcript,
                                currentStep.Samples / (double)NoteAsrPlan.SampleRate);
                            currentStep.ReceiveTranscript(transcript, coverage, result.LogId, requestId,
                                logId: result.LogId);
                        }
                        if (isCurrentExecution)
                            current.StopRequested |= result.Status == AiRequestStatus.Blocked &&
                                !cancelledBeforeSend;
                        current.CompletionAcknowledged |= isCurrentExecution && current.Route is not null &&
                            current.Steps.All(x => x.Current.Status is "Succeeded" or "NoContent");
                        await tasks.SaveCheckpointLockedAsync(current, lockedCt);
                        return true;
                    }, budget.Token);
                    if (completedAfterNoContent)
                        await SyncCloudAttemptAsync(owner, id, budget.Token);
                    else
                        await SyncCloudAttemptAsync(owner, id, budget.Token, execution);
                }
                catch (StaleExecutionException) { }
            }

            async Task MarkAsync(string status, string message, bool stop)
            {
                try
                {
                    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var completedAfterNoContent = false;
                    await tasks.WithLockAsync(owner, async lockedCt =>
                    {
                        var current = await tasks.ReadAsync(owner, id, lockedCt);
                        if (step.Index < 0 || step.Index >= current.Steps.Count)
                            throw new StaleExecutionException();
                        var currentStep = current.Steps[step.Index];
                        var isCurrentExecution = ExecutionMatches(current, execution) &&
                            currentStep.Current.RequestId == requestId;
                        var isLateNoContentReceipt = currentStep.NoContentPendingRequestIds.Contains(requestId);
                        if (!isCurrentExecution && !isLateNoContentReceipt)
                            throw new StaleExecutionException();
                        await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
                        current = await tasks.ReadAsync(owner, id, lockedCt);
                        if (step.Index < 0 || step.Index >= current.Steps.Count)
                            throw new StaleExecutionException();
                        currentStep = current.Steps[step.Index];
                        isCurrentExecution = ExecutionMatches(current, execution) &&
                            currentStep.Current.RequestId == requestId;
                        isLateNoContentReceipt = currentStep.NoContentPendingRequestIds.Contains(requestId);
                        if (!isCurrentExecution && !isLateNoContentReceipt)
                            throw new StaleExecutionException();
                        if (isCurrentExecution &&
                            !await AttemptMatchesAsync(owner, current, execution, allowStopped: true, lockedCt))
                            throw new StaleExecutionException();
                        var attempt = isCurrentExecution
                            ? currentStep.Current
                            : currentStep.Attempts.FirstOrDefault(x => x.RequestId == requestId);
                        if (attempt is null) throw new StaleExecutionException();
                        completedAfterNoContent = !isCurrentExecution;
                        attempt.Status = status;
                        attempt.ErrorMessage = message;
                        if (completedAfterNoContent && status is not ("Queued" or "Running" or "Unknown"))
                            currentStep.NoContentPendingRequestIds.Remove(requestId);
                        if (isCurrentExecution) current.StopRequested |= stop;
                        await tasks.SaveCheckpointLockedAsync(current, lockedCt);
                        return true;
                    }, budget.Token);
                    if (completedAfterNoContent)
                        await SyncCloudAttemptAsync(owner, id, budget.Token);
                    else
                        await SyncCloudAttemptAsync(owner, id, budget.Token, execution);
                }
                catch (StaleExecutionException) { }
            }
        }
    }

    private async Task<HttpResponseMessage> DispatchIfActiveAsync(Guid owner,
        NoteAsrStepExecutionSnapshot execution, CancellationToken ct,
        Func<Task<HttpResponseMessage>> dispatch, Guid? adaptiveRequestId = null)
    {
        if (ct.IsCancellationRequested)
        {
            var stopped = await tasks.ReadAsync(owner, execution.Claim.TaskId, CancellationToken.None);
            if (stopped.StopRequested) throw new AiProviderSendRejectedException();
            ct.ThrowIfCancellationRequested();
        }

        Task<HttpResponseMessage> pending;
        try
        {
            pending = await tasks.WithLockAsync(owner, async lockedCt =>
            {
                var current = await tasks.ReadAsync(owner, execution.Claim.TaskId, lockedCt);
                await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
                current = await tasks.ReadAsync(owner, execution.Claim.TaskId, lockedCt);
                if (!ExecutionMatches(current, execution) ||
                    !await AttemptMatchesAsync(owner, current, execution, allowStopped: false, lockedCt) ||
                    current.StopRequested || !await tasks.IsCurrentSegmentRetryAsync(current, lockedCt))
                    throw new AiProviderSendRejectedException();
                var step = current.Steps[execution.Claim.StepIndex];
                if (adaptiveRequestId is { } requestId)
                {
                    var adaptiveAttempt = LocateAttempt(current.Steps,
                        execution.Claim.StepIndex, requestId);
                    if (adaptiveAttempt?.Status != "Running")
                        throw new AiProviderSendRejectedException();
                    if (requestId == step.Current.RequestId)
                    {
                        if (step.Current.Status == "Queued")
                        {
                            step.Current.Status = "Running";
                            await tasks.SaveCheckpointLockedAsync(current, lockedCt);
                        }
                        else if (step.Current.Status != "Running")
                            throw new AiProviderSendRejectedException();
                    }
                    else if (step.Current.Status is not ("Queued" or "Running" or "Incomplete") &&
                             !(step.Current.Status == "Succeeded" && step.Current.EvidenceId is null))
                    {
                        throw new AiProviderSendRejectedException();
                    }
                }
                else
                {
                    if (step.Current.Status == "Queued")
                    {
                        step.Current.Status = "Running";
                        await tasks.SaveCheckpointLockedAsync(current, lockedCt);
                    }
                    else if (step.Current.Status != "Running")
                        throw new AiProviderSendRejectedException();
                }
                lockedCt.ThrowIfCancellationRequested();
                return dispatch();
            }, ct);
        }
        catch (DomainException error) when (error.ErrorCode == 40901)
        {
            throw new AiProviderSendRejectedException();
        }
        return await pending;
    }

    private async Task WatchForStopAsync(Guid owner, Guid taskId,
        CancellationTokenSource callCancellation, Func<bool> admissionAcquired,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !admissionAcquired())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
                if (admissionAcquired()) return;
                var state = await tasks.ReadAsync(owner, taskId, ct);
                if (state.StopRequested && !admissionAcquired())
                {
                    callCancellation.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task<NoteAsrAdaptiveRun> RunAdaptiveAsync(Guid owner, Guid taskId, NoteAsrState rootState,
        NoteAsrStep rootStep, int maxCalls, NoteAsrStepExecutionSnapshot execution,
        CancellationToken ct)
    {
        var options = NoteAsrAdaptiveOptions.Default with { MaxCalls = maxCalls };
        var preparedAudio = new Dictionary<Guid, PreparedNoteAsrAudio>();
        var engine = new NoteAsrAdaptiveTranscription(
            options,
            async (request, token) =>
            {
                var current = await tasks.ReadAsync(owner, taskId, token);
                var routeStopRequested = rootState.AttemptId is { } attemptId &&
                    await db.NoteAsrAttempts.AsNoTracking().AnyAsync(x =>
                        x.Id == attemptId && x.OwnerId == owner && x.StopRequested, token);
                if (current.StopRequested || routeStopRequested)
                    throw new OperationCanceledException(token);
                if (current.AttemptId != rootState.AttemptId)
                    throw new DomainException(40901, "任务执行快照已变化");
                if (!ExecutionMatches(current, execution))
                    throw new StaleExecutionException();
                var version = await materials.GetAsync(owner, rootState.Request.VersionId, token);
                if (NoteMaterialManifestValidator.Hash(version.InputJson) != rootState.InputSha256 ||
                    NoteMaterialManifestValidator.Hash(version.ManifestJson) != rootState.ManifestSha256)
                    throw new DomainException(40901, "固定材料已改变，本片未发送");
                if (request.Range.OffsetSamples < 0 || request.Range.Samples <= 0 ||
                    request.Range.OffsetSamples > rootStep.Samples ||
                    request.Range.Samples > rootStep.Samples - request.Range.OffsetSamples)
                    throw new DomainException(40901, "本地音频范围超出固定分片，本片未发送");
                var sourceSpans = NoteAsrPlan.ToSourceSpans(rootStep, request.Range.OffsetSamples,
                    request.Range.Samples);
                var providerAudio = await NoteAsrProviderAudioReader.ReadAsync(owner,
                    rootState.Request.VersionId, rootStep, materials,
                    NoteAsrPlan.BudgetOrDefault(rootState.SamplesPerCall), token,
                    request.Range.OffsetSamples, request.Range.Samples);
                var bytes = providerAudio.Bytes;
                var providerAudioSha256 = Sha256(bytes);
                var decoderVersion = providerAudio.DecoderVersion;
                var providerAudioFormat = providerAudio.Format;
                var firstSource = sourceSpans[0];
                var audioProvenance = new NoteAsrAudioCallProvenance(rootState.Request.VersionId,
                    rootState.InputSha256, rootStep.Index, firstSource.RecordingOffsetSamples,
                    firstSource.TimelineOffsetSamples, firstSource.SourceOffsetSamples,
                    request.Range.Samples, providerAudioFormat,
                    providerAudioSha256, decoderVersion, sourceSpans);
                current = await tasks.ReadAsync(owner, taskId, token);
                var latestRouteStopRequested = rootState.AttemptId is { } latestAttemptId &&
                    await db.NoteAsrAttempts.AsNoTracking().AnyAsync(x =>
                        x.Id == latestAttemptId && x.OwnerId == owner && x.StopRequested, token);
                if (current.StopRequested || latestRouteStopRequested)
                    throw new OperationCanceledException(token);
                if (current.AttemptId != rootState.AttemptId)
                    throw new DomainException(40901, "任务执行快照已变化");
                if (!ExecutionMatches(current, execution))
                    throw new StaleExecutionException();
                await tasks.UpdateAsync(owner, taskId, state =>
                {
                    if (state.AttemptId != rootState.AttemptId || state.StopRequested)
                        throw new DomainException(40901, "任务执行快照或停止状态已变化");
                    if (!ExecutionMatches(state, execution))
                        throw new StaleExecutionException();
                    var currentStep = state.Steps[rootStep.Index];
                    var attempt = LocateAttempt(state.Steps, rootStep.Index, request.ChildRequestId);
                    if (attempt is null)
                    {
                        var parent = request.ParentRequestId is { } parentId
                            ? LocateAttempt(state.Steps, rootStep.Index, parentId)
                            : null;
                        if (parent is null)
                            throw new InvalidDataException("Adaptive ASR parent attempt is missing");
                        attempt = new NoteAsrAttempt
                        {
                            RequestId = request.ChildRequestId,
                            SourceOffsetSamples = firstSource.SourceOffsetSamples,
                            Samples = request.Range.Samples,
                            AdaptiveDepth = request.Depth,
                            AdaptiveBranch = request.Branch
                        };
                        parent.Children.Add(attempt);
                    }
                    if (attempt.Status is not ("Queued" or "Running"))
                        throw new DomainException(40901, "Adaptive ASR attempt 已处于不可重发状态");
                    if (attempt.ProviderAudioSha256 is { } oldHash && oldHash != providerAudioSha256)
                        throw new DomainException(40901, "固定原件重建的 Adaptive Provider 音频摘要发生变化，本片未发送");
                    if (attempt.DecoderVersion is { } priorDecoder && priorDecoder != decoderVersion)
                        throw new DomainException(40901,
                            "固定原件重建的 Adaptive 解码器版本发生变化，本片未发送");
                    if (attempt.ProviderAudioFormat is { } priorFormat &&
                        priorFormat != providerAudioFormat)
                        throw new DomainException(40901,
                            "固定原件重建的 Adaptive Provider 音频格式发生变化，本片未发送");
                    attempt.ProviderAudioFormat = providerAudioFormat;
                    attempt.ProviderAudioSha256 = providerAudioSha256;
                    attempt.DecoderVersion = decoderVersion;
                    if (attempt.SourceSpans.Count > 0 &&
                        !attempt.SourceSpans.SequenceEqual(sourceSpans))
                        throw new DomainException(40901,
                            "固定 Ogg 原件重建的 Adaptive 来源范围发生变化，本片未发送");
                    attempt.SourceSpans = sourceSpans.ToList();
                    if (request.Depth == 0 && request.Range.OffsetSamples == 0 &&
                        request.Range.Samples == rootStep.Samples)
                    {
                        currentStep.ProviderAudioFormat = providerAudioFormat;
                        currentStep.ProviderAudioSha256 = providerAudioSha256;
                        currentStep.DecoderVersion = decoderVersion;
                    }
                    attempt.Status = "Running";
                    attempt.ErrorMessage = null;
                }, token);
                preparedAudio[request.ChildRequestId] = new(bytes, audioProvenance);
            },
            async (request, token) =>
            {
                var current = await tasks.ReadAsync(owner, taskId, token);
                if (current.AttemptId != rootState.AttemptId ||
                    !ExecutionMatches(current, execution))
                    return new(NoteAsrAdaptiveOutcome.Cancelled, ReasonCode: "execution_superseded");
                var attempt = LocateAttempt(current.Steps, rootStep.Index, request.ChildRequestId);
                if (attempt is null) return null;
                var routeStopRequested = rootState.AttemptId is { } attemptId &&
                    await db.NoteAsrAttempts.AsNoTracking().AnyAsync(x =>
                        x.Id == attemptId && x.OwnerId == owner && x.StopRequested, token);
                var row = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.UserId == owner && x.ClientRequestId == request.ChildRequestId &&
                    x.Purpose == "ai.asr-call" &&
                    x.SourceObjectType == "native-note-asr-task" &&
                    x.SourceObjectId == taskId.ToString(), token);
                if (attempt.LogId is { } expectedLogId && row?.Id != expectedLogId)
                    return TerminalWithoutLog(attempt);
                if (row is null)
                {
                    if (current.StopRequested || routeStopRequested)
                        return new(NoteAsrAdaptiveOutcome.Cancelled, ReasonCode: "stop_requested");
                    return attempt.Status is "Running" or "Queued" ? null : TerminalWithoutLog(attempt);
                }
                if (row.Status == "queued")
                {
                    if (current.StopRequested || routeStopRequested)
                    {
                        await calls.CancelQueuedForOwnerAsync(owner, taskId, request.ChildRequestId, token);
                        return new(NoteAsrAdaptiveOutcome.Cancelled, ReasonCode: "stop_requested");
                    }
                    return null;
                }
                return Classify(row, attempt);
            },
            async (request, token) =>
                await CallAdaptiveAsync(owner, taskId, rootState, rootStep, request, preparedAudio,
                    execution, token));
        return await engine.RunAsync(rootStep.Current.RequestId,
            new NoteAsrAdaptiveRange(0, rootStep.Samples, NoteAsrPlan.SampleRate), ct);
    }

    private async ValueTask<NoteAsrAdaptiveResult> CallAdaptiveAsync(Guid owner, Guid taskId,
        NoteAsrState rootState, NoteAsrStep rootStep, NoteAsrAdaptiveRequest request,
        Dictionary<Guid, PreparedNoteAsrAudio> preparedAudio,
        NoteAsrStepExecutionSnapshot execution, CancellationToken ct)
    {
        NoteAsrState current;
        NoteAsrAttemptEntity? routedAttempt;
        try
        {
            current = await tasks.ReadAsync(owner, taskId, ct);
            if (current.AttemptId != rootState.AttemptId ||
                !ExecutionMatches(current, execution))
            {
                // A retry can happen after preparation marked the child Running. The retry
                // supersedes the open old attempt tree, so the stale pass must neither call the
                // provider nor write into the new step.
                return new(NoteAsrAdaptiveOutcome.Cancelled, ReasonCode: "attempt_changed");
            }
            if (current.StopRequested)
            {
                await calls.CancelQueuedForOwnerAsync(owner, taskId, request.ChildRequestId,
                    CancellationToken.None);
                await PersistAdaptiveAttemptAsync(owner, taskId, rootStep.Index, request.ChildRequestId,
                    "Cancelled", "任务已停止，此调用未发送", null, execution,
                    CancellationToken.None);
                return new(NoteAsrAdaptiveOutcome.Cancelled, ReasonCode: "stop_requested");
            }
            routedAttempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == rootState.AttemptId && x.OwnerId == owner, ct);
        }
        catch (OperationCanceledException)
        {
            await PreserveAdaptiveAdmissionAfterCancellationAsync(owner, taskId, rootStep.Index,
                request.ChildRequestId, execution);
            throw;
        }
        if (!preparedAudio.Remove(request.ChildRequestId, out var prepared))
        {
            await PersistAdaptiveAttemptAsync(owner, taskId, rootStep.Index, request.ChildRequestId,
                "Blocked", "本地音频输入尚未准备完成，未发送至转写服务", null, execution,
                CancellationToken.None);
            return new(NoteAsrAdaptiveOutcome.PreparationFailed,
                ReasonCode: "input_not_prepared", Reason: "本地音频输入尚未准备完成");
        }
        var bytes = prepared.Bytes;
        if (routedAttempt is null)
        {
            await PersistAdaptiveAttemptAsync(owner, taskId, rootStep.Index, request.ChildRequestId,
                "Blocked", "ASR 执行快照不存在，本片未发送", null, execution,
                CancellationToken.None);
            return new(NoteAsrAdaptiveOutcome.ConfigurationRejected,
                ReasonCode: "attempt_missing", Reason: "ASR 执行快照不存在");
        }
        if (!CanDispatchAttempt(routedAttempt, owner, taskId, rootState))
        {
            if (rootState.StopRequested || routedAttempt.StopRequested)
                await calls.CancelQueuedForOwnerAsync(owner, taskId, request.ChildRequestId,
                    CancellationToken.None);
            await PersistAdaptiveAttemptAsync(owner, taskId, rootStep.Index, request.ChildRequestId,
                "Blocked", "ASR 执行快照已停止或处于不可执行状态，本片未发送", null,
                execution, CancellationToken.None);
            return new(NoteAsrAdaptiveOutcome.ConfigurationRejected,
                ReasonCode: "attempt_not_dispatchable",
                Reason: "ASR 执行快照已停止或处于不可执行状态");
        }
        if (string.IsNullOrWhiteSpace(routedAttempt.PromptRendered) ||
            string.IsNullOrWhiteSpace(routedAttempt.PromptSha256) ||
            string.IsNullOrWhiteSpace(routedAttempt.PromptRevision) ||
            string.IsNullOrWhiteSpace(routedAttempt.PromptTemplateSha256) ||
            string.IsNullOrWhiteSpace(routedAttempt.PromptTemplateRevision))
        {
            await PersistAdaptiveAttemptAsync(owner, taskId, rootStep.Index, request.ChildRequestId,
                "Blocked", "ASR 提示词快照缺失，本片未发送", null, execution,
                CancellationToken.None);
            return new(NoteAsrAdaptiveOutcome.ConfigurationRejected,
                ReasonCode: "prompt_snapshot_missing", Reason: "ASR 提示词快照缺失");
        }
        var prompt = new AiAsrPromptSnapshot(routedAttempt.PromptRendered,
            rootState.Request.Language, routedAttempt.PromptSha256, routedAttempt.PromptRevision,
            routedAttempt.PromptTemplateSha256, routedAttempt.PromptTemplateRevision);
        var consent = rootState.Request.Consent
            ?? throw new DomainException(40901, "云端 ASR 缺少已确认的模型目标");
        var callRequest = new AiAsrCallRequest(request.ChildRequestId, owner,
            new(NoteAsrProviderAudioReader.FileName(
                    $"segment-{rootStep.Index + 1:D5}-{SafeBranch(request.Branch)}",
                    prepared.Provenance.ProviderAudioFormat),
                prepared.Provenance.ProviderAudioFormat,
                Convert.ToBase64String(bytes)), consent, rootState.Request.Language,
            consent.ModelId, prompt);
        var providerDispatchStarted = false;
        var admissionAcquired = 0;
        AiTextCallResultDto result;
        try
        {
            var latest = await tasks.ReadAsync(owner, taskId, ct);
            if (!ExecutionMatches(latest, execution))
                return new(NoteAsrAdaptiveOutcome.Cancelled,
                    ReasonCode: "execution_superseded");
            if (BeforeProviderCallForTests is { } beforeProviderCall) await beforeProviderCall(ct);
            await NoteAsrRouteConsentGuard.RequireCurrentForCloudAttemptAsync(
                db, owner, routedAttempt, ct);
            await materials.EnsureVersionNoteActiveAsync(owner, rootState.Request.VersionId, ct);
            using var callCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var stopMonitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var stopMonitor = WatchForStopAsync(owner, taskId, callCancellation,
                () => Volatile.Read(ref admissionAcquired) != 0, stopMonitorCancellation.Token);
            try
            {
                result = await calls.CallForOwnerAsync(owner, callRequest, taskId, callCancellation.Token,
                    (token, dispatch) =>
                    {
                        Interlocked.Exchange(ref admissionAcquired, 1);
                        return DispatchIfActiveAsync(owner, execution, token, () =>
                        {
                            providerDispatchStarted = true;
                            return dispatch();
                        }, request.ChildRequestId);
                    },
                    prepared.Provenance);
                if (result.Status == AiRequestStatus.Blocked && !providerDispatchStarted &&
                    (await tasks.ReadAsync(owner, taskId, ct)).StopRequested)
                {
                    await PersistAdaptiveAttemptAsync(owner, taskId, rootStep.Index,
                        request.ChildRequestId, "Cancelled", "任务已停止，此调用未发送", result.LogId,
                        execution, CancellationToken.None);
                    return new(NoteAsrAdaptiveOutcome.Cancelled, ReasonCode: "stop_requested");
                }
            }
            catch (OperationCanceledException) when (callCancellation.IsCancellationRequested &&
                !ct.IsCancellationRequested && !providerDispatchStarted)
            {
                var stopped = await tasks.ReadAsync(owner, taskId, CancellationToken.None);
                if (!stopped.StopRequested) throw;
                await calls.CancelQueuedForOwnerAsync(owner, taskId, request.ChildRequestId,
                    CancellationToken.None);
                await PersistAdaptiveAttemptAsync(owner, taskId, rootStep.Index, request.ChildRequestId,
                    "Cancelled", "任务已停止，此调用未发送", null, execution, CancellationToken.None);
                return new(NoteAsrAdaptiveOutcome.Cancelled, ReasonCode: "stop_requested");
            }
            finally
            {
                stopMonitorCancellation.Cancel();
                try { await stopMonitor; }
                catch (OperationCanceledException) when (stopMonitorCancellation.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested &&
            Volatile.Read(ref admissionAcquired) == 0 && !providerDispatchStarted)
        {
            await PreserveAdaptiveAdmissionAfterCancellationAsync(owner, taskId, rootStep.Index,
                request.ChildRequestId, execution);
            throw;
        }
        catch (OperationCanceledException)
        {
            await PersistAdaptiveAttemptAsync(owner, taskId, rootStep.Index, request.ChildRequestId,
                "Unknown", "ASR 调用取消，未确认供应商是否处理；不会自动重发", null,
                execution, CancellationToken.None);
            throw;
        }
        catch (DomainException error)
        {
            var busy = error.ErrorCode == 50302;
            await PersistAdaptiveAttemptAsync(owner, taskId, rootStep.Index, request.ChildRequestId,
                busy ? "Queued" : "Blocked", error.Message, null, execution,
                CancellationToken.None);
            return busy
                ? new(NoteAsrAdaptiveOutcome.TransientFailure, ReasonCode: "admission_busy", Reason: error.Message)
                : new(NoteAsrAdaptiveOutcome.ConfigurationRejected,
                    ReasonCode: "provider_configuration_or_admission_rejected", Reason: error.Message);
        }
        await PersistAdaptiveAttemptAsync(owner, taskId, rootStep.Index, request.ChildRequestId,
            result.Status.ToString(), result.ErrorMessage, result.LogId, execution,
            CancellationToken.None);
        var row = await db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == result.LogId &&
            x.UserId == owner && x.Purpose == "ai.asr-call" && x.SourceObjectId == taskId.ToString(), ct);
        return Classify(row, null);
    }

    private async Task PersistAdaptiveAttemptAsync(Guid owner, Guid taskId, int segmentIndex,
        Guid requestId, string status, string? error, Guid? logId,
        NoteAsrStepExecutionSnapshot execution,
        CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var state = await tasks.ReadAsync(owner, taskId, lockedCt);
            if (!ExecutionMatches(state, execution))
                throw new StaleExecutionException();
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, state.NoteId, lockedCt);
            state = await tasks.ReadAsync(owner, taskId, lockedCt);
            if (!ExecutionMatches(state, execution) ||
                !await AttemptMatchesAsync(owner, state, execution, allowStopped: true, lockedCt))
                throw new StaleExecutionException();
            var attempt = LocateAttempt(state.Steps, segmentIndex, requestId)
                ?? throw new InvalidDataException("Adaptive ASR child attempt is missing");
            attempt.Status = status;
            attempt.ErrorMessage = error;
            attempt.LogId = logId ?? attempt.LogId;
            await tasks.SaveCheckpointLockedAsync(state, lockedCt);
            return true;
        }, linked.Token);
    }

    private async Task PreserveAdaptiveAdmissionAfterCancellationAsync(Guid owner, Guid taskId,
        int segmentIndex, Guid requestId, NoteAsrStepExecutionSnapshot execution)
    {
        var current = await tasks.ReadAsync(owner, taskId, CancellationToken.None);
        var routeStopRequested = current.AttemptId is { } attemptId &&
            await db.NoteAsrAttempts.AsNoTracking().AnyAsync(x =>
                x.Id == attemptId && x.OwnerId == owner && x.StopRequested, CancellationToken.None);
        var receipt = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x =>
            x.UserId == owner && x.ClientRequestId == requestId &&
            x.Purpose == "ai.asr-call" &&
            x.SourceObjectType == "native-note-asr-task" &&
            x.SourceObjectId == taskId.ToString(), CancellationToken.None);

        if (current.StopRequested || routeStopRequested)
        {
            await calls.CancelQueuedForOwnerAsync(owner, taskId, requestId, CancellationToken.None);
            await PersistAdaptiveAttemptAsync(owner, taskId, segmentIndex, requestId,
                "Cancelled", "任务已停止，此调用未发送", receipt?.Id, execution,
                CancellationToken.None);
            return;
        }

        await PersistAdaptiveAttemptAsync(owner, taskId, segmentIndex, requestId,
            "Queued", "Provider 容量等待因 worker 中断而暂停，可由重投继续",
            receipt?.Status == "queued" ? receipt.Id : null, execution, CancellationToken.None);
    }

    private static bool AttemptIdentityMatches(NoteAsrAttemptEntity attempt, Guid owner, Guid taskId,
        NoteAsrState state) =>
        attempt.OwnerId == owner &&
        attempt.TaskId == taskId &&
        attempt.VersionId == state.Request.VersionId &&
        attempt.InputSha256 == state.InputSha256 &&
        attempt.Route == state.Route;

    private static bool CanDispatchAttempt(NoteAsrAttemptEntity attempt, Guid owner, Guid taskId,
        NoteAsrState state) =>
        AttemptIdentityMatches(attempt, owner, taskId, state) &&
        !attempt.StopRequested &&
        attempt.State is ("Queued" or "Running");

    private async Task<bool> EnsureCanonicalAsync(Guid owner, Guid id, NoteAsrState state,
        CancellationToken ct)
    {
        if (state.Request.ParentTaskId is not null) return true;
        if (await tasks.IsCanonicalInitialAsync(owner, id, state.Request.VersionId, ct)) return true;
        // A legacy duplicate without a durable attempt has never spent money; leave its auditable
        // status untouched. Once an attempt exists, revoke it before any provider-side effect.
        if (state.AttemptId is not { } attemptId) return false;
        await NoteAsrRouteConsentGuard.RevokeAttemptAsync(db, owner, attemptId,
            NoteAsrRouteConsentGuard.NonCanonicalCode,
            NoteAsrRouteConsentGuard.NonCanonicalMessage, ct);
        await NoteAsrRouteConsentGuard.StopTaskAsync(tasks, owner, id, state.AttemptId,
            NoteAsrRouteConsentGuard.NonCanonicalMessage, ct);
        return false;
    }

    private async Task<bool> EnsureCloudConsentAsync(Guid owner, NoteAsrAttemptEntity attempt,
        CancellationToken ct)
    {
        if (!NoteAsrRoute.IsCloud(attempt.Route)) return true;
        try
        {
            await NoteAsrRouteConsentGuard.RequireCurrentForCloudAttemptAsync(
                db, owner, attempt, ct);
            return true;
        }
        catch (DomainException)
        {
            await NoteAsrRouteConsentGuard.StopTaskAsync(tasks, owner, attempt.TaskId,
                attempt.Id, NoteAsrRouteConsentGuard.RouteDriftMessage, ct);
            return false;
        }
    }

    private async Task RecordAdaptiveSuccessAsync(Guid owner, Guid taskId, NoteAsrState state,
        NoteAsrStep step, NoteAsrAdaptiveRun run, NoteAsrStepExecutionSnapshot execution,
        CancellationToken ct)
    {
        if (run.Status != NoteAsrAdaptiveRunStatus.Succeeded || run.Successes.Count == 0)
            throw new InvalidDataException("Adaptive ASR success requires complete ordered transcript coverage");
        var successes = run.Successes.OrderBy(x => x.Request.Range.OffsetSamples).ToArray();
        var transcript = ComposeAdaptiveTranscript(successes, NoteAsrPlan.SampleRate);
        if (string.IsNullOrWhiteSpace(transcript))
            throw new InvalidDataException("Adaptive ASR success has no visible transcript");
        var auditedState = await tasks.ReadAsync(owner, taskId, ct);
        if (!ExecutionMatches(auditedState, execution) ||
            step.Index >= auditedState.Steps.Count)
            throw new StaleExecutionException();
        if (!await AttemptMatchesAsync(owner, auditedState, execution, allowStopped: true, ct))
            throw new StaleExecutionException();
        var auditedStep = auditedState.Steps[step.Index];
        var sourceSpans = NoteAsrPlan.ToSourceSpans(step);
        var children = successes.Select(success =>
        {
            var child = LocateAttempt(auditedState.Steps, step.Index,
                success.Request.ChildRequestId);
            var expected = NoteAsrPlan.ToSourceSpans(step, success.Request.Range.OffsetSamples,
                success.Request.Range.Samples);
            if (child is null || !NoteAsrProviderAudioReader.MatchesPersistedAdaptiveProviderAudio(step,
                    success.Request.Range.OffsetSamples, success.Request.Range.Samples,
                    child.ProviderAudioFormat, child.DecoderVersion) ||
                child.ProviderAudioSha256 is null || child.DecoderVersion is null ||
                !child.SourceSpans.SequenceEqual(expected))
                throw new InvalidDataException(
                    "Adaptive ASR child is missing a verifiable source-audio fingerprint");
            return new
            {
                requestId = success.Request.ChildRequestId,
                offsetSamples = success.Request.Range.OffsetSamples,
                samples = success.Request.Range.Samples,
                textSha256 = Sha256(success.Text),
                providerAudioFormat = child.ProviderAudioFormat,
                providerAudioSha256 = child.ProviderAudioSha256,
                decoderVersion = child.DecoderVersion,
                sourceSpans = expected
            };
        }).ToArray();
        var attemptEntity = state.AttemptId is { } id
            ? await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(
                x => x.Id == id && x.OwnerId == owner, ct)
            : null;
        if (attemptEntity is null)
            throw new DomainException(40901, "Adaptive ASR 缺少固定执行快照");
        var rootLogId = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.UserId == owner && x.ClientRequestId == step.Current.RequestId &&
                x.Purpose == "ai.asr-call" && x.SourceObjectId == taskId.ToString())
            .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
        var coverage = JsonSerializer.Serialize(new
        {
            recordFormat = "adaptive-transcription-v1",
            sourceAuditVersion = 1,
            sourceSpans,
            providerAudioFormat = auditedStep.ProviderAudioFormat ?? NoteAsrPlan.ProviderAudioFormat,
            providerAudioSha256 = auditedStep.ProviderAudioSha256,
            decoderVersion = auditedStep.DecoderVersion ??
                NoteAsrPlan.DecoderVersionFor(sourceSpans),
            rootRequestId = step.Current.RequestId,
            executionEpoch = execution.Claim.ExecutionEpoch,
            promptRevision = attemptEntity.PromptRevision,
            promptSha256 = attemptEntity.PromptSha256,
            children
        }, Json);
        var resultSha = Sha256(transcript);
        var providerHandle = NoteAsrAcceptedEvidence.AdaptiveProviderHandle(step.Current.RequestId);
        var evidenceId = Guid.Empty;
        // Retry uses the same account-scoped task lock. Holding it across the epoch check,
        // evidence insert and checkpoint update makes stale adaptive success either fully win
        // before the retry or observe the retry and write nothing. The checkpoint is the only
        // commit point: if its write fails, the just-inserted row is compensated so a later
        // retry cannot be blocked by evidence that no checkpoint ever accepted.
        var recorded = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, taskId, lockedCt);
            if (!ExecutionMatches(current, execution) ||
                !await AttemptMatchesAsync(owner, current, execution, allowStopped: true, lockedCt))
                throw new StaleExecutionException();
            if (current.AttemptId != attemptEntity.Id) return false;
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            var existing = await db.NoteAsrSegmentEvidence.SingleOrDefaultAsync(x => x.OwnerId == owner &&
                x.AttemptId == attemptEntity.Id && x.FencingToken == attemptEntity.FencingToken &&
                x.SegmentIndex == step.Index && x.ReceiptKind == "adaptive", lockedCt);
            var referenced = existing is not null &&
                CheckpointReferencesEvidence(current, step.Index, existing.Id);
            var created = false;
            if (existing is not null &&
                !AdaptiveEvidenceMatches(existing, providerHandle, resultSha, coverage))
            {
                // A previous process may have committed evidence and then failed before the
                // checkpoint, so nothing consumes it. Only a referenced row is immutable.
                if (referenced)
                    throw new DomainException(40901, "同一分片已有不同自适应成功证据，原记录保留");
                db.NoteAsrSegmentEvidence.Remove(existing);
                await db.SaveChangesAsync(lockedCt);
                existing = null;
            }
            if (existing is null)
            {
                var candidate = NewAdaptiveEvidence(owner, taskId, attemptEntity, step,
                    providerHandle, transcript, resultSha, coverage);
                db.NoteAsrSegmentEvidence.Add(candidate);
                try
                {
                    await db.SaveChangesAsync(lockedCt);
                    existing = candidate;
                    created = true;
                }
                catch (DbUpdateException error) when (IsUniqueViolation(error))
                {
                    db.Entry(candidate).State = EntityState.Detached;
                    existing = await db.NoteAsrSegmentEvidence.AsNoTracking().SingleOrDefaultAsync(x =>
                        x.OwnerId == owner && x.AttemptId == attemptEntity.Id &&
                        x.FencingToken == attemptEntity.FencingToken && x.SegmentIndex == step.Index &&
                        x.ReceiptKind == "adaptive", lockedCt)
                        ?? throw new DomainException(40901, "同一分片已有不同自适应成功证据，原记录保留");
                    referenced = CheckpointReferencesEvidence(current, step.Index, existing.Id);
                    if (!AdaptiveEvidenceMatches(existing, providerHandle, resultSha, coverage))
                    {
                        if (referenced)
                            throw new DomainException(40901,
                                "同一分片已有不同自适应成功证据，原记录保留");
                        db.NoteAsrSegmentEvidence.Remove(existing);
                        await db.SaveChangesAsync(lockedCt);
                        var replacement = NewAdaptiveEvidence(owner, taskId, attemptEntity, step,
                            providerHandle, transcript, resultSha, coverage);
                        db.NoteAsrSegmentEvidence.Add(replacement);
                        await db.SaveChangesAsync(lockedCt);
                        existing = replacement;
                        created = true;
                    }
                }
            }
            evidenceId = existing.Id;
            try
            {
                var target = current.Steps[step.Index].Current;
                target.Status = "Succeeded";
                target.ErrorMessage = null;
                target.LogId = rootLogId;
                target.EvidenceId = evidenceId;
                var targetStep = current.Steps[step.Index];
                targetStep.ReceiveTranscript(transcript, coverage, evidenceId, targetStep.Current.RequestId,
                    evidenceId, rootLogId, "adaptive", providerHandle);
                current.CompletionAcknowledged = current.Steps.All(x => x.Current.Status is "Succeeded" or "NoContent");
                await tasks.SaveCheckpointLockedAsync(current, lockedCt);
            }
            catch
            {
                if (created || !referenced)
                    await TryDeleteUncommittedEvidenceAsync(owner, evidenceId);
                throw;
            }
            return true;
        }, ct);
        if (!recorded || evidenceId == Guid.Empty)
        {
            // A stop or attempt change prevents the step checkpoint, but the durable attempt
            // still needs to leave StopAttemptAsync's non-terminal Unknown state.
            await SyncCloudAttemptAsync(owner, taskId, ct, execution);
            return;
        }
        var completed = await db.NoteAsrSegmentEvidence.AsNoTracking().Where(x =>
                x.OwnerId == owner && x.AttemptId == attemptEntity.Id &&
                x.FencingToken == attemptEntity.FencingToken)
            .Select(x => x.SegmentIndex).Distinct().CountAsync(ct);
        await UpdateAttemptCountersAsync(owner, attemptEntity, completed, ct);
        await SyncCloudAttemptAsync(owner, taskId, ct, execution);
    }

    /// <summary>
    /// Atomically advances the frozen attempt for an adaptive success, guarding route, version,
    /// fence and a concurrent stop. Non-relational test providers use an explicit tracked branch.
    /// </summary>
    private async Task UpdateAttemptCountersAsync(Guid owner, NoteAsrAttemptEntity attempt, int completed,
        CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await db.NoteAsrAttempts.Where(x => x.Id == attempt.Id && x.OwnerId == owner &&
                    x.Route == attempt.Route && x.VersionId == attempt.VersionId &&
                    x.FencingToken == attempt.FencingToken && !x.StopRequested &&
                    x.State != "Succeeded" && x.State != "Cancelled" && x.State != "Failed")
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.CompletedSegments, completed)
                    .SetProperty(x => x.State, x => x.State == "Queued" ? "Running" : x.State)
                    .SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.LastErrorMessage, (string?)null)
                    .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), ct);
            return;
        }
        var tracked = await db.NoteAsrAttempts.SingleOrDefaultAsync(x => x.Id == attempt.Id && x.OwnerId == owner, ct);
        if (tracked is null || tracked.Route != attempt.Route || tracked.VersionId != attempt.VersionId ||
            tracked.FencingToken != attempt.FencingToken || tracked.StopRequested ||
            tracked.State is "Succeeded" or "Cancelled" or "Failed") return;
        tracked.CompletedSegments = completed;
        if (tracked.State == "Queued") tracked.State = "Running";
        tracked.LastErrorCode = null; tracked.LastErrorMessage = null;
        tracked.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private async Task RecordAdaptiveFailureAsync(Guid owner, Guid taskId, Guid expectedAttemptId,
        NoteAsrStep step, NoteAsrAdaptiveRun run, NoteAsrStepExecutionSnapshot execution,
        CancellationToken ct)
    {
        if (run.StopResult?.Outcome == NoteAsrAdaptiveOutcome.TransientFailure)
        {
            await MarkAsync("Queued", run.StopResult.Reason ?? "ASR并发已满，本片保持排队", false);
            return;
        }
        var (status, message) = run.StopResult?.Outcome switch
        {
            NoteAsrAdaptiveOutcome.Empty =>
                ("Incomplete", "未识别到文字，待核实；已停止本片自动二分，其他片段继续处理"),
            NoteAsrAdaptiveOutcome.Cancelled =>
                ("Cancelled", "ASR 调用已取消；供应商是否处理未确认，不会自动重发"),
            NoteAsrAdaptiveOutcome.ConfigurationRejected or NoteAsrAdaptiveOutcome.ConsentRejected =>
                ("Blocked", "ASR 配置、目标授权或同意已拒绝，本片未继续发送"),
            NoteAsrAdaptiveOutcome.PreparationFailed =>
                ("Blocked", "本地音频输入准备失败，未发送至转写服务；请核对材料后显式重试"),
            NoteAsrAdaptiveOutcome.UnconfirmedTimeout or NoteAsrAdaptiveOutcome.Unknown =>
                ("Unknown", "ASR 结果未确认；已保留已有成功子片和真实记录，请人工核对"),
            _ => ("Failed", "自动分片重试未能覆盖完整原分片；已成功子片和真实记录保留")
        };
        var detail = run.StopResult?.Outcome == NoteAsrAdaptiveOutcome.PreparationFailed
            ? null
            : run.PartialReason ?? run.StopResult?.Reason;
        await MarkAsync(status, string.IsNullOrWhiteSpace(detail) ? message : message + "：" + detail, true);

        async Task MarkAsync(string nextStatus, string error, bool stop)
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
            await tasks.WithLockAsync(owner, async lockedCt =>
            {
                var current = await tasks.ReadAsync(owner, taskId, lockedCt);
                if (!ExecutionMatches(current, execution) ||
                    !await AttemptMatchesAsync(owner, current, execution, allowStopped: true, lockedCt))
                    throw new StaleExecutionException();
                await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
                current = await tasks.ReadAsync(owner, taskId, lockedCt);
                if (!ExecutionMatches(current, execution) ||
                    !await AttemptMatchesAsync(owner, current, execution, allowStopped: true, lockedCt))
                    throw new StaleExecutionException();
                if (current.AttemptId != expectedAttemptId) return false;
                if (current.Steps.Count <= step.Index) return false;
                var target = current.Steps[step.Index].Current;
                target.Status = nextStatus;
                target.ErrorMessage = error;
                current.StopRequested |= stop;
                current.CompletionAcknowledged = false;
                await tasks.SaveCheckpointLockedAsync(current, lockedCt);
                return true;
            }, linked.Token);
            await SyncCloudAttemptAsync(owner, taskId, linked.Token, execution);
        }
    }

    private static NoteAsrAttempt? LocateAttempt(IReadOnlyList<NoteAsrStep> steps, int segmentIndex, Guid requestId)
    {
        if (segmentIndex < 0 || segmentIndex >= steps.Count) return null;
        NoteAsrAttempt? Find(NoteAsrAttempt attempt)
        {
            if (attempt.RequestId == requestId) return attempt;
            foreach (var child in attempt.Children)
                if (Find(child) is { } match) return match;
            return null;
        }
        foreach (var attempt in steps[segmentIndex].Attempts)
            if (Find(attempt) is { } match) return match;
        return null;
    }

    private static NoteAsrAdaptiveResult TerminalWithoutLog(NoteAsrAttempt attempt) =>
        attempt.Status switch
        {
            "Cancelled" => new(NoteAsrAdaptiveOutcome.Cancelled, ReasonCode: "cancelled_without_receipt"),
            _ => new(NoteAsrAdaptiveOutcome.Unknown, ReasonCode: "attempt_without_receipt")
        };

    private static NoteAsrAdaptiveResult Classify(AiRequestLogEntity row, NoteAsrAttempt? attempt)
    {
        if (row.Status == "running")
            return new(NoteAsrAdaptiveOutcome.Unknown, ReasonCode: "call_still_running");
        if (row.Status == "succeeded")
            return new(NoteAsrAdaptiveOutcome.Succeeded, row.ResponseText);
        if (row.Status == "incomplete")
        {
            var reason = row.FinishReason ?? "";
            if (reason.Contains("truncation", StringComparison.OrdinalIgnoreCase) ||
                reason.Equals("length", StringComparison.OrdinalIgnoreCase) ||
                reason.Equals("max_tokens", StringComparison.OrdinalIgnoreCase))
                return new(NoteAsrAdaptiveOutcome.Truncated, ReasonCode: "provider_truncation");
            if (reason.Contains("repetition", StringComparison.OrdinalIgnoreCase))
                return new(NoteAsrAdaptiveOutcome.Repetition, ReasonCode: "provider_repetition");
            if (reason.Contains("empty", StringComparison.OrdinalIgnoreCase))
                return new(NoteAsrAdaptiveOutcome.Empty, ReasonCode: "provider_empty");
            return new(NoteAsrAdaptiveOutcome.Unknown, ReasonCode: row.ErrorCode ?? "incomplete_unconfirmed");
        }
        if (row.Status is "timed_out" or "cancelled")
            return new(NoteAsrAdaptiveOutcome.UnconfirmedTimeout, ReasonCode: row.ErrorCode ?? row.Status);
        if (row.Status == "blocked" || row.ErrorCode == "configuration_unavailable" ||
            row.ErrorCode is "upstream_http_400" or "upstream_http_401" or
                "upstream_http_403" or "upstream_http_404" or "upstream_http_422")
            return new(NoteAsrAdaptiveOutcome.ConfigurationRejected, ReasonCode: row.ErrorCode ?? "blocked");
        return new(NoteAsrAdaptiveOutcome.Unknown, ReasonCode: row.ErrorCode ?? attempt?.Status ?? row.Status);
    }

    private static string SafeBranch(string branch) =>
        new(branch.Select(character => char.IsLetterOrDigit(character) ? character : '_').ToArray());

    private static string ComposeAdaptiveTranscript(IReadOnlyList<NoteAsrAdaptiveSuccess> successes, int sampleRate)
    {
        var blocks = new List<string>(successes.Count);
        foreach (var success in successes.OrderBy(x => x.Request.Range.OffsetSamples))
        {
            var offsetSeconds = success.Request.Range.OffsetSamples / (double)sampleRate;
            var lines = success.Text.Replace("\r\n", "\n").Replace('\r', '\n')
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            blocks.Add(string.Join("\n", lines.Select(line => OffsetTimestamp(line, offsetSeconds))));
        }
        return string.Join("\n", blocks.Where(x => x.Length > 0));
    }

    private static string OffsetTimestamp(string line, double offsetSeconds)
    {
        var match = TimedTranscriptLine.Match(line);
        if (!match.Success ||
            !double.TryParse(match.Groups["start"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var start) ||
            !double.TryParse(match.Groups["end"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var end))
            return line;
        return string.Create(CultureInfo.InvariantCulture,
            $"{start + offsetSeconds:0.#########}-{end + offsetSeconds:0.#########}{match.Groups["rest"].Value}");
    }

    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Sha256(byte[] value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private static bool AdaptiveEvidenceMatches(NoteAsrSegmentEvidenceEntity row,
        string providerHandle, string resultSha, string coverage) =>
        row.ProviderHandle == providerHandle && row.ResultSha256 == resultSha &&
        string.Equals(row.CoverageJson, coverage, StringComparison.Ordinal);

    private static NoteAsrSegmentEvidenceEntity NewAdaptiveEvidence(Guid owner, Guid taskId,
        NoteAsrAttemptEntity attempt, NoteAsrStep step, string providerHandle, string transcript,
        string resultSha, string coverage) => new()
    {
        OwnerId = owner, AttemptId = attempt.Id, TaskId = taskId, VersionId = attempt.VersionId,
        Route = attempt.Route, FencingToken = attempt.FencingToken, SegmentIndex = step.Index,
        RecordingId = step.RecordingId, RecordingSegment = step.RecordingSegment,
        ChunkIndex = step.ChunkIndex, SourceFileIndex = step.FileIndex,
        SourceSha256 = step.Sha256, SourceOffsetSamples = step.SourceOffset, Samples = step.Samples,
        ReceiptKind = "adaptive", ProviderHandle = providerHandle, ResultText = transcript,
        ResultSha256 = resultSha, CoverageJson = coverage
    };

    private static bool CheckpointReferencesEvidence(NoteAsrState state, int stepIndex, Guid evidenceId) =>
        stepIndex >= 0 && stepIndex < state.Steps.Count &&
        state.Steps[stepIndex].Current.EvidenceId == evidenceId;

    /// <summary>
    /// Best-effort compensation for a failed checkpoint write. Leaving the row behind is safe for
    /// readers (acceptance requires the checkpoint reference), but deleting it lets a later retry
    /// reuse the same attempt/fence/segment unique slot without waiting for recovery.
    /// </summary>
    private async Task TryDeleteUncommittedEvidenceAsync(Guid owner, Guid evidenceId)
    {
        try
        {
            var row = db.NoteAsrSegmentEvidence.Local.FirstOrDefault(x =>
                    x.OwnerId == owner && x.Id == evidenceId)
                ?? await db.NoteAsrSegmentEvidence.FirstOrDefaultAsync(x =>
                    x.OwnerId == owner && x.Id == evidenceId, CancellationToken.None);
            if (row is null) return;
            db.NoteAsrSegmentEvidence.Remove(row);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception error) when (error is DbUpdateException or InvalidOperationException)
        {
            // The original checkpoint failure is the actionable error. A leftover row is ignored
            // by readers and replaced on the next adaptive success for this segment.
        }
    }

    private static bool IsUniqueViolation(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException { SqlState: "23505" }) return true;
            if (current.GetType().Name == "SqliteException" &&
                current.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool ExecutionMatches(NoteAsrState state, NoteAsrStepExecutionSnapshot execution)
    {
        if (state.NoteId != execution.NoteId || state.Request.VersionId != execution.VersionId ||
            state.InputSha256 != execution.InputSha256 || state.ManifestSha256 != execution.ManifestSha256 ||
            state.Route != execution.Route || state.AttemptId != execution.AttemptId ||
            !ClaimMatches(state, execution.Claim))
            return false;
        var index = execution.Claim.StepIndex;
        if (index < 0 || index >= state.Steps.Count) return false;
        var step = state.Steps[index];
        if (step.RecordingId != execution.RecordingId ||
            step.RecordingSegment != execution.RecordingSegment || step.ChunkIndex != execution.ChunkIndex ||
            step.FileIndex != execution.FileIndex || step.Path != execution.Path ||
            step.Sha256 != execution.Sha256 || step.SourceOffset != execution.SourceOffset ||
            step.RecordingOffset != execution.RecordingOffset || step.TimelineOffset != execution.TimelineOffset ||
            step.Samples != execution.Samples ||
            !NoteAsrPlan.SourcesOrLegacy(step).SequenceEqual(execution.Sources))
            return false;
        return execution.ProviderAudioFormat is null ||
            (step.ProviderAudioFormat == execution.ProviderAudioFormat &&
             step.ProviderAudioSha256 == execution.ProviderAudioSha256 &&
             step.DecoderVersion == execution.DecoderVersion);
    }

    private static bool ClaimMatches(NoteAsrState state, NoteAsrStepClaimSnapshot claim) =>
        claim.StepIndex >= 0 && claim.StepIndex < state.Steps.Count &&
        state.AttemptId == claim.AttemptId &&
        string.Equals(state.Steps[claim.StepIndex].DispatchClaimKey, claim.ClaimKey,
            StringComparison.Ordinal) &&
        state.Steps[claim.StepIndex].Current.RequestId == claim.RequestId &&
        state.Steps[claim.StepIndex].ExecutionEpoch == claim.ExecutionEpoch;

    private async Task<bool> AttemptMatchesAsync(Guid owner, NoteAsrState state,
        NoteAsrStepExecutionSnapshot execution, bool allowStopped, CancellationToken ct)
    {
        if (execution.AttemptId is not { } attemptId)
            return state.AttemptId is null;
        if (state.AttemptId != attemptId || state.Route != execution.Route) return false;
        var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == attemptId && x.OwnerId == owner, ct);
        return attempt is not null && attempt.TaskId == execution.Claim.TaskId &&
            attempt.NoteId == execution.NoteId && attempt.VersionId == execution.VersionId &&
            attempt.InputSha256 == execution.InputSha256 && attempt.Route == execution.Route &&
            attempt.FencingToken == execution.FencingToken &&
            (allowStopped || !attempt.StopRequested);
    }

    private sealed record PreparedNoteAsrAudio(byte[] Bytes, NoteAsrAudioCallProvenance Provenance);

    private sealed class StaleExecutionException : Exception { }

    private async Task SyncCloudAttemptAsync(Guid owner, Guid taskId, CancellationToken ct,
        NoteAsrStepExecutionSnapshot? execution = null)
    {
        var state = await tasks.ReadAsync(owner, taskId, ct);
        if (execution is not null &&
            (!ExecutionMatches(state, execution) ||
             !await AttemptMatchesAsync(owner, state, execution, allowStopped: true, ct)))
            return;
        if (state.AttemptId is not { } attemptId) return;
        var completed = state.Steps.Count(x => x.Current.Status is "Succeeded" or "NoContent");
        var failed = state.Steps.Count(x => x.Current.Status is not ("Queued" or "Running" or "Succeeded" or "NoContent"));
        var hasPendingReceipts = state.Steps.Any(x => x.NoContentPendingRequestIds.Count > 0);
        var terminal = state.Steps.Count > 0 && completed == state.Steps.Count && !hasPendingReceipts;
        var stopped = state.StopRequested;
        var hasActiveSteps = hasPendingReceipts ||
            state.Steps.Any(x => x.Current.Status is "Queued" or "Running" or "Unknown");
        var hasTerminalFailure = state.Steps.Any(x => x.Current.Status is "Blocked" or "Failed");
        var nextState = terminal ? "Succeeded"
            : hasTerminalFailure && !hasActiveSteps ? "Failed"
            : stopped && !hasActiveSteps ? "Cancelled"
            : failed > 0 && !hasActiveSteps ? "Failed" : "Running";
        // CAS against the exact observed attempt row: a concurrent stop, retry convergence,
        // new attempt version or terminal transition must not be overwritten by this stale pass.
        var observed = await db.NoteAsrAttempts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, ct);
        if (observed is null) return;
        // A stop that landed after this pass read the task file is never cleared by the stale pass.
        if (observed.StopRequested && !stopped) return;
        if (db.Database.IsRelational())
        {
            await db.NoteAsrAttempts.Where(x => x.Id == attemptId && x.OwnerId == owner &&
                    x.Route == observed.Route && x.VersionId == observed.VersionId &&
                    x.FencingToken == observed.FencingToken && x.StopRequested == observed.StopRequested &&
                    x.UpdatedAt == observed.UpdatedAt &&
                    x.State != "Succeeded" && x.State != "Cancelled")
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.CompletedSegments, completed)
                    .SetProperty(x => x.FailedSegments, failed)
                    .SetProperty(x => x.State, nextState)
                    .SetProperty(x => x.StopRequested, stopped)
                    .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), ct);
            return;
        }
        // Explicit non-relational branch for in-memory test providers; production always uses the
        // single-statement CAS above.
        var tracked = await db.NoteAsrAttempts.SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, ct);
        if (tracked is null || tracked.StopRequested && !stopped ||
            tracked.UpdatedAt != observed.UpdatedAt ||
            tracked.State is "Succeeded" or "Cancelled") return;
        tracked.CompletedSegments = completed;
        tracked.FailedSegments = failed;
        tracked.State = nextState;
        tracked.StopRequested = stopped;
        tracked.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}
