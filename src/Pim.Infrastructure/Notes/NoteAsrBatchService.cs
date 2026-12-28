using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Secrets;

namespace Pim.Infrastructure.Notes;

/// <summary>
/// Durable MiMo Batch orchestration. Submission is explicit, owner-bound and never retried blindly;
/// provider handles and per-item reconciliation survive process restarts.
/// </summary>
public sealed class NoteAsrBatchService(PimDbContext db, ICurrentUserService user, NoteAsrTaskStore tasks,
    NoteMaterialUploadStore materials, INoteAsrEvidenceSink evidence, IMimoBatchHandleSink sink,
    IMimoBatchClientFactory clients, ISecretProtector secrets, IOptions<NoteAsrBatchOptions> options,
    NoteAsrService? noteAsr = null, AiAsrPresetRegistry? presets = null, AiUsageLimitService? usageLimits = null,
    AiProviderDispatchScheduler? dispatchScheduler = null, ILogger<NoteAsrBatchService>? logger = null)
{
    private static readonly string[] SupportedModels = ["mimo-v2.6-pro", "mimo-v2.6-flash"];
    private static readonly TimeSpan PersistenceBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ResultImportLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan BatchDispatchBudget = TimeSpan.FromMinutes(2);
    private const string BatchDispatchGroup = "native-note-asr-batch";
    private const string TaskCheckpointPendingCode = "batch_task_checkpoint_pending";
    private const string TaskCheckpointPendingSuffix = "；任务进度写回待后台修复";
    private const string IntentSnapshotUnreadableReason = "Batch 执行意图快照无法解析，任务执行代次尚未核验";

    private Guid Owner => user.UserId ?? throw new DomainException(40101, "请先登录");
    internal Func<CancellationToken, Task>? BeforeFreezeForTests { get; set; }
    internal Func<CancellationToken, Task>? BeforeProviderAudioForTests { get; set; }
    internal Func<CancellationToken, Task>? BeforeUploadForTests { get; set; }
    internal Func<CancellationToken, Task>? AfterDispatchClaimForTests { get; set; }
    internal Func<CancellationToken, Task>? AfterUploadGateForTests { get; set; }
    internal Func<CancellationToken, Task>? BeforeCreateForTests { get; set; }
    internal Func<CancellationToken, Task>? AfterCreateGateForTests { get; set; }
    internal Func<CancellationToken, Task>? AfterCreateHandleForTests { get; set; }
    internal Func<Guid, Exception?>? BeforeAttemptOutcomeSaveForTests { get; set; }
    internal Func<Guid, int, CancellationToken, Task>? BeforeInputReferencePersistForTests { get; set; }

    public async Task<NoteAsrBatchJobDto> StartAsync(StartNoteAsrBatchRequest request, Stream jsonl, long length,
        string filename, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        RequireAudioCapability();
        if (request.AttemptId is not { } attemptId)
            throw new DomainException(40001, "请从本账号的云端多模态 attempt 发起");
        var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == attemptId && x.OwnerId == owner, ct)
            ?? throw new DomainException(40401, "Batch attempt 不存在");
        var state = await tasks.ReadAsync(owner, attempt.TaskId, ct);
        if (state.SegmentRetry is not null)
            throw new DomainException(40901, "单片 Batch 由后台使用已确认的音频范围提交");
        var pendingIndexes = BatchSubmissionIndexes(state);
        if (pendingIndexes.Length == 0)
            throw new DomainException(40901, "当前 Batch 的固定分片均已人工确认无内容，无需提交供应商任务");
        return await StartCoreAsync(owner, request, jsonl, length, filename,
            pendingIndexes.Select(NoteAsrBatchJsonlReader.CustomId).ToArray(), ct);
    }

    private async Task<NoteAsrBatchJobDto> StartCoreAsync(Guid owner, StartNoteAsrBatchRequest request, Stream jsonl,
        long length, string filename, string[] expectedCustomIds, CancellationToken ct)
    {
        RequireAudioCapability();
        if (request.AttemptId is not { } attemptId || !request.BatchScopeConfirmed ||
            string.IsNullOrWhiteSpace(request.ConsentRef) || request.ConsentRef.Length > 128)
            throw new DomainException(40001, "请从本账号的云端多模态 attempt 发起，并对整批范围明确确认");
        if (request.ConsentRef.Any(char.IsControl))
            throw new DomainException(40001, "Batch 同意引用包含无效字符");
        if (!string.Equals(request.CompletionWindow, MimoBatchDefaults.CompletionWindow, StringComparison.Ordinal))
            throw new DomainException(40001, "Batch completion_window 当前仅允许官方明确的 24h");
        if (string.IsNullOrWhiteSpace(filename) || filename.Length > 200 || filename.Any(char.IsControl) ||
            filename.IndexOfAny(['/', '\\']) >= 0)
            throw new DomainException(40001, "Batch 文件名无效");
        var maxBytes = options.Value.MaxJsonlBytes <= 0
            ? 0
            : Math.Min(options.Value.MaxJsonlBytes, MimoBatchDefaults.MaxJsonlBytes);
        if (jsonl is null || length <= 0 || maxBytes <= 0 || length > maxBytes)
            throw new DomainException(41301, "Batch 输入必须非空且不超过配置与供应商共同上限");

        var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == attemptId && x.OwnerId == owner, ct)
            ?? throw new DomainException(40401, "Batch attempt 不存在");
        if (attempt.TaskId != request.TaskId)
            throw new DomainException(40901, "Batch 任务与 attempt 绑定不一致，请重新核对原任务");
        if (attempt.Route != NoteAsrRoute.CloudMultimodal ||
            attempt.ExecutionMode != NoteAsrExecutionMode.Batch ||
            attempt.ModelId != request.ModelId || attempt.ModelRevision is null ||
            attempt.PresetId != MimoMultimodalPreset.PresetId ||
            attempt.ConsentVersion != request.ConsentRef || attempt.StopRequested)
            throw new DomainException(40901, "Batch attempt、模型、同意或执行状态不匹配");
        var frozenState = await RequireBatchAttemptAsync(owner, request.TaskId, attempt.Id, ct);
        if (frozenState.Request.TaskId != request.TaskId)
            throw new DomainException(40901, "Batch 任务快照与请求不一致");
        if (expectedCustomIds.Length is < 1 || expectedCustomIds.Length > attempt.ExpectedSegments)
            throw new DomainException(40901, "Batch 提交范围与 attempt 快照不一致");
        if (attempt.ExpectedSegments is < 1 or > 5_000)
            throw new DomainException(40901, "Batch attempt、模型、同意或执行状态不匹配");
        if (attempt.FencingToken is < 0 or > int.MaxValue)
            throw new DomainException(40901, "Batch attempt fencing token 超出当前 provider 契约范围");
        var frozenPrompt = ValidateFrozenPrompt(attempt);

        // A concurrent/replayed Start reads the durable intent before enforcing Queued.
        // The unique owner/task row makes this an idempotent return, not a second provider call.
        var existingJob = await db.NoteAsrBatchJobs.AsNoTracking()
            .Where(x => x.OwnerId == owner && x.TaskId == attempt.TaskId && x.AttemptId == attempt.Id)
            .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
        if (existingJob is not null)
            return Describe(existingJob);
        await RequireCurrentRouteConsentAsync(owner, attempt.ConfigRevision,
            attempt.ConsentVersion, ct);
        if (attempt.State != "Queued")
            throw new DomainException(40901, "Batch attempt 已离开待提交状态");

        var (profile, baseUri, apiKey) = await AuthorizedProfileAsync(request.ModelId, attempt.ModelRevision.Value, ct);
        var state = await tasks.ReadAsync(owner, attempt.TaskId, ct);
        var material = await materials.GetAsync(owner, attempt.VersionId, ct);
        var inherited = expectedCustomIds.Length < state.Steps.Count;
        ValidateTrustedPlan(owner, attempt, state, material, profile, request.ConsentRef, inherited);

        await using var input = await NoteAsrBatchJsonlReader.ReadAsync(jsonl, length, owner, attempt.VersionId,
            state.Steps, state.SamplesPerCall, state.Request.Language, profile.Model, frozenPrompt.Text, materials,
            checked((int)maxBytes), expectedCustomIds, profile.MaxOutputTokens, ct);
        if (input.CustomIds.Length > attempt.ExpectedSegments)
            throw new DomainException(40901, "Batch 分片范围与 attempt 快照不一致");
        var intent = new MimoBatchIntent(owner, attempt.VersionId.ToString("D"), attempt.TaskId.ToString("D"),
            checked((int)attempt.FencingToken), "", profile.Id.ToString("D"),
            profile.Revision.ToString("D"),
            baseUri.AbsoluteUri, profile.Model, request.CompletionWindow, request.ConsentRef,
            profile.ProviderConnectionId);
        return await SubmitFrozenAsync(owner, attempt, state, material, profile, baseUri, apiKey, intent,
            input, filename, request, job =>
            {
                job.TaskId = request.TaskId;
                job.AttemptId = attempt.Id;
            }, ct);
    }

    /// <summary>
    /// Generates a complete immutable child task through the real Start pipeline, then submits the
    /// exact trusted audio slices. No client-supplied JSONL/audio or guessed consent is accepted.
    /// </summary>
    public async Task<NoteAsrBatchSubmissionResultDto> StartFromTaskAsync(
        StartNoteAsrBatchFromTaskRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        RequireAudioCapability();
        if (request is null || request.SourceTaskId == Guid.Empty || request.ClientTaskId == Guid.Empty ||
            request.ExpectedUserId != owner)
            throw new DomainException(40001, "Batch 子任务或账号标识无效");
        ValidateSubmissionConsent(request.Route, request.Target, request.Reason);
        var source = await RequireCanonicalTaskAsync(owner, request.SourceTaskId,
            attemptId: null, expectedRevision: request.ExpectedSourceRevision, ct);
        if (source.SegmentRetry is not null)
            throw new DomainException(40901, "单片 Batch 由后台使用已确认的音频范围提交");
        if (request.ClientTaskId == request.SourceTaskId)
        {
            // Initial submission: the caller already started this task in batch mode through the typed
            // ASR pipeline, so submit that exact task/attempt instead of cloning a child and wasting slots.
            var prepared = await PreparedExistingBatchTaskAsync(owner, source, request.Route, request.Target, ct);
            return await SubmitGeneratedAsync(owner, prepared, request.Route.ExpectedConsentVersion,
                request.Target.CompletionWindow, "initial", request.SourceTaskId,
                BatchSubmissionIndexes(prepared.State), request.Reason, ct);
        }
        if (!await ChildTaskExistsAsync(owner, request.ClientTaskId, ct))
        {
            // A distinct full reprocess may only copy a finished source. Running or queued work must
            // never be duplicated into a second paid submission. An existing child replay is exempt.
            var sourceView = NoteAsrTaskStore.Describe(source);
            if (sourceView.Phase is not ("Succeeded" or "NeedsAttention" or "Stopped"))
                throw new DomainException(40901,
                    "只能从已完成、失败或已停止的源任务创建新的 Batch 子任务；排队或运行中的任务不能复制");
        }
        var child = await EnsureChildTaskAsync(owner, source, request.ClientTaskId, request.Route, request.Target,
            request.Reason, preservePlan: false, ct);
        // The attempt freezes the route-config consent revision. The provider destination reference is
        // validated separately in EnsureChildTaskAsync and must not be conflated with it.
        return await SubmitGeneratedAsync(owner, child, request.Route.ExpectedConsentVersion,
            request.Target.CompletionWindow, "full", request.SourceTaskId,
            Enumerable.Range(0, child.State.Steps.Count).ToArray(),
            request.Reason, ct);
    }

    /// <summary>
    /// Submits only failed/missing segments to a distinct child attempt. Successful original
    /// evidence is provenanced into the child attempt and never uploaded again.
    /// </summary>
    public async Task<NoteAsrBatchSubmissionResultDto> RetryFailedItemsAsync(
        RetryFailedNoteAsrBatchRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        RequireAudioCapability();
        if (request is null || request.SourceJobId == Guid.Empty || request.ClientTaskId == Guid.Empty ||
            request.ExpectedUserId != owner)
            throw new DomainException(40001, "Batch 重试任务或账号标识无效");
        var sourceJob = await db.NoteAsrBatchJobs.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == request.SourceJobId && x.OwnerId == owner, ct)
            ?? throw new DomainException(40401, "原 Batch 任务不存在");
        if (string.IsNullOrWhiteSpace(sourceJob.BatchId))
            throw new DomainException(40901, "原 Batch 没有已核验的 provider id，禁止自动重试");
        if (sourceJob.OutputImportedAt is null ||
            sourceJob.Status is not ("Failed" or "Expired" or "Cancelled" or "Completed"))
            throw new DomainException(40901, "原 Batch 尚未完成失败项导入，不能重试");
        if (sourceJob.Status == "Completed" && sourceJob.FailedItems is 0 && sourceJob.LastErrorCode is null)
            throw new DomainException(40901, "原 Batch 已完整成功，禁止重复付费提交");
        var sourceAttempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == sourceJob.AttemptId && x.OwnerId == owner && x.TaskId == sourceJob.TaskId, ct)
            ?? throw new DomainException(40901, "原 Batch attempt 快照不存在");
        if (sourceAttempt.Model != sourceJob.Model || sourceAttempt.ModelRevision != sourceJob.ProfileRevision ||
            sourceAttempt.ConsentVersion != sourceJob.ConsentRef)
            throw new DomainException(40901, "原 Batch attempt 与 provider 快照不一致");
        var sourceTask = await RequireCanonicalTaskAsync(owner, sourceJob.TaskId,
            sourceJob.AttemptId, expectedRevision: null, ct);
        if (sourceTask.SegmentRetry is not null)
            throw new DomainException(40901, "请从原任务的片段入口重新转写");
        var expected = JsonSerializer.Deserialize<string[]>(sourceJob.ExpectedCustomIdsJson) ?? [];
        if (expected.Length is < 1 || expected.Length > sourceAttempt.ExpectedSegments ||
            expected.Distinct(StringComparer.Ordinal).Count() != expected.Length)
            throw new DomainException(40901, "原 Batch 固定分片标识不完整");
        var succeeded = await NoteAsrAcceptedEvidence.LoadAsync(db, owner, sourceAttempt, sourceTask, ct);
        var retryIndexes = Enumerable.Range(0, sourceAttempt.ExpectedSegments)
            .Where(x => !succeeded.ContainsKey(x) && !sourceTask.Steps[x].NoContentMarked &&
                        !sourceTask.Steps[x].AwaitingExplicitRetranscription &&
                        !sourceTask.Steps[x].ReusedFromBaseVersion).ToArray();
        if (retryIndexes.Length == 0)
            throw new DomainException(40901, "原 Batch 没有失败或缺失的分片，禁止重复付费提交");
        var child = await EnsureChildTaskAsync(owner, sourceTask, request.ClientTaskId, request.Route,
            request.Target, request.Reason, preservePlan: true, ct);
        return await SubmitGeneratedAsync(owner, child, request.Route.ExpectedConsentVersion,
            request.Target.CompletionWindow, "failed_missing", sourceJob.TaskId, retryIndexes,
            request.Reason, ct);
    }

    internal async Task DispatchSegmentRetryAsync(Guid owner, NoteAsrState state, CancellationToken ct)
    {
        if (state.SegmentRetry is null || state.ExecutionMode != NoteAsrExecutionMode.Batch ||
            state.AttemptId is not { } attemptId || state.Steps.Count != 1 || state.StopRequested ||
            state.Steps[0].Current.Status is not ("Queued" or "Running" or "Unknown")) return;
        var job = await db.NoteAsrBatchJobs.AsNoTracking().SingleOrDefaultAsync(x =>
            x.OwnerId == owner && x.AttemptId == attemptId && x.TaskId == state.Request.TaskId, ct);
        if (job is not null)
        {
            if (job.OutputImportedAt is not null) return;
            var status = job.Status switch
            {
                "Unknown" => "Unknown",
                "Failed" or "Expired" or "Cancelled" or "Deleted" when job.BatchId is null || job.OutputImportedAt is not null => "Failed",
                _ => "Running"
            };
            await UpdateSegmentBatchStateAsync(owner, state, status, job.LastErrorMessage, ct);
            return;
        }
        if (!await tasks.IsCurrentSegmentRetryAsync(state, ct))
        {
            await UpdateSegmentBatchStateAsync(owner, state, "Cancelled", "片段处置已变化，本次 Batch 未发送", ct);
            return;
        }
        try
        {
            RequireAudioCapability();
            var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x =>
                x.OwnerId == owner && x.Id == attemptId && x.TaskId == state.Request.TaskId, ct);
            await SubmitGeneratedAsync(owner, new(state, attempt), state.RouteConsentVersion,
                MimoBatchDefaults.CompletionWindow, "segment", state.Request.ParentTaskId!.Value, [0],
                new NoteAsrReprocessReason("quality", null), ct);
        }
        catch (DomainException error) when (error.ErrorCode != 50302)
        {
            if (!await db.NoteAsrBatchJobs.AsNoTracking().AnyAsync(x =>
                    x.OwnerId == owner && x.AttemptId == attemptId, ct))
                await UpdateSegmentBatchStateAsync(owner, state, "Blocked", error.Message, ct);
        }
    }

    private async Task UpdateSegmentBatchStateAsync(Guid owner, NoteAsrState observed, string status,
        string? error, CancellationToken ct)
    {
        if (observed.Steps[0].Current.Status == status && observed.Steps[0].Current.ErrorMessage == error) return;
        await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var state = await tasks.ReadAsync(owner, observed.Request.TaskId, lockedCt);
            if (state.Revision != observed.Revision || state.AttemptId != observed.AttemptId) return false;
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, state.NoteId, lockedCt);
            state.Steps[0].Current.Status = status;
            state.Steps[0].Current.ErrorMessage = error;
            await tasks.SaveCheckpointLockedAsync(state, lockedCt);
            return true;
        }, ct);
    }

    private sealed record PreparedChild(NoteAsrState State, NoteAsrAttemptEntity Attempt);

    private async Task<bool> ChildTaskExistsAsync(Guid owner, Guid clientTaskId, CancellationToken ct)
    {
        try
        {
            await tasks.ReadAsync(owner, clientTaskId, ct);
            return true;
        }
        catch (DomainException error) when (error.ErrorCode == 40401)
        {
            return false;
        }
    }

    /// <summary>
    /// Accepts only a task that the trusted ASR pipeline already froze as a queued batch attempt.
    /// A ready task is never submitted twice, and a realtime or terminal source is not eligible.
    /// </summary>
    private async Task<PreparedChild> PreparedExistingBatchTaskAsync(Guid owner, NoteAsrState source,
        NoteAsrReprocessRoute route, NoteAsrBatchTarget target, CancellationToken ct)
    {
        if (source.Route != NoteAsrRoute.CloudMultimodal || source.ExecutionMode != NoteAsrExecutionMode.Batch)
            throw new DomainException(40901, "初次 Batch 提交要求源任务已按多模态 Batch 方式创建");
        if (source.AttemptId is not { } attemptId)
            throw new DomainException(40901, "初次 Batch 提交缺少已冻结的执行快照，请重新创建任务");
        var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == attemptId && x.OwnerId == owner && x.TaskId == source.Request.TaskId, ct)
            ?? throw new DomainException(40901, "初次 Batch 提交缺少已冻结的执行快照，请重新创建任务");
        // A durable job for this exact task/attempt is a replay: return it before any frozen-config
        // comparison so drift after a lost response can never trigger a second submission.
        var existingJob = await db.NoteAsrBatchJobs.AsNoTracking()
            .Where(x => x.OwnerId == owner && x.TaskId == attempt.TaskId && x.AttemptId == attempt.Id)
            .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
        if (existingJob is not null) return new(source, attempt);
        if (attempt.Route != NoteAsrRoute.CloudMultimodal ||
            attempt.ExecutionMode != NoteAsrExecutionMode.Batch ||
            attempt.ConfigRevision != route.ExpectedConfigRevision ||
            !string.Equals(attempt.ConsentVersion, route.ExpectedConsentVersion, StringComparison.Ordinal) ||
            attempt.ModelId != target.ModelId || attempt.ModelRevision != target.ModelRevision)
            throw new DomainException(40901, "确认的 Batch 目标与已冻结的执行快照不一致，请刷新后重新确认");
        if (attempt.State != "Queued" || attempt.StopRequested)
            throw new DomainException(40901, "初次 Batch 提交只接受尚未发送的待执行任务");
        return new(source, attempt);
    }

    private static void ValidateSubmissionConsent(NoteAsrReprocessRoute? route, NoteAsrBatchTarget? target,
        NoteAsrReprocessReason? reason)
    {
        if (route is null || target is null || reason is null || route.Route != NoteAsrRoute.CloudMultimodal ||
            route.ExecutionMode != NoteAsrExecutionMode.Batch || !route.Confirmed ||
            !route.BatchScopeConfirmed || !target.Confirmed || !target.BatchScopeConfirmed ||
            string.IsNullOrWhiteSpace(route.ExpectedConsentVersion) || route.ExpectedConsentVersion.Length > 64 ||
            string.IsNullOrWhiteSpace(target.ConsentRef) || target.ConsentRef.Length > 128 ||
            target.ConsentRef.Any(char.IsControl) ||
            !string.Equals(target.CompletionWindow, MimoBatchDefaults.CompletionWindow, StringComparison.Ordinal))
            throw new DomainException(40001, "Batch 子任务必须显式确认多模态、整批范围和24小时窗口");
    }

    private async Task<PreparedChild> EnsureChildTaskAsync(Guid owner, NoteAsrState source, Guid clientTaskId,
        NoteAsrReprocessRoute route, NoteAsrBatchTarget target, NoteAsrReprocessReason reason,
        bool preservePlan, CancellationToken ct)
    {
        ValidateSubmissionConsent(route, target, reason);
        var managedNoteAsr = noteAsr ?? throw new DomainException(40901, "Batch 服务未配置真实任务创建流水线");
        var model = await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == target.ModelId, ct)
            ?? throw new DomainException(40901, "Batch 模型不存在");
        if (model.Revision != target.ModelRevision || model.AsrPresetId != MimoMultimodalPreset.PresetId ||
            !model.Enabled || (model.Capabilities & AiModelCapabilityFlags.Transcription) == 0 ||
            !SupportedModels.Contains(model.Model, StringComparer.Ordinal))
            throw new DomainException(40901, "Batch 模型、配置修订或多模态能力不匹配，请刷新重新确认");
        var managedPresets = presets ?? throw new DomainException(40901, "Batch 预设注册不可用");
        var preset = managedPresets.Resolve(model.AsrPresetId);
        var descriptor = preset.Descriptor;
        var endpoint = AiAsrPresetRegistry.OperationEndpoint(preset.NormalizeEndpoint(model.BaseUrl), descriptor);
        var configured = await db.AiModelProfiles.AsNoTracking().CountAsync(x => x.Id == model.Id &&
            x.Revision == model.Revision && x.Enabled, ct);
        if (configured != 1) throw new DomainException(40901, "Batch 模型配置在创建期间发生变化");
        var consent = new AiAsrDestinationConsent(model.Id, model.Revision, endpoint, descriptor.Id,
            descriptor.Version, true);
        var start = new StartNoteAsrRequest(clientTaskId, owner, source.Request.VersionId, consent,
            source.Request.Language, new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal,
                route.ExpectedConfigRevision, route.ExpectedConsentVersion, true, NoteAsrExecutionMode.Batch,
                route.BatchScopeConfirmed), source.Request.TaskId, ReasonText(reason));
        try
        {
            var existing = await tasks.ReadAsync(owner, clientTaskId, ct);
            if (existing.Fingerprint != NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(start,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))))
                throw new DomainException(40901, "Batch 客户端任务标识已绑定另一输入");
            await managedNoteAsr.StartChainedForOwnerAsync(owner, start, ct);
        }
        catch (DomainException error) when (error.ErrorCode == 40401)
        {
            await managedNoteAsr.StartChainedForOwnerAsync(owner, start, ct);
        }
        var state = await tasks.ReadAsync(owner, clientTaskId, ct);
        var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(
            x => x.OwnerId == owner && x.TaskId == clientTaskId && x.FencingToken == 0, ct)
            ?? throw new DomainException(40901, "Batch 子任务 attempt 尚未冻结");
        if (state.AttemptId != attempt.Id)
            throw new DomainException(40901,
                "Batch 子任务绑定的执行快照与数据库记录不一致");
        if (state.ParentTaskId != source.Request.TaskId || state.Request.ParentTaskId != source.Request.TaskId ||
            state.Route != NoteAsrRoute.CloudMultimodal || state.ExecutionMode != NoteAsrExecutionMode.Batch ||
            state.Request.VersionId != source.Request.VersionId || state.InputSha256 != source.InputSha256 ||
            state.ManifestSha256 != source.ManifestSha256 ||
            preservePlan && state.Steps.Count != source.Steps.Count)
            throw new DomainException(40901, "Batch 子任务未保留原任务固定材料、分片或父链");
        if (preservePlan)
            for (var index = 0; index < source.Steps.Count; index++)
                if (!SameStep(source.Steps[index], state.Steps[index]))
                    throw new DomainException(40901, "Batch 重试子任务固定分片与原任务不一致");
        return new(state, attempt);
    }

    private async Task<NoteAsrBatchSubmissionResultDto> SubmitGeneratedAsync(Guid owner, PreparedChild child,
        string consentRef, string completionWindow, string scope, Guid parentTaskId, int[] retryIndexes,
        NoteAsrReprocessReason reason, CancellationToken ct)
    {
        var attempt = child.Attempt;
        if (attempt.ModelId is not { } modelId || attempt.ModelRevision is not { } modelRevision)
            throw new DomainException(40901, "Batch attempt 缺少固定模型修订");
        var current = await RequireBatchAttemptAsync(owner, attempt.TaskId, attempt.Id, ct);
        if (current.Request.TaskId != child.State.Request.TaskId ||
            current.Revision != child.State.Revision)
            child = child with { State = current };
        var existingJob = await db.NoteAsrBatchJobs.AsNoTracking()
            .Where(x => x.OwnerId == owner && x.TaskId == attempt.TaskId && x.AttemptId == attempt.Id)
            .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
        if (existingJob is not null)
        {
            var initial = await tasks.TryReadInitialForVersionAsync(owner, current.Request.VersionId, ct);
            return new(Describe(existingJob), NoteAsrTaskStore.Describe(current, initial?.Request.TaskId),
                parentTaskId, scope);
        }
        var submissionState = await SynchronizeNoContentDispositionsAsync(owner, child.State, ct);
        var submissionIndexes = retryIndexes.Where(index =>
            !submissionState.Steps[index].NoContentMarked &&
            !submissionState.Steps[index].AwaitingExplicitRetranscription).ToArray();
        if (submissionIndexes.Length == 0)
            throw new DomainException(40901, "当前 Batch 没有可提交的片段");
        await RequireCurrentRouteConsentAsync(owner, attempt.ConfigRevision, attempt.ConsentVersion, ct);
        var (profile, _, _) = await AuthorizedProfileAsync(modelId, modelRevision, ct);
        if (submissionState.Request.ParentTaskId is not null)
        {
            await ImportInheritedEvidenceAsync(owner, attempt, submissionState.Steps.Count, submissionIndexes, ct);
            // Inherited evidence import can persist provider-audio audit fields and advance the
            // task revision. Use that checkpoint for the later audit write and final scope gates.
            submissionState = await tasks.ReadAsync(owner, attempt.TaskId, ct);
            submissionIndexes = retryIndexes.Where(index =>
                !submissionState.Steps[index].NoContentMarked &&
                !submissionState.Steps[index].AwaitingExplicitRetranscription).ToArray();
            if (submissionIndexes.Length == 0)
                throw new DomainException(40901, "当前 Batch 没有可提交的片段");
        }
        await using var generated = await NoteAsrBatchJsonlReader.GenerateFromPlanAsync(owner, attempt.VersionId,
            submissionState.Steps, submissionState.SamplesPerCall, submissionState.Request.Language, attempt.Model,
            ValidateFrozenPrompt(attempt).Text, materials,
            checked((int)Math.Min(options.Value.MaxJsonlBytes, MimoBatchDefaults.MaxJsonlBytes)),
            ExpectedCustomIds(submissionState.Steps.Count), submissionIndexes, profile.MaxOutputTokens, ct);
        var request = new StartNoteAsrBatchRequest(submissionState.Request.TaskId, attempt.Id, attempt.ModelId!.Value,
            consentRef, true, completionWindow);
        using var budget = new CancellationTokenSource(PersistenceBudget);
        var job = await StartCoreAsync(owner, request, generated.Content, generated.Length,
            $"pim-{scope}.jsonl", generated.CustomIds, budget.Token);
        var completed = await tasks.ReadAsync(owner, submissionState.Request.TaskId, ct);
        var canonical = await tasks.TryReadInitialForVersionAsync(owner,
            completed.Request.VersionId, ct);
        return new(job, NoteAsrTaskStore.Describe(completed, canonical?.Request.TaskId),
            parentTaskId, scope);
    }

    internal async Task<NoteAsrState> SynchronizeNoContentDispositionsAsync(Guid owner, NoteAsrState child,
        CancellationToken ct)
    {
        if (child.Request.ParentTaskId is not { } parentId || child.SegmentRetry is not null) return child;
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var parent = await tasks.ReadAsync(owner, parentId, lockedCt);
            var current = await tasks.ReadAsync(owner, child.Request.TaskId, lockedCt);
            if (current.Request.ParentTaskId != parentId ||
                parent.Request.VersionId != current.Request.VersionId ||
                parent.InputSha256 != current.InputSha256 ||
                parent.ManifestSha256 != current.ManifestSha256 ||
                parent.Steps.Count != current.Steps.Count)
                throw new DomainException(40901, "Batch 子任务与父任务材料或固定分片不一致");

            if (parent.Steps.Where((step, index) => !current.Steps[index].SameAudio(step)).Any())
                throw new DomainException(40901, "Batch 子任务与父任务固定音频不一致");

            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            foreach (var source in parent.Steps)
            {
                var step = current.Steps[source.Index];
                if (source.NoContentMarked)
                {
                    var inheritedOperation = HasInheritedNoContentDisposition(current, step, parent, source);
                    if (step.NoContentMarked && !inheritedOperation)
                        continue;
                    if (!step.NoContentMarked)
                    {
                        if (NoteAsrTaskStore.CloudPipeline(current) &&
                            step.Current.Status is ("Queued" or "Running" or "Unknown") &&
                            !step.NoContentPendingRequestIds.Contains(step.Current.RequestId))
                            step.NoContentPendingRequestIds.Add(step.Current.RequestId);
                        step.Attempts.Add(new NoteAsrAttempt { Status = "NoContent" });
                    }
                    step.NoContentMarked = true;
                    step.NoContentPreviousTranscript = source.NoContentPreviousTranscript;
                    step.NoContentPreviousEvidenceId = source.NoContentPreviousEvidenceId;
                    step.NoContentPreviousLogId = source.NoContentPreviousLogId;
                    step.NoContentPreviousStatus = source.NoContentPreviousStatus;
                    step.NoContentPreviousError = source.NoContentPreviousError;
                    step.NoContentPreviousTranscriptManuallyModified =
                        source.NoContentPreviousTranscriptManuallyModified;
                    step.NoContentPreviousTranscriptManuallyCleared =
                        source.NoContentPreviousTranscriptManuallyCleared;
                    step.NoContentPreviousTranscriptState = source.NoContentPreviousTranscriptState is { } previousState
                        ? NoteAsrTranscriptProjection.CloneSnapshot(previousState) : null;
                    step.NoContentPreviousTranscriptSentences = NoteAsrTranscriptProjection.Clone(
                        source.NoContentPreviousTranscriptSentences);
                    step.NoContentPreviousSentenceTimelineIssue = source.NoContentPreviousSentenceTimelineIssue;
                    step.NoContentPreviousSpeakerManuallyModified = source.NoContentPreviousSpeakerManuallyModified;
                    step.NoContentOperationId = source.NoContentOperationId;
                    step.NoContentOriginTaskId = source.NoContentOriginTaskId ?? parent.Request.TaskId;
                    step.NoContentOriginOperationId = source.NoContentOriginOperationId ?? source.NoContentOperationId;
                    step.LastDispositionOperationId = source.LastDispositionOperationId;
                    if (step.NoContentPreviousTranscriptState is { } restoredState)
                        NoteAsrTranscriptProjection.Restore(step, restoredState);
                    else
                    {
                        step.DisplayedTranscript = source.NoContentPreviousTranscript;
                        step.DisplayedEvidenceId = source.NoContentPreviousEvidenceId;
                        step.DisplayedLogId = source.NoContentPreviousLogId;
                        step.DisplayedReceiptKind = source.DisplayedReceiptKind;
                        step.DisplayedProviderHandle = source.DisplayedProviderHandle;
                        step.DisplayedCoverageJson = source.DisplayedCoverageJson;
                        step.TranscriptSentences = NoteAsrTranscriptProjection.Clone(
                            source.NoContentPreviousTranscriptSentences);
                        step.MachineTranscriptSentences = NoteAsrTranscriptProjection.Clone(
                            source.NoContentPreviousTranscriptSentences);
                        step.SentenceTimelineIssue = source.NoContentPreviousSentenceTimelineIssue;
                        step.SpeakerManuallyModified = source.NoContentPreviousSpeakerManuallyModified;
                    }
                    step.AwaitingExplicitRetranscription = false;
                    step.ExecutionEpoch = source.ExecutionEpoch;
                    step.Current.Status = "NoContent";
                    step.Current.ErrorMessage = null;
                }
                else if (step.NoContentMarked && HasInheritedNoContentDisposition(current, step, parent, source))
                {
                    var hasTranscript = source.NoContentPreviousTranscript is not null;
                    var previous = step.Attempts.LastOrDefault(x => x.Status != "NoContent");
                    step.NoContentOriginTaskId ??= source.NoContentOriginTaskId ?? parent.Request.TaskId;
                    step.NoContentOriginOperationId ??= source.NoContentOriginOperationId ??
                        step.NoContentOperationId;
                    step.NoContentMarked = false;
                    step.NoContentOperationId = null;
                    step.LastDispositionOperationId = source.LastDispositionOperationId;
                    step.NoContentPreviousTranscriptState = source.NoContentPreviousTranscriptState is { } inheritedState
                        ? NoteAsrTranscriptProjection.CloneSnapshot(inheritedState) : null;
                    if (step.NoContentPreviousTranscriptState is { } restoredState)
                        NoteAsrTranscriptProjection.Restore(step, restoredState);
                    else
                    {
                        step.DisplayedTranscript = source.NoContentPreviousTranscript;
                        step.DisplayedEvidenceId = source.NoContentPreviousEvidenceId;
                        step.DisplayedLogId = source.NoContentPreviousLogId;
                        step.DisplayedReceiptKind = source.DisplayedReceiptKind;
                        step.DisplayedProviderHandle = source.DisplayedProviderHandle;
                        step.DisplayedCoverageJson = source.DisplayedCoverageJson;
                        step.TranscriptManuallyModified = source.NoContentPreviousTranscriptManuallyModified;
                        step.TranscriptManuallyCleared = source.NoContentPreviousTranscriptManuallyCleared;
                        step.TranscriptSentences = NoteAsrTranscriptProjection.Clone(
                            source.NoContentPreviousTranscriptSentences);
                        step.MachineTranscriptSentences = NoteAsrTranscriptProjection.Clone(
                            source.NoContentPreviousTranscriptSentences);
                        step.SentenceTimelineIssue = source.NoContentPreviousSentenceTimelineIssue;
                        step.SpeakerManuallyModified = source.NoContentPreviousSpeakerManuallyModified;
                    }
                    step.AwaitingExplicitRetranscription = !hasTranscript;
                    step.ExecutionEpoch = source.ExecutionEpoch;
                    step.Attempts.Add(new NoteAsrAttempt
                    {
                        RequestId = previous?.RequestId ?? Guid.NewGuid(),
                        LogId = source.NoContentPreviousLogId,
                        EvidenceId = source.NoContentPreviousEvidenceId,
                        Status = hasTranscript ? "Succeeded" : "Incomplete",
                        ErrorMessage = hasTranscript ? null : "已撤销无内容标记，请手动重新转写本片"
                    });
                }
            }

            current.CompletionAcknowledged = current.Steps.All(step =>
                step.Current.Status is "Succeeded" or "NoContent");
            return await tasks.SaveCheckpointLockedAsync(current, lockedCt);
        }, ct);
    }

    private static bool HasInheritedNoContentDisposition(NoteAsrState targetState, NoteAsrStep target,
        NoteAsrState parent, NoteAsrStep source)
    {
        var originTaskId = source.NoContentOriginTaskId ?? parent.Request.TaskId;
        var originOperationId = source.NoContentOriginOperationId ?? source.NoContentOperationId;
        if (target.NoContentOriginTaskId == originTaskId &&
            target.NoContentOriginOperationId == originOperationId)
            return true;
        if (target.NoContentOriginTaskId is not null || target.NoContentOperationId is not { } inheritedId ||
            targetState.SegmentOperations.ContainsKey(inheritedId) ||
            !parent.SegmentOperations.TryGetValue(inheritedId, out var inheritedFingerprint) ||
            inheritedFingerprint != SegmentOperationFingerprint("no-content", source.Index))
            return false;
        return source.NoContentMarked || source.LastDispositionOperationId is { } restoreId &&
            parent.SegmentOperations.TryGetValue(restoreId, out var restoreFingerprint) &&
            restoreFingerprint == SegmentOperationFingerprint("restore-no-content", source.Index);
    }

    private static string SegmentOperationFingerprint(string action, int segmentIndex) =>
        action + ":" + segmentIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":";

    private async Task ImportInheritedEvidenceAsync(Guid owner, NoteAsrAttemptEntity child, int totalSegments,
        int[] retryIndexes,
        CancellationToken ct)
    {
        if (retryIndexes.Length == totalSegments) return;
        var childState = await tasks.ReadAsync(owner, child.TaskId, ct);
        var parentId = childState.Request.ParentTaskId
            ?? throw new DomainException(40901, "Batch 子任务缺少可信父链，不能继承成功证据");
        var parent = await tasks.ReadAsync(owner, parentId, ct);
        var parentAttempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(
            x => x.OwnerId == owner && x.TaskId == parentId && x.Id == parent.AttemptId, ct)
            ?? throw new DomainException(40901, "原 Batch attempt 不存在");
        if (parent.Request.VersionId != child.VersionId || parent.InputSha256 != child.InputSha256)
            throw new DomainException(40901, "原任务与子任务材料不一致，不能继承证据");
        if (parent.Steps.Count != totalSegments || retryIndexes.Any(x => x < 0 || x >= totalSegments))
            throw new DomainException(40901, "原任务与子任务固定分片计划不一致");
        var existing = (await NoteAsrAcceptedEvidence.LoadAsync(db, owner, child, childState, ct))
            .Keys.ToHashSet();
        var retry = retryIndexes.ToHashSet();
        var rows = await NoteAsrAcceptedEvidence.LoadAsync(db, owner, parentAttempt, parent, ct);
        foreach (var (index, row) in rows.OrderBy(x => x.Key))
        {
            var source = parent.Steps[index];
            if (retry.Contains(index) || existing.Contains(index) || source.NoContentMarked ||
                source.AwaitingExplicitRetranscription) continue;
            if (!childState.Steps[index].SameAudio(source))
                throw new DomainException(40901, "原成功证据与子任务分片身份不一致");
            // The evidence writer binds the source spans from this identical child plan.
            if (source.ProviderAudioSha256 is not null)
                await tasks.UpdateAsync(owner, child.TaskId, current =>
                {
                    var step = current.Steps[index];
                    step.ProviderAudioFormat = step.Current.ProviderAudioFormat = source.ProviderAudioFormat;
                    step.ProviderAudioSha256 = step.Current.ProviderAudioSha256 = source.ProviderAudioSha256;
                    step.DecoderVersion = step.Current.DecoderVersion = source.DecoderVersion;
                }, ct);
            var provenance = JsonSerializer.Serialize(new
            {
                schemaVersion = 1, inherited = true, parentTaskId = parentId,
                parentAttemptId = parentAttempt.Id, parentEvidenceId = row.Id,
                parentFencingToken = row.FencingToken
            });
            await evidence.WriteForPersistedOwnerAsync(owner, child.Id, index, "inherited",
                $"inherit:{row.Id:D}", row.ResultText, provenance, true, ct,
                childState.Steps[index].ExecutionEpoch, bindExecutionEpoch: true);
        }
    }

    private static void EnsureRetryJobHasInheritedPlan(List<NoteAsrBatchJobEntity> jobs, Guid owner,
        NoteAsrAttemptEntity attempt, NoteAsrState state)
    {
        if (jobs.Count == 0) return;
        var job = jobs.SingleOrDefault() ?? throw new DomainException(40901, "Batch attempt 已绑定多个任务");
        var ids = JsonSerializer.Deserialize<string[]>(job.ExpectedCustomIdsJson) ?? [];
        if (ids.Length == state.Steps.Count) return;
        if (state.Request.ParentTaskId is null ||
            jobs.Any(x => x.OwnerId != owner || x.AttemptId != attempt.Id))
            throw new DomainException(40901, "Batch 子集任务缺少可信父链");
    }

    private static int[] BatchSubmissionIndexes(NoteAsrState state) => state.Steps
        .Where(step => !step.NoContentMarked && !step.AwaitingExplicitRetranscription &&
            !step.ReusedFromBaseVersion)
        .Select(step => step.Index).ToArray();

    private static string[] ExpectedCustomIds(int count) =>
        Enumerable.Range(0, count).Select(NoteAsrBatchJsonlReader.CustomId).ToArray();

    private static bool BatchExecutionEpochMatches(NoteAsrState state, int segmentIndex,
        IReadOnlyDictionary<int, Guid?>? executionEpochs)
    {
        if (segmentIndex < 0 || segmentIndex >= state.Steps.Count) return false;
        var step = state.Steps[segmentIndex];
        return executionEpochs is null
            ? step.Attempts.Count == 1
            : executionEpochs.TryGetValue(segmentIndex, out var expectedEpoch) &&
              expectedEpoch == step.ExecutionEpoch;
    }

    private async Task<NoteAsrState> RequireCanonicalTaskAsync(Guid owner, Guid taskId,
        Guid? attemptId, Guid? expectedRevision, CancellationToken ct)
    {
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var state = await tasks.ReadAsync(owner, taskId, lockedCt);
            if (attemptId is { } bound && state.AttemptId != bound)
                throw new DomainException(40901,
                    "任务绑定的执行快照与提交记录不一致，不能继续 Batch 操作");
            if (expectedRevision is { } revision && state.Revision != revision)
                throw new DomainException(40901, "原任务已变化，请刷新后重新确认");
            if (state.Request.ParentTaskId is null &&
                !await tasks.IsCanonicalInitialUnlockedAsync(owner, taskId,
                    state.Request.VersionId, lockedCt))
                throw new DomainException(40901,
                    "该材料版本已有当前转写链；历史重复任务不会外发或重复计费");
            return state;
        }, ct);
    }

    private async Task<NoteAsrState> RequireBatchAttemptAsync(Guid owner, Guid taskId,
        Guid attemptId, CancellationToken ct)
    {
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var state = await tasks.ReadAsync(owner, taskId, lockedCt);
            if (state.AttemptId != attemptId)
                throw new DomainException(40901,
                    "任务绑定的执行快照与数据库记录不一致，不能提交 Batch");
            if (state.Request.ParentTaskId is null &&
                !await tasks.IsCanonicalInitialUnlockedAsync(owner, taskId,
                    state.Request.VersionId, lockedCt))
                throw new DomainException(40901,
                    "该材料版本已有当前转写链；历史重复任务不会外发或重复计费");
            return state;
        }, ct);
    }

    private async Task RequireCurrentRouteConsentAsync(Guid owner, Guid configRevision,
        string? consentVersion, CancellationToken ct) =>
        await NoteAsrRouteConsentGuard.RequireCurrentAsync(db, owner, configRevision,
            consentVersion, ct);

    /// <summary>
    /// Audio Batch is NOT-VERIFIED upstream. The single capability gate runs before any submission
    /// mutation so a disabled flag cannot leave an orphan child task/attempt or a paid provider call.
    /// </summary>
    private void RequireAudioCapability()
    {
        if (!options.Value.AllowUnverifiedAudioBatch)
            throw new DomainException(40901, "MiMo Batch 音频能力尚未验证；管理员显式开启后仍属 NOT-VERIFIED");
    }

    private static string ReasonText(NoteAsrReprocessReason reason)
    {
        var kind = reason.Kind?.Trim().ToLowerInvariant();
        if (!NoteAsrReprocessReasonKind.Known(kind) || reason.Text?.Length > 200)
            throw new DomainException(40001, "Batch 重处理原因只能是 manual 或 quality，说明最多200字");
        var text = $"batch-retry: {kind} {reason.Text}".Trim();
        return text.Length <= 240 ? text : text[..240];
    }

    private static bool SameStep(NoteAsrStep left, NoteAsrStep right) =>
        left.Index == right.Index && left.RecordingId == right.RecordingId &&
        left.RecordingSegment == right.RecordingSegment && left.ChunkIndex == right.ChunkIndex &&
        left.FileIndex == right.FileIndex && left.Path == right.Path && left.Sha256 == right.Sha256 &&
        left.SourceOffset == right.SourceOffset && left.RecordingOffset == right.RecordingOffset &&
        left.TimelineOffset == right.TimelineOffset && left.Samples == right.Samples &&
        NoteAsrPlan.SameSources(left, right);

    private async Task PersistProviderAudioAsync(Guid owner, Guid attemptId, NoteAsrState observed,
        IReadOnlyDictionary<int, NoteAsrProviderAudioDigest> providerAudio, CancellationToken ct)
    {
        await tasks.UpdateAsync(owner, observed.Request.TaskId, current =>
        {
            if (current.AttemptId != attemptId || current.Revision != observed.Revision ||
                current.Steps.Count != observed.Steps.Count)
                throw new DomainException(40901, "Batch 固定任务在音频校验期间已变化");
            foreach (var (index, digest) in providerAudio)
            {
                if (index < 0 || index >= current.Steps.Count ||
                    !NoteAsrPlan.SameSources(current.Steps[index], observed.Steps[index]))
                    throw new DomainException(40901, "Batch provider 音频来源与固定逻辑分片不一致");
                var step = current.Steps[index];
                if (step.ProviderAudioSha256 is { } priorSha && priorSha != digest.Sha256)
                    throw new DomainException(40901, "固定 Ogg 原件重建的 Batch WAV 摘要发生变化，本片未发送");
                if (step.DecoderVersion is { } priorDecoder && priorDecoder != digest.DecoderVersion)
                    throw new DomainException(40901, "固定 Ogg 原件重建的 Batch WAV 解码器版本发生变化，本片未发送");
                if (step.ProviderAudioFormat is { } priorFormat && priorFormat != digest.Format)
                    throw new DomainException(40901, "固定 Ogg 原件重建的 Batch Provider 音频格式发生变化，本片未发送");
                step.ProviderAudioFormat = digest.Format;
                step.ProviderAudioSha256 = digest.Sha256;
                step.DecoderVersion = digest.DecoderVersion;
                step.Current.ProviderAudioFormat = digest.Format;
                step.Current.ProviderAudioSha256 = digest.Sha256;
                step.Current.DecoderVersion = digest.DecoderVersion;
            }
        }, ct);
    }

    private async Task<bool> IsCurrentSubmissionScopeAsync(Guid owner, NoteAsrState observed,
        NoteAsrBatchJsonl input, CancellationToken ct)
    {
        var current = await tasks.ReadAsync(owner, observed.Request.TaskId, ct);
        if (current.AttemptId != observed.AttemptId || current.StopRequested ||
            input.ProviderAudio.Keys.Any(index => index < 0 || index >= current.Steps.Count ||
                index >= observed.Steps.Count) ||
            !input.ProviderAudio.Keys.All(index => !current.Steps[index].NoContentMarked &&
                !current.Steps[index].AwaitingExplicitRetranscription &&
                current.Steps[index].ExecutionEpoch == observed.Steps[index].ExecutionEpoch)) return false;
        if (current.SegmentRetry is not null && !await tasks.IsCurrentSegmentRetryAsync(current, ct))
            return false;

        foreach (var inputIndex in input.ProviderAudio.Keys)
        {
            var cursor = current;
            var cursorIndex = inputIndex;
            var visited = new HashSet<Guid> { cursor.Request.TaskId };
            while (cursor.Request.ParentTaskId is { } parentId)
            {
                if (!visited.Add(parentId)) return false;
                var parent = await tasks.ReadAsync(owner, parentId, ct);
                var parentIndex = cursor.SegmentRetry is { } retry
                    ? retry.SourceIndex
                    : FindMatchingStepIndex(parent, cursor, cursorIndex);
                if (parent.Request.VersionId != cursor.Request.VersionId ||
                    parent.InputSha256 != cursor.InputSha256 || parent.ManifestSha256 != cursor.ManifestSha256 ||
                    parentIndex < 0 || parentIndex >= parent.Steps.Count ||
                    cursorIndex < 0 || cursorIndex >= cursor.Steps.Count ||
                    !parent.Steps[parentIndex].SameAudio(cursor.Steps[cursorIndex]) ||
                    parent.Steps[parentIndex].NoContentMarked) return false;
                cursor = parent;
                cursorIndex = parentIndex;
            }
        }
        return true;
    }

    private static int FindMatchingStepIndex(NoteAsrState parent, NoteAsrState child, int childIndex)
    {
        if (childIndex < 0 || childIndex >= child.Steps.Count) return -1;
        if (childIndex < parent.Steps.Count &&
            parent.Steps[childIndex].SameAudio(child.Steps[childIndex]))
            return childIndex;
        var matches = parent.Steps.Select((step, index) => (step, index))
            .Where(item => item.step.SameAudio(child.Steps[childIndex])).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].index : -1;
    }

    private enum BatchSubmissionGate
    {
        Ready,
        JobChanged,
        UploadReferenceUnpersisted,
        TaskScopeChanged,
        RouteConsentChanged,
        AttemptStopped
    }

    private async Task<bool> PersistUploadedInputReferenceAsync(NoteAsrBatchJobEntity job,
        MimoFileRef uploaded, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await db.Entry(job).ReloadAsync(ct);
            if (job.InputFileId is { } currentFileId)
                return currentFileId == uploaded.FileId && job.Status == "Creating" && job.BatchId is null;
            if (job.Status != "Creating" || job.BatchId is not null)
                return false;

            var expectedRevision = job.Revision;
            if (BeforeInputReferencePersistForTests is { } beforePersist)
                await beforePersist(job.Id, attempt, ct);
            var nextRevision = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var updated = await db.NoteAsrBatchJobs
                .Where(x => x.Id == job.Id && x.OwnerId == job.OwnerId && x.Revision == expectedRevision &&
                            x.Status == "Creating" && x.BatchId == null && x.InputFileId == null)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.InputFileId, uploaded.FileId)
                    .SetProperty(x => x.InputExpireAt, uploaded.ExpireAt)
                    .SetProperty(x => x.UpdatedAt, now)
                    .SetProperty(x => x.Revision, nextRevision), ct);

            await db.Entry(job).ReloadAsync(ct);
            if (job.InputFileId == uploaded.FileId && job.Status == "Creating" && job.BatchId is null)
                return true;
            if (updated == 0 && (job.Status != "Creating" || job.BatchId is not null ||
                                job.InputFileId is { } differentFileId && differentFileId != uploaded.FileId))
                return false;
        }

        return false;
    }

    private async Task<BatchSubmissionGate> CheckBatchSubmissionGateAsync(Guid owner,
        NoteAsrAttemptEntity attempt, NoteAsrState observed, NoteAsrBatchJsonl input,
        NoteAsrBatchJobEntity job, CancellationToken ct)
    {
        await db.Entry(job).ReloadAsync(ct);
        if (job.Status != "Creating" || job.BatchId is not null)
            return BatchSubmissionGate.JobChanged;
        if (!await NoteAsrRouteConsentGuard.IsCurrentAsync(db, owner, attempt.ConfigRevision,
                attempt.ConsentVersion, ct))
            return BatchSubmissionGate.RouteConsentChanged;
        var attemptCanDispatch = await db.NoteAsrAttempts.AsNoTracking().AnyAsync(x =>
            x.Id == attempt.Id && x.OwnerId == owner && x.TaskId == observed.Request.TaskId &&
            x.FencingToken == attempt.FencingToken && x.ExecutionMode == NoteAsrExecutionMode.Batch &&
            x.State == "Running" && !x.StopRequested, ct);
        if (!attemptCanDispatch) return BatchSubmissionGate.AttemptStopped;
        return await IsCurrentSubmissionScopeAsync(owner, observed, input, ct)
            ? BatchSubmissionGate.Ready
            : BatchSubmissionGate.TaskScopeChanged;
    }

    private Task<bool> BeginBatchProviderDispatchAsync(Guid owner, NoteAsrAttemptEntity attempt,
        NoteAsrState observed, NoteAsrBatchJsonl input, CancellationToken ct) =>
        tasks.WithLockAsync(owner, async lockedCt =>
        {
            if (!await IsCurrentSubmissionScopeAsync(owner, observed, input, lockedCt))
                return false;

            var startedAt = DateTimeOffset.UtcNow;
            var claimed = await db.NoteAsrAttempts
                .Where(x => x.Id == attempt.Id && x.OwnerId == owner && x.TaskId == observed.Request.TaskId &&
                            x.FencingToken == attempt.FencingToken &&
                            x.ExecutionMode == NoteAsrExecutionMode.Batch &&
                            x.State == "Creating" && !x.StopRequested)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.State, "Running")
                    .SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.LastErrorMessage, (string?)null)
                    .SetProperty(x => x.UpdatedAt, startedAt), lockedCt);
            if (claimed == 0) return false;
            await tasks.UpdateLockedAsync(owner, observed.Request.TaskId, current =>
            {
                if (current.AttemptId != attempt.Id) return;
                foreach (var step in current.Steps)
                {
                    if (step.NoContentMarked || step.AwaitingExplicitRetranscription ||
                        step.Current.Status != "Queued")
                        continue;
                    step.Current.Status = "Running";
                    step.Current.ErrorMessage = null;
                }
            }, lockedCt);
            return true;
        }, ct);

    private async Task<NoteAsrBatchJobDto> SubmitFrozenAsync(Guid owner, NoteAsrAttemptEntity attempt,
        NoteAsrState state, NoteMaterialVersionDto material, AiModelProfileEntity profile, Uri baseUri,
        string apiKey, MimoBatchIntent intent, NoteAsrBatchJsonl input, string filename,
        StartNoteAsrBatchRequest request,
        Action<NoteAsrBatchJobEntity> bind, CancellationToken ct)
    {
        var submissionLease = tasks.TryRunLease(owner, attempt.TaskId);
        if (submissionLease is null)
        {
            // The winner acquires the file lease before it commits the durable placeholder.
            // Wait through the DB-only freeze window, returning the durable job if it appears.
            // If the winner exits before committing a job, take its released lease and continue.
            for (var attemptNumber = 0; attemptNumber < PersistenceBudget.TotalMilliseconds / 50; attemptNumber++)
            {
                var existing = await db.NoteAsrBatchJobs.AsNoTracking()
                    .Where(x => x.OwnerId == owner && x.TaskId == attempt.TaskId && x.AttemptId == attempt.Id)
                    .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
                if (existing is not null) return Describe(existing);
                submissionLease = tasks.TryRunLease(owner, attempt.TaskId);
                if (submissionLease is not null) break;
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            }
            if (submissionLease is null)
                throw new DomainException(40901, "Batch 任务正在被另一执行者处理，请刷新原任务后重试");
        }
        using var heldSubmissionLease = submissionLease;
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Batch submit must own its durable placeholder transaction");

        NoteAsrBatchJobEntity NewJob()
        {
            var job = new NoteAsrBatchJobEntity
            {
                OwnerId = owner,
                Model = profile.Model, BaseUrl = baseUri.AbsoluteUri, ProfileRevision = profile.Revision,
                CredentialSecret = secrets.Protect(apiKey), ConsentRef = request.ConsentRef,
                CompletionWindow = request.CompletionWindow,
                ExpectedCustomIdsJson = JsonSerializer.Serialize(input.CustomIds),
                TotalItems = input.CustomIds.Length
            };
            bind(job);
            job.IntentJson = JsonSerializer.Serialize(intent with
            {
                ProviderHandle = job.Id.ToString("D"),
                ExecutionEpochs = state.Steps.ToDictionary(step => step.Index, step => step.ExecutionEpoch)
            });
            return job;
        }

        // The retrying execution strategy wraps only the DB-only freeze unit. It may replay this
        // delegate after a transient/unknown commit, so every attempt rebuilds the tracked entity
        // and relies on the owner/task unique key for exactly-once submission.
        if (BeforeFreezeForTests is { } beforeFreeze) await beforeFreeze(ct);
        var frozen = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, state.NoteId, ct);
            db.ChangeTracker.Clear();
            var candidate = NewJob();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Last-moment check inside the durable freeze unit: JSONL generation and a concurrent
            // route edit must not slip between the earlier consent check and this reservation.
            if (!await NoteAsrRouteConsentGuard.IsCurrentAsync(db, owner, attempt.ConfigRevision,
                    attempt.ConsentVersion, ct))
                throw new DomainException(40901, NoteAsrRouteConsentGuard.RouteDriftMessage);
            var claimedAt = DateTimeOffset.UtcNow;
            var won = await db.NoteAsrAttempts
                .Where(x => x.Id == attempt.Id && x.OwnerId == owner && x.TaskId == request.TaskId &&
                            x.VersionId == attempt.VersionId && x.InputSha256 == attempt.InputSha256 &&
                            x.Route == NoteAsrRoute.CloudMultimodal &&
                            x.ExecutionMode == NoteAsrExecutionMode.Batch &&
                            x.ModelId == request.ModelId && x.ModelRevision == attempt.ModelRevision &&
                            x.ConsentVersion == request.ConsentRef && x.FencingToken == attempt.FencingToken &&
                            x.State == "Queued" && !x.StopRequested)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.State, "Creating")
                    .SetProperty(x => x.UpdatedAt, claimedAt), ct);
            if (won == 0)
            {
                await tx.RollbackAsync(ct);
                var winner = await db.NoteAsrBatchJobs.AsNoTracking()
                    .Where(x => x.OwnerId == owner && x.TaskId == attempt.TaskId && x.AttemptId == attempt.Id)
                    .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
                if (winner is not null)
                    return new FrozenSubmission(winner, false);
                throw new DomainException(40901, "Batch attempt 已被并发操作占用，请刷新原记录");
            }

            db.NoteAsrBatchJobs.Add(candidate);
            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return new FrozenSubmission(candidate, true);
            }
            catch (DbUpdateException)
            {
                await tx.RollbackAsync(CancellationToken.None);
                db.Entry(candidate).State = EntityState.Detached;
                var winner = await db.NoteAsrBatchJobs.AsNoTracking()
                    .Where(x => x.OwnerId == owner && x.TaskId == attempt.TaskId && x.AttemptId == attempt.Id)
                    .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(CancellationToken.None);
                if (winner is not null)
                    return new FrozenSubmission(winner, false);
                throw;
            }
        });

        var job = frozen.Job;
        if (!frozen.Created) return Describe(job);

        try
        {
            if (BeforeProviderAudioForTests is { } beforeProviderAudio)
                await beforeProviderAudio(ct);
            await PersistProviderAudioAsync(owner, attempt.Id, state, input.ProviderAudio, ct);
        }
        catch (Exception error) when (error is DomainException or IOException or InvalidDataException)
        {
            await PersistFailedAsync(job, "batch_audio_audit_persist_failed",
                "Batch Provider WAV 来源审计未能持久化；未上传输入文件，也未调用供应商");
            return Describe(job);
        }
        catch (OperationCanceledException)
        {
            await FailBatchDispatchAsync(job, "batch_pre_upload_cancelled",
                "Batch 在 Provider 上传前被取消；未上传输入文件，也未创建供应商 Batch");
            return Describe(job);
        }

        try
        {
            if (BeforeUploadForTests is { } beforeUpload) await beforeUpload(ct);
            if (!await IsCurrentSubmissionScopeAsync(owner, state, input, ct))
            {
                await PersistFailedAsync(job, "batch_segment_superseded", "片段处置已变化，Batch 未上传");
                return Describe(job);
            }
            if (!await RecheckBatchRouteConsentAsync(owner, attempt, job, ct)) return Describe(job);
            if (!await AcquireBatchLeaseAsync(job, profile.ProviderConnectionId, ct)) return Describe(job);
            if (!await BeginBatchProviderDispatchAsync(owner, attempt, state, input, ct))
            {
                await PersistFailedAsync(job, "batch_segment_superseded",
                    "片段处置或重试范围已变化，Batch 未上传");
                return Describe(job);
            }
            if (AfterDispatchClaimForTests is { } afterDispatchClaim)
                await afterDispatchClaim(ct);
        }
        catch (OperationCanceledException)
        {
            await FailBatchDispatchAsync(job, "batch_pre_upload_cancelled",
                "Batch 在 Provider 上传前被取消；未上传输入文件，也未创建供应商 Batch");
            return Describe(job);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await FailBatchDispatchAsync(job, "batch_pre_upload_failed",
                "Batch 在 Provider 上传前的本地准备失败；未上传输入文件，也未创建供应商 Batch");
            return Describe(job);
        }

        BatchSubmissionGate uploadGate;
        MimoFileRef? uploadedReference = null;
        try
        {
            using var uploadHttp = clients.Create(baseUri, apiKey);
            uploadGate = await tasks.WithLockAsync<BatchSubmissionGate>(owner, async lockedCt =>
            {
                return await CheckBatchSubmissionGateAsync(owner, attempt, state, input, job, lockedCt);
            }, ct);
            if (uploadGate == BatchSubmissionGate.Ready && AfterUploadGateForTests is { } afterUploadGate)
                await afterUploadGate(ct);
            if (uploadGate == BatchSubmissionGate.Ready)
            {
                Task<MimoFileRef>? uploadTask = null;
                uploadGate = await tasks.WithLockAsync<BatchSubmissionGate>(owner, async lockedCt =>
                {
                    var gate = await CheckBatchSubmissionGateAsync(owner, attempt, state, input, job, lockedCt);
                    if (gate != BatchSubmissionGate.Ready) return gate;
                    uploadTask = uploadHttp.Client.UploadJsonlAsync(input.Content, input.Length, filename, lockedCt);
                    return BatchSubmissionGate.Ready;
                }, ct);
                if (uploadGate == BatchSubmissionGate.Ready)
                {
                    uploadedReference = await uploadTask!;
                    if (!await PersistUploadedInputReferenceAsync(job, uploadedReference, ct))
                        uploadGate = BatchSubmissionGate.UploadReferenceUnpersisted;
                }
            }
        }
        catch (OperationCanceledException)
        {
            var code = uploadedReference is null ? "batch_upload_unknown" : "batch_upload_reference_unpersisted";
            await PersistUnknownAsync(job, code,
                uploadedReference is null
                    ? "输入文件上传期间请求取消，结果未确认；不得自动重复提交"
                    : "输入文件已上传但引用写回期间请求取消；未调用 Batch create",
                uploadedReference?.FileId, uploadedReference?.ExpireAt);
            return Describe(job);
        }
        catch (Exception error) when (uploadedReference is null && IsDefiniteRejection(error))
        {
            await PersistFailedAsync(job, "batch_upload_rejected",
                "供应商明确拒绝输入文件；本次未创建 Batch，请核对配置或文件后新建 attempt");
            return Describe(job);
        }
        catch (Exception error) when (IsUncertainTransport(error))
        {
            var code = uploadedReference is null ? "batch_upload_unknown" : "batch_upload_reference_unpersisted";
            await PersistUnknownAsync(job, code,
                uploadedReference is null
                    ? "输入文件上传结果未确认；不得自动重复提交"
                    : "输入文件已上传但引用写回结果未确认；未调用 Batch create",
                uploadedReference?.FileId, uploadedReference?.ExpireAt);
            return Describe(job);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var code = uploadedReference is null ? "batch_upload_unknown" : "batch_upload_reference_unpersisted";
            await PersistUnknownAsync(job, code,
                uploadedReference is null
                    ? "输入文件上传准备期间发生未分类异常；未调用 Batch create"
                    : "输入文件已上传但引用写回失败；未调用 Batch create",
                uploadedReference?.FileId, uploadedReference?.ExpireAt);
            return Describe(job);
        }

        if (uploadGate != BatchSubmissionGate.Ready)
        {
            await HandleBatchSubmissionGateFailureAsync(owner, attempt, job, uploadGate, ct, uploadedReference);
            return Describe(job);
        }

        AiRequestLogEntity[] usageRows = [];
        var providerCreateInvoked = false;
        try
        {
            if (BeforeCreateForTests is { } beforeCreate) await beforeCreate(ct);
            using var createHttp = clients.Create(baseUri, apiKey);
            var createGate = await tasks.WithLockAsync<BatchSubmissionGate>(owner,
                lockedCt => CheckBatchSubmissionGateAsync(owner, attempt, state, input, job, lockedCt), ct);
            if (createGate == BatchSubmissionGate.Ready && AfterCreateGateForTests is { } afterCreateGate)
                await afterCreateGate(ct);
            if (createGate == BatchSubmissionGate.Ready)
            {
                createGate = await tasks.WithLockAsync<BatchSubmissionGate>(owner,
                    lockedCt => CheckBatchSubmissionGateAsync(owner, attempt, state, input, job, lockedCt), ct);
            }

            if (createGate != BatchSubmissionGate.Ready)
            {
                await HandleBatchSubmissionGateFailureAsync(owner, attempt, job, createGate, ct);
                return Describe(job);
            }

            usageRows = await AiBatchUsage.SubmitAsync(db, job, profile, input.CustomIds,
                input.RequestPayloads, apiKey, ct);
            Task<MimoBatchCreateOutcome>? createTask = null;
            createGate = await tasks.WithLockAsync<BatchSubmissionGate>(owner, async lockedCt =>
            {
                var gate = await CheckBatchSubmissionGateAsync(owner, attempt, state, input, job, lockedCt);
                if (gate != BatchSubmissionGate.Ready) return gate;
                createTask = createHttp.Client.CreateBatchAsync(job.InputFileId!,
                    MimoBatchDefaults.ChatCompletionsEndpoint, $"pim-{job.Id:N}", request.CompletionWindow,
                    containsAudio: true, ct: lockedCt, beforeDispatch: async () =>
                    {
                        await AiBatchUsage.MarkCreateStartedAsync(db, usageRows, DateTimeOffset.UtcNow, lockedCt);
                        providerCreateInvoked = true;
                    });
                return BatchSubmissionGate.Ready;
            }, ct);
            if (createGate != BatchSubmissionGate.Ready)
            {
                AiBatchUsage.FinishUnconfirmed(usageRows, rejected: true);
                await AiBatchUsage.PersistUnconfirmedAsync(db, usageRows, rejected: true, CancellationToken.None);
                await HandleBatchSubmissionGateFailureAsync(owner, attempt, job, createGate, ct);
                return Describe(job);
            }

            var created = await createTask!;
            if (created is MimoBatchCreateOutcome.Known accepted)
                await AiBatchUsage.MarkCreateAcceptedAsync(db, usageRows, accepted.ResponseBody, apiKey,
                    CancellationToken.None);
            else if (created is MimoBatchCreateOutcome.Unknown unknown)
                await AiBatchUsage.PersistUnconfirmedAsync(db, usageRows, rejected: false,
                    CancellationToken.None, errorMessage: "Batch 创建结果未确认（" + unknown.Reason + "）；不得自动重发",
                    secret: apiKey);

            try
            {
                await sink.SaveAsync(created, intent with { ProviderHandle = job.Id.ToString("D") },
                    CancellationToken.None);
            }
            catch (Exception saveError) when (saveError is not OutOfMemoryException)
            {
                if (created is MimoBatchCreateOutcome.Known knownOutcome)
                {
                    await PersistKnownAsync(job, knownOutcome.Batch);
                }
                else
                {
                    job.Status = "Unknown";
                    job.StatusRaw = null;
                    job.LastErrorCode = "batch_create_unknown";
                    job.LastErrorMessage = "Batch 创建结果未确认；不得自动重发";
                    job.UpdatedAt = DateTimeOffset.UtcNow;
                    await SaveBoundedAsync();
                    await MarkBatchLeaseUnknownAsync(job);
                }
            }

            if (created is MimoBatchCreateOutcome.Known && AfterCreateHandleForTests is { } afterCreateHandle)
                await afterCreateHandle(ct);

            if (created is MimoBatchCreateOutcome.Known known)
            {
                if (known.Batch.IsTerminal)
                    await ReleaseBatchLeaseAsync(job);
            }
            else
            {
                await MarkBatchLeaseUnknownAsync(job);
                await PersistAttemptOutcomeAsync(job, "Unknown", "batch_create_unknown",
                    "Batch 创建结果未确认；不得自动重发");
            }

            using var readBudget = new CancellationTokenSource(PersistenceBudget);
            return Describe((await ReadJobAsync(owner, job.Id, readBudget.Token)).Job);
        }
        catch (OperationCanceledException)
        {
            if (providerCreateInvoked && await PreservePostCreateStateAsync(job))
                return Describe(job);
            AiBatchUsage.FinishUnconfirmed(usageRows, rejected: !providerCreateInvoked);
            await AiBatchUsage.PersistUnconfirmedAsync(db, usageRows, rejected: !providerCreateInvoked,
                CancellationToken.None);
            if (providerCreateInvoked)
                await PersistUnknownAsync(job, "batch_create_unknown",
                    "Batch 创建期间请求取消，结果未确认；不得自动重发");
            else
                await PersistFailedAsync(job, "batch_create_cancelled",
                    "Batch 创建尚未调用供应商就被取消；请新建 attempt");
            return Describe(job);
        }
        catch (Exception error) when (!providerCreateInvoked && error is not OutOfMemoryException)
        {
            try
            {
                var persistedUsage = await AiBatchUsage.Rows(db, job).ToArrayAsync(CancellationToken.None);
                AiBatchUsage.FinishUnconfirmed(persistedUsage, rejected: true);
                await AiBatchUsage.PersistUnconfirmedAsync(db, persistedUsage, rejected: true,
                    CancellationToken.None);
            }
            catch (Exception usageError) when (usageError is not OutOfMemoryException)
            {
                // The batch attempt still converges even if usage reconciliation needs a later repair.
            }
            await PersistFailedAsync(job, "batch_create_prepare_failed",
                "创建 Batch 前的本地准备未完成；本次没有调用供应商 create");
            return Describe(job);
        }
        catch (Exception error) when (IsDefiniteRejection(error))
        {
            AiBatchUsage.FinishUnconfirmed(usageRows, rejected: true);
            await AiBatchUsage.PersistUnconfirmedAsync(db, usageRows, rejected: true, CancellationToken.None);
            await PersistFailedAsync(job, "batch_create_rejected",
                "供应商明确拒绝创建 Batch；本次未取得 batch id，请核对后新建 attempt");
            return Describe(job);
        }
        catch (Exception error) when (IsUncertainTransport(error))
        {
            if (providerCreateInvoked && await PreservePostCreateStateAsync(job))
                return Describe(job);
            AiBatchUsage.FinishUnconfirmed(usageRows);
            await AiBatchUsage.PersistUnconfirmedAsync(db, usageRows, rejected: false,
                CancellationToken.None, errorMessage: "Batch 创建结果未确认；不得自动重发", secret: apiKey);
            await PersistUnknownAsync(job, "batch_create_unknown",
                "Batch 创建结果未确认；不得自动重发，请平台侧按 attempt 人工核对");
            return Describe(job);
        }
    }

    private async Task HandleBatchSubmissionGateFailureAsync(Guid owner, NoteAsrAttemptEntity attempt,
        NoteAsrBatchJobEntity job, BatchSubmissionGate gate, CancellationToken ct, MimoFileRef? uploaded = null)
    {
        switch (gate)
        {
            case BatchSubmissionGate.UploadReferenceUnpersisted:
                await PersistUnknownAsync(job, "batch_upload_reference_unpersisted",
                    "Provider 输入文件已上传但引用写回遇到并发冲突，未调用 Batch create；请求保持未知状态，请勿重发",
                    uploaded?.FileId, uploaded?.ExpireAt);
                break;
            case BatchSubmissionGate.RouteConsentChanged:
                await RecheckBatchRouteConsentAsync(owner, attempt, job, ct);
                break;
            case BatchSubmissionGate.TaskScopeChanged:
                await PersistFailedAsync(job, "batch_segment_superseded",
                    "片段处置或重试范围已变化，Batch 未继续外发");
                break;
            case BatchSubmissionGate.AttemptStopped:
                await PersistFailedAsync(job, "batch_stop_requested",
                    "Batch attempt 已请求停止，未继续调用供应商");
                break;
            case BatchSubmissionGate.JobChanged:
                await RecheckBatchCreateStateAsync(job, ct);
                break;
        }
    }

    private sealed record FrozenSubmission(NoteAsrBatchJobEntity Job, bool Created);

    /// <summary>
    /// A frozen Batch placeholder must never cross a route-consent edit into a paid upload or
    /// provider Batch. Drift revokes the attempt, stops the task, and leaves the placeholder Failed
    /// without a batch id so it can never be mistaken for a live submission.
    /// </summary>
    private async Task<bool> RecheckBatchRouteConsentAsync(Guid owner, NoteAsrAttemptEntity attempt,
        NoteAsrBatchJobEntity job, CancellationToken ct)
    {
        if (await NoteAsrRouteConsentGuard.IsCurrentAsync(db, owner, attempt.ConfigRevision,
                attempt.ConsentVersion, ct))
            return true;
        await NoteAsrRouteConsentGuard.RevokeAttemptAsync(db, owner, attempt.Id,
            NoteAsrRouteConsentGuard.RouteDriftCode, NoteAsrRouteConsentGuard.RouteDriftMessage, ct);
        await NoteAsrRouteConsentGuard.StopTaskAsync(tasks, owner, attempt.TaskId, attempt.Id,
            NoteAsrRouteConsentGuard.RouteDriftMessage, ct);
        await PersistFailedAsync(job, "batch_route_consent_drift",
            "Batch 提交期间路由配置或同意版本已变化；未继续上传或创建付费任务，请刷新后重新确认");
        return false;
    }

    private async Task<bool> AcquireBatchLeaseAsync(NoteAsrBatchJobEntity job, Guid? connectionId,
        CancellationToken ct)
    {
        if (dispatchScheduler is null || connectionId is not { } providerConnectionId)
            return await FailBatchDispatchAsync(job, "batch_dispatch_unavailable",
                "Batch Provider 调度未配置；未上传输入文件，也未创建供应商 Batch");
        try
        {
            await dispatchScheduler.AcquireAsync(providerConnectionId, null,
                BatchDispatchRequestKey(job.Id), BatchDispatchGroup, AiProviderDispatchKinds.Batch,
                BatchDispatchBudget, ct, cancelQueuedOnCancellation: false, holdUntilReleased: true);
            return await RecheckBatchCreateStateAsync(job, ct);
        }
        catch (OperationCanceledException)
        {
            // No provider call has started. Persist Failed and release a queued or running
            // admission row so the parent request key remains a terminal local identity.
            return await FailBatchDispatchAsync(job, "batch_dispatch_cancelled",
                "等待 Batch Provider 额度期间已取消；未上传输入文件，也未创建供应商 Batch");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A scheduling/configuration failure must fail closed. A durable row may already
            // exist, so release it before returning the failed local job.
            return await FailBatchDispatchAsync(job, "batch_dispatch_unavailable",
                "Batch Provider 调度额度不可用；未上传输入文件，也未创建供应商 Batch");
        }
    }

    private static string BatchDispatchRequestKey(Guid jobId) => $"note-asr-batch:{jobId:N}";

    private async Task<bool> FailBatchDispatchAsync(NoteAsrBatchJobEntity job, string code,
        string message)
    {
        try
        {
            await db.Entry(job).ReloadAsync(CancellationToken.None);
        }
        catch
        {
            // The durable scheduler row is still terminalized below when the local row cannot
            // be refreshed. A later reconciliation can replay the same idempotent cleanup.
        }

        if (job.Status == "Deleted")
        {
            await ReleaseBatchLeaseAsync(job);
            return false;
        }
        if (job.Status == "Unknown")
        {
            // Without a verified handle, keep the request key blocked from replay.
            // A known provider handle continues to consume capacity until polling reaches terminal.
            if (job.BatchId is null)
                await MarkBatchLeaseUnknownAsync(job);
            return false;
        }
        if (job.BatchId is not null && !TerminalState(job))
            return false;
        if (TerminalState(job))
        {
            await ReleaseBatchLeaseAsync(job);
            return false;
        }

        await PersistFailedAsync(job, code, message);
        return false;
    }

    private async Task<bool> RecheckBatchCreateStateAsync(NoteAsrBatchJobEntity job,
        CancellationToken ct)
    {
        await db.Entry(job).ReloadAsync(ct);
        if (job.Status == "Creating" && job.BatchId is null)
            return true;

        if (job.Status == "Unknown" && job.BatchId is null)
            await MarkBatchLeaseUnknownAsync(job);
        else if (job.BatchId is null || TerminalState(job))
            await ReleaseBatchLeaseAsync(job);
        return false;
    }

    public async Task<IReadOnlyList<NoteAsrBatchJobDto>> ListAsync(CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var jobs = await WithNote(db.NoteAsrBatchJobs.AsNoTracking().Where(x => x.OwnerId == owner)
            .OrderByDescending(x => x.CreatedAt).Take(50)).ToListAsync(ct);
        var readable = await materials.FilterReadableTasksAsync(owner, jobs, item => item.NoteId, ct);
        return readable.Select(item => Describe(item.Job)).ToArray();
    }

    private sealed record JobWithNote(NoteAsrBatchJobEntity Job, Guid NoteId);

    // ResultJson contains the transcript. Resolve its note in the same snapshot as the job,
    // even after the ASR task file has already been removed by a failed purge attempt.
    private IQueryable<JobWithNote> WithNote(IQueryable<NoteAsrBatchJobEntity> jobs) =>
        jobs.Select(job => new JobWithNote(job, db.NoteAsrAttempts
            .Where(attempt => attempt.OwnerId == job.OwnerId && attempt.TaskId == job.TaskId &&
                (!job.AttemptId.HasValue || attempt.Id == job.AttemptId))
            .OrderByDescending(attempt => attempt.CreatedAt)
            .Select(attempt => attempt.NoteId).FirstOrDefault()));

    public async Task<NoteAsrBatchJobDto> GetAsync(Guid id, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        return Describe((await ReadJobAsync(owner, id, ct)).Job);
    }

    private async Task<JobWithNote> ReadJobAsync(Guid owner, Guid id, CancellationToken ct)
    {
        // Read the persisted row: a verified handle may have been written through
        // an independent sink context while this context still tracks "Creating".
        var item = await WithNote(db.NoteAsrBatchJobs.AsNoTracking()
            .Where(x => x.Id == id && x.OwnerId == owner)).SingleOrDefaultAsync(ct)
            ?? throw new DomainException(40401, "Batch 任务不存在");
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, item.NoteId, ct);
        return item;
    }

    /// <summary>Polling is explicit and idempotent; status and both file handles come from one bounded GET.</summary>
    public async Task<NoteAsrBatchJobDto> PollAsync(Guid id, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var item = await ReadJobAsync(owner, id, ct);
        var result = await PollCoreAsync(owner, id, ct);
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, item.NoteId, ct);
        return result;
    }

    /// <summary>
    /// Trusted background entry: the owner comes from the persisted job row, never from HTTP state.
    /// Only known batch ids are polled; this method never uploads, creates, or lists batches.
    /// </summary>
    internal async Task<NoteAsrBatchJobDto> PollForOwnerAsync(Guid owner, Guid id, CancellationToken ct)
    {
        if (owner == Guid.Empty)
            throw new DomainException(40001, "Batch 后台轮询缺少持久化 owner");
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == owner && x.IsActive, ct))
            throw new DomainException(40301, "账号已停用");
        return await PollCoreAsync(owner, id, ct);
    }

    private async Task<NoteAsrBatchJobDto> PollCoreAsync(Guid owner, Guid id, CancellationToken ct)
    {
        var job = await OwnedAsync(owner, id, ct);
        // Pick up terminal/delete transitions committed by another request before applying a stale GET.
        await db.Entry(job).ReloadAsync(ct);
        if (job.Status == "Deleted")
        {
            await ReleaseBatchLeaseAsync(job);
            return Describe(job);
        }
        if (string.IsNullOrWhiteSpace(job.BatchId))
        {
            // A fresh Creating row may still be waiting for durable admission or for the
            // submitting process to finish. Only the grace-period recovery job may infer an
            // unknown provider outcome from an abandoned Creating row.
            if (job.Status == "Creating")
                return Describe(job);
            if (job.Status == "Unknown" || TerminalState(job))
            {
                if (job.Status == "Unknown")
                {
                    if (IsUploadOutcomeUnknown(job))
                        await ReleaseBatchLeaseAsync(job);
                    else
                        await MarkBatchLeaseUnknownAsync(job);
                }
                else
                    await ReleaseBatchLeaseAsync(job);
            }
            return Describe(job);
        }

        var apiKey = ReadStoredCredential(job);
        using var http = clients.Create(new Uri(job.BaseUrl), apiKey);
        var batch = await http.Client.GetBatchAsync(job.BatchId, ct);
        if (!string.Equals(batch.BatchId, job.BatchId, StringComparison.Ordinal))
            throw new MimoBatchException(40906, "供应商返回的Batch ID与本地请求不一致，拒绝覆盖本地状态");
        ApplyBatch(job, batch);
        job.LastPolledAt = DateTimeOffset.UtcNow;
        job.UpdatedAt = job.LastPolledAt.Value;
        // Persist status before importing: the evidence sink may share this DbContext,
        // and its SaveChanges must not compete with a pending job-row update.
        if (!await SaveBoundedAsync() && !TerminalState(job) && job.Status != "Deleted")
        {
            // Another writer won the revision race; its row was reloaded. Re-apply once
            // and let the optimistic token decide again (never rewind a terminal row).
            ApplyBatch(job, batch);
            job.LastPolledAt = DateTimeOffset.UtcNow;
            job.UpdatedAt = job.LastPolledAt.Value;
            await SaveBoundedAsync();
        }
        if (batch.Status == MimoBatchStatusKind.Unknown && job.BatchId is null)
            await MarkBatchLeaseUnknownAsync(job);
        else if (batch.IsTerminal)
            await ReleaseBatchLeaseAsync(job);
        try
        {
            await ImportTerminalIfReadyAsync(job, apiKey, ct);
        }
        catch (OperationCanceledException)
        {
            // Keep the terminal status and both file handles even when the caller disconnects.
            await SaveBoundedAsync();
            throw;
        }
        await SaveBoundedAsync();
        return Describe(job);
    }

    public async Task<NoteAsrBatchJobDto> CancelAsync(Guid id, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var job = await OwnedAsync(owner, id, ct);
        await db.Entry(job).ReloadAsync(ct);
        if (job.Status == "Deleted")
            throw new DomainException(40901, "Batch 已删除，取消不再适用");
        if (string.IsNullOrWhiteSpace(job.BatchId))
            throw new DomainException(40901, "没有可核对的 batch id；请在平台侧人工核对，不应重发");
        if (TerminalState(job))
            throw new DomainException(40901, "Batch 已终态，取消不再适用");
        var apiKey = ReadStoredCredential(job);
        using var http = clients.Create(new Uri(job.BaseUrl), apiKey);
        var batch = await http.Client.CancelAsync(job.BatchId, ct);
        if (!string.Equals(batch.BatchId, job.BatchId, StringComparison.Ordinal))
            throw new MimoBatchException(40906, "供应商返回的Batch ID与本地请求不一致，拒绝覆盖本地状态");
        ApplyBatch(job, batch);
        job.UpdatedAt = DateTimeOffset.UtcNow;
        // Persist the CAS status before importing: the evidence sink may share this
        // DbContext and must not flush the job row outside the revision guard.
        if (!await SaveBoundedAsync() && !TerminalState(job) && job.Status != "Deleted")
        {
            ApplyBatch(job, batch);
            job.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveBoundedAsync();
        }
        if (batch.Status == MimoBatchStatusKind.Unknown && job.BatchId is null)
            await MarkBatchLeaseUnknownAsync(job);
        else if (batch.IsTerminal)
            await ReleaseBatchLeaseAsync(job);
        try
        {
            await ImportTerminalIfReadyAsync(job, apiKey, ct);
        }
        catch (OperationCanceledException)
        {
            await SaveBoundedAsync();
            throw;
        }
        await SaveBoundedAsync();
        return Describe(job);
    }

    public async Task DeleteTerminalAsync(Guid id, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var job = await OwnedAsync(owner, id, ct);
        await db.Entry(job).ReloadAsync(ct);
        if (job.Status == "Deleted")
        {
            await ReleaseBatchLeaseAsync(job);
            return;
        }
        if (string.IsNullOrWhiteSpace(job.BatchId) ||
            !TerminalState(job) ||
            job.OutputImportedAt is null && (job.OutputFileId is not null || job.ErrorFileId is not null))
            throw new DomainException(40901, "仅终态 Batch 资源可删除；取消不是 DELETE，也不证明音频已删除");
        var apiKey = ReadStoredCredential(job);
        using var http = clients.Create(new Uri(job.BaseUrl), apiKey);
        var current = new MimoBatchRef(job.BatchId!, job.StatusRaw ?? job.Status,
            MimoBatchStatus.Normalize(job.StatusRaw ?? job.Status), job.BatchExpiresAt,
            job.TotalItems, job.CompletedItems, job.FailedItems, job.InputFileId, job.OutputFileId, job.ErrorFileId);
        await http.Client.DeleteAsync(current, ct);
        job.Status = "Deleted";
        job.StatusRaw = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        if (!await SaveBoundedAsync() && job.Status != "Deleted")
        {
            job.Status = "Deleted";
            job.StatusRaw = null;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveBoundedAsync();
        }
        await ReleaseBatchLeaseAsync(job);
    }

    private async Task ImportAsync(NoteAsrBatchJobEntity job, string apiKey, CancellationToken ct)
    {
        var expected = JsonSerializer.Deserialize<string[]>(job.ExpectedCustomIdsJson) ?? [];
        var intent = JsonSerializer.Deserialize<MimoBatchIntent>(job.IntentJson)
            ?? throw new DomainException(40901, "Batch 执行意图无法恢复");
        var executionEpochs = intent.ExecutionEpochs;
        using var http = clients.Create(new Uri(job.BaseUrl), apiKey);
        string? output = null;
        string? errors = null;
        if (job.OutputFileId is not null)
            output = await http.Client.DownloadOutputAsync(job.OutputFileId, ct);
        if (job.ErrorFileId is not null)
            errors = await http.Client.DownloadErrorAsync(job.ErrorFileId, ct);
        var reconciliation = MimoBatchResultParser.Reconcile(expected, output, errors, credential: apiKey);
        if (job.AttemptId is not { } attemptId || string.IsNullOrWhiteSpace(job.BatchId))
            throw new DomainException(40901, "Batch 结果缺少持久化 attempt 或 provider handle");
        await AiBatchUsage.RecordAsync(db, job, reconciliation, usageLimits, apiKey, ct);
        foreach (var item in reconciliation.Items.Where(x => x.Disposition == MimoBatchItemDisposition.AsrSucceeded))
        {
            var segmentIndex = SegmentIndex(item.CustomId);
            if (segmentIndex < 0 || string.IsNullOrWhiteSpace(item.Content))
                throw new DomainException(40901, "Batch 成功条目未绑定固定分片或缺少转写文本");
            Guid? executionEpoch = null;
            if (executionEpochs is not null && !executionEpochs.TryGetValue(segmentIndex, out executionEpoch))
                throw new DomainException(40901, "Batch 执行意图缺少分片执行身份");
            await evidence.WriteForPersistedOwnerAsync(job.OwnerId, attemptId, segmentIndex, "batch", job.BatchId,
                item.Content, BatchTranscriptCoverage(item.RawBody), updateAttemptCounters: true, ct, executionEpoch,
                bindExecutionEpoch: executionEpochs is not null);
        }
        await evidence.FinalizeBatchForPersistedOwnerAsync(job.OwnerId, attemptId,
            MimoBatchStatus.Normalize(job.StatusRaw) == MimoBatchStatusKind.Completed, ct, executionEpochs);
        // Evidence writes own their retry transaction and clear this shared context. Reattach the
        // persisted job before recording import completion so the poll cannot return a stale row.
        if (db.Entry(job).State == EntityState.Detached)
            db.Attach(job);
        job.ResultJson = JsonSerializer.Serialize(reconciliation);
        job.OutputImportedAt = DateTimeOffset.UtcNow;
        job.LastErrorCode = reconciliation.HasFailures ? "partial_or_failed_items" : null;
        job.LastErrorMessage = reconciliation.HasFailures
            ? "Batch 结果已保存；仅失败或缺失条目应显式新建 attempt 重试，成功条目不得重跑"
            : null;
    }

    private static int SegmentIndex(string customId)
    {
        const string prefix = "seg-";
        return customId.StartsWith(prefix, StringComparison.Ordinal) &&
               int.TryParse(customId.AsSpan(prefix.Length), System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture, out var index) &&
               index >= 0 && customId == NoteAsrBatchJsonlReader.CustomId(index)
            ? index
            : -1;
    }

    private static string? BatchTranscriptCoverage(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return null;
        try
        {
            using var document = JsonDocument.Parse(rawBody, new JsonDocumentOptions { MaxDepth = 64 });
            var semantics = MimoMultimodalResponseParser.Inspect(document.RootElement);
            return semantics.HasTranscript
                ? MimoTranscriptParser.CreateCoverageJson(semantics.Text)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task ImportTerminalIfReadyAsync(NoteAsrBatchJobEntity job, string apiKey, CancellationToken ct)
    {
        var providerStatus = MimoBatchStatus.Normalize(job.StatusRaw);
        if (!MimoBatchStatus.IsTerminal(providerStatus) || job.OutputImportedAt is not null)
            return;
        if (job.OutputFileId is null && job.ErrorFileId is null)
        {
            var usageRows = await AiBatchUsage.Rows(db, job).AsNoTracking().ToListAsync(ct);
            await AiBatchUsage.PersistUnconfirmedAsync(db, usageRows, rejected: false, ct,
                submissionAccepted: true, errorMessage: "Batch 终态未提供结果文件，逐项结果仍未确认",
                secret: ReadStoredCredential(job));
            job.LastErrorCode = "result_files_missing";
            job.LastErrorMessage = "Batch 已终态但未返回成功或错误文件句柄；保留状态等待人工核对";
            await PersistAttemptOutcomeAsync(job, "Failed", "result_files_missing",
                job.LastErrorMessage);
            return;
        }
        // Only the caller holding the current revision may import. This prevents two terminal
        // pollers from racing the same task checkpoint; a crash leaves a claim that a later poll
        // can retry because the guard is only the current revision plus OutputImportedAt.
        var claimRevision = Guid.NewGuid();
        var importLeaseCutoff = DateTimeOffset.UtcNow - ResultImportLease;
        var claimed = await db.NoteAsrBatchJobs
            .Where(x => x.Id == job.Id && x.OwnerId == job.OwnerId &&
                        x.OutputImportedAt == null && x.Revision == job.Revision &&
                        (x.LastErrorCode != "result_import_in_progress" ||
                         x.UpdatedAt < importLeaseCutoff))
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.LastErrorCode, "result_import_in_progress")
                .SetProperty(x => x.LastErrorMessage, "Batch 终态文件正在安全导入")
                .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow)
                .SetProperty(x => x.Revision, claimRevision), ct);
        if (claimed == 0)
            return;
        await db.Entry(job).ReloadAsync(ct);
        if (job.OutputImportedAt is not null ||
            !MimoBatchStatus.IsTerminal(MimoBatchStatus.Normalize(job.StatusRaw)))
            return;
        try
        {
            await ImportAsync(job, apiKey, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is MimoBatchException or HttpRequestException or IOException or
                                      UnauthorizedAccessException or JsonException or DomainException or
                                      DbUpdateConcurrencyException)
        {
            if (db.Entry(job).State == EntityState.Detached)
                db.Attach(job);
            job.LastErrorCode = "result_import_failed";
            job.LastErrorMessage = "Batch 已终态但结果文件尚未安全入库；轮询会重试下载，不得重复创建 Batch";
            job.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveBoundedAsync();
        }
    }

    private async Task ReleaseBatchLeaseAsync(NoteAsrBatchJobEntity job)
    {
        if (dispatchScheduler is null)
            return;
        var connectionId = await ResolveBatchProviderConnectionIdAsync(job);
        if (connectionId is not { } providerConnectionId)
            return;
        await dispatchScheduler.ReleaseAsync(providerConnectionId, BatchDispatchRequestKey(job.Id),
            AiProviderDispatchKinds.Batch, CancellationToken.None);
    }

    internal async Task MarkBatchLeaseUnknownAsync(NoteAsrBatchJobEntity job)
    {
        if (dispatchScheduler is null)
            return;
        var connectionId = await ResolveBatchProviderConnectionIdAsync(job);
        if (connectionId is not { } providerConnectionId)
            return;
        await dispatchScheduler.MarkUnknownAsync(providerConnectionId, BatchDispatchRequestKey(job.Id),
            AiProviderDispatchKinds.Batch, CancellationToken.None);
    }

    private async Task<Guid?> ResolveBatchProviderConnectionIdAsync(NoteAsrBatchJobEntity job)
    {
        if (TryReadBatchProviderConnectionId(job, out var connectionId))
            return connectionId;

        // Older durable intents may predate ProviderConnectionId. If their parent lease was
        // persisted, use that lease's unique connection identity for terminal reconciliation.
        var connectionIds = await db.AiProviderDispatchLeases.AsNoTracking()
            .Where(x => x.RequestKey == BatchDispatchRequestKey(job.Id) &&
                        x.Kind == AiProviderDispatchKinds.Batch)
            .Select(x => x.ConnectionId).Distinct().Take(2).ToListAsync(CancellationToken.None);
        if (connectionIds.Count == 1)
            return connectionIds[0];
        return null;
    }

    private static bool TryReadBatchProviderConnectionId(NoteAsrBatchJobEntity job, out Guid connectionId)
    {
        connectionId = Guid.Empty;
        try
        {
            var intent = JsonSerializer.Deserialize<MimoBatchIntent>(job.IntentJson);
            if (intent is null || intent.ProviderConnectionId is not { } providerConnectionId ||
                providerConnectionId == Guid.Empty ||
                intent.Owner != job.OwnerId ||
                !Guid.TryParse(intent.ProviderHandle, out var handle) || handle != job.Id ||
                !Guid.TryParse(intent.Segment, out var taskId) || taskId != job.TaskId)
                return false;
            connectionId = providerConnectionId;
            return true;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return false;
        }
    }

    private async Task<(AiModelProfileEntity Profile, Uri BaseUri, string ApiKey)> AuthorizedProfileAsync(
        Guid profileId, Guid revision, CancellationToken ct)
    {
        var profile = await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == profileId, ct)
            ?? throw new DomainException(40901, "Batch 模型配置不存在");
        var runtimeEnabled = await db.AiModelRuntime.AsNoTracking()
            .AnyAsync(x => x.Id == AiModelRuntimeEntity.SingletonId && x.Enabled, ct);
        if (profile.Revision != revision || !runtimeEnabled)
            throw new DomainException(40901, "Batch 模型配置修订已变化，请新建 attempt 并重新确认");
        if (!profile.Enabled || (profile.Capabilities & AiModelCapabilityFlags.Transcription) == 0)
            throw new DomainException(40901, "Batch 模型配置不可用或未开启语音识别能力");
        if (profile.AsrPresetId != MimoMultimodalPreset.PresetId ||
            !SupportedModels.Contains(profile.Model, StringComparer.Ordinal))
            throw new DomainException(40901, "Batch 需要使用已声明的 MiMo 多模态模型");
        var baseUri = BatchOrigin(profile.AsrBatchBaseUrl);
        var apiKey = ReadCredential(profile.ApiKeySecret);
        return (profile, baseUri, apiKey);
    }

    private static void ValidateTrustedPlan(Guid owner, NoteAsrAttemptEntity attempt, NoteAsrState state,
        NoteMaterialVersionDto material, AiModelProfileEntity profile, string consentRef, bool inherited = false)
    {
        if (state.Owner != owner || state.Request.TaskId != attempt.TaskId ||
            state.Request.VersionId != attempt.VersionId || state.NoteId != attempt.NoteId ||
            state.AttemptId != attempt.Id || state.Route != NoteAsrRoute.CloudMultimodal ||
            state.RouteConfigRevision != attempt.ConfigRevision ||
            state.RouteConsentVersion != attempt.ConsentVersion ||
            state.ExecutionMode != attempt.ExecutionMode || state.StopRequested ||
            state.Request.Route is not
            {
                Route: NoteAsrRoute.CloudMultimodal,
                Confirmed: true,
                BatchScopeConfirmed: true,
                ExecutionMode: NoteAsrExecutionMode.Batch
            } requestRoute ||
            requestRoute.ConfigRevision != attempt.ConfigRevision ||
            requestRoute.ConsentVersion != consentRef ||
            state.Request.Language != attempt.Language ||
            state.Steps.Count != attempt.ExpectedSegments ||
            state.InputSha256 != attempt.InputSha256 ||
            !FixedEquals(state.InputSha256, NoteMaterialManifestValidator.Hash(material.InputJson)) ||
            !FixedEquals(state.ManifestSha256, NoteMaterialManifestValidator.Hash(material.ManifestJson)))
            throw new DomainException(40901, "Batch 任务、材料、版本或固定分片计划已变化，请重新创建 attempt");
        if (attempt.Model != profile.Model || attempt.ModelRevision != profile.Revision ||
            state.Request.Consent.ModelId != attempt.ModelId ||
            state.Request.Consent.ModelRevision != attempt.ModelRevision ||
            state.Request.Consent.PresetId != MimoMultimodalPreset.PresetId ||
            state.Request.Consent.PresetVersion != "1" || !state.Request.Consent.Confirmed ||
            state.RouteConsentVersion != consentRef)
            throw new DomainException(40901, "Batch 模型、预设、版本或同意快照不匹配");
        if (state.SamplesPerCall <= 0)
            throw new DomainException(40901, "Batch 固定分片计划缺少可信的单片时长，请新建 attempt");
        for (var index = 0; index < state.Steps.Count; index++)
        {
            var step = state.Steps[index];
            if (step.Index != index || step.Samples <= 0 || step.Samples > state.SamplesPerCall ||
                step.Current.Status != "NoContent" &&
                !(inherited && step.Current.Status == "Succeeded") && step.Current.Status != "Queued")
                throw new DomainException(40901, "Batch 固定分片计划不是完整的待执行快照");
        }
    }

    private static AiAsrPromptSnapshot ValidateFrozenPrompt(NoteAsrAttemptEntity attempt)
    {
        if (string.IsNullOrWhiteSpace(attempt.PromptTemplate) ||
            string.IsNullOrWhiteSpace(attempt.PromptTemplateSha256) ||
            string.IsNullOrWhiteSpace(attempt.PromptTemplateRevision) ||
            string.IsNullOrWhiteSpace(attempt.PromptRendered) ||
            string.IsNullOrWhiteSpace(attempt.PromptSha256) ||
            string.IsNullOrWhiteSpace(attempt.PromptRevision))
            throw new DomainException(40901, "Batch 冻结提示词快照缺失，请新建 attempt");

        AiAsrPromptTemplate template;
        AiAsrPromptSnapshot rendered;
        try
        {
            template = AiAsrPromptTemplate.Normalize(attempt.PromptTemplate);
            rendered = template.Snapshot(attempt.Language);
        }
        catch (DomainException)
        {
            throw new DomainException(40901, "Batch 冻结提示词快照无效，请新建 attempt");
        }
        if (!string.Equals(template.Text, attempt.PromptTemplate, StringComparison.Ordinal) ||
            !FixedEquals(template.Sha256, attempt.PromptTemplateSha256) ||
            !FixedEquals(template.Revision, attempt.PromptTemplateRevision) ||
            !string.Equals(rendered.Text, attempt.PromptRendered, StringComparison.Ordinal) ||
            !FixedEquals(rendered.Sha256, attempt.PromptSha256) ||
            !FixedEquals(rendered.Revision, attempt.PromptRevision))
            throw new DomainException(40901, "Batch 冻结提示词模板或渲染哈希/修订不匹配");
        return rendered;
    }

    private static Uri BatchOrigin(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            (uri.Scheme != Uri.UriSchemeHttps &&
             !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            !uri.Host.Contains("batch-api-", StringComparison.OrdinalIgnoreCase))
            throw new DomainException(40901, "Batch origin 不是 MiMo batch-api 专用 HTTPS 地址");
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    private static bool TerminalState(NoteAsrBatchJobEntity job) =>
        job.Status is "Deleted" or "Completed" or "Failed" or "Expired" or "Cancelled" ||
        MimoBatchStatus.IsTerminal(MimoBatchStatus.Normalize(job.StatusRaw));

    private static int? Max(int? left, int? right) =>
        right is null ? left : left is null ? right : Math.Max(left.Value, right.Value);

    private static void ApplyBatch(NoteAsrBatchJobEntity job, MimoBatchRef batch)
    {
        // A deleted job is never resurrected and a late non-terminal response never
        // rewinds a terminal state; only missing handles and counters may be filled.
        if (job.Status == "Deleted")
            return;
        job.InputFileId = batch.InputFileId ?? job.InputFileId;
        job.OutputFileId = batch.OutputFileId ?? job.OutputFileId;
        job.ErrorFileId = batch.ErrorFileId ?? job.ErrorFileId;
        job.CompletedItems = Max(job.CompletedItems, batch.Completed);
        job.FailedItems = Max(job.FailedItems, batch.Failed);
        if (TerminalState(job))
            return;
        job.StatusRaw = batch.StatusRaw;
        job.Status = batch.Status.ToString();
        job.BatchExpiresAt = batch.ExpiresAt ?? job.BatchExpiresAt;
        if (batch.Status == MimoBatchStatusKind.Unknown)
        {
            job.LastErrorCode = "batch_status_unknown";
            job.LastErrorMessage = "供应商返回未识别状态；保持 UNKNOWN，不视为成功且不自动重发";
        }
        else if (job.LastErrorCode == "batch_status_unknown")
        {
            job.LastErrorCode = null;
            job.LastErrorMessage = null;
        }
    }

    private async Task PersistUnknownAsync(NoteAsrBatchJobEntity job, string code, string message,
        string? unpersistedInputFileId = null, DateTimeOffset? unpersistedInputExpireAt = null)
    {
        var uploadOutcome = code is "batch_upload_unknown" or "batch_upload_reference_unpersisted";
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await db.Entry(job).ReloadAsync(CancellationToken.None);
                if (job.BatchId is not null || job.Status == "Deleted" || TerminalState(job))
                    return;

                job.Status = "Unknown";
                job.StatusRaw = null;
                job.LastErrorCode = code;
                job.LastErrorMessage = message;
                if (unpersistedInputFileId is not null && job.InputFileId is null)
                {
                    job.InputFileId = unpersistedInputFileId;
                    job.InputExpireAt = unpersistedInputExpireAt;
                }
                job.UpdatedAt = DateTimeOffset.UtcNow;
                if (await SaveBoundedAsync())
                {
                    await PersistAttemptOutcomeAsync(job, "Unknown", code, message);
                    return;
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger?.LogWarning(error,
                "Could not persist unknown Batch upload state for job {BatchJobId}", job.Id);
        }
        finally
        {
            try
            {
                if (job.BatchId is null)
                {
                    if (uploadOutcome)
                        await ReleaseBatchLeaseAsync(job);
                    else
                        await MarkBatchLeaseUnknownAsync(job);
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logger?.LogWarning(error,
                    "Could not settle Batch dispatch lease for job {BatchJobId}", job.Id);
            }
        }
    }

    private async Task<bool> PreservePostCreateStateAsync(NoteAsrBatchJobEntity job)
    {
        try
        {
            await db.Entry(job).ReloadAsync(CancellationToken.None);
        }
        catch
        {
            // Without a fresh row, keep the durable placeholder for stale recovery.
            return true;
        }

        if (job.BatchId is null)
            return job.Status == "Deleted" || TerminalState(job);
        if (TerminalState(job))
            await ReleaseBatchLeaseAsync(job);
        return true;
    }

    private async Task PersistFailedAsync(NoteAsrBatchJobEntity job, string code, string message)
    {
        ApplyFailed(job, code, message);
        if (!await SaveBoundedAsync() && job.BatchId is null && !TerminalState(job))
        {
            ApplyFailed(job, code, message);
            await SaveBoundedAsync();
        }
        if (job.BatchId is null)
            await ReleaseBatchLeaseAsync(job);
        if (job.Status == "Failed")
            await PersistAttemptOutcomeAsync(job, "Failed", code, message);

        static void ApplyFailed(NoteAsrBatchJobEntity job, string code, string message)
        {
            job.Status = "Failed";
            job.StatusRaw = null;
            job.LastErrorCode = code;
            job.LastErrorMessage = message;
            job.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    private async Task PersistAttemptOutcomeAsync(NoteAsrBatchJobEntity job, string outcome,
        string code, string message)
    {
        await tasks.WithLockAsync<bool>(job.OwnerId, async _ =>
        {
            await PersistAttemptOutcomeLockedAsync(job, outcome, code, message);
            return true;
        }, CancellationToken.None);
    }

    private async Task PersistAttemptOutcomeLockedAsync(NoteAsrBatchJobEntity job, string outcome,
        string code, string message)
    {
        if (job.AttemptId is not { } attemptId) return;
        IReadOnlyDictionary<int, Guid?>? executionEpochs;
        var intentSnapshotReadable = false;
        try
        {
            var intent = string.IsNullOrWhiteSpace(job.IntentJson)
                ? null
                : JsonSerializer.Deserialize<MimoBatchIntent>(job.IntentJson);
            executionEpochs = intent?.ExecutionEpochs;
            intentSnapshotReadable = intent is not null;
        }
        catch (JsonException)
        {
            executionEpochs = null;
        }
        var checkpointPersisted = false;
        var checkpointPendingReason = "任务进度写回待后台修复";
        try
        {
            var current = await tasks.ReadAsync(job.OwnerId, job.TaskId, CancellationToken.None);
            if (current.AttemptId != attemptId)
            {
                checkpointPersisted = true;
            }
            else if (!intentSnapshotReadable)
            {
                checkpointPendingReason = IntentSnapshotUnreadableReason;
            }
            else
            {
                await tasks.UpdateLockedAsync(job.OwnerId, job.TaskId, state =>
                {
                    foreach (var step in state.Steps)
                    {
                        if (!BatchExecutionEpochMatches(state, step.Index, executionEpochs))
                            continue;
                        if (step.NoContentMarked || step.AwaitingExplicitRetranscription ||
                            step.Current.Status is not ("Queued" or "Running"))
                            continue;
                        step.Current.Status = outcome;
                        step.Current.ErrorMessage = message;
                    }
                }, CancellationToken.None);
                checkpointPersisted = true;
            }
        }
        catch (DomainException error) when (error.ErrorCode == 40401)
        {
            // The task was permanently removed, so there is no checkpoint left to reconcile.
            checkpointPersisted = true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Keep a durable repair marker on the terminal attempt. The worker retries this
            // checkpoint even though the provider job itself has already converged.
        }

        var now = DateTimeOffset.UtcNow;
        var persistedCode = checkpointPersisted ? code : TaskCheckpointPendingCode;
        var persistedMessage = checkpointPersisted
            ? message
            : $"{message}；{checkpointPendingReason}";
        if (BeforeAttemptOutcomeSaveForTests?.Invoke(attemptId) is { } injected)
            throw injected;
        await db.NoteAsrAttempts
            .Where(x => x.Id == attemptId && x.OwnerId == job.OwnerId && x.TaskId == job.TaskId &&
                        x.ExecutionMode == NoteAsrExecutionMode.Batch &&
                        (x.State == "Queued" || x.State == "Creating" || x.State == "Running" ||
                         x.State == outcome && x.LastErrorCode == TaskCheckpointPendingCode ||
                         x.State == "Unknown" && x.StopRequested && x.LastErrorCode == "stop_requested"))
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.State, outcome)
                .SetProperty(x => x.LastErrorCode, persistedCode)
                .SetProperty(x => x.LastErrorMessage, persistedMessage)
                .SetProperty(x => x.UpdatedAt, now), CancellationToken.None);
    }

    internal FileStream? TryAcquireTaskRunLease(Guid owner, Guid taskId) =>
        tasks.TryRunLease(owner, taskId);

    internal async Task MarkStaleBatchAttemptUnknownAsync(NoteAsrBatchJobEntity job)
    {
        // A Batch create cannot be invoked until the uploaded input id is durable on this row.
        // If recovery still sees no input id, no provider Batch can be running and the slot is safe to release.
        var uploadOutcomeUnknown = IsUploadOutcomeUnknown(job);
        if (uploadOutcomeUnknown)
            await ReleaseBatchLeaseAsync(job);
        else
            await MarkBatchLeaseUnknownAsync(job);
        var usageRows = await AiBatchUsage.Rows(db, job).AsNoTracking().ToListAsync(CancellationToken.None);
        await AiBatchUsage.PersistUnconfirmedAsync(db, usageRows, rejected: false, CancellationToken.None);
        var code = uploadOutcomeUnknown
            ? job.LastErrorCode is "batch_upload_unknown" or "batch_upload_reference_unpersisted"
                ? job.LastErrorCode : "batch_upload_reference_unpersisted"
            : "batch_create_unknown";
        var message = uploadOutcomeUnknown
            ? "后台恢复未发现持久化的输入文件引用；未创建供应商 Batch，可在核对文件记录后重新提交"
            : "后台轮询未发现已核验 batch id；等待人工核对，禁止自动重发";
        await PersistAttemptOutcomeAsync(job, "Unknown", code, message);
    }

    private static bool IsUploadOutcomeUnknown(NoteAsrBatchJobEntity job) => job.BatchId is null &&
        (job.InputFileId is null || job.LastErrorCode is "batch_upload_unknown" or
            "batch_upload_reference_unpersisted");

    internal async Task ReconcileTerminalBatchAttemptsAsync(CancellationToken ct)
    {
        const string batchRequestPrefix = "note-asr-batch:";
        var unsettledBatchRequests = await db.AiProviderDispatchLeases.AsNoTracking()
            .Where(lease => lease.Kind == AiProviderDispatchKinds.Batch &&
                            (lease.Status == "queued" || lease.Status == "running" ||
                             lease.Status == "unknown") &&
                            lease.RequestKey.StartsWith(batchRequestPrefix))
            .Select(lease => lease.RequestKey)
            .ToListAsync(ct);
        var unsettledUploadJobIds = unsettledBatchRequests
            .Select(requestKey => requestKey[batchRequestPrefix.Length..])
            .Select(value => Guid.TryParseExact(value, "N", out var id) ? id : (Guid?)null)
            .OfType<Guid>()
            .ToArray();
        var jobs = await db.NoteAsrBatchJobs.AsNoTracking()
            .Where(job => job.AttemptId != null &&
                          db.NoteAsrAttempts.Any(attempt => attempt.Id == job.AttemptId &&
                              (attempt.LastErrorCode == TaskCheckpointPendingCode ||
                               job.Status == "Unknown" && job.BatchId == null &&
                               (job.InputFileId == null || job.LastErrorCode == "batch_upload_unknown" ||
                                job.LastErrorCode == "batch_upload_reference_unpersisted") &&
                               unsettledUploadJobIds.Contains(job.Id) ||
                               job.BatchId == null && (job.Status == "Failed" || job.Status == "Unknown") &&
                               (attempt.State == "Queued" || attempt.State == "Creating" ||
                                attempt.State == "Running" ||
                                attempt.State == "Unknown" && attempt.StopRequested &&
                                attempt.LastErrorCode == "stop_requested") ||
                               job.BatchId != null && job.OutputImportedAt == null &&
                               job.OutputFileId == null && job.ErrorFileId == null &&
                               (job.Status == "Completed" || job.Status == "Failed" ||
                                job.Status == "Expired" || job.Status == "Cancelled") &&
                               (attempt.State == "Queued" || attempt.State == "Creating" ||
                                attempt.State == "Running"))))
            .OrderBy(job => job.UpdatedAt).ThenBy(job => job.Id).Take(200).ToListAsync(ct);
        foreach (var job in jobs)
        {
            ct.ThrowIfCancellationRequested();
            using var submissionLease = tasks.TryRunLease(job.OwnerId, job.TaskId);
            if (submissionLease is null) continue;
            try
            {
                var attempt = await db.NoteAsrAttempts.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == job.AttemptId && x.OwnerId == job.OwnerId &&
                                               x.TaskId == job.TaskId, ct);
                if (attempt is null) continue;
                var checkpointPending = attempt.LastErrorCode == TaskCheckpointPendingCode;
                var missingResultFiles = job.BatchId is not null && job.OutputImportedAt is null &&
                    job.OutputFileId is null && job.ErrorFileId is null &&
                    job.Status is "Completed" or "Failed" or "Expired" or "Cancelled";
                var outcome = checkpointPending ? attempt.State :
                    missingResultFiles ? "Failed" : job.Status;
                var code = missingResultFiles ? "result_files_missing" :
                    job.LastErrorCode ?? "batch_submission_failed";
                var message = missingResultFiles
                    ? "Batch 已终态但未返回成功或错误文件句柄；保留状态等待人工核对"
                    : job.LastErrorMessage ?? "Batch 提交未能确认，请核对 attempt 状态";
                if (checkpointPending)
                {
                    code = job.LastErrorCode ?? "batch_task_checkpoint_reconciled";
                    message = attempt.LastErrorMessage ?? message;
                    if (message.EndsWith(TaskCheckpointPendingSuffix, StringComparison.Ordinal))
                        message = message[..^TaskCheckpointPendingSuffix.Length];
                    var unreadableIntentSuffix = "；" + IntentSnapshotUnreadableReason;
                    if (message.EndsWith(unreadableIntentSuffix, StringComparison.Ordinal))
                        message = message[..^unreadableIntentSuffix.Length];
                }
                else if (job.Status == "Unknown" && job.BatchId is null &&
                         (job.InputFileId is null || job.LastErrorCode is "batch_upload_unknown" or
                             "batch_upload_reference_unpersisted"))
                    await ReleaseBatchLeaseAsync(job);
                else if (job.Status == "Unknown")
                    await MarkBatchLeaseUnknownAsync(job);
                else
                    await ReleaseBatchLeaseAsync(job);

                if (job.BatchId is null)
                {
                    var usageRows = await AiBatchUsage.Rows(db, job).AsNoTracking().ToListAsync(ct);
                    await AiBatchUsage.PersistUnconfirmedAsync(db, usageRows,
                        rejected: job.Status == "Failed", ct: ct);
                }

                await PersistAttemptOutcomeAsync(job, outcome, code, message);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger?.LogWarning(error, "Batch terminal attempt reconciliation failed for job {BatchJobId}", job.Id);
            }
        }
    }

    private async Task PersistKnownAsync(NoteAsrBatchJobEntity job, MimoBatchRef batch)
    {
        EnsureSameVerifiedHandle(job, batch);
        ApplyKnown(job, batch);
        if (await SaveBoundedAsync())
            return;
        EnsureSameVerifiedHandle(job, batch);
        if (job.BatchId is not null || job.Status == "Deleted")
            return;
        // Conflict reloaded the row and no immutable handle exists yet: fill only the
        // verified handle, never rewind a terminal state or overwrite a different one.
        ApplyKnown(job, batch);
        await SaveBoundedAsync();

        static void ApplyKnown(NoteAsrBatchJobEntity job, MimoBatchRef batch)
        {
            if (job.BatchId is not null &&
                !string.Equals(job.BatchId, batch.BatchId, StringComparison.Ordinal))
                return;
            var terminal = job.Status is "Deleted" or "Completed" or "Failed" or "Expired" or "Cancelled" ||
                           MimoBatchStatus.IsTerminal(MimoBatchStatus.Normalize(job.StatusRaw));
            job.BatchId = batch.BatchId;
            job.InputFileId = batch.InputFileId ?? job.InputFileId;
            job.OutputFileId = batch.OutputFileId ?? job.OutputFileId;
            job.ErrorFileId = batch.ErrorFileId ?? job.ErrorFileId;
            job.BatchExpiresAt = batch.ExpiresAt ?? job.BatchExpiresAt;
            job.CompletedItems = batch.Completed ?? job.CompletedItems;
            job.FailedItems = batch.Failed ?? job.FailedItems;
            job.LastErrorCode = null;
            job.LastErrorMessage = null;
            if (!terminal)
            {
                job.StatusRaw = batch.StatusRaw;
                job.Status = batch.Status.ToString();
            }
            job.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    private static void EnsureSameVerifiedHandle(NoteAsrBatchJobEntity job, MimoBatchRef batch)
    {
        if (job.BatchId is not null &&
            !string.Equals(job.BatchId, batch.BatchId, StringComparison.Ordinal))
            throw new DomainException(40901, "Batch 已绑定另一个不可变 provider handle；禁止覆盖");
    }

    private async Task<bool> SaveBoundedAsync()
    {
        foreach (var entry in db.ChangeTracker.Entries<NoteAsrBatchJobEntity>()
                     .Where(x => x.State == EntityState.Modified))
            NoteAsrBatchRevision.Bump(entry.Entity);
        using var budget = new CancellationTokenSource(PersistenceBudget);
        try
        {
            await db.SaveChangesAsync(budget.Token);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Reload the winning row so callers can never persist a stale status over it.
            foreach (var entry in db.ChangeTracker.Entries<NoteAsrBatchJobEntity>()
                         .Where(x => x.State == EntityState.Modified))
                await entry.ReloadAsync(budget.Token);
            return false;
        }
    }

    private static bool FixedEquals(string left, string right)
    {
        var leftBytes = System.Text.Encoding.ASCII.GetBytes(left);
        var rightBytes = System.Text.Encoding.ASCII.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static bool IsDefiniteRejection(Exception error)
    {
        if (error is not MimoBatchException batch)
            return error is ArgumentException or UriFormatException or InvalidOperationException;
        if (batch.ErrorCode is 40302 or 50204 ||
            batch.ErrorCode is >= 42203 and <= 42210)
            return true;
        if (batch.ErrorCode != 50205) return false;
        var status = HttpStatus(batch.Message);
        return status is >= 400 and < 500 && status is not (408 or 409 or 425 or 429);
    }

    private static bool IsUncertainTransport(Exception error) =>
        error is HttpRequestException or IOException or JsonException or FormatException or InvalidDataException ||
        error is MimoBatchException { ErrorCode: 50205 } && !IsDefiniteRejection(error);

    private static int? HttpStatus(string message)
    {
        const string marker = "返回HTTP ";
        var start = message.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return null;
        start += marker.Length;
        return start + 3 <= message.Length && int.TryParse(message.AsSpan(start, 3), out var status)
            ? status
            : null;
    }

    private async Task<NoteAsrBatchJobEntity> OwnedAsync(Guid owner, Guid id, CancellationToken ct) =>
        await db.NoteAsrBatchJobs.SingleOrDefaultAsync(x => x.Id == id && x.OwnerId == owner, ct)
        ?? throw new DomainException(40401, "Batch 任务不存在");

    private async Task<Guid> RequireActiveOwnerAsync(CancellationToken ct)
    {
        var owner = Owner;
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == owner && x.IsActive, ct))
            throw new DomainException(40301, "账号已停用");
        return owner;
    }

    private string ReadStoredCredential(NoteAsrBatchJobEntity job)
    {
        if (string.IsNullOrWhiteSpace(job.CredentialSecret))
            throw new DomainException(40901, "Batch 凭据快照不可用；请人工核对，不会改用当前模型凭据");
        return ReadCredential(job.CredentialSecret);
    }

    private string ReadCredential(string protectedValue)
    {
        try
        {
            var value = secrets.Unprotect(protectedValue);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or FormatException) { }
        throw new DomainException(40901, "Batch 凭据当前不可用");
    }

    private static NoteAsrBatchJobDto Describe(NoteAsrBatchJobEntity x) => new(x.Id, x.TaskId, x.AttemptId,
        x.Status, x.StatusRaw, x.BatchId, x.InputFileId, x.OutputFileId, x.ErrorFileId, x.InputExpireAt,
        x.BatchExpiresAt, x.Model, x.BaseUrl, x.ConsentRef, x.CompletionWindow, x.TotalItems, x.CompletedItems,
        x.FailedItems, x.ResultJson, x.OutputImportedAt is not null, x.LastErrorCode, x.LastErrorMessage,
        x.LastPolledAt, x.CreatedAt, x.UpdatedAt);
}

/// <summary>Bumps the per-row optimistic concurrency token before every Batch job save.</summary>
internal static class NoteAsrBatchRevision
{
    public static void Bump(NoteAsrBatchJobEntity job) => job.Revision = Guid.NewGuid();
}
