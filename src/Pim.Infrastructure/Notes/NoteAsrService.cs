using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Secrets;

namespace Pim.Infrastructure.Notes;

public sealed class NoteAsrService(NoteAsrTaskStore tasks, NoteMaterialUploadStore materials,
    PimDbContext db, ICurrentUserService user, AiAsrPresetRegistry presets, IConfiguration configuration,
    ISecretProtector secrets, NoteAsrRoutingService routing, NoteDerivedStore? derived = null)
{
    private readonly NoteDerivedStore? _derived = derived;
    private Guid Owner => user.UserId ?? throw new DomainException(40101, "请先登录");
    private bool BackgroundProcessingAvailable => !(bool.TryParse(configuration["DisableHangfire"], out var disabled) && disabled)
        && !string.IsNullOrWhiteSpace(configuration.GetConnectionString("DefaultConnection"));
    private NoteAsrTaskDto Describe(NoteAsrState state, Guid? canonicalInitialTaskId = null) =>
        NoteAsrTaskStore.Describe(state, canonicalInitialTaskId) with
        {
            BackgroundProcessingAvailable = BackgroundProcessingAvailable
        };

    private async Task<NoteAsrTaskDto> DescribeAsync(Guid owner, NoteAsrState state,
        CancellationToken ct)
    {
        var canonical = await tasks.TryReadInitialForVersionAsync(owner,
            state.Request.VersionId, ct);
        return Describe(state, canonical?.Request.TaskId);
    }
    public Task<NoteAsrTaskDto> StartAsync(StartNoteAsrRequest request, CancellationToken ct) =>
        StartCoreAsync(Owner, request, allowChain: false, ct);

    internal Task<NoteAsrTaskDto> StartForOwnerAsync(Guid owner,
        StartNoteAsrRequest request, CancellationToken ct) =>
        StartCoreAsync(owner, request, allowChain: false, ct);

    /// <summary>
    /// Starts a task that is already bound to a trusted server-side parent. Only the reprocess and
    /// batch pipelines may use this; the public ASR start endpoint must never choose a parent chain.
    /// </summary>
    internal Task<NoteAsrTaskDto> StartChainedForOwnerAsync(Guid owner,
        StartNoteAsrRequest request, CancellationToken ct) =>
        StartCoreAsync(owner, request, allowChain: true, ct);

    private async Task<NoteAsrTaskDto> StartCoreAsync(Guid owner, StartNoteAsrRequest request,
        bool allowChain, CancellationToken ct, NoteAsrSegmentRetry? segmentRetry = null)
    {
        await RequireActiveOwnerAsync(owner, ct);
        if (request.ExpectedUserId != owner) throw new DomainException(40301, "账号已改变，请重新核对材料和目标");
        if (request.TaskId == Guid.Empty || request.VersionId == Guid.Empty) throw new DomainException(40001, "任务或版本标识无效");
        if (!allowChain && (request.ParentTaskId is not null ||
                            !string.IsNullOrWhiteSpace(request.ReprocessReason)))
            throw new DomainException(40001, "任务链来源只能由服务端重处理或批量流程提交");
        if ((request.ParentTaskId is null) != string.IsNullOrWhiteSpace(request.ReprocessReason) ||
            request.ReprocessReason is { Length: > 240 })
            throw new DomainException(40001, "重跑来源和原因必须同时提供，原因最多240字");
        // Validate the material lifecycle before replay. A recycled note must not regain
        // processing merely because its old task id is replayed.
        var version = await materials.GetAsync(owner, request.VersionId, ct);
        // A lost HTTP response replays an already persisted intent even after configuration changes.
        try
        {
            var old = await tasks.ReadAsync(owner, request.TaskId, ct);
            var hash = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            if (old.Fingerprint != hash) throw new DomainException(40901, "任务标识已绑定另一份输入，原任务保留");
            if (old.Request.ParentTaskId is null)
            {
                var canonical = await tasks.TryReadInitialForVersionAsync(owner,
                    old.Request.VersionId, ct);
                if (canonical is not null && canonical.Request.TaskId != old.Request.TaskId)
                {
                    if (!NoteAsrTaskStore.SameInitialRequest(canonical.Request, request))
                        throw new DomainException(40901,
                            "同一材料版本已有另一条转写任务链；原任务保留");
                    await EnsureAttemptAsync(owner, canonical, ct);
                    return await DescribeAsync(owner, await tasks.ReadAsync(owner,
                        canonical.Request.TaskId, ct), ct);
                }
            }
            await EnsureAttemptAsync(owner, old, ct);
            return await DescribeAsync(owner, await tasks.ReadAsync(owner, request.TaskId, ct), ct);
        }
        catch (DomainException error) when (error.ErrorCode == 40401) { }
        var resolved = await ResolveRouteAsync(owner, request, ct);
        var samplesPerCall = resolved?.SamplesPerCall ?? NoteAsrPlan.SamplesPerCall;
        if (resolved is null) await ValidateDestinationAsync(request.Consent, request.Language, ct);
        List<NoteAsrStep> steps = segmentRetry is null ? NoteAsrPlan.Build(version, samplesPerCall) : [];
        var state = await tasks.CreateAsync(owner, request, version, steps,
            resolved?.Consent, resolved?.ExecutionMode, samplesPerCall, ct, segmentRetry);
        await EnsureAttemptAsync(owner, state, ct);
        return await DescribeAsync(owner, await tasks.ReadAsync(owner, state.Request.TaskId, ct), ct);
    }

    /// <summary>
    /// Resolves the high-level account defaults and current route snapshot without issuing a call.
    /// Cloud routes require the default transcription model and its fixed consent snapshot; local
    /// routes only require the current local model identity. Missing or invalid targets are rejected
    /// before any child task is persisted.
    /// </summary>
    internal async Task<StartNoteAsrRequest> BuildDefaultRequestForProcessingAsync(Guid owner,
        NoteMaterialVersionDto version, bool confirmed, CancellationToken ct)
    {
        var taskId = NoteProcessingIdentity.Task(owner, version.Upload.VersionId,
            NoteProcessingTaskKind.Asr);
        var config = await db.NoteAsrRouteConfigs.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OwnerId == owner, ct);
        if (config is null)
        {
            var (consent, _) = await DefaultCloudConsentAsync(owner, preferredModelId: null,
                confirmed, ct);
            return new(taskId, owner, version.Upload.VersionId, consent);
        }

        var route = config.DefaultRoute.Trim();
        if (!NoteAsrRoute.Known(route))
            throw new DomainException(40901, "账号当前转写路由无效，材料保持待发起");
        var routeConsent = new NoteAsrRouteConsent(route, config.Revision,
            config.ConsentVersion, confirmed, NoteAsrExecutionMode.Realtime);
        if (route == NoteAsrRoute.Local)
        {
            if (string.IsNullOrWhiteSpace(config.LocalModelId))
                throw new DomainException(40901, "账号当前本机转写路由缺少模型，材料保持待发起");
            return new(taskId, owner, version.Upload.VersionId, null, "auto", routeConsent);
        }

        var (cloudConsent, descriptor) = await DefaultCloudConsentAsync(owner, config.CloudModelId,
            confirmed, ct);
        var isMultimodal = descriptor.Id == MimoMultimodalPreset.PresetId;
        var effectiveRoute = NoteAsrRouteResolution.EffectiveCloudRoute(route,
            config.CloudModelId, descriptor.Id);
        routeConsent = routeConsent with { Route = effectiveRoute };
        if (effectiveRoute == NoteAsrRoute.CloudMultimodal && !isMultimodal)
            throw new DomainException(40901,
                "账号当前多模态路由缺少 MiMo 多模态默认模型，材料保持待发起");
        if (effectiveRoute == NoteAsrRoute.CloudAsr && isMultimodal)
            throw new DomainException(40901,
                "账号当前专用云端 ASR 路由不能使用多模态默认模型，材料保持待发起");
        return new(taskId, owner, version.Upload.VersionId, cloudConsent, "auto",
            routeConsent);
    }
    public async Task<IReadOnlyList<NoteAsrTaskDto>> ListAsync(CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var result = new List<NoteAsrTaskDto>();
        var canonicalByVersion = new Dictionary<Guid, Guid?>();
        foreach (var (_, id) in tasks.Enumerate(owner))
        {
            var state = await tasks.ReadAsync(owner, id, ct);
            if (!canonicalByVersion.TryGetValue(state.Request.VersionId, out var canonicalId))
            {
                canonicalId = (await tasks.TryReadInitialForVersionAsync(owner,
                    state.Request.VersionId, ct))?.Request.TaskId;
                canonicalByVersion[state.Request.VersionId] = canonicalId;
            }
            result.Add(Describe(state, canonicalId));
        }
        var readable = await materials.FilterReadableTasksAsync(owner, result, task => task.NoteId, ct);
        return readable.OrderByDescending(x => x.CreatedAt).ToArray();
    }
    public async Task<NoteAsrSourcesSnapshotDto> SourcesAsync(int offset, int limit, bool includeUploading,
        CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        return await materials.ListAsrSourcesSnapshotAsync(owner, offset, limit, includeUploading, ct);
    }
    public async Task<NoteAsrDestinationsDto> DestinationsAsync(CancellationToken ct)
    {
        await RequireActiveOwnerAsync(ct);
        if (!await db.AiModelRuntime.AsNoTracking().AnyAsync(x => x.Enabled, ct))
            return new(0, []);
        var profiles = await db.AiModelProfiles.AsNoTracking()
            .Where(x => x.Enabled && (x.Capabilities & AiModelCapabilityFlags.Transcription) != 0)
            .OrderBy(x => x.Name).ThenBy(x => x.Id).ToListAsync(ct);
        var destinations = profiles.Select(TryDescribe).Where(x => x is not null).Cast<NoteAsrDestinationDto>().ToArray();
        return new(destinations.Length, destinations);
    }
    public async Task<NoteAsrTaskDto> GetAsync(Guid id, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var state = await ReconcileAsync(owner, id, ct);
        var task = await DescribeAsync(owner, state, ct);
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, state.NoteId, ct);
        return task;
    }

    /// <summary>
    /// Repairs only the durable attempt for one exact owner/version task. This never calls a provider;
    /// an ambiguous checkpoint is explicitly blocked instead of being rebound to another snapshot.
    /// </summary>
    internal async Task<NoteAsrState> EnsureAttemptForOwnerAsync(Guid owner, Guid taskId,
        Guid versionId, CancellationToken ct)
    {
        return await tasks.WithLockAsync(owner,
            lockedCt => EnsureAttemptLockedAsync(owner, taskId, versionId, lockedCt), ct);
    }
    public Task<NoteAsrSegmentsDto> SegmentsAsync(Guid id, int offset, int limit, CancellationToken ct) =>
        SegmentsAsync(id, recordingId: null, offset, limit, ct);

    /// <summary>
    /// Reads the stored slices of one user recording within an existing task. Plan order and
    /// per-slice boundaries are preserved; a null recording id keeps the existing whole-task view.
    /// </summary>
    internal async Task<NoteAsrSegmentsDto> SegmentsAsync(Guid id, Guid? recordingId, int offset, int limit, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (offset < 0 || limit is < 1 or > 20) throw new DomainException(40001, "分片分页范围无效，单页最多20片");
        var state = await ReconcileAsync(owner, id, ct);
        state.Speakers = CloneSpeakers(await tasks.ReadSpeakersAsync(owner, state.NoteId, ct));
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, state.NoteId, ct);
        IReadOnlyList<NoteAsrStep> steps = recordingId is { } selected
            ? state.Steps.Where(x => x.RecordingId == selected).ToArray()
            : state.Steps;
        if (recordingId is not null && steps.Count == 0)
            throw new DomainException(40401, "录音转写不存在");
        var page = steps.Skip(offset).Take(limit).ToArray();
        var logIds = page.Select(x => x.Current.LogId).Where(x => x.HasValue).Select(x => x!.Value).ToArray();
        var logs = await db.AiRequestLogs.AsNoTracking().Where(x => x.UserId == owner && logIds.Contains(x.Id))
            .Select(x => new { x.Id, x.ResponseText }).ToDictionaryAsync(x => x.Id, ct);
        var evidence = await CurrentEvidenceAsync(owner, state, ct);
        var retries = new Dictionary<Guid, NoteAsrState>();
        foreach (var retryId in page.SelectMany(step => new[] { step.SegmentRetryTaskId, step.AdoptedSegmentRetryTaskId })
                     .OfType<Guid>().Distinct())
            if (await TryReadTaskAsync(owner, retryId, ct) is { } retry) retries.Add(retryId, retry);
        return new(steps.Count, offset, page.Select(x =>
        {
            evidence.TryGetValue(x.Index, out var proof);
            var retry = x.SegmentRetryTaskId is { } retryId ? retries.GetValueOrDefault(retryId) : null;
            var adopted = x.AdoptedSegmentRetryTaskId is { } adoptedId ? retries.GetValueOrDefault(adoptedId) : null;
            var retryStatus = retry is null ? null : SegmentRetryStatus(retry);
            var status = x.NoContentMarked ? "NoContent" :
                x.AwaitingExplicitRetranscription ? "Incomplete" :
                x.Current.Status is "Queued" or "Running" && x.DisplayedTranscript is not null ? "Retranscribing" :
                proof is not null ? "Succeeded" : x.Current.Status;
            var transcript = x.NoContentMarked || x.AwaitingExplicitRetranscription ? null : x.DisplayedTranscript ?? proof?.ResultText ??
                (x.Current.LogId is { } log && logs.TryGetValue(log, out var row) ? row.ResponseText : null);
            if (transcript is not null && !x.NoContentMarked && !x.AwaitingExplicitRetranscription)
            {
                x.DisplayedTranscript ??= transcript;
                x.MachineTranscript ??= transcript;
                x.DisplayedCoverageJson ??= proof?.CoverageJson ??
                    MimoTranscriptParser.CreateCoverageJson(transcript,
                        x.Samples / (double)NoteAsrPlan.SampleRate);
                x.DisplayedEvidenceId ??= proof?.Id;
                x.DisplayedLogId ??= x.Current.LogId;
                x.DisplayedReceiptKind ??= proof?.ReceiptKind;
                x.DisplayedProviderHandle ??= proof?.ProviderHandle;
                NoteAsrTranscriptProjection.EnsureCurrent(x);
            }
            var sentences = x.NoContentMarked || x.AwaitingExplicitRetranscription
                ? null : NoteAsrTranscriptProjection.ToDto(x, state.Speakers);
            var pendingSentences = x.NoContentMarked || x.PendingTranscript is null
                ? null : NoteAsrTranscriptProjection.ToPendingDto(x, state.Speakers);
            var pendingTimeline = x.PendingTranscript is null ? null
                : MimoTranscriptParser.ParseCoverage(x.PendingTranscriptCoverageJson, x.PendingTranscript,
                    x.Samples / (double)NoteAsrPlan.SampleRate);
            var visibleTranscript = transcript is null || sentences is null
                ? transcript : NoteAsrTranscriptProjection.EffectiveText(x);
            var visiblePendingTranscript = x.PendingTranscript is null
                ? null : NoteAsrTranscriptProjection.EffectivePendingText(x);
            return new NoteAsrSegmentDto(x.Index, x.RecordingId, x.RecordingSegment,
                x.ChunkIndex, x.FileIndex, x.Path, x.Sha256, x.SourceOffset, x.RecordingOffset, x.TimelineOffset, x.Samples, status,
                visibleTranscript, FlattenAttempts(x.Attempts).Select(a => new NoteAsrAttemptDto(a.RequestId, a.LogId, a.Status, a.ErrorMessage,
                    a.EvidenceId, ProviderAudioSha256: a.ProviderAudioSha256,
                    DecoderVersion: a.DecoderVersion, ProviderAudioFormat: a.ProviderAudioFormat)).ToArray(),
                x.NoContentMarked ? null : x.DisplayedEvidenceId ?? proof?.Id,
                x.NoContentMarked ? null : x.DisplayedReceiptKind ?? proof?.ReceiptKind,
                x.NoContentMarked ? null : x.DisplayedProviderHandle ?? proof?.ProviderHandle,
                x.NoContentMarked ? null : x.DisplayedCoverageJson ?? proof?.CoverageJson,
                NoteAsrPlan.ToSourceSpans(x), x.ProviderAudioSha256, x.DecoderVersion,
                x.ProviderAudioFormat, x.TranscriptManuallyModified, visiblePendingTranscript,
                x.NoContentMarked, x.NoContentPreviousTranscript is not null,
                retry?.Request.TaskId, retryStatus, retry?.Steps[0].Current.ErrorMessage,
                x.AwaitingExplicitRetranscription, adopted?.Request.Consent,
                adopted?.ExecutionMode, adopted?.Route, sentences, x.SentenceTimelineIssue,
                x.SentenceTimelineHasGaps, x.SentenceTimelineHasOverlaps,
                NoteAsrTranscriptProjection.SpeakersFor(state), x.TranscriptManuallyCleared, pendingSentences,
                x.TranscriptEditSessionId is not null &&
                    x.TranscriptEditSessionExpiresAt > DateTimeOffset.UtcNow,
                x.PendingTranscriptSentenceIssue, pendingTimeline?.HasGaps ?? false,
                pendingTimeline?.HasOverlaps ?? false,
                x.DisplayedTranscript is null && x.TranscriptSentenceResultId is null &&
                    x.MachineTranscript is null ? null : NoteAsrTranscriptProjection.ResultIdentity(x));
        }).ToArray());
    }
    private static string SegmentRetryStatus(NoteAsrState state)
    {
        var status = state.Steps[0].Current.Status;
        return state.StopRequested && status is "Queued" or "Running" ? "Cancelled" : status;
    }

    public async Task<NoteAsrTaskDto> StopAsync(Guid id, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        return await StopForOwnerAsync(owner, id, ct);
    }

    /// <summary>
    /// Stops a task without requiring the interactive current user. Used by the note recycle
    /// lifecycle, which must stop queued and in-flight work for every material version before
    /// the note becomes read-only.
    /// </summary>
    internal async Task<NoteAsrTaskDto> StopForOwnerAsync(Guid owner, Guid id,
        CancellationToken ct)
    {
        var before = await tasks.ReadAsync(owner, id, ct);
        var canonicalId = (await tasks.TryReadInitialForVersionAsync(owner,
            before.Request.VersionId, ct))?.Request.TaskId;
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var updated = await tasks.StopLockedAsync(owner, id, lockedCt);
            var attemptIds = await db.NoteAsrAttempts.AsNoTracking()
                .Where(x => x.OwnerId == owner && x.TaskId == id &&
                    x.State != "Succeeded" && x.State != "Failed" && x.State != "Cancelled")
                .Select(x => x.Id)
                .ToArrayAsync(lockedCt);
            foreach (var attemptId in attemptIds)
                await routing.StopAttemptForOwnerLockedAsync(owner, id, attemptId, lockedCt);
            return Describe(updated, canonicalId);
        }, ct);
    }

    /// <summary>
    /// A non-canonical local task whose lease was issued before canonical enforcement is still
    /// executable by the device. Dispatch must revoke that lease and stop the duplicate before it
    /// skips the task, otherwise the node could keep renewing/reading/acking the old chain.
    /// </summary>
    internal async Task RevokeNonCanonicalLeaseAsync(Guid owner, NoteAsrState state,
        CancellationToken ct)
    {
        if (state.AttemptId is not { } attemptId) return;
        var hasActiveLease = await db.NoteAsrLeases.AsNoTracking().AnyAsync(x =>
            x.OwnerId == owner && x.AttemptId == attemptId && x.Status == "Active", ct);
        if (!hasActiveLease) return;
        await NoteAsrRouteConsentGuard.RevokeAttemptAsync(db, owner, attemptId,
            NoteAsrRouteConsentGuard.NonCanonicalCode,
            NoteAsrRouteConsentGuard.NonCanonicalMessage, ct);
        await NoteAsrRouteConsentGuard.StopTaskAsync(tasks, owner, state.Request.TaskId,
            attemptId, NoteAsrRouteConsentGuard.NonCanonicalMessage, ct);
    }

    public Task<NoteAsrTaskDto> RetryAsync(Guid id, RetryNoteAsrRequest request, CancellationToken ct) =>
        RetryCoreAsync(id, request, allowSucceeded: false, ct);

    public async Task<NoteAsrTaskDto> RetranscribeSegmentAsync(Guid id, int segmentIndex,
        RetryNoteAsrRequest request, CancellationToken ct)
    {
        if (request.SegmentIndexes is not { Count: 1 } || request.SegmentIndexes[0] != segmentIndex)
            throw new DomainException(40001, "单片重新转写只能提交当前片段");
        return await RetranscribeAsChildAsync(id, segmentIndex, request, ct);
    }

    private async Task<NoteAsrTaskDto> RetranscribeAsChildAsync(Guid sourceTaskId, int segmentIndex,
        RetryNoteAsrRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (request.ExpectedUserId != owner || request.RetryId == Guid.Empty)
            throw new DomainException(40301, "账号或操作标识无效");
        if (sourceTaskId == request.RetryId)
            throw new DomainException(40001, "单片重新转写必须使用新的任务标识");
        var fingerprint = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(new
        {
            sourceTaskId, segmentIndex, request.Consent, request.Route, request.AcknowledgePossibleDuplicateCharge
        }));
        var retry = new NoteAsrSegmentRetry(segmentIndex, request.ExpectedRevision, fingerprint);
        var source = await tasks.ReadAsync(owner, sourceTaskId, ct);
        var sourceStep = GetStep(source, segmentIndex);
        await RequireActiveNoteAsync(owner, source.NoteId, "重新转写", ct);
        var existing = await TryReadTaskAsync(owner, request.RetryId, ct);
        if (existing is not null)
        {
            if (existing.Request.ParentTaskId != sourceTaskId ||
                existing.SegmentRetry is not { } binding || binding.Fingerprint != fingerprint)
                throw new DomainException(40901, "操作标识已绑定另一任务，原记录保留");
            return await StartCoreAsync(owner, existing.Request, allowChain: true, ct, binding);
        }
        var adopted = sourceStep.AdoptedSegmentRetryTaskId is { } adoptedId
            ? await TryReadTaskAsync(owner, adoptedId, ct) ?? source : source;
        var route = request.Route ?? adopted.Request.Route ?? (adopted.Route is { } routeName
            ? new NoteAsrRouteConsent(routeName, adopted.RouteConfigRevision, adopted.RouteConsentVersion,
                true, adopted.ExecutionMode ?? NoteAsrExecutionMode.Realtime)
            : null);
        var consent = request.Consent ?? adopted.Request.Consent;
        if ((route is null || NoteAsrRoute.IsCloud(route.Route)) &&
            (!request.AcknowledgePossibleDuplicateCharge || consent?.Confirmed != true))
            throw new DomainException(40001, "云端单片重转需确认目标与可能计费");
        var childRequest = new StartNoteAsrRequest(request.RetryId, owner, source.Request.VersionId,
            route?.Route == NoteAsrRoute.Local ? null : consent, source.Request.Language, route,
            sourceTaskId, "segment-retranscription");
        return await StartCoreAsync(owner, childRequest, allowChain: true, ct, retry);
    }

    private async Task<NoteAsrState?> TryReadTaskAsync(Guid owner, Guid taskId, CancellationToken ct)
    {
        try { return await tasks.ReadAsync(owner, taskId, ct); }
        catch (DomainException error) when (error.ErrorCode == 40401) { return null; }
    }

    public async Task<NoteAsrTaskDto> MarkNoContentAsync(Guid id, int segmentIndex,
        NoteAsrSegmentDispositionRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "标记片段", ct);
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("no-content", segmentIndex);
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out var replay))
            {
                await PropagateSegmentDispositionToDescendantsLockedAsync(owner, replay, segmentIndex, lockedCt);
                return Describe(replay);
            }
            if (current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            var step = GetStep(current, segmentIndex);
            if (step.TranscriptEditSessionId is not null &&
                step.TranscriptEditSessionExpiresAt > DateTimeOffset.UtcNow)
                throw new DomainException(40901, "请先完成当前文字编辑，再标记片段无内容");
            if (step.NoContentMarked)
                throw new DomainException(40901, "本片已标记为无内容，请刷新后核对");
            await using (await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt))
            {
                await EnsureCurrentTranscriptAsync(owner, current, step, lockedCt);
                var previousTranscript = step.DisplayedTranscript;
                step.NoContentPreviousEvidenceId = step.DisplayedEvidenceId ?? step.Current.EvidenceId;
                step.NoContentPreviousLogId = step.DisplayedLogId ?? step.Current.LogId;
                step.NoContentPreviousTranscriptState = NoteAsrTranscriptProjection.Capture(step);
                step.NoContentPreviousTranscript = previousTranscript;
                step.NoContentPreviousStatus = step.Current.Status;
                step.NoContentPreviousError = step.Current.ErrorMessage;
                step.NoContentPreviousTranscriptManuallyModified = step.TranscriptManuallyModified;
                step.NoContentPreviousTranscriptManuallyCleared = step.TranscriptManuallyCleared;
                step.NoContentPreviousTranscriptSentences = NoteAsrTranscriptProjection.Clone(step.TranscriptSentences);
                step.NoContentPreviousSentenceTimelineIssue = step.SentenceTimelineIssue;
                step.NoContentPreviousSpeakerManuallyModified = step.SpeakerManuallyModified;
                step.TranscriptEditSessionId = null;
                step.TranscriptEditSessionExpiresAt = null;
                if (NoteAsrTaskStore.CloudPipeline(current) &&
                    step.Current.Status is ("Queued" or "Running" or "Unknown") &&
                    !step.NoContentPendingRequestIds.Contains(step.Current.RequestId))
                    step.NoContentPendingRequestIds.Add(step.Current.RequestId);
                step.NoContentMarked = true;
                step.NoContentOperationId = request.OperationId;
                step.NoContentOriginTaskId = current.Request.TaskId;
                step.NoContentOriginOperationId = request.OperationId;
                step.LastDispositionOperationId = request.OperationId;
                step.Attempts.Add(new NoteAsrAttempt { Status = "NoContent" });
                step.ExecutionEpoch = Guid.NewGuid();
                current.SegmentOperations[request.OperationId] = fingerprint;
                current.CompletionAcknowledged = current.Steps.All(IsProcessed);
                current = await tasks.SaveCheckpointLockedAsync(current, lockedCt);
            }
            await PropagateSegmentDispositionToDescendantsLockedAsync(owner, current, segmentIndex, lockedCt);
            return Describe(current);
        }, ct);
    }

    public async Task<NoteAsrTaskDto> RestoreNoContentAsync(Guid id, int segmentIndex,
        NoteAsrSegmentDispositionRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "撤销无内容标记", ct);
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("restore-no-content", segmentIndex);
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out var replay))
            {
                await PropagateSegmentDispositionToDescendantsLockedAsync(owner, replay, segmentIndex, lockedCt);
                return Describe(replay);
            }
            if (current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            var step = GetStep(current, segmentIndex);
            if (!step.NoContentMarked) return Describe(current);
            await using (await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt))
            {
                step.NoContentOriginTaskId ??= current.Request.TaskId;
                step.NoContentOriginOperationId ??= step.NoContentOperationId;
                step.NoContentMarked = false;
                step.NoContentOperationId = null;
                step.LastDispositionOperationId = request.OperationId;
                if (step.NoContentPreviousTranscriptState is { } snapshot)
                    NoteAsrTranscriptProjection.Restore(step, snapshot);
                else
                {
                    step.DisplayedTranscript = step.NoContentPreviousTranscript;
                    step.DisplayedEvidenceId = step.NoContentPreviousEvidenceId;
                    step.DisplayedLogId = step.NoContentPreviousLogId;
                    step.TranscriptManuallyModified = step.NoContentPreviousTranscriptManuallyModified;
                    step.TranscriptManuallyCleared = step.NoContentPreviousTranscriptManuallyCleared;
                    step.TranscriptSentences = NoteAsrTranscriptProjection.Clone(step.NoContentPreviousTranscriptSentences);
                    step.MachineTranscriptSentences = NoteAsrTranscriptProjection.Clone(step.NoContentPreviousTranscriptSentences);
                    step.SentenceTimelineIssue = step.NoContentPreviousSentenceTimelineIssue;
                    step.SpeakerManuallyModified = step.NoContentPreviousSpeakerManuallyModified;
                }
                var hasTranscript = step.NoContentPreviousTranscriptState?.DisplayedTranscript is not null ||
                    step.NoContentPreviousTranscriptState is null && step.NoContentPreviousTranscript is not null;
                step.AwaitingExplicitRetranscription = !hasTranscript;
                // Keep the original receipt identity and the separate disposition in history.
                var previous = step.Attempts.Last(x => x.Status != "NoContent");
                step.Attempts.Add(new NoteAsrAttempt
                {
                    RequestId = previous.RequestId, LogId = previous.LogId, EvidenceId = previous.EvidenceId,
                    Status = hasTranscript ? "Succeeded" : "Incomplete",
                    ErrorMessage = hasTranscript ? null : "已撤销无内容标记，请手动重新转写本片"
                });
                step.ExecutionEpoch = Guid.NewGuid();
                current.SegmentOperations[request.OperationId] = fingerprint;
                current.CompletionAcknowledged = current.Steps.All(IsProcessed);
                current = await tasks.SaveCheckpointLockedAsync(current, lockedCt);
            }
            await PropagateSegmentDispositionToDescendantsLockedAsync(owner, current, segmentIndex, lockedCt);
            return Describe(current);
        }, ct);
    }

    private async Task PropagateSegmentDispositionToDescendantsLockedAsync(Guid owner,
        NoteAsrState source, int sourceIndex, CancellationToken ct)
    {
        var candidates = new Dictionary<Guid, NoteAsrState>();
        foreach (var (_, candidateTaskId) in tasks.Enumerate(owner))
        {
            if (candidateTaskId == source.Request.TaskId)
                continue;

            var candidate = await TryReadTaskAsync(owner, candidateTaskId, ct);
            if (candidate is not null) candidates[candidateTaskId] = candidate;
        }

        var indexes = new Dictionary<Guid, int> { [source.Request.TaskId] = sourceIndex };
        var descendants = new List<(Guid TaskId, int StepIndex)>();
        while (true)
        {
            var added = false;
            foreach (var candidate in candidates.Values)
            {
                if (candidate.Request.ParentTaskId is not { } parentId ||
                    !indexes.TryGetValue(parentId, out var parentIndex) ||
                    indexes.ContainsKey(candidate.Request.TaskId))
                    continue;

                NoteAsrState parent;
                if (parentId == source.Request.TaskId)
                    parent = source;
                else if (!candidates.TryGetValue(parentId, out var parentCandidate))
                    continue;
                else
                    parent = parentCandidate;
                var targetIndex = candidate.SegmentRetry is { } retry
                    ? retry.SourceIndex == parentIndex && candidate.Steps.Count == 1 ? 0 : -1
                    : FindMatchingStep(parent, candidate, parentIndex);
                if (targetIndex < 0 || targetIndex >= candidate.Steps.Count ||
                    parentIndex < 0 || parentIndex >= parent.Steps.Count ||
                    !parent.Steps[parentIndex].SameAudio(candidate.Steps[targetIndex]))
                    continue;

                indexes[candidate.Request.TaskId] = targetIndex;
                descendants.Add((candidate.Request.TaskId, targetIndex));
                added = true;
            }
            if (!added) break;
        }

        var sourceStep = source.Steps[sourceIndex];
        foreach (var (taskId, stepIndex) in descendants)
        {
            await tasks.UpdateLockedAsync(owner, taskId, state =>
            {
                var step = state.Steps[stepIndex];
                if (!step.SameAudio(sourceStep)) return;
                var inheritedDisposition = HasInheritedNoContentDisposition(state, step, source, sourceStep,
                    sourceIndex);
                if (sourceStep.NoContentMarked)
                {
                    if (step.NoContentMarked && !inheritedDisposition) return;
                    CopyNoContentToDescendant(step, source.Request.TaskId, sourceStep,
                        NoteAsrTaskStore.CloudPipeline(state));
                }
                else if (step.NoContentMarked && inheritedDisposition)
                {
                    RestoreNoContentInDescendant(step, source.Request.TaskId, sourceStep);
                }
                state.CompletionAcknowledged = state.Steps.All(IsProcessed);
            }, ct);
        }
    }

    private static int FindMatchingStep(NoteAsrState parent, NoteAsrState candidate, int parentIndex)
    {
        if (parentIndex < 0 || parentIndex >= parent.Steps.Count) return -1;
        if (parentIndex < candidate.Steps.Count &&
            parent.Steps[parentIndex].SameAudio(candidate.Steps[parentIndex]))
            return parentIndex;

        var matches = candidate.Steps.Select((step, index) => (step, index))
            .Where(item => parent.Steps[parentIndex].SameAudio(item.step)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].index : -1;
    }

    private static bool HasInheritedNoContentDisposition(NoteAsrState targetState, NoteAsrStep target,
        NoteAsrState source, NoteAsrStep sourceStep, int sourceIndex)
    {
        var originTaskId = sourceStep.NoContentOriginTaskId ?? source.Request.TaskId;
        var originOperationId = sourceStep.NoContentOriginOperationId ?? sourceStep.NoContentOperationId;
        if (target.NoContentOriginTaskId == originTaskId &&
            target.NoContentOriginOperationId == originOperationId)
            return true;

        // Older task files do not have origin fields. Recognize their direct-parent inheritance
        // through the parent's operation ledger while they are upgraded by this propagation. A
        // matching operation id in the child's own ledger belongs to that task and remains local.
        return target.NoContentOriginTaskId is null && target.NoContentOperationId is { } operationId &&
            !targetState.SegmentOperations.ContainsKey(operationId) &&
            source.SegmentOperations.TryGetValue(operationId, out var fingerprint) &&
            fingerprint == SegmentOperationFingerprint("no-content", sourceIndex);
    }

    private static void CopyNoContentToDescendant(NoteAsrStep target, Guid sourceTaskId, NoteAsrStep source,
        bool trackPendingRequest)
    {
        if (!target.NoContentMarked)
        {
            if (trackPendingRequest && target.Current.Status is ("Queued" or "Running" or "Unknown") &&
                !target.NoContentPendingRequestIds.Contains(target.Current.RequestId))
                target.NoContentPendingRequestIds.Add(target.Current.RequestId);
            target.Attempts.Add(new NoteAsrAttempt { Status = "NoContent" });
        }
        target.NoContentMarked = true;
        target.NoContentOperationId = source.NoContentOperationId;
        target.NoContentOriginTaskId = source.NoContentOriginTaskId ?? sourceTaskId;
        target.NoContentOriginOperationId = source.NoContentOriginOperationId ?? source.NoContentOperationId;
        target.LastDispositionOperationId = source.LastDispositionOperationId;
        target.NoContentPreviousTranscript = source.NoContentPreviousTranscript;
        target.NoContentPreviousEvidenceId = source.NoContentPreviousEvidenceId;
        target.NoContentPreviousLogId = source.NoContentPreviousLogId;
        target.NoContentPreviousStatus = source.NoContentPreviousStatus;
        target.NoContentPreviousError = source.NoContentPreviousError;
        target.NoContentPreviousTranscriptManuallyModified = source.NoContentPreviousTranscriptManuallyModified;
        target.NoContentPreviousTranscriptManuallyCleared = source.NoContentPreviousTranscriptManuallyCleared;
        target.NoContentPreviousTranscriptState = source.NoContentPreviousTranscriptState is { } snapshot
            ? NoteAsrTranscriptProjection.CloneSnapshot(snapshot) : null;
        target.NoContentPreviousTranscriptSentences = NoteAsrTranscriptProjection.Clone(
            source.NoContentPreviousTranscriptSentences);
        target.NoContentPreviousSentenceTimelineIssue = source.NoContentPreviousSentenceTimelineIssue;
        target.NoContentPreviousSpeakerManuallyModified = source.NoContentPreviousSpeakerManuallyModified;
        target.ExecutionEpoch = source.ExecutionEpoch;
        if (target.NoContentPreviousTranscriptState is { } restoredSnapshot)
            NoteAsrTranscriptProjection.Restore(target, restoredSnapshot);
        else
        {
            target.DisplayedTranscript = source.NoContentPreviousTranscript;
            target.DisplayedEvidenceId = source.NoContentPreviousEvidenceId;
            target.DisplayedLogId = source.NoContentPreviousLogId;
            target.DisplayedReceiptKind = source.DisplayedReceiptKind;
            target.DisplayedProviderHandle = source.DisplayedProviderHandle;
            target.DisplayedCoverageJson = source.DisplayedCoverageJson;
            target.TranscriptSentences = NoteAsrTranscriptProjection.Clone(source.NoContentPreviousTranscriptSentences);
            target.MachineTranscriptSentences = NoteAsrTranscriptProjection.Clone(source.NoContentPreviousTranscriptSentences);
            target.SentenceTimelineIssue = source.NoContentPreviousSentenceTimelineIssue;
            target.SpeakerManuallyModified = source.NoContentPreviousSpeakerManuallyModified;
        }
        target.Current.Status = "NoContent";
        target.Current.ErrorMessage = null;
    }

    private static void RestoreNoContentInDescendant(NoteAsrStep target, Guid sourceTaskId, NoteAsrStep source)
    {
        if (!target.NoContentMarked) return;
        var transcript = source.NoContentPreviousTranscript;
        var hasTranscript = transcript is not null;
        var previous = target.Attempts.LastOrDefault(x => x.Status != "NoContent");
        target.NoContentOriginTaskId ??= source.NoContentOriginTaskId ?? sourceTaskId;
        target.NoContentOriginOperationId ??= source.NoContentOriginOperationId ?? target.NoContentOperationId;
        target.NoContentMarked = false;
        target.NoContentOperationId = null;
        target.LastDispositionOperationId = source.LastDispositionOperationId;
        if (source.NoContentPreviousTranscriptState is { } snapshot)
            NoteAsrTranscriptProjection.Restore(target, snapshot);
        else
        {
            target.DisplayedTranscript = transcript;
            target.DisplayedEvidenceId = source.NoContentPreviousEvidenceId;
            target.DisplayedLogId = source.NoContentPreviousLogId;
            target.DisplayedReceiptKind = source.DisplayedReceiptKind;
            target.DisplayedProviderHandle = source.DisplayedProviderHandle;
            target.DisplayedCoverageJson = source.DisplayedCoverageJson;
            target.TranscriptManuallyModified = source.NoContentPreviousTranscriptManuallyModified;
            target.TranscriptManuallyCleared = source.NoContentPreviousTranscriptManuallyCleared;
            target.TranscriptSentences = NoteAsrTranscriptProjection.Clone(source.NoContentPreviousTranscriptSentences);
            target.MachineTranscriptSentences = NoteAsrTranscriptProjection.Clone(source.NoContentPreviousTranscriptSentences);
            target.SentenceTimelineIssue = source.NoContentPreviousSentenceTimelineIssue;
            target.SpeakerManuallyModified = source.NoContentPreviousSpeakerManuallyModified;
        }
        target.AwaitingExplicitRetranscription = !hasTranscript;
        target.ExecutionEpoch = source.ExecutionEpoch;
        target.Attempts.Add(new NoteAsrAttempt
        {
            RequestId = previous?.RequestId ?? Guid.NewGuid(),
            LogId = source.NoContentPreviousLogId,
            EvidenceId = source.NoContentPreviousEvidenceId,
            Status = hasTranscript ? "Succeeded" : "Incomplete",
            ErrorMessage = hasTranscript ? null : "已撤销无内容标记，请手动重新转写本片"
        });
    }

    public async Task<NoteAsrTaskDto> EditSegmentTranscriptAsync(Guid id, int segmentIndex,
        NoteAsrSegmentTranscriptRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        if (request.Transcript is null || request.Transcript.Length > 2_000_000)
            throw new DomainException(40001, "转写文字长度无效");
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "修改转写", ct);
        var updated = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("transcript", segmentIndex,
                NoteMaterialManifestValidator.Hash(request.Transcript) + ":" +
                request.EditSessionId?.ToString("N"));
            var history = await ReconcileTranscriptEditHistoryLockedAsync(owner,
                current.NoteId, lockedCt);
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out _)) return current;
            if (current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            var step = GetStep(current, segmentIndex);
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            await EnsureCurrentTranscriptAsync(owner, current, step, lockedCt);
            RequireEditableTranscript(step, request.EditSessionId);
            var before = NoteAsrTranscriptProjection.CaptureEditValue(step);
            step.MachineTranscript ??= "";
            NoteAsrTranscriptProjection.TrySetWholeText(step, request.Transcript);
            RefreshTranscriptEditLease(step, request.EditSessionId);
            step.LastDispositionOperationId = request.OperationId;
            current.SegmentOperations[request.OperationId] = fingerprint;
            var after = NoteAsrTranscriptProjection.CaptureEditValue(step);
            return await SaveTranscriptEditWithHistoryLockedAsync(current, step, before, after,
                null, request.EditSessionId, request.OperationId, fingerprint, history, lockedCt);
        }, ct);
        return Describe(updated);
    }

    public async Task<NoteAsrTaskDto> EditSegmentSentenceAsync(Guid id, int segmentIndex,
        string sentenceId, NoteAsrSegmentSentenceRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        if (string.IsNullOrWhiteSpace(sentenceId) || request.Text is null || request.Text.Length > 500_000)
            throw new DomainException(40001, "句子标识或文字无效");
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "修改转写句子", ct);
        var updated = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("transcript-sentence", segmentIndex,
                sentenceId + ":" + NoteMaterialManifestValidator.Hash(request.Text) + ":" +
                request.EditSessionId?.ToString("N"));
            var history = await ReconcileTranscriptEditHistoryLockedAsync(owner,
                current.NoteId, lockedCt);
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out _)) return current;
            if (current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            var step = GetStep(current, segmentIndex);
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            await EnsureCurrentTranscriptAsync(owner, current, step, lockedCt);
            RequireEditableTranscript(step, request.EditSessionId);
            var before = NoteAsrTranscriptProjection.CaptureEditValue(step);
            if (!NoteAsrTranscriptProjection.TrySetSentence(step, sentenceId, request.Text))
                throw new DomainException(40901, "句子已变化或没有可用句级结构，请刷新后编辑整片文字");
            RefreshTranscriptEditLease(step, request.EditSessionId);
            step.LastDispositionOperationId = request.OperationId;
            current.SegmentOperations[request.OperationId] = fingerprint;
            var after = NoteAsrTranscriptProjection.CaptureEditValue(step);
            return await SaveTranscriptEditWithHistoryLockedAsync(current, step, before, after,
                sentenceId, request.EditSessionId, request.OperationId, fingerprint, history, lockedCt);
        }, ct);
        return Describe(updated);
    }

    public async Task<NoteAsrTaskDto> BeginTranscriptEditAsync(Guid id, int segmentIndex,
        NoteAsrTranscriptEditSessionRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        if (request.SessionId == Guid.Empty) throw new DomainException(40001, "编辑会话标识无效");
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "修改转写", ct);
        var updated = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("transcript-edit-begin", segmentIndex,
                request.SessionId.ToString("D"));
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out _)) return current;
            if (current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            var step = GetStep(current, segmentIndex);
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            await EnsureCurrentTranscriptAsync(owner, current, step, lockedCt);
            if (step.NoContentMarked ||
                step.Current.Status != "Succeeded" && step.DisplayedTranscript is null)
                throw new DomainException(40901, "当前片段没有可编辑的转写文字");
            if (step.TranscriptEditSessionId is { } activeSession && activeSession != request.SessionId &&
                step.TranscriptEditSessionExpiresAt > DateTimeOffset.UtcNow)
                throw new DomainException(40901, "本片正在另一设备中编辑");
            step.TranscriptEditSessionId = request.SessionId;
            step.TranscriptEditSessionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(20);
            current.SegmentOperations[request.OperationId] = fingerprint;
            return await tasks.SaveCheckpointLockedAsync(current, lockedCt);
        }, ct);
        return Describe(updated);
    }

    public async Task<NoteAsrTaskDto> RenewTranscriptEditAsync(Guid id, int segmentIndex,
        Guid sessionId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (sessionId == Guid.Empty) throw new DomainException(40001, "编辑会话标识无效");
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "继续修改转写", ct);
        var updated = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var step = GetStep(current, segmentIndex);
            if (step.TranscriptEditSessionId != sessionId ||
                step.TranscriptEditSessionExpiresAt <= DateTimeOffset.UtcNow)
                throw new DomainException(40901, "转写编辑会话已结束，请重新打开编辑");
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            step.TranscriptEditSessionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(20);
            return await tasks.SaveCheckpointLockedAsync(current, lockedCt);
        }, ct);
        return Describe(updated);
    }

    public async Task<NoteAsrTaskDto> EndTranscriptEditAsync(Guid id, int segmentIndex,
        NoteAsrTranscriptEditSessionRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        if (request.SessionId == Guid.Empty) throw new DomainException(40001, "编辑会话标识无效");
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "结束转写编辑", ct);
        var updated = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("transcript-edit-end", segmentIndex,
                request.SessionId.ToString("D"));
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out _)) return current;
            if (current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            var step = GetStep(current, segmentIndex);
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            if (step.TranscriptEditSessionId != request.SessionId)
                throw new DomainException(40901, "转写编辑会话已变化，请刷新后核对");
            step.TranscriptEditSessionId = null;
            step.TranscriptEditSessionExpiresAt = null;
            if (!step.TranscriptManuallyModified && !step.TranscriptManuallyCleared &&
                !step.SpeakerManuallyModified && step.PendingTranscript is { } pending)
                step.AdoptTranscript(pending, step.PendingTranscriptCoverageJson,
                    step.PendingTranscriptResultId, step.PendingTranscriptSourceRequestId,
                    step.PendingTranscriptEvidenceId, step.PendingTranscriptLogId,
                    step.PendingTranscriptReceiptKind, step.PendingTranscriptProviderHandle);
            current.SegmentOperations[request.OperationId] = fingerprint;
            return await tasks.SaveCheckpointLockedAsync(current, lockedCt);
        }, ct);
        return Describe(updated);
    }

    private static void RequireEditableTranscript(NoteAsrStep step, Guid? editSessionId)
    {
        if (step.NoContentMarked ||
            step.Current.Status != "Succeeded" && step.DisplayedTranscript is null)
            throw new DomainException(40901, "当前片段没有可编辑的转写文字");
        if (step.TranscriptEditSessionId is { } activeSession &&
            step.TranscriptEditSessionExpiresAt > DateTimeOffset.UtcNow &&
            editSessionId != activeSession)
            throw new DomainException(40901, "本片正在另一设备中编辑");
        if (editSessionId is { } suppliedSession &&
            (step.TranscriptEditSessionId != suppliedSession ||
             step.TranscriptEditSessionExpiresAt <= DateTimeOffset.UtcNow))
            throw new DomainException(40901, "转写编辑会话已结束，请刷新后重新编辑");
    }

    private static void RefreshTranscriptEditLease(NoteAsrStep step, Guid? editSessionId)
    {
        if (editSessionId is not { } sessionId || step.TranscriptEditSessionId != sessionId) return;
        step.TranscriptEditSessionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(20);
    }

    public async Task<NoteAsrTranscriptHistoryDto> TranscriptEditHistoryAsync(Guid id,
        CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var state = await tasks.ReadAsync(owner, id, ct);
        return await NoteEditHistoryAsync(state.NoteId, ct);
    }

    public async Task<NoteAsrTranscriptHistoryDto> NoteEditHistoryAsync(Guid noteId,
        CancellationToken ct, Guid? operationId = null)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        await RequireActiveNoteAsync(owner, noteId, "读取笔记编辑历史", ct);
        var history = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            await materials.EnsureNoteActiveAsync(owner, noteId, lockedCt);
            var current = await ReconcileTranscriptEditHistoryLockedAsync(owner, noteId, lockedCt);
            if (current.Revision == Guid.Empty)
                await tasks.SaveTranscriptEditHistoryLockedAsync(current, lockedCt);
            return current;
        }, ct);
        return DescribeTranscriptEditHistory(history, operationId);
    }

    public async Task<NoteAsrTranscriptHistoryDto> UndoTranscriptEditAsync(Guid id,
        NoteAsrTranscriptHistoryOperationRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var state = await tasks.ReadAsync(owner, id, ct);
        return await ApplyNoteEditHistoryAsync(state.NoteId, request, redo: false, ct);
    }

    public async Task<NoteAsrTranscriptHistoryDto> RedoTranscriptEditAsync(Guid id,
        NoteAsrTranscriptHistoryOperationRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var state = await tasks.ReadAsync(owner, id, ct);
        return await ApplyNoteEditHistoryAsync(state.NoteId, request, redo: true, ct);
    }

    public Task<NoteAsrTranscriptHistoryDto> UndoNoteEditAsync(Guid noteId,
        NoteAsrTranscriptHistoryOperationRequest request, CancellationToken ct) =>
        ApplyNoteEditHistoryAsync(noteId, request, redo: false, ct);

    public Task<NoteAsrTranscriptHistoryDto> RedoNoteEditAsync(Guid noteId,
        NoteAsrTranscriptHistoryOperationRequest request, CancellationToken ct) =>
        ApplyNoteEditHistoryAsync(noteId, request, redo: true, ct);

    private async Task<NoteAsrTranscriptHistoryDto> ApplyNoteEditHistoryAsync(Guid noteId,
        NoteAsrTranscriptHistoryOperationRequest request, bool redo, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        if (request.ExpectedHistoryRevision == Guid.Empty)
            throw new DomainException(40001, "文字编辑历史版本无效");
        await RequireActiveNoteAsync(owner, noteId, redo ? "重做笔记修改" : "撤销笔记修改", ct);

        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            await materials.EnsureNoteActiveAsync(owner, noteId, lockedCt);
            var history = await ReconcileTranscriptEditHistoryLockedAsync(owner, noteId, lockedCt);
            var action = redo ? "redo" : "undo";
            var fingerprint = SegmentOperationFingerprint("note-history-" + action, -1,
                request.ExpectedHistoryRevision.ToString("N"));
            if (history.OperationReceipts.TryGetValue(request.OperationId, out var receipt))
            {
                if (!string.Equals(receipt, fingerprint, StringComparison.Ordinal))
                    throw new DomainException(40901, "操作标识已绑定另一项笔记历史操作");
                return DescribeTranscriptEditHistory(history, request.OperationId);
            }

            var pending = history.Pending.SingleOrDefault(item => item.OperationId == request.OperationId);
            if (pending is not null)
            {
                if (!string.Equals(pending.Fingerprint, fingerprint, StringComparison.Ordinal) ||
                    pending.Action != (redo ? "material-redo" : "material-undo"))
                    throw new DomainException(40901, "操作标识已绑定另一项笔记历史操作");
                await ApplyPendingMaterialHistoryAsync(owner, history, pending, lockedCt);
                history = await ReconcileTranscriptEditHistoryLockedAsync(owner, noteId, lockedCt);
                return DescribeTranscriptEditHistory(history, request.OperationId);
            }

            if (history.Revision != request.ExpectedHistoryRevision)
                throw new DomainException(40901, "同篇笔记的内容已在另一处修改，请刷新后核对");

            var sourceStack = redo ? history.RedoStack : history.UndoStack;
            if (sourceStack.Count == 0)
                throw new DomainException(40901, redo ? "没有可重做的笔记修改" : "没有可撤销的笔记修改");
            var entry = sourceStack[^1];
            if (string.Equals(entry.Kind, "material", StringComparison.Ordinal))
            {
                var expectedVersionId = redo ? entry.BeforeVersionId : entry.AfterVersionId;
                var targetVersionId = redo ? entry.AfterVersionId : entry.BeforeVersionId;
                if (expectedVersionId is null || targetVersionId is null)
                    throw new DomainException(40901, "该材料版本没有可恢复的前一版本");
                var current = await materials.GetCurrentAsync(owner, noteId, lockedCt);
                if (current.Upload.VersionId != expectedVersionId)
                {
                    history.UndoStack.RemoveAll(item => item.Id == entry.Id);
                    history.RedoStack.RemoveAll(item => item.Id == entry.Id);
                    await tasks.SaveTranscriptEditHistoryLockedAsync(history, lockedCt);
                    throw new DomainException(40901, "当前材料版本已变化，旧笔记历史已清除，请刷新后继续");
                }
                pending = new NoteAsrTranscriptEditHistoryPending
                {
                    OperationId = request.OperationId,
                    Fingerprint = fingerprint,
                    Action = redo ? "material-redo" : "material-undo",
                    Entry = entry,
                    EntryId = entry.Id,
                    ExpectedVersionId = expectedVersionId,
                    TargetVersionId = targetVersionId,
                    MaterialFingerprint = NoteMaterialUploadStore.MaterialPromotionFingerprint(
                        targetVersionId.Value, expectedVersionId)
                };
                history.Pending.Add(pending);
                await tasks.SaveTranscriptEditHistoryLockedAsync(history, lockedCt);
                await ApplyPendingMaterialHistoryAsync(owner, history, pending, lockedCt);
                history = await ReconcileTranscriptEditHistoryLockedAsync(owner, noteId, lockedCt);
                return DescribeTranscriptEditHistory(history, request.OperationId);
            }

            if (string.Equals(entry.Kind, "derived", StringComparison.Ordinal))
            {
                if (_derived is null || entry.DerivedArtifactId is not { } artifactId)
                    throw new InvalidDataException("概览编辑历史缺少派生产物服务");
                var expectedVersionId = redo ? entry.BeforeVersionId : entry.AfterVersionId;
                var targetVersionId = redo ? entry.AfterVersionId : entry.BeforeVersionId;
                if (expectedVersionId is null || targetVersionId is null)
                    throw new DomainException(40901, "该概览历史没有可恢复版本");
                var artifact = await _derived.DescribeArtifactAsync(owner, artifactId, lockedCt);
                if (artifact.HeadVersionId != expectedVersionId)
                {
                    history.UndoStack.RemoveAll(item => item.Id == entry.Id);
                    history.RedoStack.RemoveAll(item => item.Id == entry.Id);
                    await tasks.SaveTranscriptEditHistoryLockedAsync(history, lockedCt);
                    throw new DomainException(40901, "当前概览版本已变化，旧笔记历史已清除，请刷新后继续");
                }

                var pendingDerived = new NoteAsrTranscriptEditHistoryPending
                {
                    OperationId = request.OperationId,
                    Fingerprint = fingerprint,
                    Action = redo ? "derived-redo" : "derived-undo",
                    Entry = entry,
                    EntryId = entry.Id,
                    ExpectedVersionId = expectedVersionId,
                    ExpectedHeadRevision = artifact.Revision,
                    TargetVersionId = targetVersionId
                };
                history.Pending.Add(pendingDerived);
                await tasks.SaveTranscriptEditHistoryLockedAsync(history, lockedCt);
                await _derived.SelectHeadForHistoryAsync(owner, artifactId,
                    expectedVersionId.Value, artifact.Revision, targetVersionId.Value,
                    request.OperationId, lockedCt);
                CompleteTranscriptEditHistoryMutation(history, pendingDerived);
                await tasks.SaveTranscriptEditHistoryLockedAsync(history, lockedCt);
                return DescribeTranscriptEditHistory(history, request.OperationId);
            }

            var target = await tasks.ReadAsync(owner, entry.TaskId, lockedCt);
            if (target.NoteId != noteId)
                throw new InvalidDataException("Transcript edit history points to another note");
            var step = GetStep(target, entry.SegmentIndex);
            var expectedValue = redo ? entry.Before : entry.After;
            var nextValue = redo ? entry.After : entry.Before;
            if (expectedValue is null || nextValue is null)
                throw new InvalidDataException("Transcript edit history is missing its text values");
            var currentValue = NoteAsrTranscriptProjection.CaptureEditValue(step);
            if (step.NoContentMarked ||
                NoteAsrTranscriptProjection.ResultIdentity(step) != entry.ResultIdentity ||
                !NoteAsrTranscriptProjection.SameEditValue(currentValue, expectedValue))
            {
                history.UndoStack.RemoveAll(item => item.Id == entry.Id);
                history.RedoStack.RemoveAll(item => item.Id == entry.Id);
                await tasks.SaveTranscriptEditHistoryLockedAsync(history, lockedCt);
                throw new DomainException(40901, "当前转写结果已变化，旧文字历史已清除，请刷新后继续");
            }

            history.Pending.Add(new NoteAsrTranscriptEditHistoryPending
            {
                OperationId = request.OperationId,
                Fingerprint = fingerprint,
                Action = action,
                Entry = entry,
                EntryId = entry.Id
            });
            await tasks.SaveTranscriptEditHistoryLockedAsync(history, lockedCt);

            NoteAsrTranscriptProjection.RestoreEditValue(step, nextValue);
            step.LastDispositionOperationId = request.OperationId;
            target.SegmentOperations[request.OperationId] = fingerprint;
            await tasks.SaveCheckpointLockedAsync(target, lockedCt);
            history = await ReconcileTranscriptEditHistoryLockedAsync(owner, noteId, lockedCt);
            return DescribeTranscriptEditHistory(history, request.OperationId);
        }, ct);
    }

    public async Task<NoteMaterialUploadDto> CompleteMaterialVersionAsync(Guid versionId,
        CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var before = await materials.GetAsync(owner, versionId, ct);
        // Material store commands acquire the account ledger lock themselves. Keep the task lock
        // for history sequencing without holding a ledger lease across those commands.
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var expectedVersionId = before.Upload.BaseVersionId;
            var recordsHistory = expectedVersionId is { } baseVersionId &&
                baseVersionId != versionId &&
                (await materials.GetCurrentAsync(owner, before.Upload.NoteId, lockedCt))
                    .Upload.VersionId == baseVersionId;
            var fingerprint = NoteMaterialUploadStore.MaterialPromotionFingerprint(versionId,
                expectedVersionId);
            var operationId = MaterialHistoryOperationId(fingerprint);
            var pending = recordsHistory
                ? await BeginMaterialHistoryOperationLockedAsync(owner, before.Upload.NoteId,
                    "material-complete", expectedVersionId!.Value, versionId, operationId,
                    fingerprint, lockedCt)
                : null;
            try
            {
                var completed = await materials.CompleteAsync(owner, versionId, makeCurrent: true,
                    ct: lockedCt, operationId: operationId);
                if (pending is not null)
                    _ = await ReconcileTranscriptEditHistoryLockedAsync(owner,
                        completed.NoteId, lockedCt);
                return completed;
            }
            catch
            {
                if (pending is not null)
                    await DiscardUnappliedMaterialHistoryOperationLockedAsync(owner,
                        before.Upload.NoteId, pending, lockedCt);
                throw;
            }
        }, ct);
    }

    public async Task<NoteMaterialUploadDto> PromoteMaterialVersionAsync(Guid versionId,
        Guid? expectedCurrentVersionId, Guid requestedOperationId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var version = await materials.GetAsync(owner, versionId, ct);
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var previous = await materials.GetCurrentAsync(owner, version.Upload.NoteId, lockedCt);
            var recordsHistory = previous.Upload.VersionId != versionId &&
                previous.Upload.VersionId == expectedCurrentVersionId;
            var fingerprint = NoteMaterialUploadStore.MaterialPromotionFingerprint(versionId,
                expectedCurrentVersionId);
            var operationId = requestedOperationId == Guid.Empty
                ? MaterialHistoryOperationId(fingerprint) : requestedOperationId;
            var pending = recordsHistory
                ? await BeginMaterialHistoryOperationLockedAsync(owner, version.Upload.NoteId,
                    "material-promote", previous.Upload.VersionId, versionId, operationId,
                    fingerprint, lockedCt)
                : null;
            try
            {
                var promoted = await materials.PromoteAsync(owner, versionId,
                    expectedCurrentVersionId, lockedCt, operationId);
                if (pending is not null)
                    _ = await ReconcileTranscriptEditHistoryLockedAsync(owner,
                        promoted.NoteId, lockedCt);
                return promoted;
            }
            catch
            {
                if (pending is not null)
                    await DiscardUnappliedMaterialHistoryOperationLockedAsync(owner,
                        version.Upload.NoteId, pending, lockedCt);
                throw;
            }
        }, ct);
    }

    public async Task<NoteMaterialUploadDto> ResolveMaterialConflictAsync(Guid versionId,
        Guid expectedCurrentVersionId, Guid requestedOperationId, CancellationToken ct,
        IReadOnlyList<NativeNoteMemberResolutionRequest>? memberResolutions = null)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var version = await materials.GetAsync(owner, versionId, ct);
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await materials.GetCurrentAsync(owner, version.Upload.NoteId, lockedCt);
            var recordsHistory = current.Upload.VersionId == expectedCurrentVersionId &&
                current.Upload.VersionId != versionId;
            var fingerprint = NoteMaterialUploadStore.MaterialResolutionFingerprint(versionId,
                expectedCurrentVersionId, memberResolutions);
            var operationId = requestedOperationId == Guid.Empty
                ? MaterialHistoryOperationId(fingerprint) : requestedOperationId;
            var pending = recordsHistory
                ? await BeginMaterialHistoryOperationLockedAsync(owner, version.Upload.NoteId,
                    "material-resolve", expectedCurrentVersionId, versionId, operationId,
                    fingerprint, lockedCt, memberResolutions)
                : null;
            try
            {
                var resolved = await materials.ResolveConflictAsync(owner, versionId,
                    expectedCurrentVersionId, lockedCt, operationId, memberResolutions);
                if (pending is not null)
                    _ = await ReconcileTranscriptEditHistoryLockedAsync(owner,
                        resolved.NoteId, lockedCt);
                return resolved;
            }
            catch
            {
                if (pending is not null)
                    await DiscardUnappliedMaterialHistoryOperationLockedAsync(owner,
                        version.Upload.NoteId, pending, lockedCt);
                throw;
            }
        }, ct);
    }

    private async Task<NoteAsrTranscriptEditHistoryPending?> BeginMaterialHistoryOperationLockedAsync(
        Guid owner, Guid noteId, string action, Guid beforeVersionId, Guid targetVersionId,
        Guid operationId, string fingerprint, CancellationToken ct,
        IReadOnlyList<NativeNoteMemberResolutionRequest>? memberResolutions = null)
    {
        var history = await ReconcileTranscriptEditHistoryLockedAsync(owner, noteId, ct);
        if (history.OperationReceipts.TryGetValue(operationId, out var receipt))
        {
            if (!string.Equals(receipt, fingerprint, StringComparison.Ordinal))
                throw new DomainException(40901, "材料操作标识已绑定另一项笔记修改");
            return null;
        }
        var existing = history.Pending.SingleOrDefault(item => item.OperationId == operationId);
        if (existing is not null)
        {
            if (!string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal) ||
                existing.Action != action)
                throw new DomainException(40901, "材料操作标识已绑定另一项笔记修改");
            return existing;
        }
        var entry = new NoteAsrTranscriptEditHistoryEntry
        {
            Kind = "material",
            BeforeVersionId = beforeVersionId,
            AfterVersionId = targetVersionId,
            ResultIdentity = $"material:{targetVersionId:D}",
            LastOperationId = operationId
        };
        var pending = new NoteAsrTranscriptEditHistoryPending
        {
            OperationId = operationId,
            Fingerprint = fingerprint,
            MaterialFingerprint = fingerprint,
            Action = action,
            Entry = entry,
            ExpectedVersionId = beforeVersionId,
            TargetVersionId = targetVersionId,
            MemberResolutions = memberResolutions?.ToList()
        };
        history.Pending.Add(pending);
        await tasks.SaveTranscriptEditHistoryLockedAsync(history, ct);
        return pending;
    }

    private async Task DiscardUnappliedMaterialHistoryOperationLockedAsync(Guid owner,
        Guid noteId, NoteAsrTranscriptEditHistoryPending pending, CancellationToken ct)
    {
        var fingerprint = pending.MaterialFingerprint ?? pending.Fingerprint;
        if (await materials.GetMaterialEditOperationResultVersionIdAsync(owner,
                pending.OperationId, fingerprint, ct) is not null)
            return;
        if (pending.ExpectedVersionId is { } expectedVersionId)
        {
            var current = await materials.GetCurrentAsync(owner, noteId, ct);
            if (current.Upload.VersionId != expectedVersionId) return;
        }
        var latest = await tasks.ReadTranscriptEditHistoryLockedAsync(owner, noteId, ct);
        if (latest.Pending.RemoveAll(item => item.OperationId == pending.OperationId) > 0)
            await tasks.SaveTranscriptEditHistoryLockedAsync(latest, ct);
    }

    private async Task<Guid> ApplyPendingMaterialHistoryAsync(Guid owner,
        NoteAsrTranscriptEditHistory history, NoteAsrTranscriptEditHistoryPending pending,
        CancellationToken ct)
    {
        if (pending.ExpectedVersionId is not { } expectedVersionId ||
            pending.TargetVersionId is not { } targetVersionId)
            throw new InvalidDataException("Material history operation is missing its version identities");
        var materialFingerprint = pending.MaterialFingerprint ?? pending.Fingerprint;
        var recordedResult = await materials.GetMaterialEditOperationResultVersionIdAsync(owner,
            pending.OperationId, materialFingerprint, ct);
        if (recordedResult is { } resultVersionId) return resultVersionId;
        try
        {
            var result = pending.Action switch
            {
                "material-complete" => await materials.CompleteAsync(owner, targetVersionId,
                    makeCurrent: true, ct: ct, operationId: pending.OperationId),
                "material-promote" or "material-undo" or "material-redo" =>
                    await materials.PromoteAsync(owner, targetVersionId, expectedVersionId, ct,
                        pending.OperationId),
                "material-resolve" => await materials.ResolveConflictAsync(owner, targetVersionId,
                    expectedVersionId, ct, pending.OperationId, pending.MemberResolutions),
                _ => throw new InvalidDataException("Material history operation has an unknown action")
            };
            return result.CurrentVersionId ?? result.VersionId;
        }
        catch
        {
            await DiscardUnappliedMaterialHistoryOperationLockedAsync(owner, history.NoteId,
                pending, ct);
            throw;
        }
    }

    private async Task<NoteAsrState> SaveTranscriptEditWithHistoryLockedAsync(NoteAsrState current,
        NoteAsrStep step, NoteAsrTranscriptEditValue before, NoteAsrTranscriptEditValue after,
        string? sentenceId, Guid? editSessionId, Guid operationId, string fingerprint,
        NoteAsrTranscriptEditHistory history, CancellationToken ct)
    {
        if (NoteAsrTranscriptProjection.SameEditValue(before, after))
            return await tasks.SaveCheckpointLockedAsync(current, ct);

        var resultIdentity = NoteAsrTranscriptProjection.ResultIdentity(step);
        var entry = new NoteAsrTranscriptEditHistoryEntry
        {
            TaskId = current.Request.TaskId,
            SegmentIndex = step.Index,
            SentenceId = sentenceId,
            EditSessionId = editSessionId,
            ResultIdentity = resultIdentity,
            Before = before,
            After = after,
            LastOperationId = operationId
        };
        var previous = history.UndoStack.LastOrDefault();
        var coalesceEntryId = editSessionId is { } sessionId && previous is not null &&
            previous.EditSessionId == sessionId && previous.TaskId == entry.TaskId &&
            previous.SegmentIndex == entry.SegmentIndex && previous.SentenceId == entry.SentenceId &&
            previous.ResultIdentity == resultIdentity
                ? previous.Id : (Guid?)null;
        history.Pending.Add(new NoteAsrTranscriptEditHistoryPending
        {
            OperationId = operationId,
            Fingerprint = fingerprint,
            Action = "edit",
            Entry = entry,
            CoalesceEntryId = coalesceEntryId
        });
        await tasks.SaveTranscriptEditHistoryLockedAsync(history, ct);

        var saved = await tasks.SaveCheckpointLockedAsync(current, ct);
        history = await ReconcileTranscriptEditHistoryLockedAsync(current.Owner,
            current.NoteId, ct);
        return saved;
    }

    internal async Task<NoteAsrTranscriptEditHistory> ReconcileTranscriptEditHistoryLockedAsync(
        Guid owner, Guid noteId, CancellationToken ct)
    {
        var history = await tasks.ReadTranscriptEditHistoryLockedAsync(owner, noteId, ct);
        if (history.Pending.Count == 0) return history;

        var changed = false;
        var taskIds = await tasks.ListForNoteLockedAsync(owner, noteId, ct);
        foreach (var pending in history.Pending.ToArray())
        {
            if (pending.Action == "derived-edit")
            {
                var entry = pending.Entry ?? throw new InvalidDataException(
                    "Overview edit history is missing its entry");
                if (_derived is null || entry.DerivedArtifactId is not { } artifactId ||
                    entry.AfterVersionId is not { } afterVersionId)
                    throw new InvalidDataException("Overview edit history is missing its derived version");
                try
                {
                    var version = await _derived.GetVersionAsync(owner, artifactId, afterVersionId, ct);
                    var artifact = await _derived.DescribeArtifactAsync(owner, artifactId, ct);
                    if (artifact.HeadVersionId == afterVersionId &&
                        version.ParentVersionId == entry.BeforeVersionId && !version.HasConflict)
                        CompleteTranscriptEditHistoryMutation(history, pending);
                    else if (version.ParentVersionId == entry.BeforeVersionId && !version.HasConflict)
                        CompleteTranscriptEditHistoryReceipt(history, pending);
                    else
                        history.Pending.Remove(pending);
                }
                catch (DomainException error) when (error.ErrorCode == 40401)
                {
                    history.Pending.Remove(pending);
                }
                changed = true;
                continue;
            }

            if (pending.Action is "derived-undo" or "derived-redo")
            {
                var entry = pending.Entry ?? throw new InvalidDataException(
                    "Overview history operation is missing its entry");
                if (_derived is null || entry.DerivedArtifactId is not { } artifactId ||
                    pending.ExpectedVersionId is not { } expectedVersionId ||
                    pending.TargetVersionId is not { } targetVersionId)
                    throw new InvalidDataException("Overview history operation is missing its version identities");
                var artifact = await _derived.DescribeArtifactAsync(owner, artifactId, ct);
                if (artifact.HeadVersionId == targetVersionId &&
                    await _derived.IsHeadFromHistoryOperationAsync(owner, artifactId,
                        targetVersionId, pending.OperationId, ct))
                {
                    CompleteTranscriptEditHistoryMutation(history, pending);
                    changed = true;
                    continue;
                }
                if (artifact.HeadVersionId == targetVersionId)
                {
                    history.Pending.Remove(pending);
                    changed = true;
                    continue;
                }
                if (artifact.HeadVersionId == expectedVersionId)
                {
                    if (pending.ExpectedHeadRevision is not { } expectedHeadRevision)
                    {
                        // Legacy pending rows have no original CAS revision. Reusing the
                        // current revision would turn an unverified old operation into a
                        // fresh history mutation after the head had changed.
                        history.Pending.Remove(pending);
                        changed = true;
                        continue;
                    }
                    if (artifact.Revision == expectedHeadRevision)
                        await _derived.SelectHeadForHistoryAsync(owner, artifactId,
                            expectedVersionId, expectedHeadRevision, targetVersionId,
                            pending.OperationId, ct);
                }
                artifact = await _derived.DescribeArtifactAsync(owner, artifactId, ct);
                if (artifact.HeadVersionId == targetVersionId &&
                    await _derived.IsHeadFromHistoryOperationAsync(owner, artifactId,
                        targetVersionId, pending.OperationId, ct))
                    CompleteTranscriptEditHistoryMutation(history, pending);
                else
                    history.Pending.Remove(pending);
                changed = true;
                continue;
            }

            if (pending.Action.StartsWith("material-", StringComparison.Ordinal))
            {
                if (pending.ExpectedVersionId is not { } expectedVersionId ||
                    pending.TargetVersionId is null)
                    throw new InvalidDataException("Material history operation is missing its version identities");
                var resultVersionId = await ApplyPendingMaterialHistoryAsync(owner, history,
                    pending, ct);
                if (pending.Action is "material-undo" or "material-redo")
                {
                    CompleteTranscriptEditHistoryMutation(history, pending);
                    changed = true;
                    continue;
                }
                if (resultVersionId == expectedVersionId)
                {
                    history.Pending.Remove(pending);
                    changed = true;
                    continue;
                }
                var materialEntry = pending.Entry ?? throw new InvalidDataException(
                    "Material history operation is missing its entry");
                materialEntry.AfterVersionId = resultVersionId;
                materialEntry.ResultIdentity = $"material:{resultVersionId:D}";
                CompleteTranscriptEditHistoryMutation(history, pending);
                changed = true;
                continue;
            }

            var taskId = pending.Entry?.TaskId ?? history.UndoStack.Concat(history.RedoStack)
                .SingleOrDefault(entry => entry.Id == pending.EntryId)?.TaskId;
            if (taskId is null || !taskIds.Contains(taskId.Value))
            {
                history.Pending.Remove(pending);
                changed = true;
                continue;
            }

            var task = await tasks.ReadAsync(owner, taskId.Value, ct);
            if (!task.SegmentOperations.TryGetValue(pending.OperationId, out var recordedFingerprint))
            {
                history.Pending.Remove(pending);
                changed = true;
                continue;
            }
            if (!string.Equals(recordedFingerprint, pending.Fingerprint, StringComparison.Ordinal))
                throw new DomainException(40901, "操作标识已绑定另一项文字编辑");

            CompleteTranscriptEditHistoryMutation(history, pending);
            changed = true;
        }

        if (changed) await tasks.SaveTranscriptEditHistoryLockedAsync(history, ct);
        return history;
    }

    private static void CompleteTranscriptEditHistoryMutation(NoteAsrTranscriptEditHistory history,
        NoteAsrTranscriptEditHistoryPending pending)
    {
        CompleteTranscriptEditHistoryReceipt(history, pending);
        if (pending.Action == "edit" && pending.Entry is { } newEntry)
        {
            var coalesced = pending.CoalesceEntryId is { } entryId
                ? history.UndoStack.SingleOrDefault(entry => entry.Id == entryId) : null;
            if (coalesced is null)
                history.UndoStack.Add(newEntry);
            else
            {
                coalesced.After = newEntry.After;
                coalesced.LastOperationId = newEntry.LastOperationId;
                coalesced.UpdatedAt = DateTimeOffset.UtcNow;
                if (coalesced.Before is not null && coalesced.After is not null &&
                    NoteAsrTranscriptProjection.SameEditValue(coalesced.Before, coalesced.After))
                    history.UndoStack.Remove(coalesced);
            }
            history.RedoStack.Clear();
        }
        else if (pending.Action == "derived-edit" && pending.Entry is { } derivedEntry)
        {
            var coalesced = pending.CoalesceEntryId is { } entryId
                ? history.UndoStack.SingleOrDefault(entry => entry.Id == entryId)
                : null;
            if (coalesced is null)
                history.UndoStack.Add(derivedEntry);
            else
            {
                coalesced.AfterVersionId = derivedEntry.AfterVersionId;
                coalesced.ResultIdentity = derivedEntry.ResultIdentity;
                coalesced.LastOperationId = derivedEntry.LastOperationId;
                coalesced.UpdatedAt = DateTimeOffset.UtcNow;
            }
            history.RedoStack.Clear();
        }
        else if (pending.Action is "material-complete" or "material-promote" or "material-resolve")
        {
            history.UndoStack.Add(pending.Entry ?? throw new InvalidDataException(
                "Material history operation is missing its entry"));
            history.RedoStack.Clear();
        }
        else if (pending.Action == "undo" && pending.EntryId is { } undoId &&
            history.UndoStack.LastOrDefault()?.Id == undoId)
        {
            history.UndoStack.RemoveAt(history.UndoStack.Count - 1);
            if (pending.Entry is not { } entry)
                throw new InvalidDataException("Transcript history undo entry is missing");
            if (history.RedoStack.All(item => item.Id != undoId)) history.RedoStack.Add(entry);
        }
        else if (pending.Action == "redo" && pending.EntryId is { } redoId &&
            history.RedoStack.LastOrDefault()?.Id == redoId)
        {
            history.RedoStack.RemoveAt(history.RedoStack.Count - 1);
            history.UndoStack.Add(pending.Entry ?? throw new InvalidDataException(
                "Transcript history redo entry is missing"));
        }
        else if (pending.Action == "material-undo" && pending.EntryId is { } materialUndoId &&
            history.UndoStack.LastOrDefault()?.Id == materialUndoId)
        {
            history.UndoStack.RemoveAt(history.UndoStack.Count - 1);
            if (history.RedoStack.All(item => item.Id != materialUndoId)) history.RedoStack.Add(
                pending.Entry ?? throw new InvalidDataException("Material history undo entry is missing"));
        }
        else if (pending.Action == "material-redo" && pending.EntryId is { } materialRedoId &&
            history.RedoStack.LastOrDefault()?.Id == materialRedoId)
        {
            history.RedoStack.RemoveAt(history.RedoStack.Count - 1);
            history.UndoStack.Add(pending.Entry ?? throw new InvalidDataException(
                "Material history redo entry is missing"));
        }
        else if (pending.Action == "derived-undo" && pending.EntryId is { } derivedUndoId &&
            history.UndoStack.LastOrDefault()?.Id == derivedUndoId)
        {
            history.UndoStack.RemoveAt(history.UndoStack.Count - 1);
            if (history.RedoStack.All(item => item.Id != derivedUndoId))
                history.RedoStack.Add(pending.Entry ?? throw new InvalidDataException(
                    "Derived history undo entry is missing"));
        }
        else if (pending.Action == "derived-redo" && pending.EntryId is { } derivedRedoId &&
            history.RedoStack.LastOrDefault()?.Id == derivedRedoId)
        {
            history.RedoStack.RemoveAt(history.RedoStack.Count - 1);
            history.UndoStack.Add(pending.Entry ?? throw new InvalidDataException(
                "Derived history redo entry is missing"));
        }
    }

    private static void CompleteTranscriptEditHistoryReceipt(
        NoteAsrTranscriptEditHistory history, NoteAsrTranscriptEditHistoryPending pending)
    {
        history.Pending.Remove(pending);
        history.OperationReceipts[pending.OperationId] = pending.Fingerprint;
    }

    private static NoteAsrTranscriptHistoryDto DescribeTranscriptEditHistory(
        NoteAsrTranscriptEditHistory history, Guid? operationId = null) =>
        new(history.Revision, history.UndoStack.Count > 0, history.RedoStack.Count > 0,
            operationId is { } id && history.OperationReceipts.ContainsKey(id) ? id : null);

    public async Task<NoteAsrTranscriptExportResult?> ExportTranscriptForVersionAsync(
        Guid versionId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var task = await tasks.TryReadInitialForVersionAsync(owner, versionId, ct);
        if (task is null) return null;
        return await ExportTranscriptAsync(task.Request.TaskId, ct);
    }

    public async Task<NoteAsrTranscriptExportResult> ExportTranscriptAsync(Guid id,
        CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var state = await ReconcileAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "导出转写", ct);

        var segments = new List<NoteAsrSegmentDto>();
        var offset = 0;
        while (true)
        {
            var page = await SegmentsAsync(id, offset, 20, ct);
            segments.AddRange(page.Items);
            offset += page.Items.Count;
            if (offset >= page.Total || page.Items.Count == 0) break;
        }

        var speakers = segments.SelectMany(segment => segment.Speakers ?? [])
            .GroupBy(speaker => speaker.SpeakerId).Select(group =>
                new NoteAsrTranscriptExportSpeakerDto(group.Key, group.First().Name))
            .OrderBy(speaker => speaker.SpeakerId).ToArray();
        var exportedSegments = segments.Select(segment =>
        {
            var sentences = (segment.Sentences ?? []).Select(sentence =>
                new NoteAsrTranscriptExportSentenceDto(
                    sentence.Id, sentence.Ordinal,
                    (long)Math.Round(
                        sentence.StartSeconds * NoteAsrPlan.SampleRate, MidpointRounding.AwayFromZero),
                    (long)Math.Round(
                        sentence.EndSeconds * NoteAsrPlan.SampleRate, MidpointRounding.AwayFromZero),
                    sentence.Text, sentence.ModelSpeaker, sentence.SpeakerId, sentence.SpeakerName,
                    sentence.HasSpeakerOverride ? "manual" : sentence.ModelSpeaker is null ? "unlabeled" : "model",
                    sentence.SourceRequestId, sentence.HasSpeakerOverride)).ToArray();
            return new NoteAsrTranscriptExportSegmentDto(segment.Index, segment.RecordingId,
                segment.RecordingOffsetSamples, segment.TimelineOffsetSamples, segment.Samples,
                segment.Status, segment.Transcript, segment.TranscriptManuallyModified,
                segment.TranscriptManuallyCleared, segment.SentenceTimelineIssue,
                segment.SentenceTimelineHasGaps, segment.SentenceTimelineHasOverlaps,
                segment.SourceSpans ?? [], sentences);
        }).ToArray();
        var transcript = new NoteAsrTranscriptExportDto(1, state.NoteId, state.Request.VersionId,
            state.Request.TaskId, NoteAsrPlan.SampleRate, "recording-relative PCM samples", speakers,
            exportedSegments);
        return new(transcript, BuildTranscriptMarkdown(transcript));
    }

    private static string BuildTranscriptMarkdown(NoteAsrTranscriptExportDto transcript)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# 转写");
        builder.AppendLine();
        builder.AppendLine($"- 采样率：{transcript.SampleRate} Hz");
        builder.AppendLine("- 时间基准：录音内 PCM 样本，句级位置为模型估算");
        builder.AppendLine();
        foreach (var segment in transcript.Segments)
        {
            var start = FormatSamples(segment.RecordingOffsetSamples, transcript.SampleRate);
            var end = FormatSamples(segment.RecordingOffsetSamples + segment.Samples, transcript.SampleRate);
            builder.AppendLine($"## 第 {segment.Index + 1} 片 · {start}–{end}");
            if (segment.Status == "NoContent")
            {
                builder.AppendLine("（人工标记为无内容）");
                builder.AppendLine();
                continue;
            }
            if (segment.Sentences.Count == 0)
            {
                builder.AppendLine(string.IsNullOrWhiteSpace(segment.Transcript) ? "（暂无转写文字）" : segment.Transcript);
            }
            else
            {
                foreach (var sentence in segment.Sentences)
                {
                    var speaker = sentence.SpeakerName ?? sentence.ModelSpeaker ?? "未标注";
                    var source = sentence.SpeakerSource == "manual" ? "人工" : "模型";
                    builder.AppendLine($"- ≈{FormatSamples(sentence.RecordingStartSamplesEstimate, transcript.SampleRate)}–{FormatSamples(sentence.RecordingEndSamplesEstimate, transcript.SampleRate)} · {speaker}（{source}） {sentence.Text}");
                }
            }
            if (!string.IsNullOrWhiteSpace(segment.SentenceTimelineIssue))
                builder.AppendLine($"\n> 句级定位回退：{segment.SentenceTimelineIssue}");
            builder.AppendLine();
        }
        return builder.ToString();
    }

    private static string FormatSamples(long samples, int sampleRate)
    {
        var seconds = Math.Max(0, samples) / (double)Math.Max(1, sampleRate);
        var minutes = (int)(seconds / 60);
        return $"{minutes:00}:{seconds - minutes * 60:00.000}";
    }

    public async Task<NoteAsrSpeakersDto> SpeakersAsync(Guid id, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var reconciled = await ReconcileAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, reconciled.NoteId, "读取说话人", ct);
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var state = await tasks.ReadAsync(owner, id, lockedCt);
            var speakerUsage = await tasks.ReadSpeakerUsageLockedAsync(owner, state.NoteId, lockedCt);
            state.Speakers = CloneSpeakers(speakerUsage.Speakers);
            await using var lifecycle = await materials.LockReadableNoteAsync(owner, state.NoteId, lockedCt);
            foreach (var step in state.Steps) NoteAsrTranscriptProjection.EnsureCurrent(step);
            return new NoteAsrSpeakersDto(speakerUsage.Revision,
                NoteAsrTranscriptProjection.SpeakersFor(state, speakerUsage.SentenceCounts));
        }, ct);
    }

    public async Task<NoteAsrTaskDto> CreateSpeakerAsync(Guid id,
        NoteAsrSpeakerRenameRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        var name = NormalizeSpeakerName(request.Name);
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "命名说话人", ct);
        var updated = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("speaker-create", -1,
                name + "\n" + request.ExpectedSpeakerRevision.ToString("N"));
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out _)) return current;
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            var registry = await tasks.ReadSpeakerRegistryLockedAsync(owner, current.NoteId, lockedCt);
            var resumed = TryReadSpeakerOperationReceipt(registry, request.OperationId, fingerprint);
            if (!resumed && current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            var speakers = CloneSpeakers(registry.Speakers);
            if (!resumed)
            {
                RequireSpeakerRegistryRevision(registry, request.ExpectedSpeakerRevision);
                if (!speakers.Any(x => x.MergedIntoSpeakerId is null &&
                        string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                    speakers.Add(new NoteAsrSpeaker { Id = Guid.NewGuid(), Name = name });
                registry.Speakers = speakers;
                registry.OperationReceipts[request.OperationId] = fingerprint;
                await tasks.SaveSpeakerRegistryLockedAsync(registry, lockedCt);
            }
            current.Speakers = CloneSpeakers(speakers);
            current.SegmentOperations[request.OperationId] = fingerprint;
            return await tasks.SaveCheckpointLockedAsync(current, lockedCt);
        }, ct);
        return Describe(updated);
    }

    public async Task<NoteAsrTaskDto> RenameSpeakerAsync(Guid id, Guid speakerId,
        NoteAsrSpeakerRenameRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        var name = NormalizeSpeakerName(request.Name);
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "修改说话人名称", ct);
        var updated = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("speaker-rename", -1,
                speakerId + ":" + name + ":" + request.ExpectedSpeakerRevision.ToString("N"));
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out _)) return current;
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            var registry = await tasks.ReadSpeakerRegistryLockedAsync(owner, current.NoteId, lockedCt);
            var resumed = TryReadSpeakerOperationReceipt(registry, request.OperationId, fingerprint);
            if (!resumed && current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            var speakers = CloneSpeakers(registry.Speakers);
            var canonicalSpeakerId = NoteAsrTranscriptProjection.ResolveSpeakerId(speakers, speakerId);
            var speaker = speakers.SingleOrDefault(x => x.Id == canonicalSpeakerId && x.MergedIntoSpeakerId is null)
                ?? throw new DomainException(40401, "说话人不存在");
            if (!resumed)
            {
                RequireSpeakerRegistryRevision(registry, request.ExpectedSpeakerRevision);
                if (speakers.Any(x => x.Id != canonicalSpeakerId && x.MergedIntoSpeakerId is null &&
                        string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw new DomainException(40901, "本篇已有同名说话人");
                speaker.Name = name;
                registry.OperationReceipts[request.OperationId] = fingerprint;
                registry.Speakers = speakers;
                await tasks.SaveSpeakerRegistryLockedAsync(registry, lockedCt);
            }
            current.Speakers = CloneSpeakers(speakers);
            foreach (var taskId in await tasks.ListForNoteLockedAsync(owner, current.NoteId, lockedCt))
            {
                var affected = taskId == current.Request.TaskId
                    ? current : await tasks.ReadAsync(owner, taskId, lockedCt);
                var changed = ProtectSpeakerForModelResults(affected, speakers, canonicalSpeakerId);
                if (changed && taskId != current.Request.TaskId)
                    await tasks.SaveCheckpointLockedAsync(affected, lockedCt);
            }
            current.SegmentOperations[request.OperationId] = fingerprint;
            return await tasks.SaveCheckpointLockedAsync(current, lockedCt);
        }, ct);
        return Describe(updated);
    }

    public async Task<NoteAsrTaskDto> AssignSpeakerAsync(Guid id, int segmentIndex,
        string sentenceId, NoteAsrSpeakerAssignmentRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "归属说话人", ct);
        var updated = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("speaker-assign", segmentIndex,
                sentenceId + ":" + request.SpeakerId + ":" + request.Name + ":" +
                request.ApplyToMatchingModelSpeaker + ":" + request.RestoreModelSpeaker + ":" +
                request.ExpectedSpeakerRevision.ToString("N"));
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out _)) return current;
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            var registry = await tasks.ReadSpeakerRegistryLockedAsync(owner, current.NoteId, lockedCt);
            var resumed = TryReadSpeakerOperationReceipt(registry, request.OperationId, fingerprint);
            if (!resumed && current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            if (!resumed) RequireSpeakerRegistryRevision(registry, request.ExpectedSpeakerRevision);
            var speakers = CloneSpeakers(registry.Speakers);
            current.Speakers = CloneSpeakers(speakers);
            var step = GetStep(current, segmentIndex);
            if (step.NoContentMarked ||
                step.Current.Status != "Succeeded" && step.DisplayedTranscript is null)
                throw new DomainException(40901, "当前片段没有可设置说话人的转写");
            await EnsureCurrentTranscriptAsync(owner, current, step, lockedCt);
            var sentence = step.TranscriptSentences.SingleOrDefault(x => x.Id == sentenceId)
                ?? throw new DomainException(40401, "转写句子不存在");
            if (request.RestoreModelSpeaker &&
                (request.SpeakerId is not null || !string.IsNullOrWhiteSpace(request.Name)))
                throw new DomainException(40001, "恢复模型说话人时不能指定人物名称");
            if (request.SpeakerId is not null && !string.IsNullOrWhiteSpace(request.Name))
                throw new DomainException(40001, "说话人名称与人物标识不能同时指定");
            if (request.ApplyToMatchingModelSpeaker && sentence.ModelSpeaker is null)
                throw new DomainException(40001, "当前句子没有模型说话人标记");
            Guid? speakerId = resumed && registry.OperationSpeakerIds.TryGetValue(request.OperationId, out var resumedSpeakerId)
                ? resumedSpeakerId : request.SpeakerId;
            if (resumed && !registry.OperationSpeakerIds.ContainsKey(request.OperationId) &&
                !request.RestoreModelSpeaker && speakerId is null && !string.IsNullOrWhiteSpace(request.Name))
            {
                var resumedName = NormalizeSpeakerName(request.Name);
                var resumedSpeaker = speakers.SingleOrDefault(x => x.MergedIntoSpeakerId is null &&
                    string.Equals(x.Name, resumedName, StringComparison.OrdinalIgnoreCase));
                if (resumedSpeaker is null)
                    throw new InvalidDataException("Speaker assignment receipt is missing its speaker identity");
                speakerId = resumedSpeaker.Id;
                registry.OperationSpeakerIds[request.OperationId] = speakerId.Value;
                await tasks.SaveSpeakerRegistryLockedAsync(registry, lockedCt,
                    updateSpeakerRevision: false);
            }
            var createdSpeaker = false;
            if (!resumed && !request.RestoreModelSpeaker && speakerId is null &&
                !string.IsNullOrWhiteSpace(request.Name))
            {
                var name = NormalizeSpeakerName(request.Name);
                var existing = speakers.SingleOrDefault(x => x.MergedIntoSpeakerId is null &&
                    string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                speakerId = existing is null
                    ? Guid.NewGuid() : NoteAsrTranscriptProjection.ResolveSpeakerId(speakers, existing.Id);
                if (existing is null)
                {
                    speakers.Add(new NoteAsrSpeaker { Id = speakerId.Value, Name = name });
                    createdSpeaker = true;
                }
            }
            if (speakerId is not null && !speakers.Any(x => x.Id == speakerId))
                throw new DomainException(40401, "目标说话人不存在");
            if (speakerId is { } selectedId)
            {
                speakerId = NoteAsrTranscriptProjection.ResolveSpeakerId(speakers, selectedId);
                if (!speakers.Any(x => x.Id == speakerId && x.MergedIntoSpeakerId is null))
                    throw new DomainException(40401, "目标说话人不存在");
            }
            if (!resumed)
            {
                registry.OperationReceipts[request.OperationId] = fingerprint;
                if (speakerId is { } assignedSpeakerId)
                    registry.OperationSpeakerIds[request.OperationId] = assignedSpeakerId;
                registry.Speakers = speakers;
                await tasks.SaveSpeakerRegistryLockedAsync(registry, lockedCt,
                    updateSpeakerRevision: createdSpeaker);
            }
            var targets = request.ApplyToMatchingModelSpeaker && sentence.ModelSpeaker is not null &&
                sentence.SourceRequestId is not null
                ? step.TranscriptSentences.Where(x => x.ModelSpeaker == sentence.ModelSpeaker &&
                    x.SourceRequestId == sentence.SourceRequestId).ToArray()
                : [sentence];
            foreach (var target in targets)
            {
                target.SpeakerId = request.RestoreModelSpeaker ? null : speakerId;
                target.HasSpeakerOverride = !request.RestoreModelSpeaker;
            }
            current.Speakers = CloneSpeakers(speakers);
            step.SpeakerManuallyModified = HasManualSpeakerOverride(step);
            step.LastDispositionOperationId = request.OperationId;
            current.SegmentOperations[request.OperationId] = fingerprint;
            return await tasks.SaveCheckpointLockedAsync(current, lockedCt);
        }, ct);
        return Describe(updated);
    }

    public async Task<NoteAsrTaskDto> MergeSpeakersAsync(Guid id, Guid speakerId,
        NoteAsrSpeakerMergeRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        if (speakerId == request.TargetSpeakerId)
            throw new DomainException(40001, "说话人不能合并到自身");
        var state = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, state.NoteId, "合并说话人", ct);
        var updated = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("speaker-merge", -1,
                speakerId + ":" + request.TargetSpeakerId + ":" +
                request.ExpectedSpeakerRevision.ToString("N"));
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out _)) return current;
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            var registry = await tasks.ReadSpeakerRegistryLockedAsync(owner, current.NoteId, lockedCt);
            var resumed = TryReadSpeakerOperationReceipt(registry, request.OperationId, fingerprint);
            if (!resumed && current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            var previousSpeakers = CloneSpeakers(registry.Speakers);
            var speakers = CloneSpeakers(registry.Speakers);
            var source = speakers.SingleOrDefault(x => x.Id == speakerId);
            var targetId = NoteAsrTranscriptProjection.ResolveSpeakerId(speakers, request.TargetSpeakerId);
            if (source is null || !speakers.Any(x => x.Id == targetId && x.MergedIntoSpeakerId is null))
                throw new DomainException(40401, "说话人不存在");
            if (resumed)
            {
                if (NoteAsrTranscriptProjection.ResolveSpeakerId(speakers, source.Id) != targetId)
                    throw new DomainException(40901, "说话人合并状态已变化，请刷新后核对");
            }
            else
            {
                RequireSpeakerRegistryRevision(registry, request.ExpectedSpeakerRevision);
                if (source.MergedIntoSpeakerId is not null || source.Id == targetId)
                    throw new DomainException(40001, "说话人不能合并到自身或已合并的说话人");
                source.MergedIntoSpeakerId = targetId;
                registry.OperationReceipts[request.OperationId] = fingerprint;
                registry.Speakers = speakers;
                await tasks.SaveSpeakerRegistryLockedAsync(registry, lockedCt);
            }
            current.Speakers = CloneSpeakers(speakers);
            foreach (var taskId in await tasks.ListForNoteLockedAsync(owner, current.NoteId, lockedCt))
            {
                var affected = taskId == current.Request.TaskId
                    ? current : await tasks.ReadAsync(owner, taskId, lockedCt);
                var changed = false;
                foreach (var step in affected.Steps)
                {
                    var references = resumed ? targetId : speakerId;
                    var referenceMap = resumed ? speakers : previousSpeakers;
                    var hasMergedSpeakerReference = HasSpeakerReference(step.TranscriptSentences,
                        referenceMap, references) || HasSpeakerReference(step.MachineTranscriptSentences,
                        referenceMap, references) || HasSpeakerReference(step.PendingTranscriptSentences,
                        referenceMap, references) || HasSpeakerReference(step.NoContentPreviousTranscriptSentences,
                        referenceMap, references);
                    var previousSpeakerChanged = ReplaceSpeakerReferences(
                        step.NoContentPreviousTranscriptSentences, speakerId, targetId);
                    var stepChanged = ReplaceSpeakerReferences(step.TranscriptSentences, speakerId, targetId);
                    stepChanged |= ReplaceSpeakerReferences(step.MachineTranscriptSentences, speakerId, targetId);
                    stepChanged |= ReplaceSpeakerReferences(step.PendingTranscriptSentences, speakerId, targetId);
                    stepChanged |= previousSpeakerChanged;
                    stepChanged |= hasMergedSpeakerReference;
                    if (step.NoContentPreviousTranscriptState is { } snapshot)
                    {
                        var snapshotReferencesMergedSpeaker = HasSpeakerReference(snapshot.TranscriptSentences,
                                referenceMap, references) ||
                            HasSpeakerReference(snapshot.MachineTranscriptSentences, referenceMap, references) ||
                            HasSpeakerReference(snapshot.PendingTranscriptSentences, referenceMap, references);
                        stepChanged |= snapshotReferencesMergedSpeaker;
                        stepChanged |= ReplaceSpeakerReferences(snapshot.TranscriptSentences, speakerId, targetId);
                        stepChanged |= ReplaceSpeakerReferences(snapshot.MachineTranscriptSentences, speakerId, targetId);
                        stepChanged |= ReplaceSpeakerReferences(snapshot.PendingTranscriptSentences, speakerId, targetId);
                        if (snapshotReferencesMergedSpeaker) snapshot.SpeakerManuallyModified = true;
                    }
                    if (stepChanged)
                    {
                        step.SpeakerManuallyModified = true;
                        if (previousSpeakerChanged) step.NoContentPreviousSpeakerManuallyModified = true;
                        changed = true;
                    }
                }
                if (changed && taskId != current.Request.TaskId)
                    await tasks.SaveCheckpointLockedAsync(affected, lockedCt);
            }
            current.Speakers = CloneSpeakers(speakers);
            current.SegmentOperations[request.OperationId] = fingerprint;
            return await tasks.SaveCheckpointLockedAsync(current, lockedCt);
        }, ct);
        return Describe(updated);
    }

    private static string NormalizeSpeakerName(string? value)
    {
        var name = value?.Trim() ?? "";
        if (name.Length is < 1 or > 40) throw new DomainException(40001, "说话人名称不能为空且最多40字");
        return name;
    }

    private static List<NoteAsrSpeaker> CloneSpeakers(IEnumerable<NoteAsrSpeaker> speakers) =>
        speakers.Select(speaker => new NoteAsrSpeaker
        {
            Id = speaker.Id, Name = speaker.Name, MergedIntoSpeakerId = speaker.MergedIntoSpeakerId
        }).ToList();

    private static bool ProtectSpeakerForModelResults(NoteAsrState state,
        IReadOnlyList<NoteAsrSpeaker> speakers, Guid speakerId)
    {
        var changed = false;
        foreach (var step in state.Steps)
        {
            var previousReferencesSpeaker = HasSpeakerReference(
                step.NoContentPreviousTranscriptSentences, speakers, speakerId);
            var snapshotReferencesSpeaker = step.NoContentPreviousTranscriptState is { } snapshot &&
                (HasSpeakerReference(snapshot.TranscriptSentences, speakers, speakerId) ||
                 HasSpeakerReference(snapshot.MachineTranscriptSentences, speakers, speakerId) ||
                 HasSpeakerReference(snapshot.PendingTranscriptSentences, speakers, speakerId));
            var referencesSpeaker = HasSpeakerReference(step.TranscriptSentences, speakers, speakerId) ||
                HasSpeakerReference(step.MachineTranscriptSentences, speakers, speakerId) ||
                HasSpeakerReference(step.PendingTranscriptSentences, speakers, speakerId) ||
                previousReferencesSpeaker || snapshotReferencesSpeaker;
            if (!referencesSpeaker) continue;

            step.SpeakerManuallyModified = true;
            if (previousReferencesSpeaker) step.NoContentPreviousSpeakerManuallyModified = true;
            if (step.NoContentPreviousTranscriptState is { } previousState)
                previousState.SpeakerManuallyModified = true;
            changed = true;
        }
        return changed;
    }

    private static bool HasSpeakerReference(IEnumerable<NoteAsrTranscriptSentence> sentences,
        IReadOnlyList<NoteAsrSpeaker> speakers, Guid speakerId) =>
        sentences.Any(sentence => sentence.SpeakerId is { } id &&
            NoteAsrTranscriptProjection.ResolveSpeakerId(speakers, id) == speakerId);

    private static bool HasManualSpeakerOverride(NoteAsrStep step) =>
        HasManualSpeakerOverride(step.TranscriptSentences) ||
        HasManualSpeakerOverride(step.PendingTranscriptSentences) ||
        HasManualSpeakerOverride(step.NoContentPreviousTranscriptSentences) ||
        SnapshotHasManualSpeakerOverride(step.NoContentPreviousTranscriptState);

    private static bool SnapshotHasManualSpeakerOverride(NoteAsrTranscriptSnapshot? snapshot) =>
        snapshot is not null && (HasManualSpeakerOverride(snapshot.TranscriptSentences) ||
            HasManualSpeakerOverride(snapshot.PendingTranscriptSentences));

    private static bool HasManualSpeakerOverride(IEnumerable<NoteAsrTranscriptSentence> sentences) =>
        sentences.Any(sentence => sentence.HasSpeakerOverride || sentence.SpeakerId is not null);

    private static bool ReplaceSpeakerReferences(IEnumerable<NoteAsrTranscriptSentence> sentences,
        Guid sourceId, Guid targetId)
    {
        var changed = false;
        foreach (var sentence in sentences.Where(x => x.SpeakerId == sourceId))
        {
            sentence.SpeakerId = targetId;
            sentence.HasSpeakerOverride = true;
            changed = true;
        }
        return changed;
    }

    public async Task<NoteAsrTaskDto> ResolveSegmentTranscriptAsync(Guid id, int segmentIndex,
        NoteAsrSegmentResultRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        ValidateSegmentOperation(request.OperationId, request.ExpectedUserId, owner);
        if (request.Choice is not ("current" or "new"))
            throw new DomainException(40001, "结果选择只能是 current 或 new");
        var updated = await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, id, lockedCt);
            var fingerprint = SegmentOperationFingerprint("transcript-result", segmentIndex, request.Choice);
            if (TryReplaySegmentOperation(current, request.OperationId, fingerprint, out _)) return current;
            if (current.Revision != request.ExpectedRevision)
                throw new DomainException(40901, "任务进度已变化，请刷新后重新确认");
            var step = GetStep(current, segmentIndex);
            if (step.NoContentMarked || step.PendingTranscript is not { } pending)
                throw new DomainException(40901, "本片没有待采用的新结果");
            if (step.TranscriptEditSessionId is not null &&
                step.TranscriptEditSessionExpiresAt > DateTimeOffset.UtcNow)
                throw new DomainException(40901, "请先完成当前文字编辑，再核对新转写");
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, current.NoteId, lockedCt);
            if (request.Choice == "new")
            {
                step.AdoptTranscript(pending, step.PendingTranscriptCoverageJson,
                    step.PendingTranscriptResultId, step.PendingTranscriptSourceRequestId,
                    step.PendingTranscriptEvidenceId, step.PendingTranscriptLogId,
                    step.PendingTranscriptReceiptKind, step.PendingTranscriptProviderHandle);
                if (step.ProjectedSegmentRetryTaskId is { } childId &&
                    await TryReadTaskAsync(owner, childId, lockedCt) is { } child)
                    AdoptSegmentRetry(step, child);
            }
            else
            {
                NoteAsrTranscriptProjection.ClearPendingTranscript(step);
            }
            step.LastDispositionOperationId = request.OperationId;
            current.SegmentOperations[request.OperationId] = fingerprint;
            return await tasks.SaveCheckpointLockedAsync(current, lockedCt);
        }, ct);
        return Describe(updated);
    }

    private static void ValidateSegmentOperation(Guid operationId, Guid expectedUserId, Guid owner)
    {
        if (operationId == Guid.Empty || expectedUserId != owner)
            throw new DomainException(40301, "账号或操作标识无效");
    }

    private static void RequireSpeakerRegistryRevision(NoteAsrSpeakerRegistry registry, Guid expectedRevision)
    {
        if (expectedRevision == Guid.Empty || registry.Revision != expectedRevision)
            throw new DomainException(40901, "说话人名册已变化，请刷新后重新确认");
    }

    private static bool TryReadSpeakerOperationReceipt(NoteAsrSpeakerRegistry registry,
        Guid operationId, string fingerprint)
    {
        if (!registry.OperationReceipts.TryGetValue(operationId, out var recorded)) return false;
        if (!string.Equals(recorded, fingerprint, StringComparison.Ordinal))
            throw new DomainException(40901, "操作标识已绑定另一项说话人修改");
        return true;
    }

    private static string SegmentOperationFingerprint(string action, int segmentIndex, string? value = null) =>
        action + ":" + segmentIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + (value ?? "");

    private static Guid MaterialHistoryOperationId(string fingerprint)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        if (new Guid(bytes.AsSpan(0, 16)) == Guid.Empty) bytes[0] = 1;
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static bool TryReplaySegmentOperation(NoteAsrState state, Guid operationId,
        string fingerprint, out NoteAsrState replay)
    {
        if (state.SegmentOperations.TryGetValue(operationId, out var existing))
        {
            if (!string.Equals(existing, fingerprint, StringComparison.Ordinal))
                throw new DomainException(40901, "操作标识已绑定另一片段操作，原记录保留");
            replay = state;
            return true;
        }
        replay = state;
        return false;
    }

    private static NoteAsrStep GetStep(NoteAsrState state, int index)
    {
        if (index < 0 || index >= state.Steps.Count)
            throw new DomainException(40401, "转写片段不存在");
        return state.Steps[index];
    }

    private static bool IsProcessed(NoteAsrStep step) =>
        step.Current.Status is "Succeeded" or "NoContent";

    private static void SupersedeOpenAttempts(NoteAsrAttempt attempt)
    {
        if (attempt.Status is "Queued" or "Running")
        {
            attempt.Status = "Cancelled";
            attempt.ErrorMessage = "已由人工无内容处置取代，迟到结果不会覆盖当前标记";
        }
        foreach (var child in attempt.Children) SupersedeOpenAttempts(child);
    }

    private async Task<string?> ReadCurrentTranscriptAsync(Guid owner, NoteAsrState state,
        NoteAsrStep step, CancellationToken ct)
    {
        if (step.DisplayedTranscript is not null) return step.DisplayedTranscript;
        var evidence = await CurrentEvidenceAsync(owner, state, ct);
        if (evidence.TryGetValue(step.Index, out var proof)) return proof.ResultText;
        if (step.Current.LogId is not { } logId) return null;
        return await db.AiRequestLogs.AsNoTracking().Where(x => x.UserId == owner && x.Id == logId)
            .Select(x => x.ResponseText).SingleOrDefaultAsync(ct);
    }

    private async Task EnsureCurrentTranscriptAsync(Guid owner, NoteAsrState state,
        NoteAsrStep step, CancellationToken ct)
    {
        var evidence = await CurrentEvidenceAsync(owner, state, ct);
        evidence.TryGetValue(step.Index, out var proof);
        if (step.DisplayedTranscript is not null)
        {
            var displayed = step.DisplayedTranscript;
            var machineMatchesEvidence = proof is not null &&
                (step.TranscriptManuallyModified || step.TranscriptManuallyCleared ||
                 string.Equals(displayed, proof.ResultText, StringComparison.Ordinal));
            if (machineMatchesEvidence)
            {
                step.MachineTranscript ??= proof!.ResultText;
                step.DisplayedCoverageJson ??= proof.CoverageJson;
                step.DisplayedEvidenceId ??= proof.Id;
                step.DisplayedLogId ??= step.Current.LogId;
                step.DisplayedReceiptKind ??= proof.ReceiptKind;
                step.DisplayedProviderHandle ??= proof.ProviderHandle;

                if ((step.TranscriptManuallyModified || step.TranscriptManuallyCleared) &&
                    step.MachineTranscriptSentences.Count == 0)
                {
                    var machineSentences = NoteAsrTranscriptProjection.Build(step, proof!.ResultText,
                        proof.CoverageJson, proof.Id, step.Current.RequestId, out var machineIssue,
                        out var hasGaps, out var hasOverlaps, proof.ReceiptKind == "adaptive");
                    step.MachineTranscriptSentences = NoteAsrTranscriptProjection.Clone(machineSentences);
                    if (machineSentences.Count > 0)
                    {
                        step.TranscriptSentences = NoteAsrTranscriptProjection.Clone(machineSentences);
                        step.SentenceTimelineIssue = null;
                        step.SentenceTimelineHasGaps = hasGaps;
                        step.SentenceTimelineHasOverlaps = hasOverlaps;
                        _ = NoteAsrTranscriptProjection.TrySetWholeText(step, displayed);
                    }
                    else
                    {
                        step.TranscriptSentences = [];
                        step.SentenceTimelineIssue = machineIssue;
                        step.SentenceTimelineHasGaps = hasGaps;
                        step.SentenceTimelineHasOverlaps = hasOverlaps;
                    }
                }
            }
            step.MachineTranscript ??= displayed;
            NoteAsrTranscriptProjection.EnsureCurrent(step);
            return;
        }

        if (proof is not null)
        {
            step.AdoptTranscript(proof.ResultText, proof.CoverageJson, proof.Id,
                step.Current.RequestId, proof.Id, step.Current.LogId, proof.ReceiptKind,
                proof.ProviderHandle);
            return;
        }

        if (step.Current.LogId is not { } logId) return;
        var transcript = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.UserId == owner && x.Id == logId)
            .Select(x => x.ResponseText).SingleOrDefaultAsync(ct);
        if (transcript is null) return;
        step.AdoptTranscript(transcript, MimoTranscriptParser.CreateCoverageJson(transcript,
            step.Samples / (double)NoteAsrPlan.SampleRate), step.Current.LogId,
            step.Current.RequestId, logId: step.Current.LogId);
    }

    private async Task<NoteAsrTaskDto> RetryCoreAsync(Guid id, RetryNoteAsrRequest request,
        bool allowSucceeded, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (request.ExpectedUserId != owner) throw new DomainException(40301, "账号已改变，请重新核对");
        if (request.RetryId == Guid.Empty || request.SegmentIndexes is not { Count: > 0 and <= 5_000 } ||
            request.SegmentIndexes.Distinct().Count() != request.SegmentIndexes.Count)
            throw new DomainException(40001, "请选择待恢复分片，核对原目标，并确认重试可能重复计费");
        // The lifecycle gate must run before reconciliation and before the idempotent replay
        // branch. A recycled note must not requeue an old attempt or clear its stop marker.
        var initial = await tasks.ReadAsync(owner, id, ct);
        await RequireActiveNoteAsync(owner, initial.NoteId, "恢复转写任务", ct);
        await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var locked = await tasks.ReadAsync(owner, id, lockedCt);
            if (locked.Request.ParentTaskId is null &&
                !await tasks.IsCanonicalInitialUnlockedAsync(owner, id,
                    locked.Request.VersionId, lockedCt))
                throw new DomainException(40901,
                    "该材料版本已有当前转写链；历史重复任务不会外发或重复计费");
            return true;
        }, ct);
        var before = await ReconcileAsync(owner, id, ct);
        // A route-config edit after the attempt was frozen must not replay the old consent. Reject
        // before any retry mutation and revoke the stale snapshot so it can never reach a provider.
        if (before.Route is { } frozenRoute && NoteAsrRoute.IsCloud(frozenRoute) &&
            !await NoteAsrRouteConsentGuard.IsCurrentAsync(db, owner,
                before.RouteConfigRevision, before.RouteConsentVersion, ct))
        {
            if (before.AttemptId is { } driftedAttemptId)
                await NoteAsrRouteConsentGuard.RevokeAttemptAsync(db, owner, driftedAttemptId,
                    NoteAsrRouteConsentGuard.RouteDriftCode,
                    NoteAsrRouteConsentGuard.RouteDriftMessage, ct);
            await BlockAttemptRecoveryAsync(owner, before,
                NoteAsrRouteConsentGuard.RouteDriftMessage, ct, stop: true);
            throw new DomainException(40901, NoteAsrRouteConsentGuard.RouteDriftMessage);
        }
        await RequireActiveNoteAsync(owner, before.NoteId, "恢复转写任务", ct);
        if (before.Route == NoteAsrRoute.Local && request.Consent is not null)
            throw new DomainException(40901, "本机重跑不涉及云端外发，不需要云端确认");
        if (before.Route != NoteAsrRoute.Local &&
            (request.Consent?.Confirmed != true || !request.AcknowledgePossibleDuplicateCharge))
            throw new DomainException(40001, "云端重试需确认原目标与可能重复计费");
        var fingerprint = NoteMaterialManifestValidator.Hash(JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        if (before.Retries.TryGetValue(request.RetryId, out var previous))
        {
            if (previous != fingerprint) throw new DomainException(40901, "恢复标识已绑定另一组分片，原恢复记录保留");
            // A replay after a file-committed/DB-failed retry must converge the durable attempt instead
            // of reporting success while the queue still holds a Failed/Unknown row.
            if (before.AttemptId is not null)
            {
                if (!before.RetryIntents.TryGetValue(request.RetryId, out var intent) ||
                    intent.Fingerprint != fingerprint)
                    throw new DomainException(40901, "恢复意图缺少原执行快照，请刷新后重新确认");
                if (!before.StopRequested) await ConvergeRetryAttemptAsync(owner, before.Request.TaskId, intent, ct);
            }
            return await DescribeAsync(owner, await tasks.ReadAsync(owner, id, ct), ct);
        }
        // Null-vs-null means the local replay matches its task; cloud replays must re-confirm the exact consent.
        if (!Equals(request.Consent, before.Request.Consent)) throw new DomainException(40901, "重试目标与固定任务不一致，请新建任务");
        if (before.Route != NoteAsrRoute.Local)
            await ValidateDestinationAsync(request.Consent, before.Request.Language, ct);
        _ = await materials.GetAsync(owner, before.Request.VersionId, ct);
        await RequireActiveNoteAsync(owner, before.NoteId, "恢复转写任务", ct);
        // Validate every retry precondition before any mutation: a rejected request must leave both
        // the task file and the routing attempt exactly as it found them.
        NoteAsrAttemptEntity? retryAttempt = null;
        if (before.AttemptId is { } attemptId)
        {
            retryAttempt = await db.NoteAsrAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, ct)
                ?? throw new DomainException(40901, "任务缺少执行快照");
        }
        else if (before.Route is not null)
        {
            // A crash can persist the database attempt before the task file binds its id.
            // Resolve that exact attempt by task identity so an acknowledged retry can converge it.
            retryAttempt = await db.NoteAsrAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.OwnerId == owner && x.TaskId == id, ct);
        }
        if (retryAttempt is not null)
        {
            var hasActiveLease = await db.NoteAsrLeases.AsNoTracking().AnyAsync(l =>
                l.OwnerId == owner && l.AttemptId == retryAttempt.Id && l.Status == "Active", ct);
            var stoppedAttempt = before.StopRequested && retryAttempt.StopRequested &&
                retryAttempt.State is "Failed" or "Unknown" or "Queued";
            // A checkpoint failure can leave the task stopped with an unfinished step while the
            // sync pass still observes the attempt as Running. Permit explicit recovery only when
            // the exact stopped attempt has no active lease and every selected step is unsettled.
            var stoppedRunningAttempt = before.StopRequested && retryAttempt.StopRequested &&
                retryAttempt.State == "Running" &&
                request.SegmentIndexes.All(index => index >= 0 && index < before.Steps.Count &&
                    before.Steps[index].Current.Status is not ("Succeeded" or "Running"));
            var partialSucceededAttempt = retryAttempt.State == "Succeeded" && before.StopRequested &&
                request.SegmentIndexes.All(index => index >= 0 && index < before.Steps.Count &&
                    before.Steps[index].Current.Status is not ("Succeeded" or "Running"));
            var recoverableState = retryAttempt.State is "Failed" or "Unknown" or "Queued" ||
                stoppedAttempt || stoppedRunningAttempt || partialSucceededAttempt;
            if (!AttemptIdentityMatches(before, retryAttempt) ||
                hasActiveLease || !recoverableState)
                throw new DomainException(40901, "执行快照未处于可人工恢复状态，原记录保留");
        }
        var preservedTranscripts = new Dictionary<int, string?>();
        if (allowSucceeded)
            foreach (var index in request.SegmentIndexes)
                preservedTranscripts[index] = await ReadCurrentTranscriptAsync(owner, before,
                    before.Steps[index], ct);
        var retryIntent = retryAttempt is null ? null : new NoteAsrRetryIntent
        {
            Fingerprint = fingerprint, AttemptId = retryAttempt.Id, TaskId = retryAttempt.TaskId,
            VersionId = retryAttempt.VersionId, InputSha256 = retryAttempt.InputSha256,
            Route = retryAttempt.Route, AttemptState = retryAttempt.State,
            AttemptStopRequested = retryAttempt.StopRequested, FencingToken = retryAttempt.FencingToken,
            AttemptUpdatedAt = retryAttempt.UpdatedAt
        };
        var updated = await tasks.UpdateAsync(owner, id, state =>
        {
            if (state.Retries.TryGetValue(request.RetryId, out var existing))
            {
                if (existing != fingerprint) throw new DomainException(40901, "恢复标识已绑定另一组分片，原恢复记录保留");
                return;
            }
            if (state.Revision != request.ExpectedRevision) throw new DomainException(40901, "任务进度已变化，请刷新后核对");
            if (state.Retries.Count >= 50) throw new DomainException(41301, "本任务恢复次数已达50，原结果保留");
            foreach (var index in request.SegmentIndexes)
                if (index < 0 || index >= state.Steps.Count ||
                    (!allowSucceeded && state.Steps[index].Current.Status == "Succeeded") ||
                    state.Steps[index].NoContentMarked || state.Steps[index].AwaitingExplicitRetranscription ||
                    (allowSucceeded && state.Steps[index].Current.Status != "Succeeded") ||
                    (state.Steps[index].Current.Status == "Running" &&
                        !(state.StopRequested && retryAttempt?.StopRequested == true)) ||
                    state.Steps[index].Attempts.Count >= 10) throw new DomainException(40901, "不能重跑成功/执行中分片，或已达单片10次上限");
            foreach (var index in request.SegmentIndexes)
            {
                var step = state.Steps[index];
                if (allowSucceeded && step.NoContentMarked)
                    throw new DomainException(40901, "无内容片段需先撤销标记");
                if (allowSucceeded && step.DisplayedTranscript is null && preservedTranscripts.TryGetValue(index, out var preserved))
                    step.DisplayedTranscript = preserved;
                // A retry is a new execution identity even when the previous pass is still Queued:
                // an in-flight adaptive call or receipt from the old RequestId must never settle
                // the new attempt. Superseding only open attempts keeps terminal history intact.
                SupersedeOpenAttempts(step.Current);
                step.Attempts.Add(new());
                step.ExecutionEpoch = Guid.NewGuid();
            }
            state.Retries.Add(request.RetryId, fingerprint); state.StopRequested = false;
            if (retryIntent is not null)
            {
                state.AttemptId = retryIntent.AttemptId;
                state.ExecutionMode = retryAttempt?.ExecutionMode ?? state.ExecutionMode;
                state.RetryIntents[request.RetryId] = retryIntent;
            }
        }, ct);
        // A recycle can land between the pre-check and the task-file commit above. Re-check
        // after the write and restore the stop marker; the retry intent itself is left intact
        // so an explicit post-restore retry can still be reconciled.
        if (!await IsActiveNoteAsync(owner, updated.NoteId, ct))
        {
            await tasks.UpdateAsync(owner, id, state => state.StopRequested = true, ct);
            throw new DomainException(40901, "笔记在回收站，请先恢复后再恢复转写任务");
        }
        // The task file is committed first; only then requeue the durable attempt against the exact
        // pre-intent attempt epoch. A crash between the two is replayable without clearing a new stop.
        if (retryIntent is not null) await RequireRetryAttemptAsync(owner, updated, retryIntent, ct);
        if (updated.Route is not null && updated.AttemptId is null && !updated.StopRequested)
        {
            await EnsureAttemptAsync(owner, updated, ct);
            updated = await tasks.ReadAsync(owner, id, ct);
        }
        return await DescribeAsync(owner, updated, ct);
    }

    private async Task RequireRetryAttemptAsync(Guid owner, NoteAsrState state, NoteAsrRetryIntent intent,
        CancellationToken ct)
    {
        if (state.AttemptId != intent.AttemptId)
            throw new DomainException(40901, "任务执行快照已变化，原记录保留");
        // A retry that raced a real user stop must not silently clear that stop.
        if (state.StopRequested) throw new DomainException(40901, "任务已停止，未恢复本机执行快照");
        await ConvergeRetryAttemptAsync(owner, state.Request.TaskId, intent, ct);
    }

    /// <summary>
    /// Converges the durable attempt only while the task file still carries this exact retry intent
    /// and the attempt row still has the pre-intent epoch. A later stop changes both the file flag and
    /// the row's UpdatedAt/StopRequested state, so it can never be erased by replay.
    /// </summary>
    private async Task ConvergeRetryAttemptAsync(Guid owner, Guid taskId, NoteAsrRetryIntent intent,
        CancellationToken ct)
    {
        await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var lockedState = await tasks.ReadAsync(owner, taskId, lockedCt);
            if (lockedState.StopRequested ||
                lockedState.AttemptId != intent.AttemptId ||
                !lockedState.RetryIntents.Values.Any(x => x.Fingerprint == intent.Fingerprint &&
                    x.AttemptId == intent.AttemptId && x.AttemptUpdatedAt == intent.AttemptUpdatedAt &&
                    x.FencingToken == intent.FencingToken))
                throw new DomainException(40901, "任务已停止或恢复意图已变化，未改变执行快照");
            var attempt = await db.NoteAsrAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == intent.AttemptId && x.OwnerId == owner, lockedCt)
                ?? throw new DomainException(40901, "任务缺少执行快照");
            if (attempt.TaskId != intent.TaskId || attempt.VersionId != intent.VersionId ||
                attempt.InputSha256 != intent.InputSha256 || attempt.Route != intent.Route ||
                attempt.FencingToken != intent.FencingToken)
                throw new DomainException(40901, "任务执行快照身份已变化，原记录保留");
            if (await db.NoteAsrLeases.AsNoTracking().AnyAsync(l =>
                    l.OwnerId == owner && l.AttemptId == attempt.Id && l.Status == "Active", lockedCt))
                throw new DomainException(40901, "任务仍有活动租约，不能恢复");
            if (attempt.State == "Queued" && !attempt.StopRequested) return true;
            if (!db.Database.IsRelational())
            {
                var tracked = await db.NoteAsrAttempts.SingleAsync(x =>
                    x.Id == intent.AttemptId && x.OwnerId == owner, lockedCt);
                if (tracked.State != intent.AttemptState || tracked.StopRequested != intent.AttemptStopRequested ||
                    tracked.FencingToken != intent.FencingToken || tracked.UpdatedAt != intent.AttemptUpdatedAt)
                    throw new DomainException(40901, "执行快照已变化，未覆盖新的停止或执行状态");
                tracked.State = "Queued"; tracked.StopRequested = false;
                tracked.LastErrorCode = null; tracked.LastErrorMessage = null;
                tracked.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(lockedCt);
                return true;
            }
            var changed = await db.NoteAsrAttempts
                .Where(x => x.Id == intent.AttemptId && x.OwnerId == owner && x.TaskId == intent.TaskId &&
                    x.VersionId == intent.VersionId && x.InputSha256 == intent.InputSha256 &&
                    x.Route == intent.Route && x.State == intent.AttemptState &&
                    x.StopRequested == intent.AttemptStopRequested && x.FencingToken == intent.FencingToken &&
                    x.UpdatedAt == intent.AttemptUpdatedAt &&
                    !db.NoteAsrLeases.Any(l => l.OwnerId == owner && l.AttemptId == intent.AttemptId && l.Status == "Active"))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, "Queued")
                    .SetProperty(x => x.StopRequested, false)
                    .SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.LastErrorMessage, (string?)null)
                    .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), lockedCt);
            if (changed == 0)
                throw new DomainException(40901, "执行快照已变化；新的停止或执行状态优先，未覆盖");
            return true;
        }, ct);
    }

    /// <summary>
    /// Resolves the route once for a new task. No route config/no explicit route remains the legacy
    /// dedicated cloud-ASR shape and deliberately does not mint a routing attempt.
    /// </summary>
    private async Task<ResolvedRoute?> ResolveRouteAsync(Guid owner, StartNoteAsrRequest request, CancellationToken ct)
    {
        var config = await db.NoteAsrRouteConfigs.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OwnerId == owner, ct);
        if (config is null)
        {
            if (request.Route is not null)
                throw new DomainException(40901, "路由配置不存在，请刷新后重新确认");
            return null;
        }

        if (request.Route is { } requested &&
            (requested.ConfigRevision != config.Revision ||
             !string.Equals(requested.ConsentVersion, config.ConsentVersion, StringComparison.Ordinal)))
            throw new DomainException(40901, "路由配置已变化，请刷新后重新确认");

        var route = request.Route?.Route?.Trim() ?? config.DefaultRoute;
        if (!NoteAsrRoute.Known(route)) throw new DomainException(40001, "执行位置无效");
        var executionMode = request.Route?.ExecutionMode ?? NoteAsrExecutionMode.Realtime;
        if (!NoteAsrExecutionMode.Known(executionMode))
            throw new DomainException(40001, "执行方式无效");
        if (executionMode == NoteAsrExecutionMode.Batch && route != NoteAsrRoute.CloudMultimodal)
            throw new DomainException(40001, "Batch 仅支持已显式确认的 MiMo 多模态云端任务");
        if (executionMode == NoteAsrExecutionMode.Batch &&
            (request.Route is null || !request.Route.Confirmed || !request.Route.BatchScopeConfirmed))
            throw new DomainException(40001, "Batch 必须在创建 attempt 前确认整批分片范围与付费方式");
        if (route == NoteAsrRoute.Local)
        {
            if (executionMode != NoteAsrExecutionMode.Realtime)
                throw new DomainException(40001, "本机节点只支持实时执行方式");
            if (string.IsNullOrWhiteSpace(config.LocalModelId))
                throw new DomainException(40901, "本机执行位置尚未配置模型");
            if (request.Route is { Confirmed: false })
                throw new DomainException(40001, "请确认本次本机转写");
            return new(new NoteAsrRouteConsent(NoteAsrRoute.Local, config.Revision, config.ConsentVersion,
                true, executionMode, request.Route?.BatchScopeConfirmed ?? false),
                executionMode, NoteAsrPlan.SamplesPerCall);
        }

        if (request.Consent is not { Confirmed: true } || request.Route is { Confirmed: false })
            throw new DomainException(40001, "请明确确认云端音频外发、长等待与可能计费");
        if (request.Consent.ModelId == Guid.Empty)
            throw new DomainException(40901, "云端目标未选择，请刷新后重新确认");
        var descriptor = await ValidateDestinationAsync(request.Consent, request.Language, ct);
        route = NoteAsrRouteResolution.EffectiveCloudRoute(route, config.CloudModelId,
            descriptor.Id);
        if (route == NoteAsrRoute.CloudMultimodal && descriptor.Id != MimoMultimodalPreset.PresetId)
            throw new DomainException(40901, "多模态执行位置尚未配置 MiMo 多模态预设");
        if (route == NoteAsrRoute.CloudAsr && descriptor.Id == MimoMultimodalPreset.PresetId)
            throw new DomainException(40901, "专用云端 ASR 路由不能使用多模态预设");

        var samplesPerCall = NoteAsrPlan.SamplesPerCall;
        return new(new NoteAsrRouteConsent(route, config.Revision, config.ConsentVersion, true,
            executionMode, request.Route?.BatchScopeConfirmed ?? false), executionMode, samplesPerCall);
    }

    private static IEnumerable<NoteAsrAttempt> FlattenAttempts(IEnumerable<NoteAsrAttempt> attempts)
    {
        foreach (var attempt in attempts)
        {
            yield return attempt;
            foreach (var child in FlattenAttempts(attempt.Children)) yield return child;
        }
    }

    private Task EnsureAttemptAsync(Guid owner, NoteAsrState state, CancellationToken ct) =>
        tasks.WithLockAsync(owner,
            lockedCt => EnsureAttemptLockedAsync(owner, state.Request.TaskId,
                state.Request.VersionId, lockedCt), ct);

    private async Task<NoteAsrState> EnsureAttemptLockedAsync(Guid owner, Guid taskId,
        Guid versionId, CancellationToken ct)
    {
        var state = await tasks.ReadAsync(owner, taskId, ct);
        if (state.Request.ExpectedUserId != owner || state.Request.VersionId != versionId)
            throw new DomainException(40901, "ASR 任务不属于当前账号或固定材料版本");
        if (state.Request.ParentTaskId is null &&
            !await tasks.IsCanonicalInitialUnlockedAsync(owner, taskId, versionId, ct))
            throw new DomainException(40901,
                "该材料版本已有当前转写链；历史重复任务不会外发或重复计费");
        var version = await materials.GetAsync(owner, versionId, ct);
        if (state.NoteId != version.Upload.NoteId ||
            state.InputSha256 != NoteMaterialManifestValidator.Hash(version.InputJson) ||
            state.ManifestSha256 != NoteMaterialManifestValidator.Hash(version.ManifestJson))
        {
            await BlockAttemptRecoveryAsync(owner, state,
                "ASR 任务与固定材料身份或摘要不一致；未自动外发，请刷新并重新确认", ct);
            throw new DomainException(40901, "ASR 任务与固定材料身份或摘要不一致");
        }
        if (state.Route is null) return state;
        if (state.StopRequested) return state;
        if (!MatchesFixedPlan(state, version))
        {
            await BlockAttemptRecoveryAsync(owner, state,
                "ASR 任务分片身份或固定偏移与材料版本不一致；未自动外发，请重新发起", ct);
            throw new DomainException(40901, "ASR 任务分片身份或固定偏移与材料版本不一致");
        }
        var existing = await db.NoteAsrAttempts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OwnerId == owner && x.TaskId == state.Request.TaskId, ct);
        if (state.AttemptId is { } bound)
        {
            if (existing is null || existing.Id != bound)
            {
                await BlockAttemptRecoveryAsync(owner, state,
                    "任务绑定的执行快照与数据库记录不一致；未自动外发，请核对记录后重试", ct);
                throw new DomainException(40901, "任务绑定的执行快照与数据库记录不一致，请核对记录");
            }
        }
        else if (existing is not null &&
            (existing.State != "Queued" || existing.StopRequested ||
             await db.NoteAsrLeases.AsNoTracking().AnyAsync(x =>
                 x.OwnerId == owner && x.AttemptId == existing.Id &&
                 x.Status == "Active" && x.ExpiresAt > DateTimeOffset.UtcNow, ct)))
        {
            await BlockAttemptRecoveryAsync(owner, state,
                "ASR 执行快照已有停止、终态或活动租约；未自动重新绑定，请核对记录后重试", ct);
            throw new DomainException(40901, "ASR 执行快照已有停止、终态或活动租约，未自动重新绑定");
        }
        else if (existing is null)
        {
            if (!HasOnlyQueuedOrExplicitNoContentSteps(state))
            {
                await BlockAttemptRecoveryAsync(owner, state,
                    "ASR 检查点已有执行进度但缺少执行快照；未自动重发，请核对记录后重试", ct);
                throw new DomainException(40901, "ASR 检查点已有执行进度但缺少执行快照，未自动重发");
            }
            var taskIdText = state.Request.TaskId.ToString("D");
            var hasDurableAsrEvidence = await db.AiRequestLogs.AsNoTracking().AnyAsync(x =>
                    x.UserId == owner && x.Purpose == "ai.asr-call" &&
                    x.SourceObjectType == "native-note-asr-task" &&
                    x.SourceObjectId == taskIdText, ct) ||
                await db.NoteAsrSegmentEvidence.AsNoTracking().AnyAsync(x =>
                    x.OwnerId == owner && x.TaskId == state.Request.TaskId, ct) ||
                await db.NoteAsrBatchJobs.AsNoTracking().AnyAsync(x =>
                    x.OwnerId == owner && x.TaskId == state.Request.TaskId, ct);
            if (hasDurableAsrEvidence)
            {
                await BlockAttemptRecoveryAsync(owner, state,
                    "ASR 检查点已有调用或分片证据但缺少执行快照；未自动重发，请核对记录后重试", ct);
                throw new DomainException(40901,
                    "ASR 检查点已有调用或分片证据但缺少执行快照，未自动重发");
            }
            try
            {
                await ValidateRecoveryTargetAsync(state, ct);
            }
            catch (DomainException)
            {
                await BlockAttemptRecoveryAsync(owner, state,
                    "ASR 执行目标已变化；未自动外发，请刷新并重新确认", ct);
                throw;
            }
            var consent = new NoteAsrRouteConsent(state.Route, state.RouteConfigRevision,
                state.RouteConsentVersion, true,
                state.ExecutionMode ?? NoteAsrExecutionMode.Realtime,
                state.Request.Route?.BatchScopeConfirmed ?? false);
            try
            {
                existing = await routing.CreateAttemptCoreAsync(owner, state.Request.TaskId,
                    state.Request.VersionId, state.Steps.Count, state.Request.Language,
                    consent, ct);
            }
            catch (DomainException)
            {
                await BlockAttemptRecoveryAsync(owner, state,
                    "ASR 执行快照无法按原任务重建；未自动外发，请核对记录后重试", ct);
                throw;
            }
        }

        if (state.AttemptId == existing.Id && existing.State == "Succeeded" &&
            !CanExecuteAttempt(existing) && !NoteAsrTaskStore.Active(state))
            return state;

        if (NoteAsrRoute.IsCloud(existing.Route) && CanExecuteAttempt(existing))
        {
            try
            {
                await NoteAsrRouteConsentGuard.RequireCurrentForCloudAttemptAsync(
                    db, owner, existing, ct);
            }
            catch (DomainException)
            {
                await BlockAttemptRecoveryAsync(owner, state,
                    NoteAsrRouteConsentGuard.RouteDriftMessage, ct, stop: true);
                throw;
            }
        }

        if (!AttemptMatches(state, existing))
        {
            await BlockAttemptRecoveryAsync(owner, state,
                "ASR 任务与执行快照身份不一致；未自动外发，请核对记录后重试", ct);
            throw new DomainException(40901, "任务与执行快照不一致，请核对记录");
        }

        if (state.AttemptId != existing.Id)
        {
            await tasks.UpdateLockedAsync(owner, state.Request.TaskId, current =>
            {
                if (!SameTaskIdentity(current, state))
                    throw new DomainException(40901, "ASR 任务身份已变化，未绑定执行快照");
                if (current.StopRequested) return;
                if (current.AttemptId is { } currentBound && currentBound != existing.Id)
                    throw new DomainException(40901, "任务已绑定另一执行快照，未覆盖");
                current.AttemptId = existing.Id;
                current.ExecutionMode = existing.ExecutionMode ?? "realtime";
            }, ct);
        }
        return await tasks.ReadAsync(owner, taskId, ct);
    }

    private static bool HasOnlyQueuedOrExplicitNoContentSteps(NoteAsrState state) =>
        state.Steps.Count > 0 && state.Steps.All(step =>
            step.Current.Status == "Queued" ||
            step.NoContentMarked && step.Current.Status == "NoContent");

    private static bool SameTaskIdentity(NoteAsrState left, NoteAsrState right) =>
        left.Owner == right.Owner &&
        left.NoteId == right.NoteId &&
        left.Request.TaskId == right.Request.TaskId &&
        left.Request.VersionId == right.Request.VersionId &&
        left.Request.ExpectedUserId == right.Request.ExpectedUserId &&
        left.Request.Language == right.Request.Language &&
        Equals(left.Request.Consent, right.Request.Consent) &&
        Equals(left.Request.Route, right.Request.Route) &&
        left.InputSha256 == right.InputSha256 &&
        left.ManifestSha256 == right.ManifestSha256 &&
        left.Route == right.Route &&
        left.RouteConfigRevision == right.RouteConfigRevision &&
        left.RouteConsentVersion == right.RouteConsentVersion &&
        left.ExecutionMode == right.ExecutionMode &&
        left.SegmentRetry == right.SegmentRetry && left.Steps.Count == right.Steps.Count;

    private static bool MatchesFixedPlan(NoteAsrState state, NoteMaterialVersionDto version)
    {
        List<NoteAsrStep> expected;
        try
        {
            expected = NoteAsrPlan.BuildPersistedPlan(version, state);
        }
        catch (DomainException)
        {
            return false;
        }

        return expected.Count == state.Steps.Count &&
            expected.Zip(state.Steps).All(pair => SameStepIdentity(pair.First, pair.Second));
    }

    private static bool SameStepIdentity(NoteAsrStep expected, NoteAsrStep actual) =>
        expected.Index == actual.Index &&
        expected.RecordingId == actual.RecordingId &&
        expected.RecordingSegment == actual.RecordingSegment &&
        expected.ChunkIndex == actual.ChunkIndex &&
        expected.FileIndex == actual.FileIndex &&
        string.Equals(expected.Path, actual.Path, StringComparison.Ordinal) &&
        string.Equals(expected.Sha256, actual.Sha256, StringComparison.Ordinal) &&
        expected.SourceOffset == actual.SourceOffset &&
        expected.RecordingOffset == actual.RecordingOffset &&
        expected.TimelineOffset == actual.TimelineOffset &&
        expected.Samples == actual.Samples &&
        NoteAsrPlan.SameSources(expected, actual);

    private async Task ValidateRecoveryTargetAsync(NoteAsrState state, CancellationToken ct)
    {
        var config = await db.NoteAsrRouteConfigs.AsNoTracking().SingleOrDefaultAsync(x =>
            x.OwnerId == state.Owner && x.Revision == state.RouteConfigRevision, ct);
        if (config is null || !string.Equals(config.ConsentVersion, state.RouteConsentVersion,
                StringComparison.Ordinal))
            throw new DomainException(40901, "ASR 路由配置已变化，请刷新并重新确认");

        if (state.Route == NoteAsrRoute.Local)
        {
            if (state.ExecutionMode != NoteAsrExecutionMode.Realtime ||
                string.IsNullOrWhiteSpace(config.LocalModelId))
                throw new DomainException(40901, "本机 ASR 执行目标已变化，请刷新并重新确认");
            return;
        }

        if (state.Route is not (NoteAsrRoute.CloudAsr or NoteAsrRoute.CloudMultimodal) ||
            state.Request.Consent is not { Confirmed: true } consent)
            throw new DomainException(40901, "云端 ASR 执行目标缺少固定确认，请刷新并重新确认");
        var descriptor = await ValidateDestinationAsync(consent, state.Request.Language, ct);
        if (state.Route == NoteAsrRoute.CloudMultimodal &&
            descriptor.Id != MimoMultimodalPreset.PresetId)
            throw new DomainException(40901, "多模态 ASR 执行目标已变化，请刷新并重新确认");
        if (state.Route == NoteAsrRoute.CloudAsr &&
            descriptor.Id == MimoMultimodalPreset.PresetId)
            throw new DomainException(40901, "专用云端 ASR 执行目标已变化，请刷新并重新确认");
    }

    private static bool AttemptMatches(NoteAsrState state, NoteAsrAttemptEntity attempt) =>
        AttemptIdentityMatches(state, attempt) && CanExecuteAttempt(attempt);

    private static bool AttemptIdentityMatches(NoteAsrState state, NoteAsrAttemptEntity attempt) =>
        attempt.OwnerId == state.Owner &&
        attempt.TaskId == state.Request.TaskId &&
        attempt.NoteId == state.NoteId &&
        attempt.VersionId == state.Request.VersionId &&
        attempt.InputSha256 == state.InputSha256 &&
        attempt.Route == state.Route &&
        attempt.ConfigRevision == state.RouteConfigRevision &&
        attempt.ConsentVersion == state.RouteConsentVersion &&
        attempt.ExpectedSegments == state.Steps.Count &&
        attempt.Language == state.Request.Language &&
        (state.Route == NoteAsrRoute.Local
            ? attempt.ModelId is null && attempt.LocalModelId is not null
            : state.Request.Consent is { } consent &&
              attempt.ModelId == consent.ModelId &&
              attempt.ModelRevision == consent.ModelRevision &&
              attempt.PresetId == consent.PresetId &&
              attempt.PresetVersion == consent.PresetVersion &&
              string.Equals(attempt.Endpoint, consent.Endpoint, StringComparison.Ordinal)) &&
        attempt.ExecutionMode == (state.ExecutionMode ?? NoteAsrExecutionMode.Realtime);

    private static bool CanExecuteAttempt(NoteAsrAttemptEntity attempt) =>
        !attempt.StopRequested && attempt.State is ("Queued" or "Running" or "Leased");

    private async Task BlockAttemptRecoveryAsync(Guid owner, NoteAsrState state, string message,
        CancellationToken ct, bool stop = false)
    {
        var current = await tasks.ReadAsync(owner, state.Request.TaskId, ct);
        if (current.Revision != state.Revision || !SameTaskIdentity(current, state)) return;
        var hasRecoverableSteps = current.Steps.Any(step =>
            step.Current.Status is "Queued" or "Running" or "Unknown");
        if (!hasRecoverableSteps && (!stop || current.StopRequested))
            return;
        await tasks.UpdateLockedAsync(owner, state.Request.TaskId, currentState =>
        {
            if (stop) currentState.StopRequested = true;
            foreach (var step in currentState.Steps.Where(step =>
                         step.Current.Status is "Queued" or "Running" or "Unknown"))
            {
                step.Current.Status = "Blocked";
                step.Current.ErrorMessage = message;
            }
        }, ct);
    }

    private async Task<Guid> RequireActiveOwnerAsync(CancellationToken ct)
    {
        var owner = Owner;
        await RequireActiveOwnerAsync(owner, ct);
        return owner;
    }

    private async Task RequireActiveOwnerAsync(Guid owner, CancellationToken ct)
    {
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == owner && x.IsActive, ct))
            throw new DomainException(40301, "账号已停用，不能创建或查看ASR任务");
    }
    private async Task<NoteAsrState> ReconcileAsync(Guid owner, Guid id, CancellationToken ct)
    {
        var state = await tasks.ReadAsync(owner, id, ct);
        // GET/segments may be used to inspect a recycled note, but they must stay read-only:
        // reconciliation and receipt recovery can write the task file, attempt and call log.
        if (!await IsActiveNoteAsync(owner, state.NoteId, ct)) return state;
        state = await ReconcileNoContentLateReceiptsAsync(owner, state, ct);
        var evidence = await CurrentEvidenceAsync(owner, state, ct);
        if (evidence.Count > 0)
        {
            // Only compare accepted proofs; a step with no proof at all is simply not yet transcribed,
            // and must not force a Revision rotation on every GET.
            var unrelated = evidence.Any(x => x.Key >= 0 && x.Key < state.Steps.Count &&
                !state.Steps[x.Key].NoContentMarked && !state.Steps[x.Key].AwaitingExplicitRetranscription &&
                (state.Steps[x.Key].Current.EvidenceId != x.Value.Id ||
                 state.Steps[x.Key].Current.Status != "Succeeded" ||
                 state.Steps[x.Key].Current.ErrorMessage is not null));
            var observedAttempt = state.AttemptId;
            var observedVersion = state.Request.VersionId;
            var observedInput = state.InputSha256;
            if (unrelated) state = await tasks.UpdateAsync(owner, id, current =>
            {
                if (current.AttemptId != observedAttempt ||
                    current.Request.VersionId != observedVersion ||
                    current.InputSha256 != observedInput) return;
                foreach (var (segmentIndex, proof) in evidence)
                {
                    if (segmentIndex < 0 || segmentIndex >= current.Steps.Count) continue;
                    if (current.Steps[segmentIndex].NoContentMarked ||
                        current.Steps[segmentIndex].AwaitingExplicitRetranscription) continue;
                    current.Steps[segmentIndex].Current.EvidenceId = proof.Id;
                    current.Steps[segmentIndex].Current.Status = "Succeeded";
                    current.Steps[segmentIndex].Current.ErrorMessage = null;
                    current.Steps[segmentIndex].ReceiveTranscript(proof.ResultText, proof.CoverageJson,
                        proof.Id, current.Steps[segmentIndex].Current.RequestId, proof.Id, null,
                        proof.ReceiptKind, proof.ProviderHandle);
                }
            }, ct);
        }
        state = await routing.RepairAcknowledgedTaskAsync(owner, state, ct);
        var waiting = state.Steps.Where(x => x.Current.Status is "Unknown" or "Running").ToArray();
        if (waiting.Length == 0 || state.Route is not null)
            return await ProjectSegmentRetriesAsync(owner, state, ct);
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var requests = waiting.Select(x => x.Current.RequestId).ToArray();
        var receipts = await db.AiRequestLogs.AsNoTracking().Where(x => x.UserId == owner &&
            x.Purpose == "ai.asr-call" && x.SourceObjectId == id.ToString() && requests.Contains(x.ClientRequestId!.Value) && x.Status != "running").ToListAsync(ct);
        if (receipts.Count == 0) return await ProjectSegmentRetriesAsync(owner, state, ct);
        state = await tasks.UpdateAsync(owner, id, current =>
        {
            foreach (var step in current.Steps.Where(x => x.Current.Status is "Unknown" or "Running"))
            {
                var receipt = receipts.SingleOrDefault(x => x.ClientRequestId == step.Current.RequestId);
                if (receipt is null) continue;
                var result = AiCallAudit.Result(receipt, true);
                step.Current.LogId = result.LogId; step.Current.Status = result.Status.ToString(); step.Current.ErrorMessage = result.ErrorMessage;
                if (result.Status == AiRequestStatus.Succeeded && !string.IsNullOrWhiteSpace(result.ResponseText))
                {
                    var coverage = MimoTranscriptParser.CreateCoverageJson(result.ResponseText,
                        step.Samples / (double)NoteAsrPlan.SampleRate);
                    step.ReceiveTranscript(result.ResponseText, coverage, result.LogId, step.Current.RequestId,
                        logId: result.LogId);
                }
            }
        }, ct);
        return await ProjectSegmentRetriesAsync(owner, state, ct);
    }

    private async Task<NoteAsrState> ReconcileNoContentLateReceiptsAsync(Guid owner,
        NoteAsrState state, CancellationToken ct)
    {
        var requestIds = state.Steps.SelectMany(step => step.NoContentPendingRequestIds)
            .Distinct().ToArray();
        if (requestIds.Length == 0) return state;
        var receipts = await db.AiRequestLogs.AsNoTracking().Where(log => log.UserId == owner &&
            log.Purpose == "ai.asr-call" && log.SourceObjectId == state.Request.TaskId.ToString() &&
            log.ClientRequestId != null && requestIds.Contains(log.ClientRequestId.Value) &&
            log.Status != "running" && log.Status != "queued" && log.Status != "cancelling")
            .OrderBy(log => log.StartedAt).ThenBy(log => log.Id).ToListAsync(ct);
        if (receipts.Count == 0) return state;
        var byRequest = receipts.GroupBy(log => log.ClientRequestId!.Value)
            .ToDictionary(group => group.Key, group => group.Last());
        var observedAttempt = state.AttemptId;
        var updated = await tasks.UpdateAsync(owner, state.Request.TaskId, current =>
        {
            if (current.AttemptId != observedAttempt) return;
            foreach (var step in current.Steps)
            {
                foreach (var requestId in step.NoContentPendingRequestIds.ToArray())
                {
                    if (!byRequest.TryGetValue(requestId, out var receipt)) continue;
                    var attempt = step.Attempts.FirstOrDefault(x => x.RequestId == requestId);
                    if (attempt is not null)
                    {
                        var result = AiCallAudit.Result(receipt, true);
                        attempt.LogId = result.LogId;
                        attempt.Status = result.Status.ToString();
                        attempt.ErrorMessage = result.ErrorMessage;
                    }
                    if (AiCallAudit.Result(receipt, true).Status != AiRequestStatus.Running)
                        step.NoContentPendingRequestIds.Remove(requestId);
                }
            }
        }, ct);
        if (updated.AttemptId is { } attemptId &&
            receipts.Any(receipt => AiCallAudit.Result(receipt, true).Status != AiRequestStatus.Running))
            await SyncCloudAttemptForNoContentReceiptAsync(owner, updated, attemptId, ct);
        return updated;
    }

    private async Task SyncCloudAttemptForNoContentReceiptAsync(Guid owner, NoteAsrState state,
        Guid attemptId, CancellationToken ct)
    {
        await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, state.Request.TaskId, lockedCt);
            if (current.Revision != state.Revision || current.AttemptId != attemptId) return false;
            var completed = current.Steps.Count(x => x.Current.Status is "Succeeded" or "NoContent");
            var failed = current.Steps.Count(x => x.Current.Status is not
                ("Queued" or "Running" or "Succeeded" or "NoContent"));
            var hasPendingReceipts = current.Steps.Any(x => x.NoContentPendingRequestIds.Count > 0);
            var hasActiveSteps = hasPendingReceipts ||
                current.Steps.Any(x => x.Current.Status is "Queued" or "Running" or "Unknown");
            var terminal = current.Steps.Count > 0 && completed == current.Steps.Count && !hasPendingReceipts;
            var nextState = terminal ? "Succeeded" : current.StopRequested || failed > 0 && !hasActiveSteps
                ? "Failed" : "Running";
            var observed = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == attemptId && x.OwnerId == owner, lockedCt);
            if (observed is null || observed.State is "Succeeded" or "Cancelled") return false;
            if (db.Database.IsRelational())
            {
                await db.NoteAsrAttempts.Where(x => x.Id == attemptId && x.OwnerId == owner &&
                        x.Route == observed.Route && x.VersionId == observed.VersionId &&
                        x.FencingToken == observed.FencingToken && x.StopRequested == observed.StopRequested &&
                        x.UpdatedAt == observed.UpdatedAt && x.State != "Succeeded" && x.State != "Cancelled")
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.CompletedSegments, completed)
                        .SetProperty(x => x.FailedSegments, failed)
                        .SetProperty(x => x.State, nextState)
                        .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), lockedCt);
                return true;
            }

            var tracked = await db.NoteAsrAttempts.SingleOrDefaultAsync(x => x.Id == attemptId &&
                x.OwnerId == owner, lockedCt);
            if (tracked is null || tracked.UpdatedAt != observed.UpdatedAt ||
                tracked.State is "Succeeded" or "Cancelled") return false;
            tracked.CompletedSegments = completed;
            tracked.FailedSegments = failed;
            tracked.State = nextState;
            tracked.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(lockedCt);
            return true;
        }, ct);
    }

    internal async Task<NoteAsrState> ProjectSegmentRetriesAsync(Guid owner, NoteAsrState source, CancellationToken ct)
    {
        foreach (var step in source.Steps.Where(x => x.SegmentRetryTaskId is not null &&
                     x.SegmentRetryTaskId != x.ProjectedSegmentRetryTaskId && !x.NoContentMarked))
        {
            var child = await TryReadTaskAsync(owner, step.SegmentRetryTaskId!.Value, ct);
            if (child is null) continue;
            await ProjectSegmentRetryAsync(owner, child, ct);
        }
        return await tasks.ReadAsync(owner, source.Request.TaskId, ct);
    }

    internal async Task ProjectSegmentRetryAsync(Guid owner, NoteAsrState child, CancellationToken ct)
    {
        if (child.SegmentRetry is not { } binding || child.Request.ParentTaskId is not { } sourceId ||
            NoteAsrTaskStore.Describe(child).Phase != "Succeeded") return;
        var childStep = child.Steps.Single();
        var proof = (await CurrentEvidenceAsync(owner, child, ct)).GetValueOrDefault(0);
        var transcript = child.Route is null
            ? await ReadCurrentTranscriptAsync(owner, child, childStep, ct)
            : proof?.ResultText;
        var hasTranscript = transcript is not null;
        await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var source = await tasks.ReadAsync(owner, sourceId, lockedCt);
            var step = GetStep(source, binding.SourceIndex);
            if (source.Request.VersionId != child.Request.VersionId || source.InputSha256 != child.InputSha256 ||
                source.ManifestSha256 != child.ManifestSha256 || !step.SameAudio(childStep) || step.NoContentMarked ||
                step.SegmentRetryTaskId != child.Request.TaskId || step.ExecutionEpoch != child.SourceExecutionEpoch ||
                step.ProjectedSegmentRetryTaskId == child.Request.TaskId) return false;
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, source.NoteId, lockedCt);
            step.ProjectedSegmentRetryTaskId = child.Request.TaskId;
            if (hasTranscript)
            {
                step.ReceiveTranscript(transcript!, childStep.DisplayedCoverageJson,
                    childStep.Current.EvidenceId, childStep.Current.RequestId,
                    childStep.Current.EvidenceId, childStep.Current.LogId,
                    childStep.DisplayedReceiptKind, childStep.DisplayedProviderHandle);
                if (step.PendingTranscript is null)
                    AdoptSegmentRetry(step, child);
                step.AwaitingExplicitRetranscription = false;
                step.Current.Status = "Succeeded";
                step.Current.ErrorMessage = null;
                source.CompletionAcknowledged = source.Steps.All(IsProcessed);
            }
            await tasks.SaveCheckpointLockedAsync(source, lockedCt);
            return true;
        }, ct);
    }

    private static void AdoptSegmentRetry(NoteAsrStep step, NoteAsrState child)
    {
        var result = child.Steps[0];
        step.AdoptedSegmentRetryTaskId = child.Request.TaskId;
        step.DisplayedEvidenceId = result.Current.EvidenceId;
        step.DisplayedLogId = result.Current.LogId;
        step.DisplayedReceiptKind = result.DisplayedReceiptKind;
        step.DisplayedProviderHandle = result.DisplayedProviderHandle;
        step.DisplayedCoverageJson = result.DisplayedCoverageJson;
    }

    private async Task<bool> IsActiveNoteAsync(Guid owner, Guid noteId, CancellationToken ct)
        => string.Equals(await materials.GetMcpNoteStatusAsync(owner, noteId, ct), "Active",
            StringComparison.Ordinal);

    private async Task RequireActiveNoteAsync(Guid owner, Guid noteId, string action,
        CancellationToken ct)
    {
        if (!await IsActiveNoteAsync(owner, noteId, ct))
            throw new DomainException(40901, $"笔记在回收站，请先恢复后再{action}");
    }

    private async Task<Dictionary<int, NoteAsrSegmentEvidenceEntity>> CurrentEvidenceAsync(Guid owner,
        NoteAsrState state, CancellationToken ct)
    {
        if (state.AttemptId is not { } attemptId) return [];
        var attempt = await db.NoteAsrAttempts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, ct);
        if (attempt is null) return [];
        // One route-aware acceptance rule shared with claim, complete and repair.
        return await routing.AcceptedEvidenceAsync(owner, attempt, state, ct);
    }

    private async Task<(AiAsrDestinationConsent Consent, AiAsrPresetDto Descriptor)>
        DefaultCloudConsentAsync(Guid owner, Guid? preferredModelId, bool confirmed,
            CancellationToken ct)
    {
        var runtime = await db.AiModelRuntime.AsNoTracking().SingleOrDefaultAsync(ct);
        if (runtime is null || !runtime.Enabled)
            throw new DomainException(40901, "AI 服务未启用，材料保持待发起");
        var modelId = preferredModelId ?? runtime.TranscriptionModelId;
        if (modelId is not { } selectedModelId)
            throw new DomainException(40901, "账号默认语音转写模型未配置，材料保持待发起");
        var model = await db.AiModelProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == selectedModelId, ct)
            ?? throw new DomainException(40901, "账号默认语音转写模型不存在，材料保持待发起");
        var preset = presets.Resolve(model.AsrPresetId);
        preset.ValidateModel(model.Model);
        var descriptor = preset.Descriptor;
        var endpoint = AiAsrPresetRegistry.OperationEndpoint(
            preset.NormalizeEndpoint(model.BaseUrl), descriptor);
        var consent = new AiAsrDestinationConsent(model.Id, model.Revision, endpoint,
            descriptor.Id, descriptor.Version, confirmed);
        _ = await ValidateDestinationAsync(consent, "auto", ct, requireConfirmed: false);
        return (consent, descriptor);
    }

    private async Task<AiAsrPresetDto> ValidateDestinationAsync(AiAsrDestinationConsent? consent,
        string language, CancellationToken ct, bool requireConfirmed = true)
    {
        if (consent is null || (requireConfirmed && !consent.Confirmed))
            throw new DomainException(40001, "请明确同意将全部录音分片发送至所示ASR目标");
        var model = await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == consent.ModelId, ct);
        if (model is null || !model.Enabled ||
            (model.Capabilities & AiModelCapabilityFlags.Transcription) == 0 ||
            !await db.AiModelRuntime.AnyAsync(x => x.Enabled, ct)) throw new DomainException(40901, "ASR配置或SDK当前不可用");
        var preset = presets.Resolve(model.AsrPresetId); var descriptor = preset.Descriptor;
        preset.ValidateModel(model.Model);
        if (!CredentialAvailable(model.ApiKeySecret)) throw new DomainException(40901, "ASR凭据当前不可用，请管理员重新保存");
        if (consent.ModelRevision != model.Revision || consent.PresetId != descriptor.Id || consent.PresetVersion != descriptor.Version ||
            consent.Endpoint != AiAsrPresetRegistry.OperationEndpoint(preset.NormalizeEndpoint(model.BaseUrl), descriptor))
            throw new DomainException(40901, "ASR目标配置已变化，请刷新并重新确认");
        if (language is null || !descriptor.Languages.Contains(language) || !descriptor.Formats.Contains("wav") ||
            descriptor.MaxAudioBytes < 44 + NoteAsrPlan.SamplesPerCall * 2) throw new DomainException(40001, "当前预设不支持本次语言或一分钟WAV分片");
        return descriptor;
    }
    private NoteAsrDestinationDto? TryDescribe(AiModelProfileEntity profile)
    {
        try
        {
            var preset = presets.Resolve(profile.AsrPresetId); var descriptor = preset.Descriptor;
            preset.ValidateModel(profile.Model);
            if (!CredentialAvailable(profile.ApiKeySecret) || !descriptor.Formats.Contains("wav") ||
                descriptor.MaxAudioBytes < 44 + NoteAsrPlan.SamplesPerCall * 2) return null;
            var endpoint = AiAsrPresetRegistry.OperationEndpoint(preset.NormalizeEndpoint(profile.BaseUrl), descriptor);
            return new(profile.Id, profile.Revision, profile.Name, profile.Model, endpoint, descriptor.Id,
                descriptor.Version, descriptor.Languages, BackgroundProcessingAvailable);
        }
        catch (Exception error) when (error is DomainException or UriFormatException or ArgumentException)
        { return null; }
    }
    private bool CredentialAvailable(string protectedValue)
    {
        try { return !string.IsNullOrEmpty(secrets.Unprotect(protectedValue)); }
        catch (Exception error) when (error is CryptographicException or FormatException) { return false; }
    }

    private sealed record ResolvedRoute(NoteAsrRouteConsent Consent, string ExecutionMode, int SamplesPerCall);
}
