using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Notes;

public sealed record NoteAsrEvidenceWriteResult(Guid EvidenceId, bool Duplicate);
public sealed record NoteAsrEvidenceSummary(int Expected, int Succeeded, bool Complete);

/// <summary>
/// Durable bridge from local/Batch execution to the note-visible transcript without fabricating an
/// SDK/cloud AiRequestLog. Callers identify only an existing owner-scoped attempt and segment.
/// </summary>
public interface INoteAsrEvidenceSink
{
    Task<NoteAsrEvidenceWriteResult> WriteAsync(Guid ownerId, Guid attemptId, int segmentIndex,
        string receiptKind, string providerHandle, string resultText, string? coverageJson,
        bool updateAttemptCounters, CancellationToken ct);

    Task<NoteAsrEvidenceSummary> FinalizeBatchAsync(Guid ownerId, Guid attemptId,
        bool providerTerminalSuccess, CancellationToken ct);

    /// <summary>Trusted background entry whose owner must come from a persisted job row, never HTTP state.</summary>
    Task<NoteAsrEvidenceWriteResult> WriteForPersistedOwnerAsync(Guid ownerId, Guid attemptId, int segmentIndex,
        string receiptKind, string providerHandle, string resultText, string? coverageJson,
        bool updateAttemptCounters, CancellationToken ct, Guid? executionEpoch = null,
        bool bindExecutionEpoch = false);

    /// <summary>Trusted background finalizer paired with WriteForPersistedOwnerAsync.</summary>
    Task<NoteAsrEvidenceSummary> FinalizeBatchForPersistedOwnerAsync(Guid ownerId, Guid attemptId,
        bool providerTerminalSuccess, CancellationToken ct,
        IReadOnlyDictionary<int, Guid?>? executionEpochs = null);
}

public sealed class NoteAsrEvidenceService(PimDbContext db, NoteAsrTaskStore tasks,
    ICurrentUserService user) : INoteAsrEvidenceSink
{
    private const int MaxResultChars = 2_000_000;
    private const int MaxCoverageChars = 100_000;

    public async Task<NoteAsrEvidenceWriteResult> WriteAsync(Guid ownerId, Guid attemptId, int segmentIndex,
        string receiptKind, string providerHandle, string resultText, string? coverageJson,
        bool updateAttemptCounters, CancellationToken ct)
    {
        var owner = RequireOwner(ownerId);
        return await WriteCoreAsync(owner, attemptId, segmentIndex, receiptKind, providerHandle,
            resultText, coverageJson, updateAttemptCounters, ct, executionEpoch: null,
            bindExecutionEpoch: false);
    }

    public async Task<NoteAsrEvidenceWriteResult> WriteForPersistedOwnerAsync(Guid ownerId, Guid attemptId,
        int segmentIndex, string receiptKind, string providerHandle, string resultText,
        string? coverageJson, bool updateAttemptCounters, CancellationToken ct, Guid? executionEpoch = null,
        bool bindExecutionEpoch = false)
    {
        if (ownerId == Guid.Empty) throw new DomainException(40101, "持久化任务缺少 owner");
        return await WriteCoreAsync(ownerId, attemptId, segmentIndex, receiptKind, providerHandle,
            resultText, coverageJson, updateAttemptCounters, ct, executionEpoch, bindExecutionEpoch);
    }

    private async Task<NoteAsrEvidenceWriteResult> WriteCoreAsync(Guid owner, Guid attemptId,
        int segmentIndex, string receiptKind, string providerHandle, string resultText,
        string? coverageJson, bool updateAttemptCounters, CancellationToken ct, Guid? executionEpoch,
        bool bindExecutionEpoch)
    {
        if (receiptKind is not ("local" or "batch" or "inherited") || string.IsNullOrWhiteSpace(providerHandle) ||
            providerHandle.Length > 256 || string.IsNullOrWhiteSpace(resultText) ||
            resultText.Length > MaxResultChars || coverageJson?.Length > MaxCoverageChars)
            throw new DomainException(40001, "分片回执来源、handle、结果或覆盖范围无效");
        ValidateCoverage(coverageJson);

        var attempt = await db.NoteAsrAttempts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, ct)
            ?? throw new DomainException(40401, "执行快照不存在");
        if (segmentIndex < 0 || segmentIndex >= attempt.ExpectedSegments)
            throw new DomainException(40001, "分片不属于当前执行快照");
        var state = await tasks.ReadAsync(owner, attempt.TaskId, ct);
        if (state.Request.VersionId != attempt.VersionId || state.InputSha256 != attempt.InputSha256 ||
            state.Steps.Count != attempt.ExpectedSegments)
            throw new DomainException(40901, "执行快照与固定笔记材料不一致");
        var step = state.Steps[segmentIndex];
        if (step.Index != segmentIndex)
            throw new DomainException(40901, "分片索引与固定计划不一致");
        if (NoteAsrPlan.RequiresSourceAudit(step) &&
            !NoteAsrPlan.HasCompleteSourceAuditMetadata(step))
            throw new DomainException(40901, "C12 Ogg/Opus 来源审计元数据不完整");
        var hasProviderAudioAudit = step.ProviderAudioSha256 is { } providerAudioSha256 &&
            NoteMaterialManifestValidator.IsDigest(providerAudioSha256) &&
            !string.IsNullOrWhiteSpace(step.DecoderVersion) &&
            step.ProviderAudioFormat == NoteAsrPlan.ProviderAudioFormat;
        var hasAdaptiveAudioAudit = NoteAsrAcceptedEvidence.AdaptiveCoverageMatches(coverageJson, step);
        if (NoteAsrPlan.RequiresSourceAudit(step) && !hasProviderAudioAudit && !hasAdaptiveAudioAudit)
            throw new DomainException(40901, "ASR 分片缺少已生成 Provider 音频的来源审计");
        string trustedCoverageJson;
        try
        {
            trustedCoverageJson = NoteAsrSourceAudit.BindEvidenceCoverage(coverageJson, step,
                executionEpoch, bindExecutionEpoch);
        }
        catch (JsonException)
        {
            throw new DomainException(40001, "分片覆盖范围不是有效 JSON");
        }
        if (trustedCoverageJson.Length > MaxCoverageChars)
            throw new DomainException(41301, "分片来源审计超过存储上限");

        var resultSha = Sha256(resultText);
        var exact = await db.NoteAsrSegmentEvidence.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OwnerId == owner && x.AttemptId == attemptId &&
                x.FencingToken == attempt.FencingToken && x.SegmentIndex == segmentIndex &&
                x.ReceiptKind == receiptKind, ct);
        if (exact is not null)
        {
            if (updateAttemptCounters)
            {
                await SyncAttemptCounterAsync(owner, attempt, ct);
                await RecoverTaskEvidenceAsync(owner, state, attempt, ct);
            }
            return ExactOrConflict(exact, providerHandle, resultSha, coverageJson,
                trustedCoverageJson, step);
        }

        var relational = db.Database.IsRelational();
        var ownsTransaction = relational && db.Database.CurrentTransaction is null;
        NoteAsrEvidenceWriteResult written;
        if (ownsTransaction)
        {
            await using var lifecycle = await tasks.Materials.LockActiveNoteAsync(owner, state.NoteId, ct);
            // Production uses EnableRetryOnFailure(3). Only the DB-only evidence unit may be
            // replayed; task-store writes happen after commit and are never part of this retry.
            written = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var replay = await ExactEvidenceAsync();
                if (replay is not null)
                {
                    if (updateAttemptCounters) await SyncAttemptCounterCoreAsync(owner, attempt, ct);
                    await tx.CommitAsync(ct);
                    return ExactOrConflict(replay, providerHandle, resultSha, coverageJson,
                        trustedCoverageJson, step);
                }

                var evidence = NewEvidence();
                db.NoteAsrSegmentEvidence.Add(evidence);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException error) when (IsUniqueViolation(error))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    db.Entry(evidence).State = EntityState.Detached;
                    var winner = await ExactEvidenceAsync();
                    if (winner is null) throw;
                    return ExactOrConflict(winner, providerHandle, resultSha, coverageJson,
                        trustedCoverageJson, step);
                }

                if (updateAttemptCounters) await SyncAttemptCounterCoreAsync(owner, attempt, ct);
                await tx.CommitAsync(ct);
                return new NoteAsrEvidenceWriteResult(evidence.Id, false);
            });
        }
        else if (relational)
        {
            // Local acknowledgements hold the ledger until their enclosing transaction commits.
            await using var lifecycle = receiptKind == "local" ? null :
                await tasks.Materials.LockActiveNoteAsync(owner, state.NoteId, ct);
            // Routing already owns a retrying execution strategy/transaction. Never open a nested
            // retry unit here; a savepoint keeps a unique-race recoverable inside that transaction.
            const string savepoint = "note_asr_evidence_write";
            await db.Database.ExecuteSqlRawAsync($"SAVEPOINT {savepoint}", ct);
            var evidence = NewEvidence();
            db.NoteAsrSegmentEvidence.Add(evidence);
            try
            {
                await db.SaveChangesAsync(ct);
                await db.Database.ExecuteSqlRawAsync($"RELEASE SAVEPOINT {savepoint}", ct);
                if (updateAttemptCounters) await SyncAttemptCounterCoreAsync(owner, attempt, ct);
                written = new(evidence.Id, false);
            }
            catch (DbUpdateException error) when (IsUniqueViolation(error))
            {
                await db.Database.ExecuteSqlRawAsync($"ROLLBACK TO SAVEPOINT {savepoint}", ct);
                await db.Database.ExecuteSqlRawAsync($"RELEASE SAVEPOINT {savepoint}", ct);
                db.Entry(evidence).State = EntityState.Detached;
                exact = await ExactEvidenceAsync();
                if (exact is null) throw;
                written = ExactOrConflict(exact, providerHandle, resultSha, coverageJson,
                    trustedCoverageJson, step);
            }
        }
        else
        {
            await using var lifecycle = receiptKind == "local" && !updateAttemptCounters ? null :
                await tasks.Materials.LockActiveNoteAsync(owner, state.NoteId, ct);
            // InMemory and other nonrelational test providers do not support SQL savepoints or
            // ExecuteUpdate. Preserve the original single-context semantics without transaction APIs.
            var evidence = NewEvidence();
            db.NoteAsrSegmentEvidence.Add(evidence);
            try
            {
                await db.SaveChangesAsync(ct);
                if (updateAttemptCounters) await SyncAttemptCounterCoreAsync(owner, attempt, ct);
                written = new(evidence.Id, false);
            }
            catch (DbUpdateException error) when (IsUniqueViolation(error))
            {
                db.ChangeTracker.Clear();
                exact = await ExactEvidenceAsync();
                if (exact is null) throw;
                if (updateAttemptCounters) await SyncAttemptCounterCoreAsync(owner, attempt, ct);
                written = ExactOrConflict(exact, providerHandle, resultSha, coverageJson,
                    trustedCoverageJson, step);
            }
        }

        if (updateAttemptCounters)
            await RecoverTaskEvidenceAsync(owner, state, attempt, ct);
        return written;

        NoteAsrSegmentEvidenceEntity NewEvidence() => new()
        {
            OwnerId = owner, AttemptId = attempt.Id, TaskId = attempt.TaskId, VersionId = attempt.VersionId,
            Route = attempt.Route, FencingToken = attempt.FencingToken, SegmentIndex = segmentIndex,
            RecordingId = step.RecordingId, RecordingSegment = step.RecordingSegment, ChunkIndex = step.ChunkIndex,
            SourceFileIndex = step.FileIndex, SourceSha256 = step.Sha256, SourceOffsetSamples = step.SourceOffset,
            Samples = step.Samples, ReceiptKind = receiptKind, ProviderHandle = providerHandle.Trim(),
            ResultText = resultText, ResultSha256 = resultSha, CoverageJson = trustedCoverageJson
        };
        Task<NoteAsrSegmentEvidenceEntity?> ExactEvidenceAsync() =>
            db.NoteAsrSegmentEvidence.AsNoTracking()
                .SingleOrDefaultAsync(x => x.OwnerId == owner && x.AttemptId == attemptId &&
                    x.FencingToken == attempt.FencingToken && x.SegmentIndex == segmentIndex &&
                    x.ReceiptKind == receiptKind, ct);
    }

    public async Task<NoteAsrEvidenceSummary> FinalizeBatchAsync(Guid ownerId, Guid attemptId,
        bool providerTerminalSuccess, CancellationToken ct)
    {
        var owner = RequireOwner(ownerId);
        return await FinalizeBatchCoreAsync(owner, attemptId, providerTerminalSuccess, ct);
    }

    public async Task<NoteAsrEvidenceSummary> FinalizeBatchForPersistedOwnerAsync(Guid ownerId,
        Guid attemptId, bool providerTerminalSuccess, CancellationToken ct,
        IReadOnlyDictionary<int, Guid?>? executionEpochs = null)
    {
        if (ownerId == Guid.Empty) throw new DomainException(40101, "持久化任务缺少 owner");
        return await FinalizeBatchCoreAsync(ownerId, attemptId, providerTerminalSuccess, ct, executionEpochs);
    }

    private async Task<NoteAsrEvidenceSummary> FinalizeBatchCoreAsync(Guid owner, Guid attemptId,
        bool providerTerminalSuccess, CancellationToken ct,
        IReadOnlyDictionary<int, Guid?>? executionEpochs = null)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        return await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var attempt = await db.NoteAsrAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == attemptId && x.OwnerId == owner, lockedCt)
                ?? throw new DomainException(40401, "执行快照不存在");
            if (attempt.Route != NoteAsrRoute.CloudMultimodal || attempt.ExecutionMode != "batch")
                throw new DomainException(40901, "该执行快照不是 Batch 多模态路径");
            var state = await tasks.ReadAsync(owner, attempt.TaskId, lockedCt);
            var evidence = await db.NoteAsrSegmentEvidence.AsNoTracking().Where(x => x.OwnerId == owner &&
                x.AttemptId == attemptId && x.FencingToken == attempt.FencingToken &&
                (x.ReceiptKind == "batch" || x.ReceiptKind == "inherited"))
                .OrderBy(x => x.SegmentIndex).ToListAsync(lockedCt);
            var acceptedEvidence = evidence.Where(row => row.SegmentIndex >= 0 &&
                row.SegmentIndex < state.Steps.Count &&
                BatchExecutionEpochMatches(state, row.SegmentIndex, executionEpochs) &&
                !state.Steps[row.SegmentIndex].NoContentMarked &&
                !state.Steps[row.SegmentIndex].AwaitingExplicitRetranscription &&
                NoteAsrAcceptedEvidence.MatchesStep(row, state.Steps[row.SegmentIndex])).ToArray();
            var indexes = acceptedEvidence.Select(x => x.SegmentIndex).Distinct().OrderBy(x => x).ToArray();
            var noContent = state.Steps.Where(x => x.NoContentMarked).Select(x => x.Index).ToHashSet();
            var processed = indexes.Concat(noContent).Distinct().OrderBy(x => x).ToArray();
            var complete = providerTerminalSuccess && processed.Length == attempt.ExpectedSegments &&
                processed.SequenceEqual(Enumerable.Range(0, attempt.ExpectedSegments));
            var activeSteps = state.Steps.Where(step => !step.NoContentMarked).ToArray();
            var taskExecutionMatches = state.AttemptId == attempt.Id && activeSteps.Length > 0 &&
                activeSteps.All(step => BatchExecutionEpochMatches(state, step.Index, executionEpochs));
            var now = DateTimeOffset.UtcNow;
            await db.NoteAsrAttempts.Where(x => x.Id == attemptId && x.OwnerId == owner &&
                    x.FencingToken == attempt.FencingToken && x.State != "Succeeded")
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.CompletedSegments, processed.Length)
                    .SetProperty(x => x.FailedSegments, complete ? 0 : Math.Max(0, attempt.ExpectedSegments - processed.Length))
                    .SetProperty(x => x.State, complete ? "Succeeded" : "Failed")
                    .SetProperty(x => x.LastErrorCode, complete ? null : "batch_partial_or_failed")
                    .SetProperty(x => x.LastErrorMessage, complete ? null :
                        "Batch 未覆盖全部固定分片或供应商任务失败；已成功结果保留，未生成整篇成功")
                    .SetProperty(x => x.UpdatedAt, now), lockedCt);
            if (state.AttemptId == attempt.Id)
            {
                await tasks.UpdateLockedAsync(owner, attempt.TaskId, current =>
                {
                    if (current.AttemptId != attempt.Id) return;
                    foreach (var step in current.Steps)
                    {
                        if (step.NoContentMarked || step.AwaitingExplicitRetranscription ||
                            !BatchExecutionEpochMatches(current, step.Index, executionEpochs))
                            continue;
                        var row = acceptedEvidence.LastOrDefault(x => x.SegmentIndex == step.Index);
                        if (row is not null)
                        {
                            step.Current.Status = "Succeeded";
                            step.Current.EvidenceId = row.Id;
                            step.Current.ErrorMessage = null;
                        }
                        else if (!complete)
                        {
                            step.Current.Status = "Failed";
                            step.Current.ErrorMessage = "Batch 未返回该固定分片的成功结果";
                        }
                    }
                    if (complete)
                        current.CompletionAcknowledged = true;
                    else if (taskExecutionMatches)
                    {
                        current.StopRequested = true;
                        current.CompletionAcknowledged = false;
                    }
                }, lockedCt);
            }
            return new NoteAsrEvidenceSummary(attempt.ExpectedSegments, processed.Length, complete);
        }, linked.Token);
    }

    private async Task RecoverTaskEvidenceAsync(Guid owner, NoteAsrState state, NoteAsrAttemptEntity attempt,
        CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        await ApplyTaskEvidenceAsync(owner, state, attempt, linked.Token);
    }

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

    private async Task SyncAttemptCounterAsync(Guid owner, NoteAsrAttemptEntity attempt, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        await SyncAttemptCounterCoreAsync(owner, attempt, linked.Token);
    }

    private async Task SyncAttemptCounterCoreAsync(Guid owner, NoteAsrAttemptEntity attempt, CancellationToken ct)
    {
        var state = await tasks.ReadAsync(owner, attempt.TaskId, ct);
        var accepted = await NoteAsrAcceptedEvidence.LoadAsync(db, owner, attempt, state, ct,
            requireProjectionBinding: false);
        var count = accepted.Values.Where(row => row.FencingToken == attempt.FencingToken)
            .Select(row => row.SegmentIndex).Distinct().Count();
        if (!db.Database.IsRelational())
        {
            var tracked = await db.NoteAsrAttempts.SingleOrDefaultAsync(x => x.Id == attempt.Id &&
                x.OwnerId == owner && x.FencingToken == attempt.FencingToken && x.State != "Succeeded", ct);
            if (tracked is null) return;
            tracked.CompletedSegments = count;
            tracked.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return;
        }
        await db.NoteAsrAttempts.Where(x => x.Id == attempt.Id && x.OwnerId == owner &&
                x.FencingToken == attempt.FencingToken && x.State != "Succeeded")
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.CompletedSegments, count)
                .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), ct);
    }

    private async Task ApplyTaskEvidenceAsync(Guid owner, NoteAsrState state, NoteAsrAttemptEntity attempt,
        CancellationToken ct)
    {
        await tasks.WithLockAsync(owner, async lockedCt =>
        {
            var current = await tasks.ReadAsync(owner, state.Request.TaskId, lockedCt);
            if (current.AttemptId != attempt.Id || current.Request.VersionId != attempt.VersionId ||
                current.InputSha256 != attempt.InputSha256 || current.Steps.Count != attempt.ExpectedSegments)
                return false;
            var accepted = await NoteAsrAcceptedEvidence.LoadAsync(db, owner, attempt, current, lockedCt,
                requireProjectionBinding: false);
            if (accepted.Count == 0) return false;
            await tasks.UpdateLockedAsync(owner, state.Request.TaskId, latest =>
            {
                if (latest.AttemptId != attempt.Id || latest.Request.VersionId != attempt.VersionId ||
                    latest.InputSha256 != attempt.InputSha256) return;
                foreach (var (segmentIndex, row) in accepted)
                {
                    if (segmentIndex < 0 || segmentIndex >= latest.Steps.Count) continue;
                    var step = latest.Steps[segmentIndex];
                    if (step.NoContentMarked || step.AwaitingExplicitRetranscription ||
                        !NoteAsrAcceptedEvidence.MatchesStep(row, step)) continue;
                    step.Current.EvidenceId = row.Id;
                    step.Current.Status = "Succeeded";
                    step.Current.ErrorMessage = null;
                }
            }, lockedCt);
            return true;
        }, ct);
    }

    private Guid RequireOwner(Guid ownerId)
    {
        var owner = user.UserId ?? throw new DomainException(40101, "请先登录");
        if (owner != ownerId) throw new DomainException(40301, "不能写入其他账号的执行证据");
        return owner;
    }

    private static NoteAsrEvidenceWriteResult ExactOrConflict(NoteAsrSegmentEvidenceEntity row,
        string providerHandle, string resultSha, string? suppliedCoverage,
        string trustedCoverage, NoteAsrStep step) =>
        row.ProviderHandle == providerHandle.Trim() && row.ResultSha256 == resultSha &&
        (string.Equals(row.CoverageJson, trustedCoverage, StringComparison.Ordinal) ||
         string.Equals(row.CoverageJson, suppliedCoverage, StringComparison.Ordinal) &&
         NoteAsrSourceAudit.IsLegacyUnboundCoverage(row.CoverageJson, step))
            ? new(row.Id, true)
            : throw new DomainException(40901, "同一分片已有不同成功回执，原证据保留");

    private static void ValidateCoverage(string? coverage)
    {
        if (coverage is null) return;
        try
        {
            using var document = JsonDocument.Parse(coverage, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
                throw new JsonException();
        }
        catch (JsonException) { throw new DomainException(40001, "分片覆盖范围不是有效 JSON"); }
    }

    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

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
}
