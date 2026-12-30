using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Secrets;

namespace Pim.Infrastructure.Notes;

public sealed class NoteAsrRoutingOptions
{
    public int NodeHeartbeatTimeoutSeconds { get; set; } = 90;
    public int MaxLeaseSeconds { get; set; } = 600;
    public int NodeScanLimit { get; set; } = 50;
    public int? MaxAutomaticResourceFailures { get; set; }
}

public sealed record NoteAsrSegmentContent(byte[] Bytes, string Sha256, string SourceSha256, Guid OwnerId,
    Guid NodeId, Guid LeaseId, Guid AttemptId, Guid VersionId, long FencingToken, int SegmentIndex,
    int SourceFileIndex, long SourceOffsetSamples, long Samples, string ContentType = "audio/wav");

/// <summary>
/// Durable #516 phase-1 routing and pull-claim authority. It never executes a model or provider call.
/// </summary>
public sealed class NoteAsrRoutingService(PimDbContext db, ICurrentUserService user, NoteMaterialUploadStore materials,
    AiAsrPresetRegistry presets, NoteAsrTaskStore legacyTasks, INoteAsrEvidenceSink evidence,
    ISecretProtector secrets, IOptions<NoteAsrRoutingOptions> options)
{
    private Guid Owner => user.UserId ?? throw new DomainException(40101, "请先登录");
    private NoteAsrRoutingOptions Options => options.Value;

    public async Task<NoteAsrRouteConfigDto> GetConfigAsync(CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var config = await db.NoteAsrRouteConfigs.AsNoTracking().SingleOrDefaultAsync(x => x.OwnerId == owner, ct);
        return await DescribeAsync(config, ct);
    }

    public async Task<NoteAsrRouteConfigDto> UpdateConfigAsync(UpdateNoteAsrRouteConfigRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var route = request.DefaultRoute is null ? NoteAsrRoute.Local : request.DefaultRoute.Trim();
        if (request.LocalModelId is { Length: > 200 } || request.LocalModelRevision is { Length: > 128 })
            throw new DomainException(40001, "本机模型标识或版本过长");
        if (!NoteAsrRoute.Known(route) || route == NoteAsrRoute.Local && string.IsNullOrWhiteSpace(request.LocalModelId) ||
            route != NoteAsrRoute.Local && request.CloudModelId is null &&
            await GlobalCloudProfileAsync(ct) is null)
            throw new DomainException(40001, "默认执行位置无效或未选择对应模型");
        if (request.ConsentVersion is { Length: > 64 }) throw new DomainException(40001, "同意版本过长");
        if (request.CloudModelId is { } cloudId) await ValidateCloudDestinationAsync(cloudId, ct);
        var effectiveGlobal = request.CloudModelId is null ? await GlobalCloudProfileAsync(ct) : null;
        if (route != NoteAsrRoute.Local && request.CloudModelId is null && effectiveGlobal is not null)
            route = NoteAsrRouteResolution.EffectiveCloudRoute(route, null,
                effectiveGlobal.AsrPresetId);
        return await legacyTasks.WithLockAsync(owner, async lockedCt =>
        {
            var activeBatchSubmission = await db.NoteAsrBatchJobs.AsNoTracking().AnyAsync(job =>
                job.OwnerId == owner && job.BatchId == null && job.Status == "Creating" &&
                db.NoteAsrAttempts.Any(attempt => attempt.Id == job.AttemptId &&
                    attempt.OwnerId == owner && attempt.ExecutionMode == NoteAsrExecutionMode.Batch &&
                    attempt.State == "Running"), lockedCt);
            if (activeBatchSubmission)
                throw new DomainException(40901,
                    "Batch 正在上传或创建，当前外发预约结束前不能修改路由同意");

            return await ExecuteDbTransactionAsync(async token =>
            {
                var current = await db.NoteAsrRouteConfigs.SingleOrDefaultAsync(x => x.OwnerId == owner, token);
                if ((current?.Revision ?? Guid.Empty) != request.ExpectedRevision)
                    throw new DomainException(40901, "路由配置已变化，请刷新后重新确认");
                if (current is null)
                {
                    current = new NoteAsrRouteConfigEntity { OwnerId = owner };
                    db.NoteAsrRouteConfigs.Add(current);
                }
                current.Revision = Guid.NewGuid(); current.DefaultRoute = route;
                current.LocalModelId = string.IsNullOrWhiteSpace(request.LocalModelId) ? null : request.LocalModelId.Trim();
                current.LocalModelRevision = string.IsNullOrWhiteSpace(request.LocalModelRevision) ? null : request.LocalModelRevision.Trim();
                current.CloudModelId = request.CloudModelId;
                current.ConsentVersion = request.ConsentVersion ?? ""; current.UpdatedAt = DateTimeOffset.UtcNow;
                try { await db.SaveChangesAsync(token); }
                catch (DbUpdateConcurrencyException) { throw new DomainException(40901, "路由配置已被并发修改，请刷新后重试"); }
                catch (DbUpdateException) when (db.Entry(current).State == EntityState.Added)
                { throw new DomainException(40901, "路由配置已被并发创建，请刷新后重试"); }
                return await DescribeAsync(current, token);
            }, lockedCt);
        }, ct);
    }

    public async Task<IReadOnlyList<NoteAsrNodeDto>> ListNodesAsync(CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var nodes = await db.NoteAsrNodes.AsNoTracking().Where(x => x.OwnerId == owner)
            .OrderBy(x => x.NodeId).Take(200).ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        return nodes.Select(x => Describe(x, now)).ToArray();
    }

    /// <summary>Only the current account may register, list, heartbeat or claim through its node identity.</summary>
    public async Task<NoteAsrNodeDto> RegisterNodeAsync(RegisterNoteAsrNodeRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (request.NodeId == Guid.Empty || string.IsNullOrWhiteSpace(request.NodeIdExternal) ||
            request.NodeIdExternal.Length > 128 || string.IsNullOrWhiteSpace(request.ModelId) ||
            request.ModelId.Length > 200 || request.ModelRevision is null || request.ModelRevision.Length > 128 ||
            !ValidCapabilities(request.Capabilities) || !ValidResourceSnapshot(request.ResourceSnapshotJson))
            throw new DomainException(40001, "节点标识、模型或能力清单无效");
        if (await db.NoteAsrNodes.AnyAsync(x => x.Id == request.NodeId && x.OwnerId != owner, ct))
            throw new DomainException(40301, "节点不属于当前账号");
        var node = await db.NoteAsrNodes.SingleOrDefaultAsync(x => x.Id == request.NodeId, ct);
        if (node is null)
        {
            node = new NoteAsrNodeEntity { Id = request.NodeId, OwnerId = owner };
            db.NoteAsrNodes.Add(node);
        }
        node.NodeId = request.NodeIdExternal.Trim(); node.Enabled = request.Enabled;
        node.ModelId = request.ModelId.Trim(); node.ModelRevision = request.ModelRevision.Trim();
        node.ModelVerified = request.ModelVerified; node.CapabilitiesJson = JsonSerializer.Serialize(request.Capabilities);
        node.RuntimeId = CleanOptional(request.RuntimeId, 128); node.RuntimeVersion = CleanOptional(request.RuntimeVersion, 128);
        node.ResourceSnapshotJson = request.ResourceSnapshotJson ?? "{}"; node.SampledAt = request.SampledAt;
        node.LastHeartbeatAt = DateTimeOffset.UtcNow; node.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Describe(node, DateTimeOffset.UtcNow);
    }

    public async Task<NoteAsrNodeDto> HeartbeatAsync(Guid nodeId, NoteAsrNodeHeartbeatRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var node = await OwnedNodeAsync(owner, nodeId, ct);
        if (request.NodeId != nodeId || string.IsNullOrWhiteSpace(request.ModelId) ||
            string.IsNullOrWhiteSpace(request.ModelRevision) || !ValidCapabilities(request.Capabilities) ||
            !ValidResourceSnapshot(request.ResourceSnapshotJson))
            throw new DomainException(40001, "心跳节点、模型或能力清单无效");
        node.ModelId = request.ModelId.Trim(); node.ModelRevision = request.ModelRevision.Trim();
        node.ModelVerified = request.ModelVerified; node.CapabilitiesJson = JsonSerializer.Serialize(request.Capabilities);
        node.RuntimeId = CleanOptional(request.RuntimeId, 128); node.RuntimeVersion = CleanOptional(request.RuntimeVersion, 128);
        node.ResourceSnapshotJson = request.ResourceSnapshotJson ?? "{}"; node.SampledAt = request.SampledAt;
        node.LastHeartbeatAt = DateTimeOffset.UtcNow; node.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Describe(node, DateTimeOffset.UtcNow);
    }

    public async Task<NoteAsrNodeDto> WithdrawNodeAsync(Guid nodeId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        return await ExecuteDbTransactionAsync(async token =>
        {
            var node = await OwnedNodeAsync(owner, nodeId, token);
            var now = DateTimeOffset.UtcNow;
            node.Enabled = false;
            node.UpdatedAt = now;
            var leases = await db.NoteAsrLeases.AsNoTracking().Where(x => x.OwnerId == owner && x.NodeId == nodeId &&
                x.Status == "Active").OrderByDescending(x => x.FencingToken).Take(100)
                .Select(x => new { x.Id, x.AttemptId, x.LeaseToken, x.FencingToken }).ToListAsync(token);
            foreach (var lease in leases)
            {
                var leaseAffected = await db.NoteAsrLeases
                    .Where(x => x.Id == lease.Id && x.OwnerId == owner && x.AttemptId == lease.AttemptId &&
                        x.LeaseToken == lease.LeaseToken && x.FencingToken == lease.FencingToken && x.Status == "Active")
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.Status, "Expired")
                        .SetProperty(x => x.EndedAt, now), token);
                if (leaseAffected == 0) continue;
                await db.NoteAsrAttempts
                    .Where(x => x.Id == lease.AttemptId && x.OwnerId == owner && x.State == "Leased" &&
                        x.FencingToken == lease.FencingToken)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.State, "Unknown")
                        .SetProperty(x => x.LastErrorCode, "node_withdrawn")
                        .SetProperty(x => x.LastErrorMessage, "节点已撤回，未证明本机已停止推理；旧租约仅保留核对")
                        .SetProperty(x => x.UpdatedAt, now), token);
            }
            await db.SaveChangesAsync(token);
            return Describe(node, now);
        }, ct);
    }

    public Task<NoteAsrClaimDto> ClaimAsync(ClaimNoteAsrTaskRequest request, CancellationToken ct) =>
        ClaimAsync(request, ct, resourceDecisionConflictRetries: 0);

    private async Task<NoteAsrClaimDto> ClaimAsync(ClaimNoteAsrTaskRequest request, CancellationToken ct,
        int resourceDecisionConflictRetries)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 128 ||
            request.LeaseSeconds is < 15 or > 3600)
            throw new DomainException(40001, "领取标识或租约时长无效");
        try
        {
            var claimed = await ExecuteDbTransactionAsync(async token =>
            {
                var node = await OwnedNodeAsync(owner, request.NodeId, token);
                var now = DateTimeOffset.UtcNow;
                var resourceGateResult = await ApplyResourceGateAsync(owner, node, request, now, token);
                if (resourceGateResult is not null)
                    return (Result: resourceGateResult, Lease: (NoteAsrLeaseEntity?)null);
                // Validate any stored resource-decision payload before replaying a claim lease.
                // The claim receipt remains authoritative even if the node heartbeat is stale.
                var replay = await TryReplayClaimAsync(owner, node.Id, request.IdempotencyKey, now, token);
                if (replay is not null) return (Result: replay, Lease: (NoteAsrLeaseEntity?)null);
                if (!NodeClaimable(node, now))
                {
                    await PersistResourceGateClaimOutcomeAsync(owner, node.Id, request, "unavailable", token);
                    return (Result: new NoteAsrClaimDto(null, "unavailable", null), Lease: (NoteAsrLeaseEntity?)null);
                }
                var expired = await ExpireStaleNodeLeasesAsync(owner, node.Id, now, token);
                await RecoverFileCommittedRetriesAsync(owner, now, token);
                var leaseSeconds = Math.Min(request.LeaseSeconds, Options.MaxLeaseSeconds);
                var (attempt, newLease, outcome, executionEpochsJson) =
                    await ClaimNextLocalAttemptAsync(owner, node, now, leaseSeconds, token);
                if (attempt is null || newLease is null)
                {
                    var replayAfter = await TryReplayClaimAsync(owner, node.Id, request.IdempotencyKey, now, token);
                    if (replayAfter is not null) return (Result: replayAfter, Lease: (NoteAsrLeaseEntity?)null);
                    var activeLease = await db.NoteAsrLeases.AsNoTracking().AnyAsync(x =>
                        x.OwnerId == owner && x.Status == "Active" && x.ExpiresAt > now, token);
                    var status = activeLease || outcome == "contended" ? "contended"
                        : expired > 0 ? "lease_expired" : "empty";
                    await PersistResourceGateClaimOutcomeAsync(owner, node.Id, request, status, token);
                    return (Result: new NoteAsrClaimDto(null, status, null), Lease: (NoteAsrLeaseEntity?)null);
                }
                db.NoteAsrAckReceipts.Add(new NoteAsrAckReceiptEntity { OwnerId = owner, AttemptId = attempt.Id,
                    LeaseId = newLease.Id, FencingToken = newLease.FencingToken, Kind = "claim", Result = "claimed",
                    ProviderHandle = request.IdempotencyKey, CoverageJson = executionEpochsJson });
                try { await db.SaveChangesAsync(token); }
                catch (DbUpdateException error) when (IsUniqueViolation(error))
                {
                    // The partial indexes choose one active lease/claim. The outer transaction is
                    // rolled back by disposal, then the exact idempotency key is replayed outside.
                    throw new ClaimLeaseConflictException(error);
                }
                await PersistResourceGateClaimOutcomeAsync(owner, node.Id, request, "claimed", token);
                return (Result: (NoteAsrClaimDto?)null, Lease: (NoteAsrLeaseEntity?)newLease);
            }, ct);
            return claimed.Lease is { } lease
                ? await ClaimAsync(owner, lease, ct)
                : claimed.Result!;
        }
        catch (ClaimLeaseConflictException)
        {
            db.ChangeTracker.Clear();
            return await TryReplayClaimAsync(owner, request.NodeId, request.IdempotencyKey,
                    DateTimeOffset.UtcNow, ct)
                ?? throw new DomainException(40901, "领取已被并发请求占用，请按同一幂等标识重试");
        }
        catch (ResourceDecisionConflictException)
            when (resourceDecisionConflictRetries == 0)
        {
            db.ChangeTracker.Clear();
            return await ClaimAsync(request, ct, resourceDecisionConflictRetries + 1);
        }
        catch (ResourceDecisionConflictException)
        {
            db.ChangeTracker.Clear();
            throw new DomainException(40901, "资源门决策发生并发冲突，请使用同一幂等标识重试");
        }
    }

    private async Task<NoteAsrClaimDto?> ApplyResourceGateAsync(Guid owner, NoteAsrNodeEntity node,
        ClaimNoteAsrTaskRequest request, DateTimeOffset now, CancellationToken ct)
    {
        var decision = request.ResourceGate;
        if (db.Database.IsRelational())
        {
            var current = await db.NoteAsrNodes.FromSqlInterpolated($"""
                SELECT * FROM note_asr_nodes
                WHERE id = {node.Id} AND owner_id = {owner}
                FOR UPDATE
                """).AsNoTracking().SingleAsync(ct);
            node.ConsecutiveAutomaticResourceFailures = current.ConsecutiveAutomaticResourceFailures;
            node.ResourceGateStatus = current.ResourceGateStatus;
            node.ResourceGateFailureReasonsJson = current.ResourceGateFailureReasonsJson;
            node.ResourceDecisionAt = current.ResourceDecisionAt;
        }
        var prior = await db.NoteAsrResourceDecisions.AsNoTracking().SingleOrDefaultAsync(x =>
            x.OwnerId == owner && x.NodeId == node.Id && x.ClaimKey == request.IdempotencyKey, ct);
        if (decision is null)
        {
            if (prior is not null)
                throw new DomainException(40901, "同一领取幂等标识不能移除已提交的资源门决策");
            return null; // A genuinely new legacy key keeps the prior claim contract.
        }
        if (prior is null && await db.NoteAsrAckReceipts.AsNoTracking().AnyAsync(x =>
                x.OwnerId == owner && x.Kind == "claim" && x.ProviderHandle == request.IdempotencyKey, ct))
            throw new DomainException(40901, "已提交的旧版领取不能补加资源门决策");

        var reasonsJson = decision.Reasons is null
            ? null
            : JsonSerializer.Serialize(decision.Reasons.Order(StringComparer.Ordinal));
        var sampledAt = TruncateToPostgresPrecision(decision.SampledAt);
        if (prior is not null)
        {
            if (prior.IsAutomatic != decision.IsAutomatic || prior.GatePassed != decision.Passed ||
                reasonsJson is null || prior.ReasonsJson != reasonsJson || prior.SampledAt != sampledAt)
                throw new DomainException(40901, "同一领取幂等标识不能改写资源门决策");
            if (!prior.GatePassed)
                return ResourceGateClaim(prior.Outcome, prior.ConsecutiveFailuresAfter,
                    DeserializeReasons(prior.ReasonsJson));
            if (prior.Outcome is "claimed" or "passed") return null;
            return ResourceGateClaim(prior.Outcome, prior.ConsecutiveFailuresAfter,
                DeserializeReasons(prior.ReasonsJson));
        }

        ValidateResourceGateDecision(decision, now);
        reasonsJson ??= "[]";
        var failures = node.ConsecutiveAutomaticResourceFailures;
        if (!decision.Passed && decision.IsAutomatic)
            failures = checked(failures + 1);
        var cap = Options.MaxAutomaticResourceFailures;
        var manualRequired = decision.IsAutomatic && cap is { } maximum && failures >= maximum;
        var outcome = !decision.Passed
            ? manualRequired ? "manual_required" : "resource_blocked"
            : manualRequired ? "manual_required" : "passed";

        node.ConsecutiveAutomaticResourceFailures = failures;
        node.ResourceGateStatus = decision.Passed ? "passed" : "blocked";
        node.ResourceGateFailureReasonsJson = reasonsJson;
        node.ResourceDecisionAt = sampledAt;
        node.UpdatedAt = now;

        var receipt = new NoteAsrResourceDecisionEntity
        {
            OwnerId = owner,
            NodeId = node.Id,
            ClaimKey = request.IdempotencyKey,
            IsAutomatic = decision.IsAutomatic,
            GatePassed = decision.Passed,
            ReasonsJson = reasonsJson,
            SampledAt = sampledAt,
            ConsecutiveFailuresAfter = failures,
            Outcome = outcome,
            CreatedAt = now
        };
        db.NoteAsrResourceDecisions.Add(receipt);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException error) when (IsUniqueViolation(error))
        {
            throw new ResourceDecisionConflictException(error);
        }

        return outcome == "passed" ? null : ResourceGateClaim(outcome, failures, decision.Reasons ?? []);
    }

    private async Task PersistResourceGateClaimOutcomeAsync(Guid owner, Guid nodeId,
        ClaimNoteAsrTaskRequest request, string outcome, CancellationToken ct)
    {
        if (request.ResourceGate is null) return;
        var receipt = await db.NoteAsrResourceDecisions.SingleAsync(x => x.OwnerId == owner &&
            x.NodeId == nodeId && x.ClaimKey == request.IdempotencyKey, ct);
        if (!receipt.GatePassed) return;
        receipt.Outcome = outcome;
        await db.SaveChangesAsync(ct);
    }

    private void ValidateResourceGateDecision(NoteAsrResourceGateDecision decision, DateTimeOffset now)
    {
        if (Options.MaxAutomaticResourceFailures is <= 0)
            throw new InvalidOperationException("MaxAutomaticResourceFailures must be positive when configured");
        if (decision.SampledAt > now || decision.SampledAt < now.AddSeconds(-Options.NodeHeartbeatTimeoutSeconds) ||
            decision.Reasons is null || decision.Reasons.Count > 8 ||
            decision.Reasons.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 64 || x.Any(char.IsControl)) ||
            decision.Reasons.Distinct(StringComparer.Ordinal).Count() != decision.Reasons.Count ||
            decision.Passed && decision.Reasons.Count != 0 || !decision.Passed && decision.Reasons.Count == 0)
            throw new DomainException(40001, "ASR 资源门决策无效或已过期");
    }

    private static NoteAsrClaimDto ResourceGateClaim(string status, int failures, IReadOnlyList<string> reasons) =>
        new(null, status, null, ConsecutiveAutomaticResourceFailures: failures,
            ManualTriggerRequired: status == "manual_required", ResourceFailureReasons: reasons);

    private static IReadOnlyList<string> DeserializeReasons(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static DateTimeOffset TruncateToPostgresPrecision(DateTimeOffset value) =>
        new(value.UtcDateTime.Ticks / 10 * 10, TimeSpan.Zero);

    /// <summary>
    /// Claims while holding the task-store owner lock, so a stop committed to the task file cannot
    /// race the Queued -> Leased CAS. A stopped or newly unbound candidate is not dispatched.
    /// </summary>
    private async Task<(NoteAsrAttemptEntity? Attempt, NoteAsrLeaseEntity? Lease, string Outcome,
            string? ExecutionEpochsJson)>
        ClaimNextLocalAttemptAsync(Guid owner, NoteAsrNodeEntity node, DateTimeOffset now,
            int leaseSeconds, CancellationToken ct)
    {
        var busy = await db.NoteAsrLeases.AnyAsync(x =>
            x.OwnerId == owner && x.Status == "Active" && x.ExpiresAt > now, ct);
        if (busy) return (null, null, "contended", null);
        var candidates = await db.NoteAsrAttempts.AsNoTracking().Where(x => x.OwnerId == owner &&
                x.Route == NoteAsrRoute.Local && x.State == "Queued" && !x.StopRequested &&
                (x.ExecutionMode == null || x.ExecutionMode == NoteAsrExecutionMode.Realtime) &&
                (x.LocalModelId == null || x.LocalModelId == node.ModelId) &&
                (x.LocalModelRevision == null || x.LocalModelRevision == node.ModelRevision))
            .OrderBy(x => x.CreatedAt).Take(Options.NodeScanLimit).ToListAsync(ct);
        var rejected = false;
        foreach (var candidate in candidates)
        {
            var result = await legacyTasks.WithLockAsync(owner, async lockedCt =>
            {
                NoteAsrState state;
                try { state = await legacyTasks.ReadAsync(owner, candidate.TaskId, lockedCt); }
                catch (DomainException error) when (error.ErrorCode == 40401)
                {
                    await QuarantineClaimAsync(owner, candidate,
                        "task_binding_missing", "任务快照缺失，无法执行；需重新发起明确重跑", lockedCt);
                    return (null, null, "invalid", null);
                }
                if (state.Request.ParentTaskId is null &&
                    !await legacyTasks.IsCanonicalInitialUnlockedAsync(owner, candidate.TaskId,
                        state.Request.VersionId, lockedCt))
                {
                    rejected = true;
                    return (null, null, "noncanonical", null);
                }
                if (state.AttemptId != candidate.Id)
                {
                    rejected = true;
                    return (null, null, "binding_mismatch", null);
                }
                if (state.StopRequested)
                    return (null, null, "stopped", null);
                if (!await IsActiveNoteAsync(owner, candidate.NoteId, lockedCt))
                {
                    await legacyTasks.StopLockedAsync(owner, candidate.TaskId, lockedCt);
                    await MarkAttemptStopRequestedAsync(owner, candidate.Id,
                        DateTimeOffset.UtcNow, lockedCt);
                    return (null, null, "recycled", null);
                }
                if (state.Request.VersionId != candidate.VersionId ||
                    state.InputSha256 != candidate.InputSha256 ||
                    state.Steps.Count != candidate.ExpectedSegments ||
                    !string.Equals(state.Request.Language, candidate.Language, StringComparison.Ordinal))
                {
                    await QuarantineClaimAsync(owner, candidate,
                        "task_binding_mismatch",
                        "任务快照与固定材料、分片或语言不一致，无法执行；需重新发起明确重跑", lockedCt);
                    return (null, null, "invalid", null);
                }
                int won;
                if (db.Database.IsRelational())
                {
                    won = await db.NoteAsrAttempts
                        .Where(x => x.Id == candidate.Id && x.OwnerId == owner &&
                            x.State == "Queued" && !x.StopRequested)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.State, "Leased")
                            .SetProperty(x => x.FencingToken, x => x.FencingToken + 1)
                            .SetProperty(x => x.UpdatedAt, now), lockedCt);
                }
                else
                {
                    var tracked = await db.NoteAsrAttempts.SingleOrDefaultAsync(x =>
                        x.Id == candidate.Id && x.OwnerId == owner, lockedCt);
                    won = tracked is { State: "Queued", StopRequested: false } ? 1 : 0;
                    if (won == 1)
                    {
                        tracked!.State = "Leased";
                        tracked.FencingToken++;
                        tracked.UpdatedAt = now;
                        await db.SaveChangesAsync(lockedCt);
                    }
                }
                if (won == 0) return (null, null, "contended", null);
                var fencing = await db.NoteAsrAttempts.AsNoTracking()
                    .Where(x => x.Id == candidate.Id && x.OwnerId == owner)
                    .Select(x => x.FencingToken).SingleAsync(lockedCt);
                var lease = new NoteAsrLeaseEntity
                {
                    OwnerId = owner,
                    AttemptId = candidate.Id,
                    NodeId = node.Id,
                    LeaseToken = Guid.NewGuid(),
                    FencingToken = fencing,
                    ExpiresAt = now.AddSeconds(leaseSeconds)
                };
                db.NoteAsrLeases.Add(lease);
                await db.SaveChangesAsync(lockedCt);
                return ((NoteAsrAttemptEntity?)candidate, (NoteAsrLeaseEntity?)lease, "claimed",
                    NoteAsrAcceptedEvidence.CaptureClaimExecutionEpochs(state));
            }, ct);
            if (result.Item1 is not null) return result;
        }
        if (rejected)
            throw new DomainException(40901,
                "存在历史重复或未绑定的执行快照；拒绝创建租约，请重新发起明确重跑");
        return (null, null, "empty", null);
    }

    private async Task<NoteAsrClaimDto?> TryReplayClaimAsync(Guid owner, Guid nodeId, string idempotencyKey,
        DateTimeOffset now, CancellationToken ct)
    {
        var replay = await db.NoteAsrAckReceipts.AsNoTracking().SingleOrDefaultAsync(x => x.OwnerId == owner &&
            x.Kind == "claim" && x.ProviderHandle == idempotencyKey, ct);
        if (replay is null) return null;
        var oldLease = await db.NoteAsrLeases.AsNoTracking().SingleOrDefaultAsync(x => x.Id == replay.LeaseId && x.OwnerId == owner, ct);
        if (oldLease is not null && oldLease.Status == "Active" && oldLease.ExpiresAt > now && oldLease.NodeId == nodeId)
            return await ClaimAsync(owner, oldLease, ct);
        return new(null, "replayed", null);
    }

    /// <summary>
    /// A retry writes the task file before the attempt CAS. If that CAS failed or the process died,
    /// the file says Queued while the row stays Failed/Unknown. Converge only when the file still
    /// records the retry and is not stopped, so a genuine concurrent stop is never cleared.
    /// </summary>
    private async Task RecoverFileCommittedRetriesAsync(Guid owner, DateTimeOffset now, CancellationToken ct)
    {
        var candidates = await db.NoteAsrAttempts.AsNoTracking()
            .Where(x => x.OwnerId == owner && x.Route == NoteAsrRoute.Local &&
                (x.State == "Failed" || x.State == "Unknown") &&
                !db.NoteAsrLeases.Any(l => l.OwnerId == owner && l.AttemptId == x.Id && l.Status == "Active"))
            .OrderBy(x => x.UpdatedAt).Take(Options.NodeScanLimit).ToListAsync(ct);
        foreach (var candidate in candidates)
        {
            await legacyTasks.WithLockAsync(owner, async lockedCt =>
            {
                NoteAsrState state;
                try { state = await legacyTasks.ReadAsync(owner, candidate.TaskId, lockedCt); }
                catch (DomainException error) when (error.ErrorCode == 40401) { return true; }
                if (state.Request.ParentTaskId is null &&
                    !await legacyTasks.IsCanonicalInitialUnlockedAsync(owner, candidate.TaskId,
                        state.Request.VersionId, lockedCt))
                    return true;
                if (!await IsActiveNoteAsync(owner, candidate.NoteId, lockedCt))
                {
                    await legacyTasks.StopLockedAsync(owner, candidate.TaskId, lockedCt);
                    await MarkAttemptStopRequestedAsync(owner, candidate.Id,
                        DateTimeOffset.UtcNow, lockedCt);
                    return true;
                }
                var intent = state.RetryIntents.Values.Where(x => x.AttemptId == candidate.Id)
                    .OrderByDescending(x => x.CreatedAt).FirstOrDefault();
                if (state.AttemptId != candidate.Id || state.StopRequested || intent is null ||
                    state.Request.VersionId != candidate.VersionId ||
                    state.InputSha256 != candidate.InputSha256)
                    return true;
                if (db.Database.IsRelational())
                {
                    await db.NoteAsrAttempts
                        .Where(x => x.Id == candidate.Id && x.OwnerId == owner && x.Route == NoteAsrRoute.Local &&
                            x.State == intent.AttemptState && x.FencingToken == intent.FencingToken &&
                            x.UpdatedAt == intent.AttemptUpdatedAt &&
                            x.StopRequested == intent.AttemptStopRequested &&
                            !db.NoteAsrLeases.Any(l => l.OwnerId == owner && l.AttemptId == x.Id &&
                                l.Status == "Active"))
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.State, "Queued")
                            .SetProperty(x => x.StopRequested, false)
                            .SetProperty(x => x.LastErrorCode, (string?)null)
                            .SetProperty(x => x.LastErrorMessage, (string?)null)
                            .SetProperty(x => x.UpdatedAt, now), lockedCt);
                }
                else
                {
                    // Explicit non-relational host branch; production uses the relational CAS above.
                    var tracked = await db.NoteAsrAttempts.SingleOrDefaultAsync(x =>
                        x.Id == candidate.Id && x.OwnerId == owner, lockedCt);
                    if (tracked is not null && tracked.Route == NoteAsrRoute.Local &&
                        tracked.State == intent.AttemptState && tracked.FencingToken == intent.FencingToken &&
                        tracked.UpdatedAt == intent.AttemptUpdatedAt &&
                        tracked.StopRequested == intent.AttemptStopRequested &&
                        !await db.NoteAsrLeases.AnyAsync(l => l.OwnerId == owner &&
                            l.AttemptId == candidate.Id && l.Status == "Active", lockedCt))
                    {
                        tracked.State = "Queued"; tracked.StopRequested = false;
                        tracked.LastErrorCode = null; tracked.LastErrorMessage = null;
                        tracked.UpdatedAt = now;
                        await db.SaveChangesAsync(lockedCt);
                    }
                }
                return true;
            }, ct);
        }
    }

    private async Task<NoteAsrClaimDto> ClaimAsync(Guid owner, NoteAsrLeaseEntity lease, CancellationToken ct)
    {
        var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == lease.AttemptId && x.OwnerId == owner, ct);
        if (!await IsActiveNoteAsync(owner, attempt.NoteId, ct))
            throw new DomainException(40901, "笔记在回收站，不能下发转写执行");
        var state = await legacyTasks.WithLockAsync(owner, async lockedCt =>
        {
            var locked = await legacyTasks.ReadAsync(owner, attempt.TaskId, lockedCt);
            if (locked.AttemptId != attempt.Id)
                throw new DomainException(40901,
                    "任务绑定的执行快照与租约不一致，不能下发执行");
            if (locked.Request.ParentTaskId is null &&
                !await legacyTasks.IsCanonicalInitialUnlockedAsync(owner, attempt.TaskId,
                    locked.Request.VersionId, lockedCt))
                throw new DomainException(40901,
                    "该材料版本已有当前转写链；历史重复任务不会外发或重复计费");
            return locked;
        }, ct);
        if (state.Request.VersionId != attempt.VersionId ||
            state.InputSha256 != attempt.InputSha256)
            throw new DomainException(40901, "attempt 固定材料与任务快照不一致，不能下发执行");
        if (state.Steps.Count != attempt.ExpectedSegments)
            throw new DomainException(40901, "attempt 分片覆盖与任务快照不一致，不能下发执行");
        // Re-leasing the same attempt must not redo segments that already have durable success
        // evidence from an earlier fence; that history stays authoritative for coverage.
        var proven = (await AcceptedEvidenceAsync(owner, attempt, state, ct)).Keys.ToList();
        var segments = state.Steps.Where(x => !x.NoContentMarked && !x.AwaitingExplicitRetranscription && !proven.Contains(x.Index)).Select(x => new NoteAsrSegmentInputDto(x.Index, x.RecordingId,
            x.RecordingSegment, x.ChunkIndex, x.FileIndex, x.Sha256, x.SourceOffset, x.Samples,
            $"/api/v1/native-notes/asr-routing/leases/{lease.Id:D}/segments/{x.Index}/content",
            NoteAsrPlan.ToSourceSpans(x), x.ProviderAudioSha256, x.DecoderVersion,
            x.ProviderAudioFormat ?? NoteAsrPlan.ProviderAudioFormat)).ToArray();
        var execution = new NoteAsrExecutionDto(attempt.Id, owner, attempt.TaskId, attempt.VersionId, attempt.NoteId,
            attempt.InputSha256, attempt.Route, attempt.Language, "", attempt.ConfigRevision, attempt.ConsentVersion,
            attempt.LocalModelId, attempt.LocalModelRevision, attempt.ExpectedSegments, segments, DateTimeOffset.UtcNow);
        return new(lease.Id, "claimed", await Describe(db, owner, lease, ct), execution);
    }

    public async Task<NoteAsrSegmentContent> ReadSegmentInputAsync(Guid leaseId, int segmentIndex,
        Guid leaseToken, long fencingToken, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var lease = await ValidLeaseAsync(owner, leaseId, leaseToken, fencingToken, ct);
        var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == lease.AttemptId &&
            x.OwnerId == owner && x.State == "Leased" && x.FencingToken == fencingToken && !x.StopRequested, ct)
            ?? throw new DomainException(40901, "attempt 已不接受固定输入读取");
        if (attempt.Route == NoteAsrRoute.Local)
            await RequireCanonicalLocalAttemptAsync(owner, attempt, ct);
        if (!await IsActiveNoteAsync(owner, attempt.NoteId, ct))
            throw new DomainException(40901, "笔记在回收站，不能继续读取转写材料");
        var state = await legacyTasks.ReadAsync(owner, attempt.TaskId, ct);
        if (state.Request.VersionId != attempt.VersionId ||
            state.InputSha256 != attempt.InputSha256 ||
            state.Steps.Count != attempt.ExpectedSegments ||
            segmentIndex < 0 || segmentIndex >= state.Steps.Count)
            throw new DomainException(40901, "固定输入快照不匹配或分片不存在");
        var step = state.Steps[segmentIndex];
        if (step.NoContentMarked || step.AwaitingExplicitRetranscription ||
            !await legacyTasks.IsCurrentSegmentRetryAsync(state, ct))
            throw new DomainException(40901, "片段处置已变化，不能继续读取本片输入");
        var sources = NoteAsrPlan.SourcesOrLegacy(step);
        // The Windows local worker contract remains audio/wav. It may receive a complete
        // single-file Opus recording after PCM conversion, but never a partial or cross-file
        // Opus range whose conversion would change the provider input boundary.
        NoteAsrProviderAudioReader.EnsureLocalWavRangeIsSafe(step, 0, step.Samples);
        var bytes = await materials.ReadAudioRangeAsync(owner, attempt.VersionId, sources, 0,
            step.Samples, ct,
            NoteAsrPlan.BudgetOrDefault(state.SamplesPerCall));
        var sliceSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var decoderVersion = NoteAsrPlan.DecoderVersionFor(sources);
        await legacyTasks.UpdateAsync(owner, attempt.TaskId, current =>
        {
            if (current.AttemptId != attempt.Id || current.StopRequested ||
                segmentIndex >= current.Steps.Count ||
                current.Steps[segmentIndex].ExecutionEpoch != step.ExecutionEpoch)
                throw new DomainException(40901, "ASR 任务已改变，不能继续读取本片输入");
            var currentStep = current.Steps[segmentIndex];
            if (currentStep.ProviderAudioSha256 is { } priorSha && priorSha != sliceSha)
                throw new DomainException(40901, "固定原件重建的 Provider WAV 摘要发生变化，本片未发送");
            if (currentStep.DecoderVersion is { } priorDecoder && priorDecoder != decoderVersion)
                throw new DomainException(40901, "固定原件重建的 Provider WAV 解码器版本发生变化，本片未发送");
            if (currentStep.ProviderAudioFormat is { } priorFormat &&
                priorFormat != NoteAsrPlan.ProviderAudioFormat)
                throw new DomainException(40901, "固定 Ogg 原件重建的 Provider 音频格式发生变化，本片未发送");
            currentStep.ProviderAudioFormat = NoteAsrPlan.ProviderAudioFormat;
            currentStep.ProviderAudioSha256 = sliceSha;
            currentStep.DecoderVersion = decoderVersion;
            currentStep.Current.ProviderAudioFormat = NoteAsrPlan.ProviderAudioFormat;
            currentStep.Current.ProviderAudioSha256 = sliceSha;
            currentStep.Current.DecoderVersion = decoderVersion;
        }, ct);
        return new(bytes, sliceSha, step.Sha256, owner, lease.NodeId, lease.Id, lease.AttemptId,
            attempt.VersionId, lease.FencingToken, segmentIndex, step.FileIndex, step.SourceOffset, step.Samples);
    }

    /// <summary>
    /// GET repairs a projection that failed after the ACK transaction had already committed. It reads
    /// only exact attempt/fence receipts and real evidence, so repair cannot replay an ACK or invent a result.
    /// </summary>
    internal async Task<NoteAsrState> RepairAcknowledgedTaskAsync(Guid owner, NoteAsrState state,
        CancellationToken ct)
    {
        // A GET repair is bounded independently: the caller's request token may be None and a stuck
        // checkpoint filesystem lock must not hold an already committed ACK hostage.
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        ct = linked.Token;
        if (state.AttemptId is not { } attemptId) return state;
        return await legacyTasks.WithLockAsync(owner, async lockedCt =>
        {
            var currentState = await legacyTasks.ReadAsync(owner, state.Request.TaskId, lockedCt);
            if (currentState.AttemptId != attemptId) return currentState;
            var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == attemptId &&
                x.OwnerId == owner && x.TaskId == currentState.Request.TaskId, lockedCt);
            if (attempt is null) return currentState;
            // Attempt-scoped receipts preserve successful earlier-fence segments after partial retry.
            var receipts = await db.NoteAsrAckReceipts.AsNoTracking().Where(x => x.OwnerId == owner &&
                    x.AttemptId == attemptId)
                .OrderBy(x => x.ReceivedAt).ToListAsync(lockedCt);
            if (receipts.Count == 0) return currentState;
            var claimsByLease = receipts.Where(x => x.Kind == "claim")
                .ToDictionary(x => (x.LeaseId, x.FencingToken));
            var currentClaims = receipts.Where(x => x.Kind == "claim" &&
                    x.FencingToken == attempt.FencingToken &&
                    NoteAsrAcceptedEvidence.ClaimExecutionEpochsMatch(x.CoverageJson, currentState))
                .ToArray();
            var currentFence = receipts.Where(x => x.FencingToken == attempt.FencingToken &&
                    claimsByLease.TryGetValue((x.LeaseId, x.FencingToken), out var claim) &&
                    NoteAsrAcceptedEvidence.ClaimExecutionEpochsMatch(claim.CoverageJson, currentState))
                .ToArray();
            var terminal = currentFence.LastOrDefault(x => x.Kind is "complete" or "fail");
            var segments = receipts.Where(x => x.Kind == "segment" &&
                    x.SegmentIndex >= 0 && x.SegmentIndex < currentState.Steps.Count &&
                    claimsByLease.TryGetValue((x.LeaseId, x.FencingToken), out var claim) &&
                    NoteAsrAcceptedEvidence.ClaimExecutionEpochMatches(claim.CoverageJson,
                        currentState.Steps[x.SegmentIndex]))
                .GroupBy(x => x.SegmentIndex).ToDictionary(x => x.Key,
                    x => x.OrderByDescending(r => r.ReceivedAt).ToArray());
            var acceptedByIndex = await AcceptedEvidenceAsync(owner, attempt, currentState, lockedCt);
            var successful = acceptedByIndex.Keys.Concat(currentState.Steps.Where(x => x.NoContentMarked)
                .Select(x => x.Index)).ToHashSet();
            var complete = terminal is { Kind: "complete", Result: "Succeeded" } &&
                attempt.State == "Succeeded" && successful.Count == attempt.ExpectedSegments &&
                Enumerable.Range(0, attempt.ExpectedSegments).All(successful.Contains);
            var stopped = terminal?.Kind == "fail" ||
                (attempt.State is "Failed" or "Unknown") && currentClaims.Length > 0;
            var projected = new Dictionary<int, (string Status, string? Error, Guid? EvidenceId)>();
            foreach (var (index, row) in acceptedByIndex)
                projected[index] = ("Succeeded", null, row.Id);
            foreach (var (index, claims) in segments)
                if (!acceptedByIndex.ContainsKey(index))
                    projected[index] = (claims[0].Result == "Succeeded" ? "Unknown" : claims[0].Result,
                        claims[0].ErrorMessage, null);
            var completionAcknowledged = complete || currentState.Steps.All(x =>
                x.Current.Status is "Succeeded" or "NoContent");
            var stopRequested = currentState.StopRequested || (stopped && !complete);
            var unchanged = projected.All(x => x.Key < currentState.Steps.Count &&
                    currentState.Steps[x.Key].Current.Status == x.Value.Status &&
                    currentState.Steps[x.Key].Current.ErrorMessage == x.Value.Error &&
                    currentState.Steps[x.Key].Current.EvidenceId == x.Value.EvidenceId) &&
                currentState.CompletionAcknowledged == completionAcknowledged &&
                currentState.StopRequested == stopRequested;
            if (unchanged) return currentState;
            var observedVersion = currentState.Request.VersionId;
            var observedInput = currentState.InputSha256;
            var observedSteps = currentState.Steps.Select(x => (x.Index, x.FileIndex, x.Sha256,
                x.SourceOffset, x.Samples, x.ExecutionEpoch, x.NoContentMarked,
                x.AwaitingExplicitRetranscription)).ToArray();
            return await legacyTasks.UpdateLockedAsync(owner, currentState.Request.TaskId, current =>
            {
                if (current.AttemptId != attempt.Id ||
                    current.Request.VersionId != observedVersion ||
                    current.InputSha256 != observedInput ||
                    !current.Steps.Select(x => (x.Index, x.FileIndex, x.Sha256, x.SourceOffset, x.Samples,
                            x.ExecutionEpoch, x.NoContentMarked, x.AwaitingExplicitRetranscription))
                        .SequenceEqual(observedSteps)) return;
                foreach (var (index, value) in projected)
                {
                    if (index < 0 || index >= current.Steps.Count) continue;
                    if (current.Steps[index].NoContentMarked ||
                        current.Steps[index].AwaitingExplicitRetranscription) continue;
                    if (current.Steps[index].Current.Status == "Succeeded" && value.Status != "Succeeded") continue;
                    var step = current.Steps[index].Current;
                    step.Status = value.Status;
                    step.ErrorMessage = value.Error;
                    if (value.EvidenceId is { } evidenceId) step.EvidenceId = evidenceId;
                }
                current.StopRequested = stopRequested;
                current.CompletionAcknowledged = completionAcknowledged;
            }, lockedCt);
        }, ct);
    }

    internal static bool EvidenceMatchesStep(NoteAsrSegmentEvidenceEntity proof, NoteAsrStep step) =>
        NoteAsrAcceptedEvidence.MatchesStep(proof, step);

    /// <summary>
    /// Route-aware accepted evidence: identity-bound to the frozen step plan, and additionally bound
    /// to the receipt that produced it for the local route. Batch and adaptive rows are accepted by
    /// their own producers, never by arbitrary rows that merely share an attempt.
    /// </summary>
    internal Task<Dictionary<int, NoteAsrSegmentEvidenceEntity>> AcceptedEvidenceAsync(Guid owner,
        NoteAsrAttemptEntity attempt, NoteAsrState state, CancellationToken ct) =>
        NoteAsrAcceptedEvidence.LoadAsync(db, owner, attempt, state, ct);

    /// <summary>Stops one executable attempt; a worker sees the flag on renew and must acknowledge the stop.</summary>
    public async Task<NoteAsrAttemptDetailDto> StopAttemptAsync(Guid attemptId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        return await StopAttemptForOwnerAsync(owner, attemptId, ct);
    }

    internal async Task<NoteAsrAttemptDetailDto> StopAttemptForOwnerAsync(Guid owner,
        Guid attemptId, CancellationToken ct)
    {
        await RequireActiveOwnerAsync(owner, ct);
        var taskId = await db.NoteAsrAttempts.AsNoTracking()
            .Where(x => x.Id == attemptId && x.OwnerId == owner)
            .Select(x => (Guid?)x.TaskId).SingleOrDefaultAsync(ct)
            ?? throw new DomainException(40401, "转写 attempt 不存在");
        return await legacyTasks.WithLockAsync(owner,
            lockedCt => StopAttemptForOwnerLockedAsync(owner, taskId, attemptId, lockedCt), ct);
    }

    internal async Task<NoteAsrAttemptDetailDto> StopAttemptForOwnerLockedAsync(Guid owner,
        Guid taskId, Guid attemptId, CancellationToken ct)
    {
        await RequireActiveOwnerAsync(owner, ct);
        var attempt = await db.NoteAsrAttempts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner && x.TaskId == taskId, ct)
            ?? throw new DomainException(40401, "转写 attempt 不存在");
        if (attempt.State is "Succeeded" or "Failed" or "Cancelled")
            return DescribeAttempt(attempt);
        var now = DateTimeOffset.UtcNow;
        if (!db.Database.IsRelational())
        {
            var tracked = await db.NoteAsrAttempts.SingleAsync(x =>
                x.Id == attemptId && x.OwnerId == owner, ct);
            if (tracked.State is "Succeeded" or "Failed" or "Cancelled")
                return DescribeAttempt(tracked);
            tracked.StopRequested = true;
            if (tracked.State != "Leased") tracked.State = "Unknown";
            tracked.LastErrorCode = "stop_requested";
            tracked.LastErrorMessage =
                "已请求停止；执行端须通过续租读取停止标记并回执，未确认前不视为已停止";
            tracked.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            return DescribeAttempt(tracked);
        }
        var affected = await StopAttemptUpdateAsync(owner, attemptId, now, ct);
        if (affected == 0)
        {
            var current = await db.NoteAsrAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, ct);
            if (current is null) throw new DomainException(40401, "转写 attempt 不存在");
            if (current.State is "Succeeded" or "Failed" or "Cancelled")
                return DescribeAttempt(current);
            // The row may have changed again between the update and the read; retry once so a
            // stop racing a non-terminal transition is still applied.
            await StopAttemptUpdateAsync(owner, attemptId, now, ct);
            current = await db.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == attemptId && x.OwnerId == owner, ct);
            return DescribeAttempt(current);
        }
        return DescribeAttempt(await db.NoteAsrAttempts.AsNoTracking()
            .SingleAsync(x => x.Id == attemptId && x.OwnerId == owner, ct));
    }

    private Task<int> StopAttemptUpdateAsync(Guid owner, Guid attemptId, DateTimeOffset now,
        CancellationToken ct) =>
        db.NoteAsrAttempts
            .Where(x => x.Id == attemptId && x.OwnerId == owner &&
                x.State != "Succeeded" && x.State != "Failed" && x.State != "Cancelled")
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.StopRequested, true)
                .SetProperty(x => x.State, x => x.State == "Leased" ? "Leased" : "Unknown")
                .SetProperty(x => x.LastErrorCode, "stop_requested")
                .SetProperty(x => x.LastErrorMessage,
                    "已请求停止；执行端须通过续租读取停止标记并回执，未确认前不视为已停止")
                .SetProperty(x => x.UpdatedAt, now), ct);

    /// <summary>Stop helper shared by relational and InMemory providers.</summary>
    private async Task MarkAttemptStopRequestedAsync(Guid owner, Guid attemptId,
        DateTimeOffset now, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await StopAttemptUpdateAsync(owner, attemptId, now, ct);
            return;
        }
        var tracked = await db.NoteAsrAttempts.SingleOrDefaultAsync(x =>
            x.Id == attemptId && x.OwnerId == owner, ct);
        if (tracked is null) return;
        if (tracked.State is "Succeeded" or "Failed" or "Cancelled") return;
        tracked.StopRequested = true;
        if (tracked.State != "Leased") tracked.State = "Unknown";
        tracked.LastErrorCode = "stop_requested";
        tracked.LastErrorMessage =
            "已请求停止；执行端须通过续租读取停止标记并回执，未确认前不视为已停止";
        tracked.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    public async Task<NoteAsrLeaseDto> RenewLeaseAsync(Guid leaseId, NoteAsrLeaseHeartbeatRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        // A lease claimed before this code was deployed can belong to a duplicate task that is no
        // longer canonical. Validate the credential-bearing request first, then revoke before the
        // expiry extension so no further audio or acknowledgement path stays alive.
        var observedLease = await db.NoteAsrLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == leaseId && x.OwnerId == owner, ct)
            ?? throw new DomainException(40401, "租约不存在");
        if (observedLease.LeaseToken != request.LeaseToken ||
            observedLease.FencingToken != request.FencingToken)
            throw new DomainException(40901, "租约、attempt 或 fence 不匹配");
        var observedAttempt = await db.NoteAsrAttempts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == observedLease.AttemptId && x.OwnerId == owner, ct)
            ?? throw new DomainException(40901, "租约绑定的执行快照不存在");
        if (observedAttempt.Route == NoteAsrRoute.Local)
            await RequireCanonicalLocalAttemptAsync(owner, observedAttempt, ct);
        return await ExecuteDbTransactionAsync(async token =>
        {
            var lease = await db.NoteAsrLeases.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == leaseId && x.OwnerId == owner, token)
                ?? throw new DomainException(40401, "租约不存在");
            if (lease.LeaseToken != request.LeaseToken || lease.FencingToken != request.FencingToken)
                throw new DomainException(40901, "租约、attempt 或 fence 不匹配");
            var now = DateTimeOffset.UtcNow;
            var attempt = await db.NoteAsrAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == lease.AttemptId && x.OwnerId == owner, token)
                ?? throw new DomainException(40401, "转写 attempt 不存在");
            if (!await IsActiveNoteAsync(owner, attempt.NoteId, token))
            {
                // Do not extend an in-flight lease. Return the stop marker so the worker can
                // terminate without treating a transient 409 as an engine failure.
                await MarkAttemptStopRequestedAsync(owner, attempt.Id, now, token);
                var stopped = await db.NoteAsrLeases.AsNoTracking()
                    .SingleAsync(x => x.Id == leaseId && x.OwnerId == owner, token);
                return await Describe(db, owner, stopped, token);
            }
            var newExpiry = now.AddSeconds(Options.NodeHeartbeatTimeoutSeconds);
            var renewed = await db.NoteAsrLeases
                .Where(x => x.Id == leaseId && x.OwnerId == owner && x.LeaseToken == request.LeaseToken &&
                    x.FencingToken == request.FencingToken && x.Status == "Active" && x.ExpiresAt > now)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExpiresAt, newExpiry), token);
            if (renewed == 0)
                throw new DomainException(40901, "租约已失效，不能续租或复活");
            var node = await OwnedNodeAsync(owner, lease.NodeId, token);
            node.LastHeartbeatAt = now;
            await db.SaveChangesAsync(token);
            var current = await db.NoteAsrLeases.AsNoTracking()
                .SingleAsync(x => x.Id == leaseId && x.OwnerId == owner, token);
            return await Describe(db, owner, current, token);
        }, ct);
    }

    /// <summary>Repeated identical acknowledgements are harmless but never complete or mutate twice.</summary>
    public async Task<NoteAsrAckDto> AcknowledgeAsync(Guid attemptId, NoteAsrAckRequest request, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (request.Kind is not ("segment" or "complete" or "fail") || request.Result is not ("Succeeded" or "Failed") ||
            request.SegmentIndex < 0 || request.ErrorCode?.Length > 64 || request.ErrorMessage?.Length > 2000 ||
            request.ProviderHandle?.Length > 256 || request.ResultText?.Length > 2_000_000 ||
            request.CoverageJson?.Length > 100_000 ||
            request.Kind == "complete" && request.Result != "Succeeded" || request.Kind == "fail" && request.Result != "Failed")
            throw new DomainException(40001, "回执类型、结果或分片无效");
        if (request.Kind == "segment" && request.Result == "Succeeded" &&
            (string.IsNullOrWhiteSpace(request.ProviderHandle) || string.IsNullOrWhiteSpace(request.ResultText)))
            throw new DomainException(40001, "成功分片必须同时提交受鉴权文本和 provider handle");
        // Only an authenticated lease/attempt/fence request may revoke a duplicate task. A malformed
        // acknowledgement must not be able to stop a legitimate canonical worker.
        var pendingLease = await db.NoteAsrLeases.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == request.LeaseId && x.OwnerId == owner && x.AttemptId == attemptId, ct);
        var pendingAttempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == attemptId && x.OwnerId == owner, ct)
            ?? throw new DomainException(40401, "执行快照不存在");
        if (pendingLease is not null &&
            pendingLease.LeaseToken == request.LeaseToken &&
            pendingLease.FencingToken == request.FencingToken &&
            pendingAttempt.FencingToken == request.FencingToken &&
            pendingAttempt.Route == NoteAsrRoute.Local)
            await RequireCanonicalLocalAttemptAsync(owner, pendingAttempt, ct);
        AckOutcome outcome;
        try
        {
            // The receipt and local transcript commit in the same transaction. A stopped
            // worker can still release its lease with a failure that carries no result.
            await using var lifecycle = request.Kind == "fail" && request.ResultText is null &&
                request.CoverageJson is null ? null :
                await materials.LockActiveNoteAsync(owner, pendingAttempt.NoteId, ct);
            outcome = await ExecuteDbTransactionAsync(async token =>
            {
                var lease = await LockLeaseForAckAsync(owner, attemptId, request.LeaseId, token)
                    ?? throw new DomainException(40401, "租约不存在");
                var attempt = await db.NoteAsrAttempts.AsNoTracking()
                    .SingleAsync(x => x.Id == attemptId && x.OwnerId == owner, token);
                if (attempt.NoteId != pendingAttempt.NoteId)
                    throw new DomainException(40901, "执行快照与笔记不一致，结果未写入");
                // Identity is checked before duplicate handling: another lease/attempt/fence is never a replay.
                if (lease.LeaseToken != request.LeaseToken || lease.FencingToken != request.FencingToken ||
                    attempt.FencingToken != request.FencingToken)
                    throw new DomainException(40901, "租约、attempt 或 fence 不匹配，结果未写入");
                if (await IsExactReceiptAsync(owner, attemptId, lease.Id, request, token))
                    return new AckOutcome(new(lease.Id, "duplicate", true, lease.FencingToken), attempt);
                if (await db.NoteAsrAckReceipts.AnyAsync(x => x.OwnerId == owner && x.AttemptId == attemptId &&
                    x.LeaseId == lease.Id && x.FencingToken == request.FencingToken && x.Kind == request.Kind &&
                    x.SegmentIndex == request.SegmentIndex, token))
                    throw new DomainException(40901, "同一分片/终态已有不同内容回执，未覆盖");
                var stoppedFail = attempt.StopRequested && request.Kind == "fail" && request.Result == "Failed";
                if (attempt.State != "Leased" || attempt.StopRequested && !stoppedFail)
                    throw new DomainException(40901, "attempt 当前状态不接受回执");
                if (request.SegmentIndex >= attempt.ExpectedSegments)
                    throw new DomainException(40901, "分片不属于该 attempt");
                var now = DateTimeOffset.UtcNow;
                if (lease.Status != "Active" || lease.ExpiresAt <= now)
                    throw new DomainException(40901, "租约已失效或过期，回执不能覆盖新结果");
                if (request.Kind == "complete")
                {
                    // Coverage is attempt-scoped, not fence-scoped: a re-lease after a partial failure must
                    // keep earlier proven segments instead of silently re-running or dropping them.
                    var plan = await legacyTasks.ReadAsync(owner, attempt.TaskId, token);
                    if (plan.Request.VersionId != attempt.VersionId || plan.InputSha256 != attempt.InputSha256 ||
                        plan.Steps.Count != attempt.ExpectedSegments)
                        throw new DomainException(40901, "固定材料与执行快照不一致，不能完成");
                    var succeeded = (await AcceptedEvidenceAsync(owner, attempt, plan, token)).Keys
                        .Concat(plan.Steps.Where(x => x.NoContentMarked).Select(x => x.Index)).ToList();
                    var missing = Enumerable.Range(0, attempt.ExpectedSegments).Except(succeeded).Take(5).ToArray();
                    if (missing.Length > 0)
                        throw new DomainException(40901, $"尚缺分片 {string.Join(",", missing)} 的成功结果，不能完成；已有结果保留");
                }
                // Success evidence from an earlier fence is final for that segment; a newer lease only
                // carries the still-missing work and must never overwrite that history.
                if (request.Kind == "segment" && request.Result == "Succeeded" &&
                    await HasEarlierFenceAcceptedAsync(owner, attempt, request.SegmentIndex,
                        request.FencingToken, token))
                    throw new DomainException(40901, "该分片已有更早 fence 的成功证据，旧结果保留，不再重复接收");
                var receipt = new NoteAsrAckReceiptEntity { OwnerId = owner, AttemptId = attemptId,
                    LeaseId = lease.Id, FencingToken = request.FencingToken, Kind = request.Kind, Result = request.Result,
                    SegmentIndex = request.SegmentIndex, ProviderHandle = request.ProviderHandle,
                    ResultText = request.ResultText, CoverageJson = request.CoverageJson,
                    ErrorCode = request.ErrorCode, ErrorMessage = request.ErrorMessage, ReceivedAt = now };
                db.NoteAsrAckReceipts.Add(receipt);
                try { await db.SaveChangesAsync(token); }
                catch (DbUpdateException error) when (IsUniqueViolation(error))
                {
                    throw new AckConflictException(error);
                }
                if (request.Kind == "segment" && request.Result == "Succeeded")
                    _ = await evidence.WriteAsync(owner, attemptId, request.SegmentIndex, "local",
                        request.ProviderHandle!, request.ResultText!, request.CoverageJson, false, token);
                // CAS on the exact fencing token: a late/old acknowledgement can never mutate a newer attempt.
                var terminalState = request.Kind == "complete" ? "Succeeded" : request.Kind == "fail" ? "Failed" : "Leased";
                var successDelta = request.Kind == "segment" && request.Result == "Succeeded" ? 1 : 0;
                var failDelta = request.Kind == "segment" && request.Result == "Failed" ? 1 : 0;
                var affected = 0;
                if (db.Database.IsRelational())
                {
                    affected = await db.NoteAsrAttempts
                        .Where(x => x.Id == attemptId && x.OwnerId == owner && x.State == "Leased" &&
                            (!x.StopRequested || request.Kind == "fail") &&
                            x.FencingToken == request.FencingToken && db.NoteAsrLeases.Any(l => l.Id == lease.Id &&
                                l.OwnerId == owner && l.AttemptId == attemptId && l.LeaseToken == request.LeaseToken &&
                                l.FencingToken == request.FencingToken && l.Status == "Active" && l.ExpiresAt > now))
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.CompletedSegments, x => x.CompletedSegments + successDelta)
                            .SetProperty(x => x.FailedSegments, x => x.FailedSegments + failDelta)
                            .SetProperty(x => x.State, x => request.Kind == "segment" ? x.State : terminalState)
                            .SetProperty(x => x.LastErrorCode, request.ErrorCode)
                            .SetProperty(x => x.LastErrorMessage, request.ErrorMessage)
                            .SetProperty(x => x.UpdatedAt, now), token);
                }
                else
                {
                    // Explicit non-relational branch for in-memory test hosts; relational hosts use the
                    // single-statement CAS above so a stale/expired lease can never mutate the attempt.
                    var trackedAttempt = await db.NoteAsrAttempts
                        .SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, token);
                    if (trackedAttempt is { State: "Leased" } && trackedAttempt.FencingToken == request.FencingToken &&
                        (!trackedAttempt.StopRequested || request.Kind == "fail") &&
                        lease is { Status: "Active" } && lease.ExpiresAt > now)
                    {
                        trackedAttempt.CompletedSegments += successDelta;
                        trackedAttempt.FailedSegments += failDelta;
                        if (request.Kind != "segment") trackedAttempt.State = terminalState;
                        trackedAttempt.LastErrorCode = request.ErrorCode;
                        trackedAttempt.LastErrorMessage = request.ErrorMessage;
                        trackedAttempt.UpdatedAt = now;
                        await db.SaveChangesAsync(token);
                        affected = 1;
                    }
                }
                if (affected == 0)
                    throw new DomainException(40901, "回执与当前 attempt/fence 不一致，结果未写入");
                if (request.Kind is "complete" or "fail")
                {
                    var leaseState = request.Result == "Succeeded" ? "Completed" : "Failed";
                    var leaseAffected = 0;
                    if (db.Database.IsRelational())
                    {
                        leaseAffected = await db.NoteAsrLeases
                            .Where(x => x.Id == lease.Id && x.OwnerId == owner && x.Status == "Active" &&
                                x.LeaseToken == request.LeaseToken && x.FencingToken == request.FencingToken &&
                                x.ExpiresAt > now)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(x => x.Status, leaseState)
                                .SetProperty(x => x.EndedAt, now), token);
                    }
                    else
                    {
                        if (lease is { Status: "Active" } && lease.ExpiresAt > now)
                        {
                            lease.Status = leaseState;
                            lease.EndedAt = now;
                            await db.SaveChangesAsync(token);
                            leaseAffected = 1;
                        }
                    }
                    if (leaseAffected == 0)
                        throw new DomainException(40901, "租约已被并发终结，回执未重复完成");
                    if (request.Kind == "complete" && request.Result == "Succeeded")
                    {
                        if (db.Database.IsRelational())
                        {
                            await db.NoteAsrNodes
                                .Where(x => x.Id == lease.NodeId && x.OwnerId == owner)
                                .ExecuteUpdateAsync(setters => setters
                                    .SetProperty(x => x.ConsecutiveAutomaticResourceFailures, 0)
                                    .SetProperty(x => x.ResourceGateStatus, "recovered")
                                    .SetProperty(x => x.ResourceGateFailureReasonsJson, "[]")
                                    .SetProperty(x => x.UpdatedAt, now), token);
                        }
                        else
                        {
                            var node = await db.NoteAsrNodes.SingleOrDefaultAsync(
                                x => x.Id == lease.NodeId && x.OwnerId == owner, token);
                            if (node is not null)
                            {
                                node.ConsecutiveAutomaticResourceFailures = 0;
                                node.ResourceGateStatus = "recovered";
                                node.ResourceGateFailureReasonsJson = "[]";
                                node.UpdatedAt = now;
                                await db.SaveChangesAsync(token);
                            }
                        }
                    }
                }
                return new AckOutcome(new(lease.Id, "accepted", false, lease.FencingToken), attempt);
            }, ct);
        }
        catch (AckConflictException)
        {
            db.ChangeTracker.Clear();
            var attempt = await db.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == attemptId && x.OwnerId == owner, ct);
            if (await IsExactReceiptAsync(owner, attemptId, request.LeaseId, request, ct))
            {
                await ApplyAckToTaskAsync(owner, attempt, request, ct);
                return new(request.LeaseId, "duplicate", true, request.FencingToken);
            }
            throw new DomainException(40901, "同一分片/终态已有不同内容回执，未覆盖");
        }
        await ApplyAckToTaskAsync(owner, outcome.Attempt, request, ct);
        return outcome.Dto;
    }

    private async Task ApplyAckToTaskAsync(Guid owner, NoteAsrAttemptEntity attempt,
        NoteAsrAckRequest request, CancellationToken ct)
    {
        if (request.Kind == "fail" && !await IsActiveNoteAsync(owner, attempt.NoteId, ct)) return;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var claimEpochsJson = attempt.Route == NoteAsrRoute.Local
            ? await db.NoteAsrAckReceipts.AsNoTracking().Where(x => x.OwnerId == owner &&
                    x.AttemptId == attempt.Id && x.LeaseId == request.LeaseId &&
                    x.FencingToken == request.FencingToken && x.Kind == "claim")
                .Select(x => x.CoverageJson).SingleOrDefaultAsync(linked.Token)
            : null;
        await legacyTasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await legacyTasks.ReadAsync(owner, attempt.TaskId, lockedCt);
            if (current.AttemptId != attempt.Id) return false;
            if (attempt.Route == NoteAsrRoute.Local)
            {
                if (request.Kind == "segment")
                {
                    if (request.SegmentIndex < 0 || request.SegmentIndex >= current.Steps.Count ||
                        !NoteAsrAcceptedEvidence.ClaimExecutionEpochMatches(claimEpochsJson,
                            current.Steps[request.SegmentIndex])) return false;
                }
                else if (request.Kind is "complete" or "fail")
                {
                    if (!NoteAsrAcceptedEvidence.ClaimExecutionEpochsMatch(claimEpochsJson, current)) return false;
                }
            }
            await legacyTasks.UpdateLockedAsync(owner, attempt.TaskId, state =>
            {
                // An exact replay from an older attempt may repair only its own task snapshot.
                if (state.AttemptId != attempt.Id) return;
                if (request.Kind == "segment" && request.SegmentIndex >= 0 &&
                    request.SegmentIndex < state.Steps.Count)
                {
                    if (state.Steps[request.SegmentIndex].NoContentMarked ||
                        state.Steps[request.SegmentIndex].AwaitingExplicitRetranscription) return;
                    var step = state.Steps[request.SegmentIndex];
                    step.Current.Status = request.Result;
                    step.Current.ErrorMessage = request.ErrorMessage;
                    if (request.Result == "Succeeded")
                        step.Current.EvidenceId = db.NoteAsrSegmentEvidence.AsNoTracking()
                            .Where(x => x.OwnerId == owner && x.AttemptId == attempt.Id &&
                                x.FencingToken == request.FencingToken && x.SegmentIndex == request.SegmentIndex &&
                                x.ReceiptKind == "local")
                            .Select(x => (Guid?)x.Id).SingleOrDefault();
                }
                else if (request.Kind == "complete")
                {
                    state.CompletionAcknowledged = true;
                    state.StopRequested = false;
                }
                else if (request.Kind == "fail")
                {
                    state.StopRequested = true;
                    state.CompletionAcknowledged = false;
                }
            }, lockedCt);
            return true;
        }, linked.Token);
    }

    private async Task<bool> HasEarlierFenceAcceptedAsync(Guid owner, NoteAsrAttemptEntity attempt,
        int segmentIndex, long currentFence, CancellationToken ct)
    {
        var plan = await legacyTasks.ReadAsync(owner, attempt.TaskId, ct);
        if (plan.Request.VersionId != attempt.VersionId || plan.InputSha256 != attempt.InputSha256) return false;
        var accepted = await AcceptedEvidenceAsync(owner, attempt, plan, ct);
        return accepted.TryGetValue(segmentIndex, out var row) && row.FencingToken != currentFence;
    }

    private async Task<NoteAsrLeaseEntity?> LockLeaseForAckAsync(Guid owner, Guid attemptId, Guid leaseId,
        CancellationToken ct)
    {
        if (!db.Database.IsRelational())
            return await db.NoteAsrLeases.SingleOrDefaultAsync(x => x.Id == leaseId && x.OwnerId == owner &&
                x.AttemptId == attemptId, ct);
        return await db.NoteAsrLeases.FromSqlInterpolated($"""
            SELECT * FROM note_asr_leases
            WHERE id = {leaseId} AND owner_id = {owner} AND attempt_id = {attemptId}
            FOR UPDATE
            """).SingleOrDefaultAsync(ct);
    }

    private async Task<bool> IsExactReceiptAsync(Guid owner, Guid attemptId, Guid leaseId,
        NoteAsrAckRequest request, CancellationToken ct) =>
        await db.NoteAsrAckReceipts.AsNoTracking().AnyAsync(x => x.OwnerId == owner && x.AttemptId == attemptId &&
            x.LeaseId == leaseId && x.FencingToken == request.FencingToken && x.Kind == request.Kind &&
            x.SegmentIndex == request.SegmentIndex && x.Result == request.Result &&
            x.ProviderHandle == request.ProviderHandle && x.ResultText == request.ResultText &&
            x.CoverageJson == request.CoverageJson && x.ErrorCode == request.ErrorCode &&
            x.ErrorMessage == request.ErrorMessage, ct);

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

    public async Task<NoteAsrAttemptDetailDto> GetAttemptAsync(Guid attemptId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, ct)
            ?? throw new DomainException(40401, "转写 attempt 不存在");
        await using var lifecycle = await materials.LockReadableNoteAsync(owner, attempt.NoteId, ct);
        return DescribeAttempt(attempt);
    }

    public async Task<IReadOnlyList<NoteAsrAttemptDetailDto>> ListAttemptsAsync(Guid taskId, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var attempts = await db.NoteAsrAttempts.AsNoTracking().Where(x => x.OwnerId == owner && x.TaskId == taskId)
            .OrderByDescending(x => x.CreatedAt).Take(100).ToListAsync(ct);
        var readable = await materials.FilterReadableTasksAsync(owner, attempts, item => item.NoteId, ct);
        return readable.Select(DescribeAttempt).ToArray();
    }

    public async Task<IReadOnlyList<NoteAsrAttemptDetailDto>> ListRecentAttemptsAsync(CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        var attempts = await db.NoteAsrAttempts.AsNoTracking().Where(x => x.OwnerId == owner)
            .OrderByDescending(x => x.CreatedAt).Take(50).ToListAsync(ct);
        var readable = await materials.FilterReadableTasksAsync(owner, attempts, item => item.NoteId, ct);
        return readable.Select(DescribeAttempt).ToArray();
    }

    /// <summary>
    /// Persists an immutable route/attempt snapshot from an existing legacy NoteAsr task.
    /// A null request keeps the legacy dedicated-ASR destination untouched.
    /// </summary>
    public async Task<NoteAsrAttemptDetailDto> CreateAttemptAsync(Guid taskId, Guid versionId,
        int expectedSegments, string language, NoteAsrRouteConsent? routeConsent, CancellationToken ct)
    {
        var owner = await RequireActiveOwnerAsync(ct);
        if (taskId == Guid.Empty || versionId == Guid.Empty || expectedSegments < 1 || expectedSegments > 5000 ||
            language is null || language.Length > 32) throw new DomainException(40001, "attempt 输入无效");
        var task = await legacyTasks.ReadAsync(owner, taskId, ct);
        var version = await materials.GetAsync(owner, versionId, ct);
        var inputSha = NoteMaterialManifestValidator.Hash(version.InputJson);
        if (task.Request.VersionId != versionId || task.NoteId != version.Upload.NoteId ||
            task.InputSha256 != inputSha || task.Steps.Count != expectedSegments ||
            !string.Equals(task.Request.Language, language, StringComparison.Ordinal))
            throw new DomainException(40901, "attempt 必须绑定当前账号已有任务的同版本、同材料、同分片数和语言");
        var attempt = await legacyTasks.WithLockAsync(owner, async lockedCt =>
        {
            var locked = await legacyTasks.ReadAsync(owner, taskId, lockedCt);
            if (locked.Request.VersionId != versionId ||
                locked.InputSha256 != inputSha ||
                locked.Steps.Count != expectedSegments ||
                !string.Equals(locked.Request.Language, language, StringComparison.Ordinal))
                throw new DomainException(40901,
                    "attempt 必须绑定当前账号已有任务的同版本、同材料、同分片数和语言");
            var frozenRoute = FrozenRouteConsent(locked);
            if (frozenRoute is not null &&
                (routeConsent is null ||
                 !string.Equals(frozenRoute.Route, routeConsent.Route, StringComparison.Ordinal) ||
                 frozenRoute.ConfigRevision != routeConsent.ConfigRevision ||
                 !string.Equals(frozenRoute.ConsentVersion, routeConsent.ConsentVersion,
                     StringComparison.Ordinal) ||
                 !string.Equals(frozenRoute.ExecutionMode, routeConsent.ExecutionMode,
                     StringComparison.Ordinal)))
                throw new DomainException(40901,
                    "attempt 必须使用任务创建时冻结的执行位置与同意版本，请刷新后重新确认");
            if (locked.Request.ParentTaskId is null &&
                !await legacyTasks.IsCanonicalInitialUnlockedAsync(owner, taskId, versionId, lockedCt))
                throw new DomainException(40901,
                    "该材料版本已有当前转写链；历史重复任务不会外发或重复计费");
            var existing = await db.NoteAsrAttempts.AsNoTracking().SingleOrDefaultAsync(x =>
                x.OwnerId == owner && x.TaskId == taskId, lockedCt);
            if (existing is not null)
            {
                if (locked.AttemptId != existing.Id)
                    throw new DomainException(40901,
                        "任务绑定的执行快照与数据库记录不一致，不能创建新的执行快照");
                throw new DomainException(40901, "该任务已有执行快照；重跑须使用新任务标识");
            }
            if (locked.AttemptId is not null)
                throw new DomainException(40901,
                    "任务绑定的执行快照与数据库记录不一致，不能创建新的执行快照");
            var created = await CreateAttemptCoreAsync(owner, taskId, versionId, expectedSegments,
                language, frozenRoute ?? routeConsent, lockedCt);
            await legacyTasks.UpdateLockedAsync(owner, taskId, current =>
            {
                if (current.AttemptId is { } bound && bound != created.Id)
                    throw new DomainException(40901,
                        "任务已绑定另一执行快照，未覆盖");
                current.AttemptId = created.Id;
                current.ExecutionMode = created.ExecutionMode;
            }, lockedCt);
            return created;
        }, ct);
        return DescribeAttempt(attempt);
    }

    private static NoteAsrRouteConsent? FrozenRouteConsent(NoteAsrState state) =>
        state.Request.Route ?? (state.Route is { } route && state.RouteConfigRevision != Guid.Empty
            ? new NoteAsrRouteConsent(route, state.RouteConfigRevision, state.RouteConsentVersion,
                true, state.ExecutionMode ?? NoteAsrExecutionMode.Realtime,
                state.Request.Route?.BatchScopeConfirmed ?? false)
            : null);

    internal async Task<NoteAsrAttemptEntity> CreateAttemptCoreAsync(Guid owner, Guid taskId, Guid versionId,
        int expectedSegments, string language, NoteAsrRouteConsent? routeConsent, CancellationToken ct)
    {
        var config = routeConsent is null
            ? await db.NoteAsrRouteConfigs.AsNoTracking().SingleOrDefaultAsync(x => x.OwnerId == owner, ct)
            : await db.NoteAsrRouteConfigs.AsNoTracking().SingleOrDefaultAsync(x => x.OwnerId == owner && x.Revision == routeConsent.ConfigRevision, ct);
        var route = routeConsent?.Route;
        // A null consent is the legacy dedicated-ASR snapshot. It must never be reinterpreted using current config.
        route ??= NoteAsrRoute.CloudAsr;
        if (!NoteAsrRoute.Known(route)) throw new DomainException(40001, "执行位置无效");
        var executionMode = routeConsent?.ExecutionMode ?? NoteAsrExecutionMode.Realtime;
        if (!NoteAsrExecutionMode.Known(executionMode) ||
            executionMode == NoteAsrExecutionMode.Batch && route != NoteAsrRoute.CloudMultimodal)
            throw new DomainException(40001, "执行方式无效；Batch 仅支持 MiMo 多模态云端任务");
        if (executionMode == NoteAsrExecutionMode.Batch &&
            (routeConsent is null || !routeConsent.Confirmed || !routeConsent.BatchScopeConfirmed))
            throw new DomainException(40001, "Batch attempt 必须冻结整批范围确认，不能用后续提交临时替代");
        if (routeConsent is not null && NoteAsrRoute.IsCloud(route) && !routeConsent.Confirmed)
            throw new DomainException(40001, "请明确确认云端音频外发、长等待与可能计费");
        if (routeConsent is not null && NoteAsrRoute.IsCloud(route) && config is null)
            throw new DomainException(40901, "云端路由配置已变化，请刷新后重新确认");
        if (routeConsent is not null && config is not null &&
            !string.Equals(config.ConsentVersion, routeConsent.ConsentVersion, StringComparison.Ordinal))
            throw new DomainException(40901, "路由配置已变化，请刷新后重新确认");
        var version = await materials.GetAsync(owner, versionId, ct);
        var task = await legacyTasks.ReadAsync(owner, taskId, ct);
        var inputSha = NoteMaterialManifestValidator.Hash(version.InputJson);
        if (task.Request.VersionId != versionId || task.NoteId != version.Upload.NoteId ||
            task.InputSha256 != inputSha || task.Steps.Count != expectedSegments ||
            !string.Equals(task.Request.Language, language, StringComparison.Ordinal))
            throw new DomainException(40901, "任务快照与版本、材料、分片数或语言不一致");
        var attempt = new NoteAsrAttemptEntity { Id = Guid.NewGuid(), OwnerId = owner, TaskId = taskId,
            NoteId = version.Upload.NoteId, VersionId = versionId,
            InputSha256 = inputSha,
            Route = route, ConfigRevision = config?.Revision ?? routeConsent?.ConfigRevision ?? Guid.Empty,
            ConsentVersion = routeConsent?.ConsentVersion ?? config?.ConsentVersion ?? "",
            ExecutionMode = executionMode, Language = language, ExpectedSegments = expectedSegments };
        if (route == NoteAsrRoute.Local)
        {
            // An explicit per-task local route is valid even when the account default remains cloud.
            if (config?.LocalModelId is not { } localModelId)
                throw new DomainException(40901, "本机执行位置尚未配置模型");
            // The local model lives on registered Windows nodes; it is not a cloud profile and needs no key.
            attempt.LocalModelId = localModelId;
            attempt.LocalModelRevision = config.LocalModelRevision;
        }
        else
        {
            // Freeze the explicit destination carried by the trusted task request; only fall back to
            // the global cloud default for legacy callers without a target.
            if (task.Request.Consent?.Confirmed != true)
                throw new DomainException(40001, "云端执行缺少明确外发确认");
            var modelId = task.Request.Consent.ModelId != Guid.Empty
                ? task.Request.Consent.ModelId : config?.CloudModelId;
            if (modelId is null && route == NoteAsrRoute.CloudAsr)
            {
                modelId = await GlobalCloudProfileIdAsync(ct);
            }
            if (modelId is not { } id) throw new DomainException(40901, "云端执行位置没有可用模型配置");
            var model = await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.Enabled, ct)
                ?? throw new DomainException(40901, "云端模型配置已变化");
            var preset = presets.Resolve(model.AsrPresetId);
            var descriptor = preset.Descriptor;
            if (route == NoteAsrRoute.CloudMultimodal && descriptor.Id != "mimo-multimodal")
                throw new DomainException(40901, "多模态执行位置尚未配置 MiMo 多模态预设");
            attempt.ModelId = model.Id; attempt.ModelRevision = model.Revision; attempt.PresetId = descriptor.Id;
            attempt.PresetVersion = descriptor.Version; attempt.Model = model.Model;
            attempt.Endpoint = AiAsrPresetRegistry.OperationEndpoint(preset.NormalizeEndpoint(model.BaseUrl), descriptor);
            var promptTemplate = AiAsrPromptTemplate.Normalize(model.AsrPrompt);
            var prompt = promptTemplate.Snapshot(language);
            attempt.PromptTemplate = promptTemplate.Text;
            attempt.PromptTemplateSha256 = promptTemplate.Sha256;
            attempt.PromptTemplateRevision = promptTemplate.Revision;
            attempt.PromptRendered = prompt.Text;
            attempt.PromptSha256 = prompt.Sha256;
            attempt.PromptRevision = prompt.Revision;
        }
        await using var lifecycle = await materials.LockActiveNoteAsync(owner, attempt.NoteId, ct);
        db.NoteAsrAttempts.Add(attempt);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException error) when (IsUniqueViolation(error))
        {
            // Concurrent Start/replay may have won the owner+task unique constraint with the same snapshot.
            db.Entry(attempt).State = EntityState.Detached;
            var existing = await db.NoteAsrAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.OwnerId == owner && x.TaskId == taskId, ct);
            if (existing is null ||
                existing.VersionId != versionId || existing.InputSha256 != attempt.InputSha256 ||
                existing.Route != route || existing.ConfigRevision != attempt.ConfigRevision ||
                !string.Equals(existing.ConsentVersion, attempt.ConsentVersion, StringComparison.Ordinal) ||
                existing.ExecutionMode != executionMode ||
                existing.ExpectedSegments != expectedSegments || existing.Language != language)
                throw new DomainException(40901, "该任务已有不同执行快照，未覆盖");
            return existing;
        }
        return attempt;
    }

    private async Task QuarantineClaimAsync(Guid owner, NoteAsrAttemptEntity attempt,
        string code, string message, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await db.NoteAsrAttempts
                .Where(x => x.Id == attempt.Id && x.OwnerId == owner && x.State == "Queued")
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, "Failed")
                    .SetProperty(x => x.LastErrorCode, code)
                    .SetProperty(x => x.LastErrorMessage, message)
                    .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), ct);
            return;
        }
        var tracked = await db.NoteAsrAttempts.SingleOrDefaultAsync(x =>
            x.Id == attempt.Id && x.OwnerId == owner, ct);
        if (tracked is not { State: "Queued" }) return;
        tracked.State = "Failed";
        tracked.LastErrorCode = code;
        tracked.LastErrorMessage = message;
        tracked.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Expires only this node's stale Active leases before selecting another queued attempt. The old
    /// attempt becomes UNKNOWN and is never automatically re-queued; a distinct queued attempt remains claimable.
    /// </summary>
    private async Task<int> ExpireStaleNodeLeasesAsync(Guid owner, Guid nodeId, DateTimeOffset now, CancellationToken ct)
    {
        var stale = await db.NoteAsrLeases.AsNoTracking().Where(x => x.OwnerId == owner && x.NodeId == nodeId &&
            x.Status == "Active" && x.ExpiresAt <= now).OrderByDescending(x => x.FencingToken).Take(16)
            .Select(x => new { x.Id, x.AttemptId, x.LeaseToken, x.FencingToken }).ToListAsync(ct);
        var expired = 0;
        foreach (var lease in stale)
        {
            var leaseAffected = await db.NoteAsrLeases
                .Where(x => x.Id == lease.Id && x.OwnerId == owner && x.NodeId == nodeId &&
                    x.LeaseToken == lease.LeaseToken && x.FencingToken == lease.FencingToken &&
                    x.Status == "Active" && x.ExpiresAt <= now)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, "Expired")
                    .SetProperty(x => x.EndedAt, now), ct);
            if (leaseAffected == 0) continue;
            expired++;
            await db.NoteAsrAttempts
                .Where(x => x.Id == lease.AttemptId && x.OwnerId == owner && x.State == "Leased" &&
                    x.FencingToken == lease.FencingToken)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, "Unknown")
                    .SetProperty(x => x.LastErrorCode, "lease_expired")
                    .SetProperty(x => x.LastErrorMessage, "租约过期，未证明本机已停止推理；等待核对后再明确恢复")
                    .SetProperty(x => x.UpdatedAt, now), ct);
        }
        return expired;
    }

    private async Task<NoteAsrNodeEntity> OwnedNodeAsync(Guid owner, Guid nodeId, CancellationToken ct) =>
        await db.NoteAsrNodes.SingleOrDefaultAsync(x => x.Id == nodeId && x.OwnerId == owner, ct)
        ?? throw new DomainException(40401, "ASR 节点不存在");

    private async Task<bool> IsActiveNoteAsync(Guid owner, Guid noteId, CancellationToken ct)
        => string.Equals(await materials.GetMcpNoteStatusAsync(owner, noteId, ct), "Active",
            StringComparison.Ordinal);

    private async Task<NoteAsrLeaseEntity> ValidLeaseAsync(Guid owner, Guid leaseId, Guid token, long fencing, CancellationToken ct)
    {
        var lease = await db.NoteAsrLeases.SingleOrDefaultAsync(x => x.Id == leaseId && x.OwnerId == owner, ct)
            ?? throw new DomainException(40401, "租约不存在");
        if (lease.LeaseToken != token || lease.FencingToken != fencing || lease.Status != "Active" || lease.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new DomainException(40901, "租约已失效");
        return lease;
    }

    /// <summary>
    /// A local lease issued before canonical-chain enforcement may point at a duplicate task. The
    /// chain head is authoritative, so renew/read/ack must stop such an attempt before it can keep
    /// spending local work or produce more evidence.
    /// </summary>
    private async Task RequireCanonicalLocalAttemptAsync(Guid owner, NoteAsrAttemptEntity attempt,
        CancellationToken ct)
    {
        try
        {
            var canonical = await legacyTasks.WithLockAsync(owner, async lockedCt =>
            {
                var state = await legacyTasks.ReadAsync(owner, attempt.TaskId, lockedCt);
                if (state.Request.VersionId != attempt.VersionId) return false;
                return state.Request.ParentTaskId is not null ||
                    await legacyTasks.IsCanonicalInitialUnlockedAsync(owner, attempt.TaskId,
                        attempt.VersionId, lockedCt);
            }, ct);
            if (canonical) return;
        }
        catch (Exception error) when (error is DomainException { ErrorCode: 40401 } or
            JsonException or InvalidDataException)
        {
        }

        await NoteAsrRouteConsentGuard.RevokeAttemptAsync(db, owner, attempt.Id,
            NoteAsrRouteConsentGuard.NonCanonicalCode,
            NoteAsrRouteConsentGuard.NonCanonicalMessage, ct);
        await NoteAsrRouteConsentGuard.StopTaskAsync(legacyTasks, owner, attempt.TaskId,
            attempt.Id, NoteAsrRouteConsentGuard.NonCanonicalMessage, ct);
        throw new DomainException(40901, NoteAsrRouteConsentGuard.NonCanonicalMessage);
    }

    /// <summary>Shared cloud destinations reuse the existing ASR checks: enabled, transcription flag, credential and preset.</summary>
    private async Task ValidateCloudDestinationAsync(Guid profileId, CancellationToken ct)
    {
        var profile = await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == profileId, ct)
            ?? throw new DomainException(40901, "云端 ASR 模型配置不存在");
        if (!profile.Enabled || (profile.Capabilities & AiModelCapabilityFlags.Transcription) == 0)
            throw new DomainException(40901, "云端 ASR 模型配置不可用或未开启语音识别能力");
        if (!CredentialAvailable(profile.ApiKeySecret)) throw new DomainException(40901, "ASR凭据当前不可用，请管理员重新保存");
        try { presets.Resolve(profile.AsrPresetId).ValidateModel(profile.Model); }
        catch (DomainException) { throw; }
        catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException)
        { throw new DomainException(40901, "ASR预设当前不可用"); }
    }

    private bool NodeClaimable(NoteAsrNodeEntity node, DateTimeOffset now) =>
        node.Enabled && node.ModelVerified && !string.IsNullOrWhiteSpace(node.ModelId) &&
        node.LastHeartbeatAt > now.AddSeconds(-Options.NodeHeartbeatTimeoutSeconds);

    private async Task<Guid> RequireActiveOwnerAsync(CancellationToken ct)
    {
        var owner = Owner;
        await RequireActiveOwnerAsync(owner, ct);
        return owner;
    }

    private async Task RequireActiveOwnerAsync(Guid owner, CancellationToken ct)
    {
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == owner && x.IsActive, ct))
            throw new DomainException(40301, "账号已停用");
    }

    /// <summary>
    /// Production enables Npgsql retrying, which rejects user-created transactions unless the whole
    /// transaction unit runs through the configured execution strategy. Callers keep file/provider
    /// side effects outside this DB-only boundary.
    /// </summary>
    private async Task<T> ExecuteDbTransactionAsync<T>(Func<CancellationToken, Task<T>> operation,
        CancellationToken ct)
    {
        if (!db.Database.IsRelational()) return await operation(ct);
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async token =>
        {
            // A retry starts a new logical unit; never re-save entities tracked by a failed attempt.
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var result = await operation(token);
            await transaction.CommitAsync(token);
            return result;
        }, ct);
    }

    private sealed record AckOutcome(NoteAsrAckDto Dto, NoteAsrAttemptEntity Attempt);
    private sealed class ClaimLeaseConflictException(Exception inner) : Exception("claim conflict", inner);
    private sealed class ResourceDecisionConflictException(Exception inner) : Exception("resource decision conflict", inner);
    private sealed class AckConflictException(Exception inner) : Exception("ack conflict", inner);

    private static bool ValidCapabilities(IReadOnlyList<string>? values) =>
        values is not null && values.Count <= 16 && values.All(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 64);

    private static bool ValidResourceSnapshot(string? value)
    {
        if (value is null) return true;
        if (value.Length > 16_384) return false;
        try
        {
            using var document = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 16 });
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    private static string? CleanOptional(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length <= max && !value.Any(char.IsControl)
            ? value.Trim() : throw new DomainException(40001, "节点运行字段无效");

    private bool CredentialAvailable(string protectedValue)
    {
        try { return !string.IsNullOrEmpty(secrets.Unprotect(protectedValue)); }
        catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or FormatException) { return false; }
    }

    private async Task<NoteAsrRouteConfigDto> DescribeAsync(NoteAsrRouteConfigEntity? x, CancellationToken ct)
    {
        var global = await GlobalCloudProfileAsync(ct);
        var effective = x?.CloudModelId is { } overrideId
            ? await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(profile =>
                profile.Id == overrideId && profile.Enabled &&
                (profile.Capabilities & AiModelCapabilityFlags.Transcription) != 0, ct)
            : global;
        var effectiveRoute = RouteOf(effective);
        var globalRoute = RouteOf(global);
        var configuredRoute = x?.DefaultRoute ?? NoteAsrRoute.Local;
        // The displayed default route must be the one that will actually carry the audio; the
        // override/no-override rule lives in the shared resolver used by the ASR task builder too.
        var defaultRoute = NoteAsrRoute.IsCloud(configuredRoute)
            ? NoteAsrRouteResolution.EffectiveCloudRoute(configuredRoute, x?.CloudModelId,
                effective?.AsrPresetId)
            : configuredRoute;
        return new(x?.Revision ?? Guid.Empty, defaultRoute,
            x?.LocalModelId, x?.LocalModelRevision, x?.CloudModelId is not null,
            x?.ConsentVersion ?? "", x?.UpdatedAt ?? DateTimeOffset.MinValue, x?.CloudModelId,
            effective?.Id, effective?.Name, effectiveRoute,
            global?.Id, global?.Name, globalRoute);
    }

    private static string? RouteOf(AiModelProfileEntity? profile) =>
        profile?.AsrPresetId == "mimo-multimodal"
            ? NoteAsrRoute.CloudMultimodal
            : profile is null ? null : NoteAsrRoute.CloudAsr;

    private async Task<AiModelProfileEntity?> GlobalCloudProfileAsync(CancellationToken ct)
    {
        var modelId = await GlobalCloudProfileIdAsync(ct);
        return modelId is not { } id ? null : await db.AiModelProfiles.AsNoTracking()
            .SingleOrDefaultAsync(profile => profile.Id == id && profile.Enabled &&
                (profile.Capabilities & AiModelCapabilityFlags.Transcription) != 0 &&
                profile.AsrPresetId != null, ct);
    }

    private async Task<Guid?> GlobalCloudProfileIdAsync(CancellationToken ct)
    {
        var runtime = await db.AiModelRuntime.AsNoTracking().SingleOrDefaultAsync(ct);
        return runtime is { Enabled: true, TranscriptionModelId: { } id } ? id : null;
    }

    private NoteAsrNodeDto Describe(NoteAsrNodeEntity x, DateTimeOffset now)
    {
        IReadOnlyList<string> capabilities;
        try { capabilities = JsonSerializer.Deserialize<string[]>(x.CapabilitiesJson) ?? []; }
        catch (JsonException) { capabilities = []; }
        var reasons = DeserializeReasons(x.ResourceGateFailureReasonsJson ?? "[]");
        var manualRequired = Options.MaxAutomaticResourceFailures is { } maximum &&
            x.ConsecutiveAutomaticResourceFailures >= maximum;
        return new(x.Id, x.NodeId, x.Enabled, x.ModelId, x.ModelRevision, x.ModelVerified, capabilities,
            x.LastHeartbeatAt, NodeClaimable(x, now), x.CreatedAt, x.RuntimeId, x.RuntimeVersion,
            x.ResourceSnapshotJson, x.SampledAt, x.ConsecutiveAutomaticResourceFailures, manualRequired,
            x.ResourceGateStatus, reasons, x.ResourceDecisionAt);
    }

    private static async Task<NoteAsrLeaseDto> Describe(PimDbContext db, Guid owner, NoteAsrLeaseEntity x, CancellationToken ct)
    {
        var attempt = await db.NoteAsrAttempts.AsNoTracking().Where(a => a.Id == x.AttemptId && a.OwnerId == owner)
            .Select(a => new { a.Route, a.StopRequested }).SingleAsync(ct);
        var now = DateTimeOffset.UtcNow;
        return new(x.Id, x.LeaseToken, x.AttemptId, x.FencingToken, x.ExpiresAt, attempt.Route, owner, now,
            StopRequested: attempt.StopRequested);
    }

    private static NoteAsrAttemptDetailDto DescribeAttempt(NoteAsrAttemptEntity x) =>
        new(x.Id, x.OwnerId, x.TaskId, x.NoteId, x.VersionId, x.InputSha256, x.Route, x.State, x.StopRequested,
            x.ConfigRevision, x.ConsentVersion, x.ModelId, x.ModelRevision, x.PresetId, x.PresetVersion, x.Model,
            x.Endpoint, x.PromptTemplateRevision, x.PromptRevision, x.ExecutionMode, x.ProviderHandle,
            x.LocalModelId, x.LocalModelRevision, x.Language,
            x.FencingToken, x.ExpectedSegments, x.CompletedSegments, x.FailedSegments, x.LastErrorCode,
            x.LastErrorMessage, x.CreatedAt, x.UpdatedAt);
}

/// <summary>
/// Single route-aware evidence rule shared by routing, task views and derived-note input assembly.
/// A row is never accepted merely because it shares an attempt id.
/// </summary>
internal static class NoteAsrAcceptedEvidence
{
    private const string ClaimEpochSnapshotFormat = "local-claim-execution-epochs-v1";

    internal static string CaptureClaimExecutionEpochs(NoteAsrState state) => JsonSerializer.Serialize(new
    {
        format = ClaimEpochSnapshotFormat,
        epochs = state.Steps.ToDictionary(step => step.Index, step => step.ExecutionEpoch)
    });

    internal static bool ClaimExecutionEpochMatches(string? coverageJson, NoteAsrStep step)
    {
        // Receipts written before epoch snapshots are safe only before any segment-local execution
        // history has advanced. New receipts always carry the exact claim-time epoch, including null.
        if (coverageJson is null) return step.Attempts.Count == 1;
        if (string.IsNullOrWhiteSpace(coverageJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(coverageJson);
            var root = document.RootElement;
            NoteAsrSourceAudit.RequireUniqueProperties(root);
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("format", out var format) ||
                format.ValueKind != JsonValueKind.String ||
                format.GetString() != ClaimEpochSnapshotFormat ||
                !root.TryGetProperty("epochs", out var epochs) ||
                epochs.ValueKind != JsonValueKind.Object ||
                !epochs.TryGetProperty(step.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    out var epoch))
                return false;
            if (epoch.ValueKind == JsonValueKind.Null) return step.ExecutionEpoch is null;
            return epoch.ValueKind == JsonValueKind.String &&
                Guid.TryParse(epoch.GetString(), out var captured) && captured == step.ExecutionEpoch;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool ClaimExecutionEpochsMatch(string? coverageJson, NoteAsrState state)
    {
        var activeSteps = state.Steps.Where(step => !step.NoContentMarked).ToArray();
        return activeSteps.Length > 0 && activeSteps.All(step =>
            ClaimExecutionEpochMatches(coverageJson, step));
    }

    internal static bool MatchesStep(NoteAsrSegmentEvidenceEntity proof, NoteAsrStep step) =>
        proof.SegmentIndex == step.Index && proof.RecordingId == step.RecordingId &&
        proof.RecordingSegment == step.RecordingSegment && proof.ChunkIndex == step.ChunkIndex &&
        proof.SourceFileIndex == step.FileIndex && proof.SourceSha256 == step.Sha256 &&
        proof.SourceOffsetSamples == step.SourceOffset && proof.Samples == step.Samples &&
        NoteAsrSourceAudit.MatchesStep(proof.CoverageJson, step) &&
        (proof.ReceiptKind == "local" || NoteAsrSourceAudit.ExecutionEpochMatches(proof.CoverageJson, step)) &&
        (proof.ReceiptKind != "adaptive" || AdaptiveCoverageMatches(proof.CoverageJson, step)) &&
        !string.IsNullOrWhiteSpace(proof.ProviderHandle) && !string.IsNullOrWhiteSpace(proof.ResultText) &&
        proof.ResultSha256 == Convert.ToHexString(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(proof.ResultText))).ToLowerInvariant();

    internal static string AdaptiveProviderHandle(Guid requestId) =>
        "adaptive:" + requestId.ToString("N");

    internal static bool AdaptiveCoverageMatches(string? coverageJson, NoteAsrStep step)
    {
        if (string.IsNullOrWhiteSpace(coverageJson) ||
            step.Attempts is not { Count: > 0 } || step.Attempts[^1] is not { } currentAttempt)
            return false;
        try
        {
            using var document = JsonDocument.Parse(coverageJson);
            var root = document.RootElement;
            NoteAsrSourceAudit.RequireUniqueProperties(root);
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("recordFormat", out var format) &&
                format.ValueKind == JsonValueKind.String &&
                format.GetString() == "adaptive-transcription-v1" &&
                root.TryGetProperty("rootRequestId", out var request) &&
                request.ValueKind == JsonValueKind.String &&
                Guid.TryParse(request.GetString(), out var requestId) &&
                requestId == currentAttempt.RequestId &&
                MatchesEpoch(root, step.ExecutionEpoch) &&
                MatchesAdaptiveChildren(root, step, currentAttempt);
        }
        catch (Exception error) when (error is JsonException or DomainException or
            InvalidOperationException or ArgumentException or OverflowException or
            IndexOutOfRangeException or NullReferenceException)
        { return false; }

        // Steps created before executionEpoch existed can only be settled by a legacy row that also
        // has no epoch; new steps always carry one, and a row without it is a failed-pre-upgrade
        // leftover that must not be accepted into the new execution.
        static bool MatchesEpoch(JsonElement root, Guid? epoch)
        {
            var hasEpoch = root.TryGetProperty("executionEpoch", out var node) &&
                node.ValueKind != JsonValueKind.Null;
            if (epoch is not { } expected) return !hasEpoch;
            return hasEpoch && node.ValueKind == JsonValueKind.String &&
                Guid.TryParse(node.GetString(), out var actual) && actual == expected;
        }
    }

    private static bool MatchesAdaptiveChildren(JsonElement root, NoteAsrStep step,
        NoteAsrAttempt currentAttempt)
    {
        if (step.Samples <= 0) return false;
        if (!root.TryGetProperty("children", out var children) ||
            children.ValueKind != JsonValueKind.Array || children.GetArrayLength() == 0)
            return false;

        // Adaptive receipts written before source auditing remain readable for their historical
        // one-file steps. New logical multi-file steps always require complete per-child proofs.
        var hasSourceAudit = root.TryGetProperty("sourceSpans", out var rootSpans);
        if (!hasSourceAudit)
        {
            if (NoteAsrPlan.RequiresSourceAudit(step)) return false;
            return LegacyChildrenCoverStep(children, step);
        }
        if (!NoteAsrSourceAudit.MatchesSourceSpans(rootSpans, NoteAsrPlan.ToSourceSpans(step)) ||
            !root.TryGetProperty("sourceAuditVersion", out var auditVersion) ||
            auditVersion.ValueKind != JsonValueKind.Number || !auditVersion.TryGetInt32(out var version) ||
            version != 1)
            return false;
        var decoderVersion = step.DecoderVersion ??
            NoteAsrPlan.DecoderVersionFor(NoteAsrPlan.ToSourceSpans(step));
        if (!root.TryGetProperty("decoderVersion", out var rootDecoder) ||
            rootDecoder.ValueKind != JsonValueKind.String || rootDecoder.GetString() != decoderVersion ||
            !root.TryGetProperty("providerAudioFormat", out var rootFormat) ||
            rootFormat.ValueKind != JsonValueKind.String ||
            rootFormat.GetString() != (step.ProviderAudioFormat ?? NoteAsrPlan.ProviderAudioFormat) ||
            !root.TryGetProperty("providerAudioSha256", out var rootAudioSha) ||
            rootAudioSha.ValueKind is not (JsonValueKind.Null or JsonValueKind.String) ||
            rootAudioSha.ValueKind == JsonValueKind.String &&
                rootAudioSha.GetString() != step.ProviderAudioSha256)
            return false;

        if (!TryCollectAttempts([currentAttempt], out var persisted)) return false;
        var seen = new HashSet<Guid>();
        long coveredUntil = 0;
        foreach (var child in children.EnumerateArray())
        {
            if (child.ValueKind != JsonValueKind.Object ||
                !child.TryGetProperty("requestId", out var requestIdNode) ||
                requestIdNode.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(requestIdNode.GetString(), out var requestId) || !seen.Add(requestId) ||
                !child.TryGetProperty("offsetSamples", out var offsetNode) ||
                !offsetNode.TryGetInt64(out var offset) || offset != coveredUntil ||
                !child.TryGetProperty("samples", out var samplesNode) ||
                !samplesNode.TryGetInt64(out var samples) || samples <= 0 ||
                samples > step.Samples - offset ||
                !child.TryGetProperty("providerAudioSha256", out var shaNode) ||
                shaNode.ValueKind != JsonValueKind.String ||
                !NoteMaterialManifestValidator.IsDigest(shaNode.GetString()) ||
                !child.TryGetProperty("providerAudioFormat", out var formatNode) ||
                formatNode.ValueKind != JsonValueKind.String ||
                !child.TryGetProperty("decoderVersion", out var decoderNode) ||
                decoderNode.ValueKind != JsonValueKind.String ||
                !child.TryGetProperty("sourceSpans", out var sourceSpans) ||
                !child.TryGetProperty("textSha256", out var textSha) ||
                textSha.ValueKind != JsonValueKind.String ||
                !NoteMaterialManifestValidator.IsDigest(textSha.GetString()))
                return false;

            var expectedSpans = NoteAsrPlan.ToSourceSpans(step, offset, samples);
            var expectedFormat = NoteAsrProviderAudioReader.FormatForRange(step, offset, samples);
            var expectedDecoder = NoteAsrProviderAudioReader.DecoderVersionForRange(step, offset, samples);
            if (!NoteAsrSourceAudit.MatchesSourceSpans(sourceSpans, expectedSpans) ||
                expectedFormat is null || expectedDecoder is null ||
                formatNode.GetString() != expectedFormat ||
                decoderNode.GetString() != expectedDecoder ||
                !persisted.TryGetValue(requestId, out var attempt) ||
                attempt.ProviderAudioFormat != formatNode.GetString() ||
                attempt.ProviderAudioSha256 != shaNode.GetString() ||
                attempt.DecoderVersion != expectedDecoder ||
                !attempt.SourceSpans.SequenceEqual(expectedSpans))
                return false;

            coveredUntil = checked(offset + samples);
        }
        return coveredUntil == step.Samples;
    }

    private static bool LegacyChildrenCoverStep(JsonElement children, NoteAsrStep step)
    {
        long coveredUntil = 0;
        foreach (var child in children.EnumerateArray())
        {
            if (!child.TryGetProperty("offsetSamples", out var offsetNode) ||
                !offsetNode.TryGetInt64(out var offset) || offset != coveredUntil ||
                !child.TryGetProperty("samples", out var samplesNode) ||
                !samplesNode.TryGetInt64(out var samples) || samples <= 0 ||
                samples > step.Samples - offset)
                return false;
            coveredUntil = checked(offset + samples);
        }
        return coveredUntil == step.Samples;
    }

    private static bool TryCollectAttempts(IEnumerable<NoteAsrAttempt>? attempts,
        out Dictionary<Guid, NoteAsrAttempt> result)
    {
        result = [];
        if (attempts is null) return false;
        foreach (var attempt in attempts)
        {
            if (attempt is null || attempt.RequestId == Guid.Empty ||
                !result.TryAdd(attempt.RequestId, attempt) ||
                !TryCollectAttempts(attempt.Children, out var nested))
                return false;
            foreach (var (requestId, child) in nested)
                if (!result.TryAdd(requestId, child)) return false;
        }
        return true;
    }

    internal static async Task<Dictionary<int, NoteAsrSegmentEvidenceEntity>> LoadAsync(PimDbContext db,
        Guid owner, NoteAsrAttemptEntity attempt, NoteAsrState state, CancellationToken ct,
        bool requireProjectionBinding = true)
    {
        // This is the single acceptance boundary used by routing, note views and derived notes.
        // Any incomplete or stale projection binding fails closed before evidence rows are considered.
        if (state.AttemptId != attempt.Id ||
            attempt.TaskId != state.Request.TaskId ||
            attempt.VersionId != state.Request.VersionId ||
            !string.Equals(attempt.InputSha256, state.InputSha256, StringComparison.Ordinal) ||
            state.Steps.Count != attempt.ExpectedSegments ||
            state.Steps.Count == 0)
            return [];
        var rows = await db.NoteAsrSegmentEvidence.AsNoTracking().Where(x => x.OwnerId == owner &&
                x.AttemptId == attempt.Id && x.TaskId == attempt.TaskId && x.VersionId == attempt.VersionId)
            .OrderBy(x => x.CreatedAt).ToListAsync(ct);
        if (rows.Count == 0) return [];
        var receipts = await db.NoteAsrAckReceipts.AsNoTracking().Where(x => x.OwnerId == owner &&
                x.AttemptId == attempt.Id && (x.Kind == "claim" ||
                    x.Kind == "segment" && x.Result == "Succeeded"))
            .ToListAsync(ct);
        var accepted = new Dictionary<int, NoteAsrSegmentEvidenceEntity>();
        foreach (var row in rows)
        {
            if (row.SegmentIndex < 0 || row.SegmentIndex >= state.Steps.Count) continue;
            if (!MatchesStep(row, state.Steps[row.SegmentIndex])) continue;
            if (row.Route != attempt.Route || row.FencingToken < 0 ||
                row.FencingToken > attempt.FencingToken) continue;
            var valid = row.ReceiptKind switch
            {
                "local" => attempt.Route == NoteAsrRoute.Local && receipts.Any(r =>
                    r.Kind == "segment" && r.Result == "Succeeded" &&
                    r.FencingToken == row.FencingToken && r.SegmentIndex == row.SegmentIndex &&
                        r.ProviderHandle?.Trim() == row.ProviderHandle && r.ResultText == row.ResultText &&
                        ClaimForReceiptMatchesStep(r, receipts, state.Steps[row.SegmentIndex])),
                "batch" => attempt.Route == NoteAsrRoute.CloudMultimodal &&
                        attempt.ExecutionMode == NoteAsrExecutionMode.Batch &&
                        (!requireProjectionBinding || state.Steps[row.SegmentIndex].Current.EvidenceId == row.Id),
                "adaptive" => NoteAsrRoute.IsCloud(attempt.Route) &&
                    (!requireProjectionBinding || state.Steps[row.SegmentIndex].Current.EvidenceId == row.Id) &&
                    row.ProviderHandle == AdaptiveProviderHandle(
                        state.Steps[row.SegmentIndex].Current.RequestId) &&
                    AdaptiveCoverageMatches(row.CoverageJson, state.Steps[row.SegmentIndex]),
                    "inherited" => NoteAsrRoute.IsCloud(attempt.Route) &&
                        (!requireProjectionBinding || state.Steps[row.SegmentIndex].Current.EvidenceId == row.Id) &&
                        InheritedCoverageMatches(row.CoverageJson, row),
                    _ => false
            };
            if (valid) accepted[row.SegmentIndex] = row;
        }
        return accepted;

        static bool ClaimForReceiptMatchesStep(NoteAsrAckReceiptEntity receipt,
            IReadOnlyCollection<NoteAsrAckReceiptEntity> allReceipts, NoteAsrStep step)
        {
            var claim = allReceipts.SingleOrDefault(x => x.Kind == "claim" &&
                x.LeaseId == receipt.LeaseId && x.FencingToken == receipt.FencingToken);
            return claim is not null && ClaimExecutionEpochMatches(claim.CoverageJson, step);
        }

        static bool InheritedCoverageMatches(string? coverageJson, NoteAsrSegmentEvidenceEntity row)
        {
            if (string.IsNullOrWhiteSpace(coverageJson)) return false;
            try
            {
                using var document = JsonDocument.Parse(coverageJson);
                return document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("inherited", out var inherited) &&
                    inherited.ValueKind == JsonValueKind.True &&
                    row.ProviderHandle.StartsWith("inherit:", StringComparison.Ordinal);
            }
            catch (JsonException) { return false; }
        }
    }
}
