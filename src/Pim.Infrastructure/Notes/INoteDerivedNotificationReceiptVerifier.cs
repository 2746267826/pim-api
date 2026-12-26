namespace Pim.Infrastructure.Notes;

/// <summary>Verifies that a succeeded derived task still has complete, bound consumption evidence.</summary>
public interface INoteDerivedNotificationReceiptVerifier
{
    Task<bool> HasCompleteReceiptAsync(Guid owner, Guid taskId, CancellationToken ct);
}
