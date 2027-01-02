using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Secrets;

namespace Pim.Infrastructure.Notes;

public sealed class NoteDerivedService(
    NoteDerivedStore store,
    NoteDerivedJob job,
    NoteMaterialUploadStore materials,
    NoteAsrTaskStore asrTasks,
    NoteAsrService asr,
    NoteDerivedSnapshotBuilder snapshots,
    PimDbContext db,
    ICurrentUserService user,
    ISecretProtector secrets,
    IConfiguration configuration,
    IOptions<NoteDerivedAudioContextOptions> audioContext,
    IAiModelInputCapabilityResolver inputCapabilities,
    ILogger<NoteDerivedService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private bool _includeDiagnostics;
    private Guid Owner => user.UserId ?? throw new DomainException(40101, "请先登录");
    private bool BackgroundProcessingAvailable => !(bool.TryParse(configuration["DisableHangfire"], out var disabled) && disabled)
        && !string.IsNullOrWhiteSpace(configuration.GetConnectionString("DefaultConnection"));

    public NoteDerivedLimitsDto Limits => NoteDerivedLimits.Describe();

    public Task<NoteDerivedTaskDto> StartAsync(StartNoteDerivedTaskRequest request,
        CancellationToken ct) =>
        StartForOwnerAsync(Owner, request, waitForAsr: false, allowIncompleteAsr: false, ct);

    internal async Task<NoteDerivedTaskDto> StartForOwnerAsync(Guid owner,
        StartNoteDerivedTaskRequest request, bool waitForAsr, bool allowIncompleteAsr,
        CancellationToken ct)
    {
        await RequireActiveOwnerAsync(owner, ct);
        if (request.TaskId == Guid.Empty || request.VersionId == Guid.Empty)
            throw Invalid("派生任务或材料版本标识无效");
        if (request.ExpectedUserId != owner)
            throw new DomainException(40301, "账号已改变，请重新核对材料和目标");
        await materials.EnsureVersionNoteActiveAsync(owner, request.VersionId, ct);
        var version = await materials.GetAsync(owner, request.VersionId, ct);
        if (version.Upload.Phase == "Uploading")
            throw Conflict("请先上传完整固定材料，再生成派生稿");
        request = await ResolveOrganizationAsync(owner, request, version.Upload.NoteId, ct);
        var inputSha = NoteMaterialManifestValidator.Hash(version.InputJson);
        var manifestSha = NoteMaterialManifestValidator.Hash(version.ManifestJson);
        var fingerprint = Fingerprint(request, inputSha, manifestSha);

        try
        {
            var existing = await store.ReadTaskAsync(owner, request.TaskId, ct);
            if (existing.Fingerprint != fingerprint)
                throw Conflict("任务标识已经绑定另一份派生输入，原任务保留");
            var canonical = await store.TryReadInitialForVersionAsync(owner,
                existing.Request.VersionId, ct);
            if (canonical is not null && canonical.Request.TaskId != existing.Request.TaskId)
            {
                if (!NoteDerivedStore.SameInitialRequest(canonical.Request, request))
                    throw Conflict("同一材料版本已有另一条整理任务链；原任务保留");
                return await DescribeAsync(canonical, ct);
            }
            return await DescribeAsync(existing, ct);
        }
        catch (DomainException error) when (error.ErrorCode == 40401)
        {
        }

        var hasImages = version.Upload.Files.Any(x => x.Kind is "Photo" or "InkPreview");
        var hasRecordings = version.Upload.Files.Any(x => x.Kind == "AudioChunk");
        var allowAudioContext = hasRecordings &&
            await AudioContextAllowedAsync(request.Consent, ct);
        var selectedProfile = await ValidateDestinationAsync(request.Consent, hasImages,
            allowAudioContext, ct);
        var built = await snapshots.BuildAsync(owner, version, inputSha, manifestSha,
            request.AsrTaskId, waitForAsr, allowIncompleteAsr, ct, allowAudioContext,
            request.Organization, inputCapabilities.Describe(selectedProfile));
        var snapshot = built.Snapshot;
        var plan = new NoteDerivedPlanner(audioContext.Value).Build(snapshot);
        var state = await store.CreateTaskAsync(owner, request, plan, fingerprint, ct,
            built.AwaitingAsr);
        foreach (var issue in state.Issues)
            logger.LogWarning(
                "Derived task {TaskId} was blocked during initial planning with issue {IssueCode} at step {StepKey}",
                state.Request.TaskId, issue.Code, issue.StepKey);
        return await DescribeAsync(state, ct);
    }

    private async Task<StartNoteDerivedTaskRequest> ResolveOrganizationAsync(Guid owner,
        StartNoteDerivedTaskRequest request, Guid noteId, CancellationToken ct)
    {
        if (request.Organization is not null)
            return ValidateOrganization(request);

        try
        {
            var existing = await store.ReadTaskAsync(owner, request.TaskId, ct);
            if (existing.Request.Organization is not null)
                return request with { Organization = existing.Request.Organization };
            return request;
        }
        catch (DomainException error) when (error.ErrorCode == 40401)
        {
        }

        var preferences = await materials.GetOrganizationPreferencesAsync(owner, noteId, ct);
        return ValidateOrganization(request with
        {
            Organization = new(preferences.Mode, preferences.Instruction)
        });
    }

    private static StartNoteDerivedTaskRequest ValidateOrganization(
        StartNoteDerivedTaskRequest request)
    {
        var organization = request.Organization
            ?? throw new InvalidOperationException("Organization should already be resolved");
        if (!Enum.IsDefined(organization.Mode) || organization.Instruction is null ||
            organization.Instruction.Length > 20000 ||
            organization.Instruction.Any(value => char.IsControl(value) &&
                value != (char)13 && value != (char)10 && value != (char)9))
            throw Invalid("本篇整理方式或补充要求无效");
        return request;
    }

    internal async Task<NoteDerivedGenerationConsent> ResolveDefaultConsentForProcessingAsync(
        Guid owner, NoteMaterialVersionDto version, bool confirmed, CancellationToken ct)
    {
        var runtime = await db.AiModelRuntime.AsNoTracking().SingleOrDefaultAsync(ct);
        if (runtime is null || !runtime.Enabled)
            throw Conflict("AI 服务未启用，无法使用账号默认模型整理笔记");
        var hasImages = version.Upload.Files.Any(x => x.Kind is "Photo" or "InkPreview");
        var modelId = AiPurposeModelResolver.ResolveId(runtime, AiPurpose.NoteOrganization, hasImages);
        if (modelId is not { } selectedModelId)
            throw Conflict("笔记整理默认模型未配置，无法整理笔记");
        var profile = await db.AiModelProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == selectedModelId, ct)
            ?? throw Conflict("笔记整理默认模型不存在，无法整理笔记");
        var hasText = AiModelCapabilityFlags.Has(profile.Capabilities, AiModelCapability.Text);
        var hasAudioUnderstanding =
            AiModelCapabilityFlags.Has(profile.Capabilities, AiModelCapability.AudioUnderstanding);
        if (!hasText || !hasAudioUnderstanding)
            throw Conflict("笔记整理默认模型必须同时声明文本和音频理解能力，请管理员替换或清除用途默认模型");
        if (hasImages && !AiModelCapabilityFlags.Has(profile.Capabilities, AiModelCapability.Vision))
            throw Conflict("笔记整理默认模型未声明视觉能力，无法处理含图片材料；请管理员调整用途默认模型");
        var consent = new NoteDerivedGenerationConsent(profile.Id, profile.Revision,
            profile.BaseUrl, confirmed);
        var hasRecordings = version.Upload.Files.Any(x => x.Kind == "AudioChunk");
        var allowAudioContext = hasRecordings && await AudioContextAllowedAsync(consent, ct);
        await ValidateDestinationAsync(consent, hasImages, allowAudioContext, ct, requireConfirmed: false);
        return consent;
    }

    public async Task<IReadOnlyList<NoteDerivedTaskDto>> ListAsync(Guid? noteId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var states = await materials.FilterReadableTasksAsync(owner,
            await store.ListTasksAsync(owner, noteId, ct), task => task.NoteId, ct);
        var result = new List<NoteDerivedTaskDto>(states.Count);
        foreach (var state in states) result.Add(await DescribeAsync(state, ct));
        return await materials.FilterReadableTasksAsync(owner, result, task => task.NoteId, ct);
    }

    public async Task<NoteDerivedTaskDto> GetAsync(Guid taskId, CancellationToken ct,
        bool includeOwnerIssueDiagnostics = false)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        await job.ReconcileAsync(owner, taskId, ct);
        var task = await DescribeAsync(await store.ReadTaskAsync(owner, taskId, ct), ct,
            includeOwnerIssueDiagnostics);
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, task.NoteId, ct);
        return task;
    }

    public async Task<NoteDerivedTaskReceiptDto> ReceiptAsync(Guid taskId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        await job.ReconcileAsync(owner, taskId, ct);
        var receipt = await job.ReceiptAsync(owner, taskId, ct);
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, receipt.NoteId, ct);
        return NoteResponsePrivacy.RedactReceipt(receipt, _includeDiagnostics);
    }

    public async Task<NoteDerivedStepsDto> StepsAsync(Guid taskId, int offset, int limit, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (offset < 0 || limit is < 1 or > 100)
            throw Invalid("派生步骤分页范围无效，单页最多100步");
        var state = await store.ReadTaskAsync(owner, taskId, ct);
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, state.NoteId, ct);
        var steps = new NoteDerivedStepsDto(state.Steps.Count, offset, state.Steps.Skip(offset).Take(limit)
            .Select(NoteDerivedStore.DescribeStep).ToArray());
        return NoteResponsePrivacy.RedactSteps(steps, _includeDiagnostics);
    }

    public async Task<NoteDerivedTaskDto> StopAsync(Guid taskId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        return await StopForOwnerAsync(owner, taskId, ct);
    }

    internal async Task<NoteDerivedTaskDto> StopForOwnerAsync(Guid owner, Guid taskId,
        CancellationToken ct)
    {
        var state = await store.StopTaskAsync(owner, taskId, ct);
        return await DescribeAsync(state, ct);
    }

    /// <summary>
    /// Clears the stop marker only when the user explicitly resumes processing after a restore.
    /// Queued steps that were cancelled by the stop checkpoint are put back in the queue; failed
    /// steps keep their failure history and remain visible for an explicit retry.
    /// </summary>
    internal async Task<NoteDerivedTaskDto> ResumeForOwnerAsync(Guid owner, Guid taskId,
        CancellationToken ct)
    {
        using var lease = store.TryRunLease(owner, taskId)
            ?? throw Conflict("派生任务仍在执行，请等待原请求核对完成后再继续");
        var before = await store.ReadTaskAsync(owner, taskId, ct);
        await materials.EnsureNoteActiveAsync(owner, before.NoteId, ct);
        if (before.Steps.Any(step => step.Current.Status is "Running" or "Unknown"))
            await job.ReconcileLockedAsync(owner, taskId, ct);
        var state = await store.UpdateCanonicalInitialTaskAsync(owner, taskId,
            before.Request.VersionId, current =>
        {
            if (current.Steps.Any(step => step.Current.Status is "Running" or "Unknown"))
                throw Conflict("派生请求结果尚未确认，请核对原回执后再继续或明确重试");
            current.StopRequested = false;
            foreach (var step in current.Steps.Where(step =>
                         step.Current.Status == "Cancelled" &&
                         step.Current.ErrorCode == "stopped_by_user"))
            {
                // A rejected dispatch can already have a durable cancelled receipt. Reusing
                // that request ID would replay the cancellation instead of sending the step.
                if (step.Current.LogId.HasValue)
                {
                    if (step.Attempts.Count >= 10)
                        throw new DomainException(41301, "单步尝试次数已达10次，原结果保留");
                    step.Attempts.Add(new());
                    continue;
                }
                step.Current.Status = "Queued";
                step.Current.ErrorCode = null;
                step.Current.ErrorMessage = null;
            }
        }, ct);
        return await DescribeAsync(state, ct);
    }

    public async Task<NoteDerivedTaskDto> RetryAsync(Guid taskId, RetryNoteDerivedTaskRequest request,
        CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (request.ExpectedUserId != owner)
            throw new DomainException(40301, "账号已改变，请重新核对");
        if (request.RetryId == Guid.Empty || request.Consent?.Confirmed != true ||
            !request.AcknowledgePossibleDuplicateCharge ||
            request.StepKeys is not { Count: > 0 and <= 100 } ||
            request.StepKeys.Distinct(StringComparer.Ordinal).Count() != request.StepKeys.Count ||
            request.StepKeys.Any(string.IsNullOrWhiteSpace))
            throw Invalid("请选择待恢复步骤，核对原目标，并确认重试可能重复计费");

        var lifecycle = await store.ReadTaskAsync(owner, taskId, ct);
        if (!await store.IsCanonicalInitialAsync(owner, taskId,
                lifecycle.Request.VersionId, ct))
            throw Conflict("该材料版本已有当前整理链；历史重复任务不能重试或外发");
        await RequireActiveNoteAsync(owner, lifecycle.NoteId, "恢复派生处理", ct);
        using var lease = store.TryRunLease(owner, taskId);
        if (lease is null)
            throw Conflict("派生任务正在执行，请先核对当前回执状态");
        var observed = await store.ReadTaskAsync(owner, taskId, ct);
        await materials.EnsureNoteActiveAsync(owner, observed.NoteId, ct);
        var observedRevision = observed.Revision;
        await job.ReconcileLockedAsync(owner, taskId, ct);

        var before = await store.ReadTaskAsync(owner, taskId, ct);
        // A caller can submit the revision returned by a read before this retry performs its
        // own durable receipt/coverage reconciliation. Accept that observed revision only when
        // it matched the task under the lease before reconciliation. The update below still
        // fences every change that occurs after this internal reconciliation.
        var expectedRevision = request.ExpectedRevision == observedRevision
            ? before.Revision
            : request.ExpectedRevision;
        var fingerprint = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(request, Json));
        if (before.Retries.TryGetValue(request.RetryId, out var previous))
        {
            if (previous != fingerprint) throw Conflict("恢复标识已经绑定另一组步骤，原恢复记录保留");
            return await DescribeAsync(before, ct);
        }
        if (before.Blocked || before.Plan is null || before.Plan.Steps.Count == 0)
            throw Conflict("当前任务存在输入级阻断，不能按步骤重试");
        if (request.Consent != before.Request.Consent)
            throw Conflict("重试目标与固定任务不一致，请新建任务");
        await ValidateDestinationAsync(request.Consent, before.Plan.Input.Images.Count > 0,
            before.Plan.Input.Audio.Count > 0, ct);

        var updated = await store.UpdateCanonicalInitialTaskAsync(owner, taskId,
            before.Request.VersionId, state =>
        {
            if (state.Retries.TryGetValue(request.RetryId, out var already))
            {
                if (already != fingerprint) throw Conflict("恢复标识已经绑定另一组步骤，原恢复记录保留");
                return;
            }
            if (state.Revision != expectedRevision)
                throw Conflict("任务进度已变化，请刷新后核对");
            if (state.StopRequested && state.Steps.Any(step => step.Current.Status == "Running"))
                throw Conflict("派生任务仍在执行，请等待原请求核对完成后再继续");
            var selected = request.StepKeys.ToHashSet(StringComparer.Ordinal);
            foreach (var key in request.StepKeys)
            {
                var step = state.Steps.SingleOrDefault(x => x.Key == key)
                    ?? throw Conflict("包含当前任务不存在的步骤，请刷新后重试");
                if (step.Current.Status is "Succeeded" or "Running")
                    throw Conflict("不能重跑成功或执行中的步骤");
                if (step.Attempts.Count >= 10)
                    throw new DomainException(41301, "单步尝试次数已达10次，原结果保留");
                var unmet = step.DependsOn.Where(dependency => !selected.Contains(dependency) &&
                    state.Steps.SingleOrDefault(x => x.Key == dependency)?.Current.Status !=
                    "Succeeded").ToArray();
                if (unmet.Length > 0)
                    throw Conflict($"所选步骤 {key} 的前序步骤尚未成功，请同时显式选择：{string.Join("、", unmet)}");
            }
            // Retry only replays the steps explicitly listed by the client. A selected step
            // whose prerequisite is still failed must name that prerequisite too; the server
            // never adds provider calls behind the user's back. The Web client expands
            // cancelled downstream steps into the same request before confirmation.
            foreach (var key in request.StepKeys)
            {
                var step = state.Steps.Single(x => x.Key == key);
                if (step.Current.Status != "Queued")
                    step.Attempts.Add(new());
                else
                {
                    step.Current.ErrorCode = null;
                    step.Current.ErrorMessage = null;
                    step.Current.ResultSha256 = null;
                }
            }
            state.Retries.Add(request.RetryId, fingerprint);
            state.StopRequested = false;
        }, ct);
        return await DescribeAsync(updated, ct);
    }

    public async Task<NoteAsrSourcesDto> SourcesAsync(int offset, int limit, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        return await materials.ListAsrSourcesAsync(owner, offset, limit, ct, includeWithoutAudio: true);
    }

    public async Task<NoteDerivedDestinationsDto> DestinationsAsync(AiPurpose purpose, CancellationToken ct)
    {
        await RequireActiveOwnerAsync(ct);
        if (!await db.AiModelRuntime.AsNoTracking().AnyAsync(x => x.Enabled, ct))
            return new(0, [], null, purpose);
        var runtime = await db.AiModelRuntime.AsNoTracking().SingleOrDefaultAsync(ct);
        var profiles = await db.AiModelProfiles.AsNoTracking()
            .Where(x => x.Enabled && (x.Capabilities & AiModelCapabilityFlags.Text) != 0)
            .OrderBy(x => x.Name).ThenBy(x => x.Id).ToListAsync(ct);
        var items = profiles.Select(TryDescribeDestination).Where(x => x is not null)
            .Cast<NoteDerivedDestinationDto>().ToArray();
        var defaultModelId = AiPurposeModelResolver.ResolveDestinationDefaultId(runtime, purpose);
        if (defaultModelId is { } requestedDefault && items.All(x => x.ModelId != requestedDefault))
            defaultModelId = null;
        return new(items.Length, items, defaultModelId, purpose);
    }

    public async Task<IReadOnlyList<NoteDerivedArtifactDto>> ListArtifactsAsync(Guid noteId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (noteId == Guid.Empty) throw Invalid("笔记标识无效");
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, noteId, ct);
        var artifacts = await store.ListArtifactsAsync(owner, noteId, ct);
        var result = new List<NoteDerivedArtifactDto>(artifacts.Count);
        foreach (var artifact in artifacts)
            result.Add(NoteResponsePrivacy.RedactArtifact(
                await store.DescribeArtifactAsync(owner, artifact, ct), _includeDiagnostics));
        return result;
    }

    public async Task<NoteDerivedArtifactDto> GetArtifactAsync(Guid artifactId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var artifact = await store.DescribeArtifactAsync(owner, artifactId, ct);
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, artifact.NoteId, ct);
        return NoteResponsePrivacy.RedactArtifact(artifact, _includeDiagnostics);
    }

    public async Task<NoteDerivedVersionDto> GetVersionAsync(Guid artifactId, Guid versionId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var artifact = await store.GetArtifactAsync(owner, artifactId, ct);
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, artifact.NoteId, ct);
        return NoteResponsePrivacy.RedactVersion(
            await store.GetVersionAsync(owner, artifact, versionId, ct), _includeDiagnostics);
    }

    public async Task<string> GetSourceReferenceCorpusAsync(Guid artifactId, Guid versionId,
        CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var artifact = await store.GetArtifactAsync(owner, artifactId, ct);
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, artifact.NoteId, ct);
        return await store.GetSourceReferenceCorpusAsync(owner, artifactId, versionId, ct);
    }

    public async Task<NoteDerivedMutationDto> SaveManualRevisionAsync(Guid artifactId,
        SaveNoteDerivedManualRevisionRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var artifact = await store.DescribeArtifactAsync(owner, artifactId, ct);
        await RequireActiveNoteAsync(owner, artifact.NoteId, "创建人工修订", ct);
        if (artifact.Kind == NoteDerivedArtifactKind.IndependentAnalysis &&
            request.ExpectedHeadVersionId is { } beforeVersionId)
        {
            return await SaveOverviewRevisionWithHistoryAsync(owner, artifact.NoteId, artifactId,
                beforeVersionId, request, ct);
        }

        var mutation = await store.AppendManualAsync(owner, artifactId, request, ct);
        return NoteResponsePrivacy.RedactMutation(mutation with
        {
            Artifact = await store.DescribeArtifactAsync(owner, mutation.Artifact.ArtifactId, ct)
        }, _includeDiagnostics);
    }

    private async Task<NoteDerivedMutationDto> SaveOverviewRevisionWithHistoryAsync(Guid owner,
        Guid noteId, Guid artifactId, Guid beforeVersionId,
        SaveNoteDerivedManualRevisionRequest request, CancellationToken ct)
    {
        return await asrTasks.WithLockAsync(owner, async lockedCt =>
        {
            var history = await asr.ReconcileTranscriptEditHistoryLockedAsync(owner, noteId,
                lockedCt);
            var fingerprint = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(new
            {
                artifactId, request = request with { EditSessionId = null }
            }, Json));
            if (history.OperationReceipts.TryGetValue(request.RevisionId, out var receipt))
            {
                if (!string.Equals(receipt, fingerprint, StringComparison.Ordinal))
                    throw new DomainException(40901, "概览编辑操作标识已绑定另一项笔记修改");
                var replay = await store.AppendManualAsync(owner, artifactId, request, lockedCt);
                return NoteResponsePrivacy.RedactMutation(replay with
                {
                    Artifact = await store.DescribeArtifactAsync(owner, replay.Artifact.ArtifactId,
                        lockedCt)
                }, _includeDiagnostics);
            }

            var pending = history.Pending.SingleOrDefault(item =>
                item.OperationId == request.RevisionId);
            if (pending is not null &&
                (!string.Equals(pending.Fingerprint, fingerprint, StringComparison.Ordinal) ||
                 pending.Action != "derived-edit"))
                throw new DomainException(40901, "概览编辑操作标识已绑定另一项笔记修改");

            if (pending is null)
            {
                var entry = new NoteAsrTranscriptEditHistoryEntry
                {
                    Kind = "derived",
                    DerivedArtifactId = artifactId,
                    BeforeVersionId = beforeVersionId,
                    AfterVersionId = request.RevisionId,
                    ResultIdentity = $"derived:{artifactId:D}:{request.RevisionId:D}",
                    EditSessionId = request.EditSessionId,
                    LastOperationId = request.RevisionId
                };
                var previous = history.UndoStack.LastOrDefault();
                var coalesceEntryId = request.EditSessionId is { } sessionId &&
                    previous is not null && previous.Kind == "derived" &&
                    previous.DerivedArtifactId == artifactId &&
                    previous.EditSessionId == sessionId &&
                    previous.AfterVersionId == beforeVersionId
                        ? previous.Id : (Guid?)null;
                pending = new NoteAsrTranscriptEditHistoryPending
                {
                    OperationId = request.RevisionId,
                    Fingerprint = fingerprint,
                    Action = "derived-edit",
                    Entry = entry,
                    EntryId = entry.Id,
                    CoalesceEntryId = coalesceEntryId
                };
                history.Pending.Add(pending);
                await asrTasks.SaveTranscriptEditHistoryLockedAsync(history, lockedCt);
            }

            var mutation = await store.AppendManualAsync(owner, artifactId, request, lockedCt);
            if (mutation.IsHead)
            {
                CompleteOverviewEditHistory(history, pending);
            }
            else if (mutation.HasConflict)
            {
                history.Pending.Remove(pending);
            }
            else
            {
                // The version is already persisted and idempotently matched, but a later
                // head change means the original history completion may have been lost.
                // Record the receipt without appending an old operation after newer history.
                CompleteOverviewEditReceipt(history, pending);
            }
            await asrTasks.SaveTranscriptEditHistoryLockedAsync(history, lockedCt);
            return NoteResponsePrivacy.RedactMutation(mutation with
            {
                Artifact = await store.DescribeArtifactAsync(owner, mutation.Artifact.ArtifactId,
                    lockedCt)
            }, _includeDiagnostics);
        }, ct);
    }

    private static void CompleteOverviewEditHistory(
        NoteAsrTranscriptEditHistory history, NoteAsrTranscriptEditHistoryPending pending)
    {
        CompleteOverviewEditReceipt(history, pending);
        var entry = pending.Entry ?? throw new InvalidDataException(
            "Overview edit history is missing its entry");
        var coalesced = pending.CoalesceEntryId is { } entryId
            ? history.UndoStack.SingleOrDefault(item => item.Id == entryId)
            : null;
        if (coalesced is null)
            history.UndoStack.Add(entry);
        else
        {
            coalesced.AfterVersionId = entry.AfterVersionId;
            coalesced.ResultIdentity = entry.ResultIdentity;
            coalesced.LastOperationId = entry.LastOperationId;
            coalesced.UpdatedAt = DateTimeOffset.UtcNow;
        }
        history.RedoStack.Clear();
    }

    private static void CompleteOverviewEditReceipt(
        NoteAsrTranscriptEditHistory history, NoteAsrTranscriptEditHistoryPending pending)
    {
        history.Pending.Remove(pending);
        history.OperationReceipts[pending.OperationId] = pending.Fingerprint;
    }

    public async Task<NoteDerivedArtifactDto> SelectAsync(Guid artifactId,
        SelectNoteDerivedVersionRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var artifact = await store.DescribeArtifactAsync(owner, artifactId, ct);
        await RequireActiveNoteAsync(owner, artifact.NoteId, "选择派生结果版本", ct);
        return NoteResponsePrivacy.RedactArtifact(
            await store.SelectHeadAsync(owner, artifactId, request, ct), _includeDiagnostics);
    }

    private async Task RequireActiveNoteAsync(Guid owner, Guid noteId, string action,
        CancellationToken ct)
    {
        if (await materials.GetMcpNoteStatusAsync(owner, noteId, ct) != "Active")
            throw Conflict($"笔记在回收站，请先恢复后再{action}");
    }

    private async Task<NoteDerivedInputSnapshot> BuildSnapshotAsync(Guid owner, NoteMaterialVersionDto version,
        string inputSha, string manifestSha, Guid? asrTaskId, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(version.InputJson);
        var input = document.RootElement;
        var note = input.GetProperty("note");
        var noteTitle = note.GetProperty("title").GetString() ?? "未命名笔记";
        var textBlocks = new List<NoteDerivedTextInput>();
        var imageBlocks = new Dictionary<string, string>(StringComparer.Ordinal);
        var issues = new List<NoteDerivedIssueDto>();
        var blockOrdinal = 0;
        foreach (var block in note.GetProperty("blocks").EnumerateArray())
        {
            var blockId = block.GetProperty("id").GetGuid();
            var kind = block.GetProperty("kind").GetString();
            if (kind == "markdown")
            {
                var text = block.GetProperty("text").GetString() ?? "";
                textBlocks.Add(new(blockOrdinal++, blockId, text));
                continue;
            }
            if (kind == "photo")
            {
                var assetId = block.GetProperty("assetId").GetGuid();
                var extension = block.GetProperty("mimeType").GetString() switch
                {
                    "image/jpeg" => "jpg", "image/png" => "png", "image/webp" => "webp", _ => "bin"
                };
                var path = $"assets/{assetId:D}.{extension}";
                imageBlocks[path] = blockId.ToString("D");
                continue;
            }
            if (kind == "ink")
            {
                var ink = block.GetProperty("ink");
                var path = $"assets/{blockId:D}-{NoteMaterialManifestValidator.Hash(ink.GetRawText())}.png";
                imageBlocks[path] = blockId.ToString("D");
            }
        }

        var markdownFiles = version.Upload.Files.Where(x => x.Kind == "Markdown").ToArray();
        var noteMarkdown = "";
        if (markdownFiles.Length != 1)
        {
            issues.Add(new("markdown_file_missing",
                $"固定材料必须恰有一个 Markdown 文件，实际为 {markdownFiles.Length} 个"));
        }
        else
        {
            try
            {
                using var markdownBytes = new MemoryStream();
                await materials.ReadFileAsync(owner, version.Upload.VersionId, markdownFiles[0].Index,
                    markdownBytes, ct);
                noteMarkdown = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false,
                    throwOnInvalidBytes: true).GetString(markdownBytes.ToArray());
            }
            catch (DecoderFallbackException)
            {
                issues.Add(new("markdown_utf8_invalid", "固定 document.md 不是有效 UTF-8",
                    markdownFiles[0].Path));
            }
            catch (DomainException error)
            {
                issues.Add(new("markdown_unreadable",
                    "无法读取固定 document.md 或实际摘要已变化：" + error.Message,
                    markdownFiles[0].Path));
            }
            catch (IOException error)
            {
                issues.Add(new("markdown_unreadable",
                    "读取固定 document.md 时发生 I/O 错误：" + error.Message,
                    markdownFiles[0].Path));
            }
        }

        var images = new List<NoteDerivedImageInput>();
        var ordinal = 0;
        foreach (var file in version.Upload.Files.Where(x => x.Kind is "Photo" or "InkPreview"))
        {
            imageBlocks.TryGetValue(file.Path, out var blockId);
            if (blockId is null)
                issues.Add(new("image_unmapped", "图片文件未对应固定原稿中的照片/手写块", file.Path));
            images.Add(new(ordinal++, file.Index, file.Path, file.Kind, file.Sha256, file.SizeBytes,
                ContentType(file.Path), blockId));
        }
        foreach (var path in imageBlocks.Keys.Where(path =>
                     version.Upload.Files.All(file => !string.Equals(file.Path, path, StringComparison.Ordinal))))
            issues.Add(new("image_missing", "固定原稿声明的图片不存在于材料清单", path,
                imageBlocks[path]));

        var recordings = input.GetProperty("recordings").GetArrayLength();
        var transcripts = new List<NoteDerivedTranscriptInput>();
        Guid? asrRevision = null;
        if (recordings == 0)
        {
            if (asrTaskId is not null)
                issues.Add(new("asr_unexpected", "零录音材料不应绑定 ASR 任务，请移除后重试"));
        }
        else if (asrTaskId is null)
        {
            issues.Add(new("asr_required", "材料包含录音，必须先完成同一固定版本的 ASR 任务"));
        }
        else
        {
            var asr = await asrTasks.ReadAsync(owner, asrTaskId.Value, ct);
            asr.Speakers = (await asrTasks.ReadSpeakersAsync(owner, asr.NoteId, ct)).ToList();
            asrRevision = asr.Revision;
            if (asr.Request.VersionId != version.Upload.VersionId ||
                asr.InputSha256 != inputSha || asr.ManifestSha256 != manifestSha)
                issues.Add(new("asr_source_mismatch", "ASR 任务不属于当前固定材料版本或摘要不一致"));
            var phase = NoteAsrTaskStore.Describe(asr).Phase;
            if (phase != "Succeeded")
                issues.Add(new("asr_incomplete", $"ASR 尚未完整成功，当前状态为 {phase}"));
            List<NoteAsrStep> expectedSteps;
            try
            {
                expectedSteps = NoteAsrPlan.BuildPersistedPlan(version, asr);
            }
            catch (DomainException error)
            {
                expectedSteps = [];
                issues.Add(new("asr_plan_invalid", "无法从固定材料重建完整 ASR 片段计划：" + error.Message));
            }
            var actualSteps = asr.Steps.OrderBy(x => x.Index).ToArray();
            if (actualSteps.Length != expectedSteps.Count)
                issues.Add(new("asr_segment_set_mismatch",
                    $"ASR 任务包含 {actualSteps.Length} 片，固定材料应有 {expectedSteps.Count} 片；禁止遗漏或复用其他片段"));
            for (var index = 0; index < Math.Min(actualSteps.Length, expectedSteps.Count); index++)
            {
                var expected = expectedSteps[index];
                var actual = actualSteps[index];
                if (actual.Index != expected.Index ||
                    actual.RecordingId != expected.RecordingId ||
                    actual.RecordingSegment != expected.RecordingSegment ||
                    actual.ChunkIndex != expected.ChunkIndex ||
                    actual.FileIndex != expected.FileIndex ||
                    !string.Equals(actual.Path, expected.Path, StringComparison.Ordinal) ||
                    !string.Equals(actual.Sha256, expected.Sha256, StringComparison.Ordinal) ||
                    actual.SourceOffset != expected.SourceOffset ||
                    actual.RecordingOffset != expected.RecordingOffset ||
                    actual.TimelineOffset != expected.TimelineOffset ||
                    actual.Samples != expected.Samples ||
                    !NoteAsrPlan.SameSources(actual, expected))
                    issues.Add(new("asr_segment_plan_mismatch",
                        "ASR 片段身份、来源文件、偏移或样本范围与固定材料重建计划不一致",
                        actual.Path, StepKey: $"asr:{actual.Index:D5}"));
            }
            var requestIds = actualSteps.Select(x => x.Current.RequestId).ToArray();
            var logs = await db.AiRequestLogs.AsNoTracking()
                .Where(x => x.UserId == owner && x.Purpose == "ai.asr-call" &&
                    x.SourceObjectType == "native-note-asr-task" &&
                    x.SourceObjectId == asrTaskId.Value.ToString() &&
                    x.ClientRequestId.HasValue && requestIds.Contains(x.ClientRequestId.Value))
                .ToDictionaryAsync(x => x.ClientRequestId!.Value, ct);
            var proofAttempt = asr.AttemptId is { } attemptId
                ? await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, ct)
                : null;
            var evidenceBySegment = proofAttempt is null
                ? []
                : await NoteAsrAcceptedEvidence.LoadAsync(db, owner, proofAttempt, asr, ct);
            var logIds = logs.Values.Select(x => x.Id).ToArray();
            var audioRows = await db.AiCallAudio.AsNoTracking()
                .Where(x => logIds.Contains(x.LogId))
                .ToListAsync(ct);
            var audioByLog = audioRows.GroupBy(x => x.LogId).ToDictionary(group => group.Key, group => group.ToArray());
            foreach (var step in actualSteps)
            {
                var attempt = step.Current;
                if (evidenceBySegment.TryGetValue(step.Index, out var proof))
                {
                    if (proof.RecordingId != step.RecordingId || proof.RecordingSegment != step.RecordingSegment ||
                        proof.ChunkIndex != step.ChunkIndex || proof.SourceFileIndex != step.FileIndex ||
                        proof.SourceSha256 != step.Sha256 || proof.SourceOffsetSamples != step.SourceOffset ||
                        proof.Samples != step.Samples || string.IsNullOrWhiteSpace(proof.ResultText))
                    {
                        issues.Add(new("asr_evidence_mismatch",
                            "本地/Batch 成功证据与固定分片身份、来源或覆盖范围不一致",
                            step.Path, StepKey: $"asr:{step.Index:D5}"));
                        continue;
                    }
                    NoteAsrTranscriptProjection.EnsureCurrentFromAcceptedResult(step, proof.ResultText,
                        proof.CoverageJson, proof.Id, attempt.RequestId, proof.Id,
                        receiptKind: proof.ReceiptKind, providerHandle: proof.ProviderHandle);
                    transcripts.Add(new(transcripts.Count, step.Index, step.RecordingId, step.RecordingSegment,
                        step.ChunkIndex, step.FileIndex, step.Path, step.Sha256, step.SourceOffset, step.Samples,
                        step.DisplayedTranscript ?? proof.ResultText, null, proof.Id, proof.ReceiptKind,
                        proof.ProviderHandle, step.RecordingOffset, step.TimelineOffset,
                        NoteAsrPlan.ToSourceSpans(step), MachineText: proof.ResultText,
                        Sentences: NoteAsrTranscriptProjection.ToDerived(step, asr.Speakers)));
                    continue;
                }
                if (attempt.Status != "Succeeded" || attempt.LogId is null)
                {
                    issues.Add(new("asr_segment_incomplete", "ASR 分片尚未成功完整",
                        step.Path, StepKey: $"asr:{step.Index:D5}"));
                    continue;
                }
                if (!logs.TryGetValue(attempt.RequestId, out var receipt) ||
                    receipt.Id != attempt.LogId || receipt.Status != "succeeded" ||
                    receipt.ResponseText is null ||
                    receipt.ModelProfileId != asr.Request.Consent.ModelId ||
                    receipt.ModelRevision != asr.Request.Consent.ModelRevision ||
                    !string.Equals(receipt.ModelEndpoint, asr.Request.Consent.Endpoint, StringComparison.Ordinal))
                {
                    issues.Add(new("asr_receipt_mismatch",
                        "ASR 成功片段缺少可核对结果，或回执的类型、模型、revision、地址与固定任务不一致",
                        step.Path, StepKey: $"asr:{step.Index:D5}"));
                    continue;
                }
                if (!audioByLog.TryGetValue(receipt.Id, out var storedAudio) || storedAudio.Length != 1)
                {
                    issues.Add(new("asr_audio_missing", "ASR 成功片段没有唯一可核对的原音频",
                        step.Path, StepKey: $"asr:{step.Index:D5}"));
                    continue;
                }
                var audio = storedAudio[0];
                var expectedFormat = step.ProviderAudioFormat ?? NoteAsrPlan.ProviderAudioFormat;
                var expectedName = NoteAsrProviderAudioReader.FileName(
                    $"segment-{step.Index + 1:D5}", expectedFormat);
                if (audio.Name != expectedName || audio.Format != expectedFormat ||
                    step.ProviderAudioSha256 is { } providerSha && providerSha != audio.Sha256)
                {
                    issues.Add(new("asr_audio_mismatch", "ASR 请求音频名称、格式、样本大小或 SHA-256 不一致",
                        step.Path, StepKey: $"asr:{step.Index:D5}"));
                    continue;
                }
                try
                {
                    var expectedBytes = await NoteAsrProviderAudioReader.ReadPersistedAsync(owner,
                        version.Upload.VersionId, step, materials,
                        NoteAsrPlan.BudgetOrDefault(asr.SamplesPerCall), ct);
                    var expectedHash = Convert.ToHexString(SHA256.HashData(expectedBytes)).ToLowerInvariant();
                    if (expectedBytes.Length != audio.SizeBytes ||
                        !string.Equals(expectedHash, audio.Sha256, StringComparison.Ordinal))
                    {
                        issues.Add(new("asr_audio_fingerprint_mismatch",
                            "ASR 请求片段摘要与固定材料重新生成的真实片段不一致",
                            step.Path, StepKey: $"asr:{step.Index:D5}"));
                        continue;
                    }
                }
                catch (DomainException error)
                {
                    issues.Add(new("asr_audio_unreadable",
                        "无法从固定材料重新核对 ASR 片段：" + error.Message,
                        step.Path, StepKey: $"asr:{step.Index:D5}"));
                    continue;
                }
                NoteAsrTranscriptProjection.EnsureCurrentFromAcceptedResult(step, receipt.ResponseText,
                    MimoTranscriptParser.CreateCoverageJson(receipt.ResponseText,
                        step.Samples / (double)NoteAsrPlan.SampleRate), receipt.Id, attempt.RequestId,
                    logId: receipt.Id);
                transcripts.Add(new(transcripts.Count, step.Index, step.RecordingId, step.RecordingSegment,
                    step.ChunkIndex, step.FileIndex, step.Path, step.Sha256, step.SourceOffset, step.Samples,
                    step.DisplayedTranscript ?? receipt.ResponseText, receipt.Id,
                    RecordingOffsetSamples: step.RecordingOffset,
                    TimelineOffsetSamples: step.TimelineOffset,
                    SourceSpans: NoteAsrPlan.ToSourceSpans(step), MachineText: receipt.ResponseText,
                    Sentences: NoteAsrTranscriptProjection.ToDerived(step, asr.Speakers)));
            }
            if (asr.Steps.Count == 0)
                issues.Add(new("asr_segment_missing", "ASR 任务没有可核对片段"));
        }

        return new(owner, version.Upload.NoteId, version.Upload.VersionId, asrTaskId, asrRevision,
            inputSha, manifestSha, noteTitle, noteMarkdown, textBlocks, transcripts,
            images, issues);
    }

    private async Task<Pim.Infrastructure.Data.Entities.AiModelProfileEntity> ValidateDestinationAsync(
        NoteDerivedGenerationConsent? consent, bool hasImages,
        bool hasAudioContext,
        CancellationToken ct, bool requireConfirmed = true)
    {
        if (consent is null || (requireConfirmed && !consent.Confirmed))
            throw Invalid("请核对本次固定材料、派生目标与实际地址，并明确同意发送");
        var profile = await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == consent.ModelId, ct);
        if (profile is null || !profile.Enabled ||
            !AiModelCapabilityFlags.Has(profile.Capabilities, AiModelCapability.Text) ||
            hasImages && !AiModelCapabilityFlags.Has(profile.Capabilities, AiModelCapability.Vision) ||
            hasAudioContext && !AiModelCapabilityFlags.Has(profile.Capabilities, AiModelCapability.AudioUnderstanding) ||
            !await db.AiModelRuntime.AsNoTracking().AnyAsync(x => x.Enabled, ct))
            throw Conflict("派生模型未启用、能力不足，或 SDK 当前不可用");
        if (consent.ModelRevision != profile.Revision ||
            !string.Equals(consent.Endpoint, profile.BaseUrl, StringComparison.Ordinal))
            throw Conflict("派生目标配置已变化，请刷新并重新确认");
        if (!CredentialAvailable(profile.ApiKeySecret))
            throw Conflict("派生模型凭据当前不可用，请管理员重新保存");
        return profile;
    }

    private async Task<bool> AudioContextAllowedAsync(NoteDerivedGenerationConsent? consent,
        CancellationToken ct)
    {
        var configured = audioContext.Value;
        if (consent is null || configured.ModelIds.Length == 0 && configured.ModelNames.Length == 0) return false;
        var profile = await db.AiModelProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == consent.ModelId, ct);
        if (profile is null || !configured.IsAllowed(profile.Id, profile.Model, profile.Name)) return false;
        if (!AiModelCapabilityFlags.Has(profile.Capabilities, AiModelCapability.AudioUnderstanding))
            throw Conflict("笔记整理配置允许发送原始录音，但模型未声明音频理解能力；请更新模型能力后重试");
        return true;
    }

    private NoteDerivedDestinationDto? TryDescribeDestination(Pim.Infrastructure.Data.Entities.AiModelProfileEntity profile)
    {
        try
        {
            if (!AiModelCapabilityFlags.Has(profile.Capabilities, AiModelCapability.Text) ||
                !CredentialAvailable(profile.ApiKeySecret)) return null;
            var capabilities = Enum.GetValues<AiModelCapability>()
                .Where(value => AiModelCapabilityFlags.Has(profile.Capabilities, value))
                .Select(value => value.ToString()).ToArray();
            return new(profile.Id, profile.Revision, profile.Name, profile.Model, profile.BaseUrl,
                capabilities, BackgroundProcessingAvailable, inputCapabilities.Describe(profile));
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private async Task<NoteDerivedTaskDto> DescribeAsync(NoteDerivedTaskState state, CancellationToken ct,
        bool includeOwnerIssueDiagnostics = false)
    {
        var canonical = await store.TryReadInitialForVersionAsync(state.Owner,
            state.Request.VersionId, ct);
        var described = NoteDerivedStore.DescribeTask(state) with
        {
            BackgroundProcessingAvailable = BackgroundProcessingAvailable,
            IsCanonicalInitial = canonical?.Request.TaskId == state.Request.TaskId,
            CanonicalInitialTaskId = canonical?.Request.TaskId
        };
        if (described.Coverage.Complete)
        {
            try
            {
                var receipt = await job.ReceiptAsync(state.Owner, state.Request.TaskId, ct);
                if (!receipt.Complete)
                {
                    var issues = NoteDerivedCoverage.DistinctIssues(described.Issues
                        .Concat(receipt.Issues)
                        .Append(new("receipt_incomplete",
                            "历史调用回执未闭合固定材料、来源、输入或输出绑定；完整记录不再标记为全材料完成，也不会自动重发",
                            StepKey: null)));
                    described = described with
                    {
                        Coverage = described.Coverage with { Complete = false, Issues = issues },
                        Issues = issues
                    };
                }
            }
            catch (Exception error) when (error is DomainException or IOException or JsonException)
            {
                var issues = NoteDerivedCoverage.DistinctIssues(described.Issues.Append(
                    new("receipt_unavailable",
                        "历史任务已完成，但当前无法重建材料消费回执；完整记录不再标记为全材料完成，也不会自动重发",
                        StepKey: null)));
                described = described with
                {
                    Coverage = described.Coverage with { Complete = false, Issues = issues },
                    Issues = issues
                };
            }
        }
        var record = await store.GetArtifactAsync(state.Owner, state.CompleteRecordArtifactId, ct);
        var analysis = await store.GetArtifactAsync(state.Owner, state.IndependentAnalysisArtifactId, ct);
        if (includeOwnerIssueDiagnostics && !_includeDiagnostics)
        {
            described = described with
            {
                Issues = described.Issues.Select(issue => issue with
                {
                    Code = AiRedactor.RedactPlainText(issue.Code) ?? string.Empty,
                    Message = AiRedactor.RedactPlainText(issue.Message) ?? string.Empty,
                    SourcePath = AiRedactor.RedactPlainText(issue.SourcePath),
                    BlockId = AiRedactor.RedactPlainText(issue.BlockId),
                    StepKey = AiRedactor.RedactPlainText(issue.StepKey)
                }).ToArray()
            };
        }

        return NoteResponsePrivacy.RedactTask(described with
        {
            Artifacts =
            [
                new(record.ArtifactId, record.Kind, record.HeadVersionId),
                new(analysis.ArtifactId, analysis.Kind, analysis.HeadVersionId)
            ]
        }, _includeDiagnostics, includeOwnerIssueDiagnostics);
    }

    private async Task<Guid> RequireActiveOwnerAsync(CancellationToken ct)
    {
        var owner = Owner;
        await RequireActiveOwnerAsync(owner, ct);
        return owner;
    }

    private async Task RequireActiveOwnerAsync(Guid owner, CancellationToken ct)
    {
        var account = await db.Users.AsNoTracking()
            .Where(x => x.Id == owner)
            .Select(x => new { x.IsActive, x.Role })
            .SingleOrDefaultAsync(ct);
        if (account is null || !account.IsActive)
            throw new DomainException(40301, "账号已停用，不能创建或查看派生稿任务");
        _includeDiagnostics = string.Equals(account.Role, AdminBootstrap.AdminRole,
            StringComparison.OrdinalIgnoreCase);
    }

    private bool CredentialAvailable(string protectedValue)
    {
        try
        {
            return !string.IsNullOrEmpty(secrets.Unprotect(protectedValue));
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return false;
        }
    }

    private static string Fingerprint(StartNoteDerivedTaskRequest request, string inputSha, string manifestSha) =>
        NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(new { request, inputSha, manifestSha }, Json));

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        _ => "application/octet-stream"
    };

    private static DomainException Invalid(string message) => new(40001, message);
    private static DomainException Conflict(string message) => new(40901, message);
}
