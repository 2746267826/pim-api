namespace Pim.Core.Notes;

/// <summary>
/// A domain module coordinates note-owned work with recycling and permanent deletion.
/// </summary>
public interface INotePurgeContributor
{
    /// <summary>Stop pending work durably, leaving in-flight receipts available for reconciliation.</summary>
    Task StopQueuedAsync(Guid owner, Guid noteId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Stage row deletions in the shared context and return AI log ids for the purge.</summary>
    Task<NotePurgeContribution> StagePurgeAsync(Guid owner, Guid noteId, CancellationToken ct);
}

public sealed record NotePurgeContribution(IReadOnlyCollection<Guid> AiLogIds);
