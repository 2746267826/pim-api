using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Notes;

/// <summary>
/// Claims one logical ASR step. The claim is durable in the task checkpoint and exclusive in the
/// shared task directory, so duplicate Hangfire deliveries cannot start the same step twice.
/// </summary>
internal sealed class NoteAsrStepScheduler(NoteAsrTaskStore tasks, PimDbContext db)
{
    internal async Task<NoteAsrStepClaim?> TryClaimAsync(Guid owner, Guid taskId, int stepIndex,
        CancellationToken ct)
    {
        var lease = tasks.TryStepLease(owner, taskId, stepIndex);
        if (lease is null) return null;

        try
        {
            var snapshot = await tasks.WithLockAsync(owner, async lockedCt =>
            {
                var state = await tasks.ReadAsync(owner, taskId, lockedCt);
                if (!CanDispatch(state, stepIndex)) return null;

                var step = state.Steps[stepIndex];
                var fencingToken = state.AttemptId is { } attemptId
                    ? await db.NoteAsrAttempts.AsNoTracking()
                        .Where(x => x.Id == attemptId && x.OwnerId == owner)
                        .Select(x => (long?)x.FencingToken)
                        .SingleOrDefaultAsync(lockedCt)
                    : null;
                var claimKey = BuildClaimKey(taskId, stepIndex, state, step, fencingToken);
                if (!string.Equals(step.DispatchClaimKey, claimKey, StringComparison.Ordinal))
                {
                    step.DispatchClaimKey = claimKey;
                    step.DispatchClaimedAt = DateTimeOffset.UtcNow;
                    await tasks.SaveCheckpointLockedAsync(state, lockedCt);
                }

                return new NoteAsrStepClaimSnapshot(taskId, stepIndex, claimKey,
                    step.Current.RequestId, step.ExecutionEpoch, state.AttemptId, fencingToken);
            }, ct);

            if (snapshot is null)
            {
                await lease.DisposeAsync();
                return null;
            }

            return new NoteAsrStepClaim(owner, snapshot, lease);
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }

    internal async Task ReleaseAsync(NoteAsrStepClaim claim, CancellationToken ct)
    {
        try
        {
            await tasks.UpdateAsync(claim.Owner, claim.Snapshot.TaskId, state =>
            {
                if (claim.Snapshot.StepIndex < 0 || claim.Snapshot.StepIndex >= state.Steps.Count)
                    return;
                var step = state.Steps[claim.Snapshot.StepIndex];
                if (!string.Equals(step.DispatchClaimKey, claim.Snapshot.ClaimKey,
                        StringComparison.Ordinal))
                    return;
                step.DispatchClaimKey = null;
                step.DispatchClaimedAt = null;
            }, ct);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or DomainException)
        {
            // The task may have been permanently deleted or recycled while an in-flight provider
            // call was finishing. The step file lease is still released in the finally path.
        }
        finally
        {
            await claim.DisposeAsync();
        }
    }

    internal static string BuildClaimKey(Guid taskId, int stepIndex, NoteAsrState state,
        NoteAsrStep step, long? fencingToken) =>
        $"note-asr:{taskId:N}:step:{stepIndex:D6}:epoch:{step.ExecutionEpoch?.ToString("N") ?? "legacy"}:" +
        $"route-attempt:{state.AttemptId?.ToString("N") ?? "legacy"}:fence:{fencingToken?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "legacy"}:" +
        $"request:{step.Current.RequestId:N}";

    internal static bool CanDispatch(NoteAsrState state, int stepIndex)
    {
        if (!NoteAsrTaskStore.CloudPipeline(state) || state.ExecutionMode == NoteAsrExecutionMode.Batch ||
            stepIndex < 0 || stepIndex >= state.Steps.Count)
            return false;

        var step = state.Steps[stepIndex];
        if (step.NoContentMarked || step.AwaitingExplicitRetranscription)
            return false;
        if (step.Current.Status == "Running") return true;
        if (state.StopRequested) return false;
        return step.Current.Status == "Queued" || IsRecoverableRoutedStep(state, step);
    }

    internal static IEnumerable<int> DispatchableStepIndices(NoteAsrState state)
    {
        if (!NoteAsrTaskStore.CloudPipeline(state) ||
            state.ExecutionMode == NoteAsrExecutionMode.Batch)
            yield break;

        for (var index = 0; index < state.Steps.Count; index++)
        {
            if (CanDispatch(state, index))
            {
                yield return index;
                continue;
            }

            var step = state.Steps[index];
            if (IsRecoverableRoutedStep(state, step))
                yield return index;
        }
    }

    private static bool IsRecoverableRoutedStep(NoteAsrState state, NoteAsrStep step) =>
        state.Route is not null && !state.StopRequested && !step.NoContentMarked &&
        !step.AwaitingExplicitRetranscription &&
        (step.Current.Status == "Incomplete" ||
            step.Current.Status == "Succeeded" && step.Current.EvidenceId is null);
}

internal sealed record NoteAsrStepClaimSnapshot(Guid TaskId, int StepIndex, string ClaimKey,
    Guid RequestId, Guid? ExecutionEpoch, Guid? AttemptId, long? FencingToken);

internal sealed record NoteAsrStepExecutionSnapshot(
    NoteAsrStepClaimSnapshot Claim, Guid NoteId, Guid VersionId, string InputSha256,
    string ManifestSha256, string? Route, Guid? AttemptId, long? FencingToken, Guid RecordingId,
    int RecordingSegment, int ChunkIndex, int FileIndex, string Path, string Sha256,
    long SourceOffset, long RecordingOffset, long TimelineOffset, long Samples,
    IReadOnlyList<NoteAsrSourceSlice> Sources, string? ProviderAudioFormat = null,
    string? ProviderAudioSha256 = null, string? DecoderVersion = null)
{
    internal static NoteAsrStepExecutionSnapshot Create(NoteAsrState state, NoteAsrStepClaimSnapshot claim,
        NoteAsrStep step) => new(claim, state.NoteId, state.Request.VersionId,
        state.InputSha256, state.ManifestSha256, state.Route, state.AttemptId, claim.FencingToken, step.RecordingId,
        step.RecordingSegment, step.ChunkIndex, step.FileIndex, step.Path, step.Sha256,
        step.SourceOffset, step.RecordingOffset, step.TimelineOffset, step.Samples,
        [.. NoteAsrPlan.SourcesOrLegacy(step)]);
}

internal sealed class NoteAsrStepClaim(Guid owner, NoteAsrStepClaimSnapshot snapshot, FileStream lease)
    : IAsyncDisposable
{
    internal Guid Owner { get; } = owner;
    internal NoteAsrStepClaimSnapshot Snapshot { get; } = snapshot;

    public ValueTask DisposeAsync() => lease.DisposeAsync();
}
