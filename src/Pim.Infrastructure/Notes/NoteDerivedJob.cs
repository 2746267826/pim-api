using System.Security.Cryptography;
using System.Text;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Notes;

public sealed class NoteDerivedDispatchJob(
    NoteDerivedStore tasks,
    NoteMaterialUploadStore materials,
    IBackgroundJobClient jobs,
    ILogger<NoteDerivedDispatchJob> logger)
{
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken ct)
    {
        foreach (var (owner, taskId) in tasks.EnumerateTasks())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var state = await tasks.ReadTaskAsync(owner, taskId, ct);
                if (await materials.GetMcpNoteStatusAsync(owner, state.NoteId, ct) != "Active")
                    continue;
                if (!await tasks.IsCanonicalInitialAsync(owner, taskId,
                        state.Request.VersionId, ct))
                    continue;
                var needsStopCheckpoint = state.StopRequested &&
                    state.Steps.Any(step => step.Current.Status == "Queued");
                if (!NoteDerivedStore.IsActive(state) && !needsStopCheckpoint) continue;
                using var lease = tasks.TryRunLease(owner, taskId);
                if (lease is not null)
                    jobs.Enqueue<NoteDerivedJob>(job => job.RunAsync(owner, taskId, CancellationToken.None));
            }
            catch (Exception error) when (error is IOException or DomainException or
                System.Text.Json.JsonException or InvalidDataException)
            {
                logger.LogWarning("A derived checkpoint could not be dispatched ({ErrorType}); other tasks continue",
                    error.GetType().Name);
            }
        }
    }
}

public sealed class NoteDerivedJob(
    NoteDerivedStore tasks,
    NoteMaterialUploadStore materials,
    NoteAsrTaskStore asrTasks,
    NoteDerivedSnapshotBuilder snapshots,
    PimDbContext db,
    AiTextCallService calls,
    IOptions<NoteDerivedAudioContextOptions> audioContext,
    ILogger<NoteDerivedJob> logger)
{
    private static readonly TimeSpan UnknownWithoutReceiptAfter = TimeSpan.FromMinutes(15);

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(Guid owner, Guid taskId, CancellationToken ct)
    {
        using var lease = tasks.TryRunLease(owner, taskId);
        if (lease is null) return;
        var initial = await tasks.ReadTaskAsync(owner, taskId, ct);
        if (!await tasks.IsCanonicalInitialAsync(owner, taskId,
                initial.Request.VersionId, ct))
            return;

        // Fairness bound mirrors ASR. Every exit is a durable checkpoint and never allocates a new attempt.
        for (var processed = 0; processed < 64; processed++)
        {
            ct.ThrowIfCancellationRequested();
            var state = await tasks.ReadTaskAsync(owner, taskId, ct);
            if (await materials.GetMcpNoteStatusAsync(owner, state.NoteId, ct) == "Recycled")
            {
                await tasks.UpdateTaskAsync(owner, taskId,
                    current => current.StopRequested = true, ct);
                return;
            }
            if (state.AwaitingAsr || NoteDerivedStore.NeedsAsrRecovery(state))
            {
                if (!await MaterializeAsrInputsAsync(owner, taskId, ct)) return;
                state = await tasks.ReadTaskAsync(owner, taskId, ct);
            }
            if (state.Blocked) return;
            if (state.StopRequested && state.Steps.All(x => x.Current.Status != "Running"))
            {
                if (state.Steps.Any(x => x.Current.Status == "Queued"))
                    await CancelQueuedAfterStopAsync(owner, taskId, ct);
                return;
            }

            var step = ReadyStep(state);
            if (step is null) return;
            var requestId = step.Current.RequestId;

            await AiCallRecovery.RecoverExpiredAsync(db, ct);
            var receipt = await FindReceiptAsync(owner, requestId, ct);
            if (receipt is not null)
            {
                if (!ReceiptMatches(step, receipt, state, out var bindingError))
                {
                    await StopWithIssueAsync(owner, taskId, step.Key, "ai_receipt_source_mismatch",
                        bindingError, "Blocked", ct);
                    return;
                }
                if (receipt.Status == "running")
                {
                    if (receipt.ExecutionExpiresAt is { } expires && expires <= DateTimeOffset.UtcNow)
                        await StopWithIssueAsync(owner, taskId, step.Key, "ai_outcome_unknown",
                            "调用执行期限已过，结果无法确认；不会自动重发，请显式确认可能重复收费后重试",
                            "Unknown", ct);
                    return;
                }

                var result = AiCallAudit.Result(receipt, true);
                var completed = await ApplyResultAsync(owner, taskId, step.Key, requestId, result, receipt, ct);
                if (!completed) return;
                continue;
            }

            if (step.Current.Status is "Running" or "Unknown")
            {
                if (await IsStaleWithoutReceiptAsync(state, step, ct))
                {
                    await StopWithIssueAsync(owner, taskId, step.Key, "ai_outcome_unknown",
                        "已持久化发送意图但未找到调用回执，结果无法确认；不会自动重发，请显式确认可能重复收费后重试",
                        "Unknown", ct);
                }
                return;
            }
            if (state.StopRequested || step.Current.Status != "Queued") return;

            var prepared = await PrepareAsync(state, step, ct);
            if (prepared.Issue is not null)
            {
                await StopWithIssueAsync(owner, taskId, step.Key, prepared.Issue.Code,
                    prepared.Issue.Message, "Blocked", ct);
                return;
            }

            // The durable attempt is marked Running before the only possible external send.
            await tasks.UpdateTaskAsync(owner, taskId, current =>
            {
                var stored = current.Steps.Single(x => x.Key == step.Key);
                if (stored.Current.RequestId != requestId)
                    throw new InvalidDataException("Derived attempt changed during execution");
                stored.InputCharacters = prepared.InputCharacters;
                if (!current.StopRequested) stored.Current.Status = "Running";
            }, ct);
            if ((await tasks.ReadTaskAsync(owner, taskId, ct)).StopRequested) return;

            try
            {
                var result = await SendAsync(owner, state, step, prepared, requestId, ct);
                var receiptAfterSend = await FindReceiptAsync(owner, requestId, ct);
                var completed = await ApplyResultAsync(owner, taskId, step.Key, requestId, result,
                    receiptAfterSend, ct);
                if (!completed) return;
            }
            catch (OperationCanceledException) { throw; }
            catch (DomainException error)
            {
                var unknown = error.ErrorCode == 50301;
                await StopWithIssueAsync(owner, taskId, step.Key,
                    unknown ? "ai_outcome_unknown" : "ai_call_blocked",
                    unknown
                        ? "调用结果未能确认保存；不会自动重发，请先核对调用记录"
                        : error.Message,
                    unknown ? "Unknown" : "Blocked", ct);
                return;
            }
            catch (Exception error) when (error is IOException or DbUpdateException or
                System.Text.Json.JsonException or InvalidDataException)
            {
                logger.LogWarning("Derived task {TaskId} step {StepKey} lost its checkpoint ({ErrorType})",
                    taskId, step.Key, error.GetType().Name);
                await StopWithIssueAsync(owner, taskId, step.Key, "checkpoint_unknown",
                    "材料或检查点读写中断，结果无法确认；任务已停止且不会自动重发", "Unknown", ct);
                return;
            }
        }
    }

    private async Task<bool> MaterializeAsrInputsAsync(Guid owner, Guid taskId,
        CancellationToken ct)
    {
        var legacy = false;
        try
        {
            var state = await tasks.ReadTaskAsync(owner, taskId, ct);
            legacy = !state.AwaitingAsr && NoteDerivedStore.NeedsAsrRecovery(state);
            if ((!state.AwaitingAsr && !legacy) || state.Request.AsrTaskId is null)
                return false;
            if (state.StopRequested)
            {
                if (legacy) await BlockLegacyAsrAsync(owner, taskId, ct);
                return false;
            }
            if (legacy && state.Steps.Any(step => step.Current.Status != "Queued"))
            {
                await BlockLegacyAsrAsync(owner, taskId, ct);
                return false;
            }
            var version = await materials.GetAsync(owner, state.Request.VersionId, ct);
            var built = await snapshots.BuildAsync(owner, version, state.InputSha256,
                state.ManifestSha256, state.Request.AsrTaskId,
                waitForAsr: true, allowIncompleteAsr: false, ct);
            var plan = new NoteDerivedPlanner().Build(built.Snapshot);
            if (built.AwaitingAsr)
            {
                if (legacy)
                {
                    await tasks.UpdateTaskAsync(owner, taskId, current =>
                    {
                        if (!NoteDerivedStore.NeedsAsrRecovery(current) ||
                            current.StopRequested) return;
                        if (current.Steps.Any(step => step.Current.Status != "Queued"))
                        {
                            current.Blocked = true;
                            current.Issues = new[] { LegacyIssue() }.Concat(current.Issues)
                                .DistinctBy(issue => (issue.Code, issue.Message,
                                    issue.SourcePath, issue.BlockId, issue.StepKey)).ToList();
                            current.Coverage = current.Coverage with
                            {
                                Complete = false,
                                Issues = current.Issues
                            };
                            return;
                        }
                        ApplyPlan(current, plan, awaitingAsr: true);
                    }, ct);
                }
                return false;
            }
            await tasks.UpdateTaskAsync(owner, taskId, current =>
            {
                if (current.StopRequested) return;
                var currentLegacy = !current.AwaitingAsr &&
                    NoteDerivedStore.NeedsAsrRecovery(current);
                if (!current.AwaitingAsr && !currentLegacy) return;
                if (currentLegacy &&
                    current.Steps.Any(step => step.Current.Status != "Queued"))
                {
                    current.Blocked = true;
                    current.Issues = new[] { LegacyIssue() }.Concat(current.Issues)
                        .DistinctBy(issue => (issue.Code, issue.Message,
                            issue.SourcePath, issue.BlockId, issue.StepKey)).ToList();
                    current.Coverage = current.Coverage with
                    {
                        Complete = false,
                        Issues = current.Issues
                    };
                    return;
                }
                ApplyPlan(current, plan, awaitingAsr: false);
            }, ct);
            return true;
        }
        catch (Exception error) when (error is DomainException or IOException or
            System.Text.Json.JsonException or InvalidDataException)
        {
            logger.LogWarning("Derived task {TaskId} could not materialize ASR inputs ({ErrorType})",
                taskId, error.GetType().Name);
            if (legacy && error is DomainException)
                await BlockLegacyAsrAsync(owner, taskId, ct);
            return false;
        }
    }

    private async Task BlockLegacyAsrAsync(Guid owner, Guid taskId, CancellationToken ct)
    {
        await tasks.UpdateTaskAsync(owner, taskId, current =>
        {
            if (!NoteDerivedStore.NeedsAsrRecovery(current)) return;
            current.Blocked = true;
            var issues = new[] { LegacyIssue() }.Concat(current.Issues)
                .DistinctBy(issue => (issue.Code, issue.Message, issue.SourcePath,
                    issue.BlockId, issue.StepKey)).ToList();
            current.Issues = issues;
            current.Coverage = current.Coverage with { Complete = false, Issues = issues };
            foreach (var step in current.Steps.Where(step =>
                         step.Current.Status is "Queued" or "Running"))
            {
                step.Current.Status = "Cancelled";
                step.Current.ErrorCode = "legacy_asr_transcript_missing";
                step.Current.ErrorMessage =
                    "旧整理任务缺少完整 ASR 转写，已阻断且不会继续发送";
            }
        }, ct);
    }

    private static void ApplyPlan(NoteDerivedTaskState current, NoteDerivedPlan plan,
        bool awaitingAsr)
    {
        current.Plan = plan;
        current.Coverage = plan.InitialCoverage;
        current.Issues = plan.InitialCoverage.Issues.ToList();
        current.Steps = plan.Steps.Select(step => new NoteDerivedStepState
        {
            Key = step.Key,
            Kind = step.Kind,
            DependsOn = step.DependsOn,
            Images = step.Images,
            InputCharacters = step.InputCharacters,
            Attempts = [new()]
        }).ToList();
        current.Blocked = !awaitingAsr &&
            (plan.Steps.Count == 0 || plan.InitialCoverage.Issues.Count > 0);
        current.AwaitingAsr = awaitingAsr;
    }

    private static NoteDerivedIssueDto LegacyIssue() => Issue(
        "legacy_asr_transcript_missing",
        "旧整理任务缺少完整 ASR 转写，已阻断，不会以空转写成功；请恢复 ASR 后重新发起整理");

    internal async Task ReconcileAsync(Guid owner, Guid taskId, CancellationToken ct)
    {
        using var lease = tasks.TryRunLease(owner, taskId);
        if (lease is null) return;
        await ReconcileLockedAsync(owner, taskId, ct);
    }

    internal async Task ReconcileLockedAsync(Guid owner, Guid taskId, CancellationToken ct)
    {
        var state = await tasks.ReadTaskAsync(owner, taskId, ct);
        if (await materials.GetMcpNoteStatusAsync(owner, state.NoteId, ct) != "Active")
        {
            if (!state.StopRequested)
                await tasks.UpdateTaskAsync(owner, taskId,
                    current => current.StopRequested = true, ct);
            return;
        }
        if (NoteDerivedStore.NeedsAsrRecovery(state))
        {
            _ = await MaterializeAsrInputsAsync(owner, taskId, ct);
            state = await tasks.ReadTaskAsync(owner, taskId, ct);
        }
        var candidates = state.Steps
            .Where(x => x.Current.RequestId != Guid.Empty &&
                x.Current.Status is "Running" or "Unknown")
            .Select(x => (x.Key, x.Current.RequestId))
            .ToArray();

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            state = await tasks.ReadTaskAsync(owner, taskId, ct);
            var step = state.Steps.SingleOrDefault(x => x.Key == candidate.Key);
            if (step is null || step.Current.RequestId != candidate.RequestId ||
                step.Current.Status is not ("Running" or "Unknown"))
                continue;

            var receipt = await FindReceiptAsync(owner, candidate.RequestId, ct);
            if (receipt is null || receipt.Status != "succeeded" ||
                !ReceiptMatches(step, receipt, state, out _))
                continue;

            var result = AiCallAudit.Result(receipt, true);
            _ = await ApplyResultAsync(owner, taskId, step.Key, candidate.RequestId, result, receipt, ct);
        }
    }

    internal async Task<NoteDerivedTaskReceiptDto> ReceiptAsync(Guid owner, Guid taskId,
        CancellationToken ct)
    {
        var state = await tasks.ReadTaskAsync(owner, taskId, ct);
        var source = await ValidateSourcesAsync(state, ct);
        var actual = await ReadActualImagesAsync(state, ct);
        var receiptContext = await LoadReceiptContextAsync(state, ct);
        var issues = NoteDerivedCoverage.DistinctIssues(source.Issues
            .Concat(actual.Issues)
            .Concat(state.Issues));
        return NoteDerivedReceipts.Build(state, actual.Images, source.CompletedLogIds,
            receiptContext, issues);
    }

    /// <summary>
    /// Search may consume recognized image text only through the same accepted evidence path the
    /// derived pipeline uses. LoadEvidenceAsync requires a succeeded step, a readable receipt,
    /// complete wire metadata and an exact AiCallImages batch match; the extra output hash check
    /// below also proves the stored response is the result that advanced the step.
    /// </summary>
    internal async Task<IReadOnlyList<NoteDerivedEvidence>> SearchEvidenceAsync(
        NoteDerivedTaskState state, CancellationToken ct)
    {
        if (state.Steps.All(step => step.Kind != NoteDerivedStepKind.ImageEvidence ||
                step.Current.Status != "Succeeded"))
            return [];
        var evidence = await LoadEvidenceAsync(state, ct);
        if (evidence.Items.Count == 0) return [];
        var logIds = evidence.Items.Select(item => item.LogId).ToArray();
        var logs = await db.AiRequestLogs.AsNoTracking()
            .Where(log => log.UserId == state.Owner && logIds.Contains(log.Id))
            .ToDictionaryAsync(log => log.Id, ct);
        return evidence.Items.Where(item =>
        {
            var step = state.Steps.Single(step => step.Key == item.StepKey);
            return step.Current.LogId == item.LogId &&
                   logs.TryGetValue(item.LogId, out var log) &&
                   log.Status == "succeeded" &&
                   log.ResponseText == item.Text &&
                   log.OutputHash == Digest(item.Text) &&
                   step.Current.ResultSha256 == log.OutputHash;
        }).ToArray();
    }

    private async Task<NoteDerivedReceiptContext> LoadReceiptContextAsync(
        NoteDerivedTaskState state, CancellationToken ct)
    {
        NoteAsrState? asr = null;
        if (state.Request.AsrTaskId is { } asrTaskId)
        {
            try { asr = await asrTasks.ReadAsync(state.Owner, asrTaskId, ct); }
            catch (DomainException) { }
        }

        var logIds = state.Steps.Where(x => x.Current.LogId.HasValue)
            .Select(x => x.Current.LogId!.Value)
            .Concat(state.Plan.Input.Transcripts.Where(x => x.LogId.HasValue)
                .Select(x => x.LogId!.Value))
            .Distinct()
            .ToArray();
        var requestIds = state.Steps.Select(x => x.Current.RequestId)
            .Concat(asr?.Steps.Select(x => x.Current.RequestId) ?? [])
            .Where(x => x != Guid.Empty)
            .Distinct()
            .ToArray();

        var logs = new List<AiRequestLogEntity>();
        if (logIds.Length > 0)
            logs.AddRange(await db.AiRequestLogs.AsNoTracking()
                .Where(x => x.UserId == state.Owner && logIds.Contains(x.Id))
                .ToListAsync(ct));
        if (requestIds.Length > 0)
            logs.AddRange(await db.AiRequestLogs.AsNoTracking()
                .Where(x => x.UserId == state.Owner && x.ClientRequestId.HasValue &&
                    requestIds.Contains(x.ClientRequestId.Value))
                .ToListAsync(ct));
        var distinctLogs = logs.DistinctBy(x => x.Id).ToArray();
        var logsById = distinctLogs.ToDictionary(x => x.Id);
        var logsByRequestId = distinctLogs
            .Where(x => x.ClientRequestId.HasValue)
            .GroupBy(x => x.ClientRequestId!.Value)
            .ToDictionary(x => x.Key, x => (IReadOnlyList<AiRequestLogEntity>)x
                .OrderBy(row => row.Id).ToArray());

        var allLogIds = distinctLogs.Select(x => x.Id).ToArray();
        var audioByLogId = allLogIds.Length == 0
            ? new Dictionary<Guid, AiCallAudioEntity>()
            : (await db.AiCallAudio.AsNoTracking()
                .Where(x => allLogIds.Contains(x.LogId))
                .ToListAsync(ct))
                .GroupBy(x => x.LogId)
                .ToDictionary(x => x.Key, x => x.OrderBy(row => row.Id).First());

        var versionsByStep = new Dictionary<string, NoteDerivedVersionDto>(StringComparer.Ordinal);
        foreach (var step in state.Steps.Where(x =>
                     x.Kind is NoteDerivedStepKind.RecordSynthesis or
                         NoteDerivedStepKind.AnalysisSynthesis))
        {
            var artifactId = step.Kind == NoteDerivedStepKind.RecordSynthesis
                ? state.CompleteRecordArtifactId
                : state.IndependentAnalysisArtifactId;
            if (artifactId == Guid.Empty || step.Current.RequestId == Guid.Empty) continue;
            var artifactKind = step.Kind == NoteDerivedStepKind.RecordSynthesis
                ? NoteDerivedArtifactKind.CompleteRecord
                : NoteDerivedArtifactKind.IndependentAnalysis;
            var versionId = VersionId(state.Request.TaskId, step.Current.RequestId, artifactKind);
            try
            {
                versionsByStep[step.Key] =
                    await tasks.GetVersionAsync(state.Owner, artifactId, versionId, ct);
            }
            catch (DomainException) { }
        }

        var attempt = asr?.AttemptId is { } attemptId
            ? await db.NoteAsrAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == state.Owner, ct)
            : null;
        var asrModel = asr?.Request.Consent is { } consent
            ? await db.AiModelProfiles.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == consent.ModelId, ct)
            : null;
        var accepted = attempt is null || asr is null
            ? new Dictionary<int, NoteAsrSegmentEvidenceEntity>()
            : await NoteAsrAcceptedEvidence.LoadAsync(db, state.Owner, attempt, asr, ct);
        return new(logsById, logsByRequestId, versionsByStep, audioByLogId, asr, attempt,
            asrModel, accepted);
    }

    private static NoteDerivedStepState? ReadyStep(NoteDerivedTaskState state)
    {
        var running = state.Steps.FirstOrDefault(x => x.Current.Status == "Running");
        if (running is not null) return running;
        if (state.StopRequested) return null;
        return state.Steps.FirstOrDefault(candidate => candidate.Current.Status == "Queued" &&
            candidate.DependsOn.All(key => state.Steps.Any(step =>
                step.Key == key && step.Current.Status == "Succeeded")));
    }

    private async Task<PreparedCall> PrepareAsync(NoteDerivedTaskState state, NoteDerivedStepState step,
        CancellationToken ct)
    {
        var source = await ValidateSourcesAsync(state, ct);
        if (source.Issues.Count > 0)
            return PreparedCall.Failed(source.Issues[0]);

        if (step.Kind == NoteDerivedStepKind.ImageEvidence)
        {
            if (step.Images.Count is < 1 or > NoteDerivedLimits.MaxImagesPerVisionCall)
                return PreparedCall.Failed(Issue("vision_batch_invalid",
                    "视觉批次必须包含 1-4 张图片；不自动拆分或截断", step.Key));
            if (step.Images.Sum(x => x.SizeBytes) > NoteDerivedLimits.MaxVisionCallBytes)
                return PreparedCall.Failed(Issue("vision_batch_too_large",
                    "视觉批次合计超过 8MiB；不压缩、不转码、不截断", step.Key));

            var images = new List<AiVisionImageRequest>(step.Images.Count);
            foreach (var image in step.Images.OrderBy(x => x.Ordinal))
            {
                byte[] bytes;
                try { bytes = await materials.ReadImageBytesAsync(state.Owner, state.Request.VersionId,
                    image.FileIndex, ct); }
                catch (DomainException error)
                {
                    return PreparedCall.Failed(Issue(error.ErrorCode == 41301 ? "image_size_limit" :
                        error.ErrorCode == 40901 ? "image_changed" : "image_unreadable",
                        error.Message, step.Key, image.Path));
                }
                if (bytes.Length != image.SizeBytes || Digest(bytes) != image.Sha256)
                    return PreparedCall.Failed(Issue("image_changed",
                        "图片实际字节与固定材料摘要不一致，未发送", step.Key, image.Path));
                images.Add(new(NoteDerivedPrompts.ImageName(image), image.ContentType,
                    Convert.ToBase64String(bytes)));
            }
            var prompt = NoteDerivedPrompts.ImageEvidence(step.Key, step.Images);
            if (prompt.Length > NoteDerivedLimits.MaxSynthesisInputChars)
                return PreparedCall.Failed(Issue("vision_prompt_too_large",
                    "视觉提示超过 SDK 实际输入上限；未截断且不会发送", step.Key));
            return PreparedCall.Vision(prompt, images, prompt.Length);
        }

        var evidence = await LoadEvidenceAsync(state, ct);
        if (evidence.Issue is not null) return PreparedCall.Failed(evidence.Issue);
        if (step.Kind == NoteDerivedStepKind.RecordSynthesis)
        {
            var coverage = await BuildCoverageAsync(state, ct);
            if (!coverage.Coverage.Complete)
                return PreparedCall.Failed(Issue("record_coverage_incomplete",
                    "完整记录只能在全部 Markdown、ASR、照片和手写预览覆盖齐备后生成", step.Key));
            var prompt = NoteDerivedPrompts.Record(state.Plan.Input, evidence.Items);
            if (prompt.Length > NoteDerivedLimits.MaxSynthesisInputChars)
                return PreparedCall.Failed(Issue("record_input_too_large",
                    $"完整记录输入 {prompt.Length} 字符，超过 SDK 实际上限 {NoteDerivedLimits.MaxSynthesisInputChars}；未截断且不会发送",
                    step.Key));
            var audio = await LoadAudioContextAsync(state, step.Key, ct);
            if (audio.Issue is not null) return PreparedCall.Failed(audio.Issue);
            return PreparedCall.Text(prompt, prompt.Length, audio.Items);
        }

        var record = state.Steps.Single(x => x.Kind == NoteDerivedStepKind.RecordSynthesis);
        if (record.Current.Status != "Succeeded" || record.Current.LogId is null)
            return PreparedCall.Failed(Issue("record_version_missing",
                "独立分析必须引用已生成的完整记录版本", step.Key));
        var recordVersionId = VersionId(state.Request.TaskId, record.Current.RequestId,
            NoteDerivedArtifactKind.CompleteRecord);
        NoteDerivedVersionDto recordVersion;
        try
        {
            recordVersion = await tasks.GetVersionAsync(state.Owner,
                state.CompleteRecordArtifactId, recordVersionId, ct);
        }
        catch (DomainException)
        {
            return PreparedCall.Failed(Issue("record_version_missing",
                "完整记录的具体版本尚不可读，独立分析未发送", step.Key));
        }
        if (recordVersion.Kind != NoteDerivedArtifactKind.CompleteRecord ||
            recordVersion.GenerationTaskId != state.Request.TaskId ||
            recordVersion.SourceVersionId != state.Request.VersionId ||
            recordVersion.InputSha256 != state.InputSha256 ||
            recordVersion.ManifestSha256 != state.ManifestSha256 ||
            recordVersion.AiCallLogId != record.Current.LogId ||
            string.IsNullOrWhiteSpace(recordVersion.ContentMarkdown))
            return PreparedCall.Failed(Issue("record_version_invalid",
                "完整记录具体版本的身份、来源或正文校验失败，独立分析未发送", step.Key));
        var analysis = NoteDerivedPrompts.Analysis(state.Plan.Input, recordVersionId,
            recordVersion.ContentMarkdown, evidence.Items);
        if (analysis.Length > NoteDerivedLimits.MaxSynthesisInputChars)
            return PreparedCall.Failed(Issue("analysis_input_too_large",
                $"独立分析输入 {analysis.Length} 字符，超过 SDK 实际上限 {NoteDerivedLimits.MaxSynthesisInputChars}；未截断且不会发送",
                step.Key));
        var audioContext = await LoadAudioContextAsync(state, step.Key, ct);
        if (audioContext.Issue is not null) return PreparedCall.Failed(audioContext.Issue);
        return PreparedCall.Text(analysis, analysis.Length, audioContext.Items);
    }

    private async Task<AudioCheck> LoadAudioContextAsync(NoteDerivedTaskState state, string stepKey,
        CancellationToken ct)
    {
        var planned = state.Plan.Input.Audio;
        if (planned.Count == 0) return new([], null);
        var denied = await AudioContextDeniedAsync(state, stepKey, ct);
        if (denied is not null) return new([], denied);

        var items = new List<AiAudioContextInput>(planned.Count);
        long total = 0;
        foreach (var audio in planned.OrderBy(x => x.Ordinal))
        {
            byte[] bytes;
            try
            {
                bytes = await materials.ReadAudioSliceAsync(state.Owner, state.Request.VersionId,
                    audio.FileIndex, audio.SourceOffsetSamples, audio.Samples, ct,
                    NoteDerivedAudioContext.MaxSamplesPerSlice);
            }
            catch (DomainException error)
            {
                return new([], Issue("audio_context_unreadable",
                    "无法读取固定原始录音片段，未发送音频上下文：" + error.Message,
                    stepKey, audio.Path));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or
                UnauthorizedAccessException)
            {
                return new([], Issue("audio_context_unreadable",
                    "无法读取固定原始录音片段，未发送音频上下文", stepKey, audio.Path));
            }
            if (bytes.Length != audio.SizeBytes)
                return new([], Issue("audio_context_changed",
                    "固定原始录音片段实际大小与计划不一致，未发送音频上下文",
                    stepKey, audio.Path));
            var digest = Digest(bytes);
            total = checked(total + bytes.Length);
            if (total > NoteDerivedAudioContext.MaxBytes)
                return new([], Issue("audio_context_too_large",
                    $"原始录音上下文合计 {total} 字节，超过单次 {NoteDerivedAudioContext.MaxBytes} 字节上限；未截断、未发送",
                    stepKey, audio.Path));
            items.Add(new AiAudioContextInput(audio.Name, "audio/wav", audio.SourceSha256,
                digest, bytes.Length, state.Owner, state.NoteId, state.Request.VersionId,
                audio.RecordingId, audio.RecordingSegment, audio.ChunkIndex, audio.FileIndex,
                audio.SourceOffsetSamples, audio.Samples, audio.Path, bytes));
        }
        return new(items, null);
    }

    private async Task<NoteDerivedIssueDto?> AudioContextDeniedAsync(NoteDerivedTaskState state,
        string stepKey, CancellationToken ct)
    {
        var configured = audioContext.Value;
        if (configured.ModelIds.Length == 0 && configured.ModelNames.Length == 0)
            return Issue("audio_context_not_allowed",
                "当前服务端未授权该派生模型接收原始录音；未发送音频上下文", stepKey);
        var modelId = state.Request.Consent.ModelId;
        var profile = await db.AiModelProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == modelId, ct);
        if (profile is null || !configured.IsAllowed(profile.Id, profile.Model, profile.Name))
            return Issue("audio_context_not_allowed",
                "派生模型已不在服务端原始录音白名单；未发送音频上下文", stepKey);
        return null;
    }

    private async Task<AiTextCallResultDto> SendAsync(Guid owner, NoteDerivedTaskState state,
        NoteDerivedStepState step, PreparedCall prepared, Guid requestId, CancellationToken ct)
    {
        var consent = state.Request.Consent;
        if (step.Kind == NoteDerivedStepKind.ImageEvidence)
        {
            var request = new AiVisionCallRequest(requestId, owner, prepared.Prompt!, prepared.Images.Count,
                prepared.Images, new(consent.ModelId, consent.ModelRevision, consent.Endpoint, consent.Confirmed),
                ModelId: consent.ModelId);
            return await calls.CallVisionForOwnerAsync(owner, request, NoteDerivedPrompts.SourceObjectType,
                state.Request.TaskId.ToString("D"), NoteDerivedPrompts.VisionPurpose, ct);
        }
        var text = new AiTextCallRequest(requestId, owner, prepared.Prompt!, ModelId: consent.ModelId);
        var purpose = step.Kind == NoteDerivedStepKind.RecordSynthesis
            ? NoteDerivedPrompts.RecordPurpose : NoteDerivedPrompts.AnalysisPurpose;
        var destination = new AiVisionDestinationConsent(consent.ModelId, consent.ModelRevision,
            consent.Endpoint, consent.Confirmed);
        return prepared.Audio.Count > 0
            ? await calls.CallWithAudioForOwnerAsync(owner, text, prepared.Audio, destination,
                NoteDerivedPrompts.SourceObjectType, state.Request.TaskId.ToString("D"), purpose, ct)
            : await calls.CallForOwnerAsync(owner, text, destination,
                NoteDerivedPrompts.SourceObjectType, state.Request.TaskId.ToString("D"), purpose, ct);
    }

    private async Task<bool> ApplyResultAsync(Guid owner, Guid taskId, string stepKey, Guid requestId,
        AiTextCallResultDto result, Pim.Infrastructure.Data.Entities.AiRequestLogEntity? receipt,
        CancellationToken ct)
    {
        var state = await tasks.ReadTaskAsync(owner, taskId, ct);
        var step = state.Steps.Single(x => x.Key == stepKey);
        if (step.Current.RequestId != requestId)
            throw new InvalidDataException("Derived attempt changed while applying its result");

        if (result.Status == AiRequestStatus.Succeeded)
        {
            if (receipt is null || receipt.Status != "succeeded")
            {
                await StopWithIssueAsync(owner, taskId, stepKey, "ai_receipt_missing",
                    "成功结果缺少可核验的真实回执", "Unknown", ct);
                return false;
            }
            if (string.IsNullOrWhiteSpace(result.ResponseText))
            {
                await StopWithIssueAsync(owner, taskId, stepKey, "ai_output_empty",
                    "模型成功回执没有可用正文；未生成派生版本", "Failed", ct);
                return false;
            }
            if (step.Kind == NoteDerivedStepKind.ImageEvidence &&
                result.ResponseText.Length > NoteDerivedLimits.MaxEvidenceCharsPerStep)
            {
                await StopWithIssueAsync(owner, taskId, stepKey, "vision_evidence_too_large",
                    $"视觉证据 {result.ResponseText.Length} 字符，超过单步上限 {NoteDerivedLimits.MaxEvidenceCharsPerStep}；未截断",
                    "Blocked", ct);
                return false;
            }
            if (step.Kind is not NoteDerivedStepKind.ImageEvidence &&
                result.ResponseText.Length > NoteDerivedLimits.MaxDerivedContentCharacters)
            {
                await StopWithIssueAsync(owner, taskId, stepKey, "derived_content_too_large",
                    $"模型输出 {result.ResponseText.Length} 字符，超过派生产物上限 {NoteDerivedLimits.MaxDerivedContentCharacters}；未截断",
                    "Blocked", ct);
                return false;
            }

            if (step.Kind == NoteDerivedStepKind.ImageEvidence)
            {
                var actual = await ReadActualImagesAsync(state, ct, receipt.Id);
                if (actual.Issues.Count > 0)
                {
                    await StopWithIssueAsync(owner, taskId, stepKey, actual.Issues[0].Code,
                        actual.Issues[0].Message, "Failed", ct);
                    return false;
                }
                if (!BatchMatchesExactly(step, receipt.Id, actual.Images))
                {
                    await StopWithIssueAsync(owner, taskId, stepKey, "vision_evidence_missing",
                        "视觉调用成功回执缺少完整的实际 AiCallImages；不按计划或清单伪造覆盖", "Failed", ct);
                    return false;
                }
            }
            else
            {
                var coverage = await BuildCoverageAsync(state, ct, stepKey);
                if (!coverage.Coverage.Complete)
                {
                    await StopWithIssueAsync(owner, taskId, stepKey, "synthesis_coverage_incomplete",
                        "材料覆盖尚未齐备，模型输出只保留为检查点，不发布为完整版本", "Blocked", ct);
                    return false;
                }
                await AppendVersionAsync(state, step, receipt, result.ResponseText, coverage.Coverage, ct);
            }

            await tasks.UpdateTaskAsync(owner, taskId, current =>
            {
                var stored = current.Steps.Single(x => x.Key == stepKey);
                if (stored.Current.RequestId != requestId)
                    throw new InvalidDataException("Derived attempt changed while recording success");
                stored.Current.LogId = receipt.Id;
                stored.Current.Status = "Succeeded";
                stored.Current.ErrorCode = null;
                stored.Current.ErrorMessage = null;
                stored.Current.ResultSha256 = Digest(result.ResponseText);
            }, ct);
            var latest = await tasks.ReadTaskAsync(owner, taskId, ct);
            var coverageAfter = await BuildCoverageAsync(latest, ct);
            await tasks.UpdateTaskAsync(owner, taskId, current =>
            {
                current.Coverage = coverageAfter.Coverage;
                current.Issues = coverageAfter.Coverage.Issues.ToList();
            }, ct);
            return true;
        }

        var status = result.Status switch
        {
            AiRequestStatus.Running => "Running",
            AiRequestStatus.Blocked => "Blocked",
            AiRequestStatus.Cancelled => "Cancelled",
            AiRequestStatus.Incomplete or AiRequestStatus.TimedOut => "Unknown",
            _ => "Failed"
        };
        var unknown = status == "Unknown";
        await StopWithIssueAsync(owner, taskId, stepKey,
            unknown ? "ai_outcome_unknown" : "ai_call_failed",
            unknown
                ? "调用结果未确认；不会自动重发，请显式确认可能重复收费后重试"
                : result.ErrorMessage ?? "模型调用失败",
            status, ct, result.LogId);
        return false;
    }

    private async Task AppendVersionAsync(NoteDerivedTaskState state, NoteDerivedStepState step,
        Pim.Infrastructure.Data.Entities.AiRequestLogEntity receipt, string content,
        NoteDerivedCoverageDto coverage, CancellationToken ct)
    {
        var kind = step.Kind == NoteDerivedStepKind.RecordSynthesis
            ? NoteDerivedArtifactKind.CompleteRecord : NoteDerivedArtifactKind.IndependentAnalysis;
        var artifactId = kind == NoteDerivedArtifactKind.CompleteRecord
            ? state.CompleteRecordArtifactId : state.IndependentAnalysisArtifactId;
        var artifact = await tasks.GetArtifactAsync(state.Owner, artifactId, ct);
        Guid? recordVersion = null;
        if (kind == NoteDerivedArtifactKind.IndependentAnalysis)
        {
            var record = state.Steps.Single(x => x.Kind == NoteDerivedStepKind.RecordSynthesis);
            if (record.Current.Status != "Succeeded" || record.Current.LogId is null)
                throw new DomainException(40901, "完整记录版本尚未成功，独立分析不能发布");
            recordVersion = VersionId(state.Request.TaskId, record.Current.RequestId,
                NoteDerivedArtifactKind.CompleteRecord);
        }
        var draft = new NoteDerivedVersionDraft(
            VersionId(state.Request.TaskId, step.Current.RequestId, kind),
            kind,
            artifact.HeadVersionId,
            recordVersion,
            state.Request.VersionId,
            state.Request.TaskId,
            content,
            state.InputSha256,
            state.ManifestSha256,
            state.Plan.PlanVersion,
            NoteDerivedPrompts.PromptVersion,
            receipt.Id,
            state.Request.Consent.ModelId,
            state.Request.Consent.ModelRevision,
            state.Request.Consent.Endpoint,
            coverage);
        // AppendGenerated only creates a candidate; the store never advances the human head here.
        _ = await tasks.AppendGeneratedAsync(state.Owner, artifactId, draft, ct);
    }

    private async Task<SourceCheck> ValidateSourcesAsync(NoteDerivedTaskState state, CancellationToken ct)
    {
        var issues = new List<NoteDerivedIssueDto>();
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == state.Owner && x.IsActive, ct))
            issues.Add(Issue("owner_inactive", "发起账号已停用，派生任务未发送"));

        var consent = state.Request.Consent;
        var profile = await db.AiModelProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == consent.ModelId, ct);
        var runtimeEnabled = await db.AiModelRuntime.AsNoTracking().AnyAsync(x => x.Enabled, ct);
        var required = state.Plan.Input.Images.Count > 0 ? 3 : 1;
        if (consent.Confirmed != true || !runtimeEnabled || profile is null || !profile.Enabled ||
            (profile.Capabilities & required) != required || profile.Capabilities == 4)
            issues.Add(Issue("destination_unavailable", "生成模型、能力或 SDK 运行配置当前不可用"));
        else if (consent.ModelRevision != profile.Revision ||
            !string.Equals(consent.Endpoint, profile.BaseUrl, StringComparison.Ordinal))
            issues.Add(Issue("destination_changed", "生成模型 revision 或目标地址已变化；未发送"));

        NoteMaterialVersionDto version;
        try { version = await materials.GetAsync(state.Owner, state.Request.VersionId, ct); }
        catch (DomainException error)
        {
            issues.Add(Issue("material_unavailable", error.Message));
            return new(issues, new HashSet<Guid>());
        }
        if (NoteMaterialManifestValidator.Hash(version.InputJson) != state.InputSha256 ||
            NoteMaterialManifestValidator.Hash(version.ManifestJson) != state.ManifestSha256)
            issues.Add(Issue("material_changed", "固定材料在任务创建后发生变化；未发送"));

        var transcripts = await ValidateTranscriptsAsync(state, ct);
        issues.AddRange(transcripts.Issues);
        return new(NoteDerivedCoverage.DistinctIssues(issues), transcripts.CompletedLogIds);
    }

    private async Task<TranscriptCheck> ValidateTranscriptsAsync(NoteDerivedTaskState state,
        CancellationToken ct)
    {
        var issues = new List<NoteDerivedIssueDto>();
        var completed = new HashSet<Guid>();
        if (state.Plan.Input.Transcripts.Count == 0)
        {
            if (state.Plan.Input.Audio.Count == 0 &&
                (state.Request.AsrTaskId is not null ||
                 state.Plan.Input.AsrTaskId is not null))
                issues.Add(Issue("asr_transcripts_missing",
                    "材料绑定了 ASR 但固定派生快照没有任何成功转写；已阻断，不会以空转写继续"));
            return new(completed, issues);
        }
        if (state.Request.AsrTaskId is null)
        {
            issues.Add(Issue("asr_required", "材料包含录音但派生任务未绑定 ASR 任务"));
            return new(completed, issues);
        }

        NoteAsrState asr;
        try { asr = await asrTasks.ReadAsync(state.Owner, state.Request.AsrTaskId.Value, ct); }
        catch (DomainException error)
        {
            issues.Add(Issue("asr_missing", error.Message));
            return new(completed, issues);
        }
        if (asr.Request.ExpectedUserId != state.Owner ||
            asr.Request.VersionId != state.Request.VersionId ||
            asr.InputSha256 != state.InputSha256 || asr.ManifestSha256 != state.ManifestSha256)
            issues.Add(Issue("asr_source_mismatch", "ASR 任务不属于同一 owner、材料版本或固定摘要"));

        var bySegment = asr.Steps.ToDictionary(x => x.Index);
        var logIds = state.Plan.Input.Transcripts.Where(x => x.LogId.HasValue).Select(x => x.LogId!.Value).ToArray();
        var receipts = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.UserId == state.Owner && logIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, ct);
        var proofAttempt = asr.AttemptId is { } currentAttemptId
            ? await db.NoteAsrAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == currentAttemptId && x.OwnerId == state.Owner, ct)
            : null;
        var acceptedEvidence = proofAttempt is null
            ? []
            : await NoteAsrAcceptedEvidence.LoadAsync(db, state.Owner, proofAttempt, asr, ct);
        foreach (var transcript in state.Plan.Input.Transcripts.OrderBy(x => x.Ordinal))
        {
            if (!bySegment.TryGetValue(transcript.AsrSegmentIndex, out var slice) ||
                slice.RecordingId != transcript.RecordingId ||
                slice.RecordingSegment != transcript.RecordingSegment ||
                slice.ChunkIndex != transcript.ChunkIndex ||
                slice.FileIndex != transcript.SourceFileIndex || slice.Path != transcript.SourcePath ||
                slice.Sha256 != transcript.SourceSha256 ||
                slice.SourceOffset != transcript.SourceOffsetSamples ||
                slice.Samples != transcript.Samples)
            {
                issues.Add(Issue("asr_receipt_mismatch",
                    "ASR 片段 owner、版本、来源、摘要或覆盖范围不一致",
                    stepKey: $"asr:{transcript.Ordinal + 1:D5}"));
                continue;
            }
            if (transcript.EvidenceId is { } evidenceId)
            {
                if (!acceptedEvidence.TryGetValue(transcript.AsrSegmentIndex, out var proof) ||
                    proof.Id != evidenceId || proof.AttemptId != asr.AttemptId ||
                    proof.RecordingId != transcript.RecordingId ||
                    proof.RecordingSegment != transcript.RecordingSegment ||
                    proof.ChunkIndex != transcript.ChunkIndex ||
                    proof.SourceFileIndex != transcript.SourceFileIndex ||
                    proof.SourceSha256 != transcript.SourceSha256 ||
                    proof.SourceOffsetSamples != transcript.SourceOffsetSamples ||
                    proof.Samples != transcript.Samples ||
                    !string.Equals(proof.ResultText, transcript.Text, StringComparison.Ordinal) ||
                    !string.Equals(proof.ProviderHandle, transcript.ProviderHandle, StringComparison.Ordinal) ||
                    !string.Equals(proof.ReceiptKind, transcript.ReceiptKind, StringComparison.Ordinal))
                {
                    issues.Add(Issue("asr_evidence_mismatch",
                        "本地/Batch 分片证据 owner、attempt、来源、覆盖或结果不一致",
                        stepKey: $"asr:{transcript.Ordinal + 1:D5}"));
                    continue;
                }
                completed.Add(proof.Id);
                continue;
            }
            if (transcript.LogId is not { } logId || slice.Current.LogId != logId ||
                !receipts.TryGetValue(logId, out var receipt) ||
                receipt.ClientRequestId != slice.Current.RequestId ||
                receipt.Purpose != "ai.asr-call" ||
                receipt.SourceObjectType != "native-note-asr-task" ||
                receipt.SourceObjectId != state.Request.AsrTaskId.Value.ToString("D") ||
                receipt.Status != "succeeded" ||
                !string.Equals(receipt.ResponseText, transcript.Text, StringComparison.Ordinal))
            {
                issues.Add(Issue("asr_receipt_mismatch",
                    "ASR 片段 owner、版本、来源、摘要、尝试或成功回执不一致",
                    stepKey: $"asr:{transcript.Ordinal + 1:D5}"));
                continue;
            }
            completed.Add(logId);
        }
        var successful = asr.Steps.Where(x => x.Current.Status == "Succeeded").ToArray();
        if (successful.Length != state.Plan.Input.Transcripts.Count ||
            successful.Any(step => state.Plan.Input.Transcripts.All(x =>
                x.LogId != step.Current.LogId && x.EvidenceId != step.Current.EvidenceId)))
            issues.Add(Issue("asr_success_omitted", "ASR 中存在未纳入固定快照的成功片段"));
        return new(completed, issues);
    }

    private async Task<CoverageCheck> BuildCoverageAsync(NoteDerivedTaskState state, CancellationToken ct,
        string? successfulStepKey = null)
    {
        var transcripts = await ValidateTranscriptsAsync(state, ct);
        var issues = new List<NoteDerivedIssueDto>(state.Plan.InitialCoverage.Issues);
        issues.AddRange(transcripts.Issues);
        foreach (var step in state.Steps.Where(x => x.Key != successfulStepKey &&
            (x.Current.Status is "Failed" or "Unknown" or "Blocked")))
        {
            issues.Add(Issue("step_" + step.Current.Status.ToLowerInvariant(),
                step.Current.ErrorMessage ?? "派生步骤未成功", stepKey: step.Key));
        }
        var actual = await ReadActualImagesAsync(state, ct);
        issues.AddRange(actual.Issues);
        var planned = state.Plan.Steps.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var states = state.Steps.ToDictionary(x => x.Key, StringComparer.Ordinal);
        return new(NoteDerivedCoverage.Reconcile(state.Plan.Input, planned, states, actual.Images,
            transcripts.CompletedLogIds, NoteDerivedCoverage.DistinctIssues(issues)));
    }

    private async Task<ActualImageCheck> ReadActualImagesAsync(NoteDerivedTaskState state,
        CancellationToken ct, Guid? pendingLogId = null)
    {
        var stepLogIds = state.Steps.Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence &&
                x.Current.LogId is not null)
            .Select(x => x.Current.LogId!.Value).ToHashSet();
        if (pendingLogId is { } pending) stepLogIds.Add(pending);
        if (stepLogIds.Count == 0) return new([], []);
        var logs = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.UserId == state.Owner && stepLogIds.Contains(x.Id) &&
                x.Purpose == NoteDerivedPrompts.VisionPurpose &&
                x.SourceObjectType == NoteDerivedPrompts.SourceObjectType &&
                x.SourceObjectId == state.Request.TaskId.ToString("D") && x.Status == "succeeded")
            .ToListAsync(ct);
        var issues = new List<NoteDerivedIssueDto>();
        var verifiedLogIds = new HashSet<Guid>();
        foreach (var log in logs)
        {
            var step = state.Steps.SingleOrDefault(x => x.Current.LogId == log.Id);
            if (step is not null && log.ClientRequestId != step.Current.RequestId)
                issues.Add(Issue("vision_receipt_mismatch",
                    "视觉日志的请求身份与当前步骤尝试不一致", stepKey: step.Key));
            else if (!CompleteVisionWireMetadata(log.MetadataJson))
                issues.Add(Issue("vision_wire_incomplete",
                    "视觉成功回执缺少 providerAttempted、requestBodyCaptured、responseBodyComplete 或 imageInputsStored 证据",
                    stepKey: step?.Key));
            else verifiedLogIds.Add(log.Id);
        }
        foreach (var expectedLogId in stepLogIds.Where(id => !verifiedLogIds.Contains(id)))
        {
            var step = state.Steps.SingleOrDefault(x => x.Current.LogId == expectedLogId);
            if (step is not null)
                issues.Add(Issue("vision_receipt_missing",
                    "当前视觉步骤的成功日志不可读或缺少完整 wire 证据", stepKey: step.Key));
        }
        if (verifiedLogIds.Count == 0) return new([], NoteDerivedCoverage.DistinctIssues(issues));
        var rows = await db.AiCallImages.AsNoTracking()
            .Where(x => verifiedLogIds.Contains(x.LogId))
            .OrderBy(x => x.LogId).ThenBy(x => x.Index)
            .Select(x => new NoteDerivedActualImage(x.LogId, x.Index, x.Name, x.ContentType,
                x.SizeBytes, x.Sha256, x.ObjectKey != null && x.ProviderKey != null))
            .ToListAsync(ct);
        if (rows.Any(x => !x.Stored))
            issues.Add(Issue("vision_image_not_stored",
                "AiCallImages 存在未持久化的原图对象，不能计入覆盖"));
        return new(rows, NoteDerivedCoverage.DistinctIssues(issues));
    }

    private static bool BatchMatchesExactly(NoteDerivedStepState step, Guid logId,
        IReadOnlyList<NoteDerivedActualImage> actual)
    {
        var expected = step.Images.OrderBy(x => x.Ordinal).ToArray();
        var rows = actual.Where(x => x.LogId == logId).OrderBy(x => x.Index).ToArray();
        if (rows.Length != expected.Length) return false;
        for (var index = 0; index < expected.Length; index++)
        {
            var row = rows[index];
            var image = expected[index];
            if (row.Index != index || !row.Stored ||
                row.Name != NoteDerivedPrompts.ImageName(image) ||
                row.Sha256 != image.Sha256 || row.SizeBytes != image.SizeBytes ||
                row.ContentType != image.ContentType) return false;
        }
        return true;
    }

    private static bool CompleteVisionWireMetadata(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            return Flag(root, "providerAttempted") && Flag(root, "requestBodyCaptured") &&
                Flag(root, "responseBodyComplete") && Flag(root, "imageInputsStored");
        }
        catch (System.Text.Json.JsonException) { return false; }

        static bool Flag(System.Text.Json.JsonElement root, string name) =>
            root.TryGetProperty(name, out var item) &&
            item.ValueKind == System.Text.Json.JsonValueKind.True;
    }

    private async Task<EvidenceCheck> LoadEvidenceAsync(NoteDerivedTaskState state, CancellationToken ct)
    {
        var issues = new List<NoteDerivedIssueDto>();
        var items = new List<NoteDerivedEvidence>();
        var actual = await ReadActualImagesAsync(state, ct);
        issues.AddRange(actual.Issues);
        var vision = state.Steps.Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence).ToArray();
        var logIds = vision.Where(x => x.Current.Status == "Succeeded" && x.Current.LogId is not null)
            .Select(x => x.Current.LogId!.Value).ToArray();
        var receipts = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.UserId == state.Owner && logIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, ct);
        foreach (var step in vision)
        {
            if (step.Current.Status != "Succeeded" || step.Current.LogId is not { } logId ||
                !receipts.TryGetValue(logId, out var receipt) ||
                receipt.Status != "succeeded" || string.IsNullOrWhiteSpace(receipt.ResponseText) ||
                !BatchMatchesExactly(step, logId, actual.Images))
            {
                issues.Add(Issue("vision_evidence_missing", "图片批次缺少成功回执正文", stepKey: step.Key));
                continue;
            }
            if (receipt.ResponseText.Length > NoteDerivedLimits.MaxEvidenceCharsPerStep)
            {
                issues.Add(Issue("vision_evidence_too_large",
                    "图片证据超过单步字符上限；未截断", stepKey: step.Key));
                continue;
            }
            items.Add(new(step.Key, receipt.Id, receipt.ResponseText, step.Images));
        }
        return issues.Count == 0 ? new(items, null) : new(items, issues[0]);
    }

    private async Task<Pim.Infrastructure.Data.Entities.AiRequestLogEntity?> FindReceiptAsync(
        Guid owner, Guid requestId, CancellationToken ct) =>
        await db.AiRequestLogs.AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == owner && x.ClientRequestId == requestId, ct);

    private static bool ReceiptMatches(NoteDerivedStepState step,
        Pim.Infrastructure.Data.Entities.AiRequestLogEntity receipt, NoteDerivedTaskState state,
        out string error)
    {
        var purpose = step.Kind switch
        {
            NoteDerivedStepKind.ImageEvidence => NoteDerivedPrompts.VisionPurpose,
            NoteDerivedStepKind.RecordSynthesis => NoteDerivedPrompts.RecordPurpose,
            _ => NoteDerivedPrompts.AnalysisPurpose
        };
        var consent = state.Request.Consent;
        if (receipt.Purpose == purpose &&
            receipt.SourceObjectType == NoteDerivedPrompts.SourceObjectType &&
            receipt.SourceObjectId == state.Request.TaskId.ToString("D") &&
            receipt.ModelProfileId == consent.ModelId &&
            receipt.ModelRevision == consent.ModelRevision &&
            string.Equals(receipt.ModelEndpoint, consent.Endpoint, StringComparison.Ordinal))
        {
            error = "";
            return true;
        }
        error = "调用请求标识已绑定到其他用途、来源或模型目标；未自动重发";
        return false;
    }

    private async Task<bool> IsStaleWithoutReceiptAsync(NoteDerivedTaskState state,
        NoteDerivedStepState step, CancellationToken ct)
    {
        var timeout = await db.AiModelProfiles.AsNoTracking()
            .Where(x => x.Id == state.Request.Consent.ModelId)
            .Select(x => (int?)x.TimeoutSeconds)
            .SingleOrDefaultAsync(ct);
        var limit = timeout is > 0 ? TimeSpan.FromSeconds(timeout.Value + 60) : UnknownWithoutReceiptAfter;
        return step.Current.Status == "Unknown" || state.UpdatedAt + limit <= DateTimeOffset.UtcNow;
    }

    private async Task StopWithIssueAsync(Guid owner, Guid taskId, string stepKey, string code,
        string message, string status, CancellationToken ct, Guid? logId = null)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await tasks.UpdateTaskAsync(owner, taskId, current =>
        {
            var step = current.Steps.Single(x => x.Key == stepKey);
            if (logId is { } receiptId) step.Current.LogId = receiptId;
            if (status != "Running") step.Current.Status = status;
            step.Current.ErrorCode = code;
            step.Current.ErrorMessage = message;
            if (status is "Failed" or "Unknown" or "Cancelled" or "Blocked")
                foreach (var queued in current.Steps.Where(x => x.Current.Status == "Queued"))
                {
                    queued.Current.Status = "Cancelled";
                    queued.Current.ErrorCode = "upstream_not_succeeded";
                    queued.Current.ErrorMessage = "前序步骤未成功，未发送后续外部调用";
                }
            var issue = new NoteDerivedIssueDto(code, message, StepKey: stepKey);
            var issues = current.Issues.Append(issue)
                .DistinctBy(x => (x.Code, x.Message, x.SourcePath, x.BlockId, x.StepKey)).ToList();
            current.Issues = issues;
            current.Coverage = current.Coverage with { Complete = false, Issues = issues };
            if (status == "Blocked") current.StopRequested = true;
        }, budget.Token);
    }

    private async Task CancelQueuedAfterStopAsync(Guid owner, Guid taskId, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await tasks.UpdateTaskAsync(owner, taskId, current =>
        {
            foreach (var step in current.Steps.Where(x => x.Current.Status == "Queued"))
            {
                step.Current.Status = "Cancelled";
                step.Current.ErrorCode = "stopped_by_user";
                step.Current.ErrorMessage = "任务已停止，此步骤尚未发送";
            }
        }, budget.Token);
    }

    private static Guid VersionId(Guid taskId, Guid requestId, NoteDerivedArtifactKind kind)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{taskId:D}:{requestId:D}:{kind}"));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string Digest(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    private static string Digest(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static NoteDerivedIssueDto Issue(string code, string message, string? stepKey = null,
        string? sourcePath = null) => new(code, message, sourcePath, StepKey: stepKey);

    private sealed record PreparedCall(string? Prompt, IReadOnlyList<AiVisionImageRequest> Images,
        IReadOnlyList<AiAudioContextInput> Audio, int InputCharacters, NoteDerivedIssueDto? Issue)
    {
        internal static PreparedCall Vision(string prompt, IReadOnlyList<AiVisionImageRequest> images,
            int inputCharacters) => new(prompt, images, [], inputCharacters, null);
        internal static PreparedCall Text(string prompt, int inputCharacters,
            IReadOnlyList<AiAudioContextInput>? audio = null) =>
            new(prompt, [], audio ?? [], inputCharacters, null);
        internal static PreparedCall Failed(NoteDerivedIssueDto issue) => new(null, [], [], 0, issue);
    }

    private sealed record SourceCheck(IReadOnlyList<NoteDerivedIssueDto> Issues,
        IReadOnlySet<Guid> CompletedLogIds);
    private sealed record TranscriptCheck(IReadOnlySet<Guid> CompletedLogIds,
        IReadOnlyList<NoteDerivedIssueDto> Issues);
    private sealed record CoverageCheck(NoteDerivedCoverageDto Coverage);
    private sealed record ActualImageCheck(IReadOnlyList<NoteDerivedActualImage> Images,
        IReadOnlyList<NoteDerivedIssueDto> Issues);
    private sealed record EvidenceCheck(IReadOnlyList<NoteDerivedEvidence> Items,
        NoteDerivedIssueDto? Issue);
    private sealed record AudioCheck(IReadOnlyList<AiAudioContextInput> Items,
        NoteDerivedIssueDto? Issue);
}
