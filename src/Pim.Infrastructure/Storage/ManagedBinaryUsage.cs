namespace Pim.Infrastructure.Storage;

/// <summary>
/// One account-local snapshot of the physical blobs managed by <see cref="ManagedBinaryStore"/>.
/// </summary>
/// <remarks>
/// The fixed measurement scope is <see cref="ManagedBlobObjectsScope"/>: existing
/// <c>*.blob</c> objects under the account directory, including already-received
/// <c>file-uploads</c> fragments and objects left behind by recycling or replacement.
/// It does not claim to include reservations not yet received (bytes not yet written
/// as <c>*.blob</c>), directory or database metadata, unreadable parts of legacy notes,
/// or physical volume availability.
/// </remarks>
public sealed record ManagedBinaryUsage(
    long UsedBytes,
    long QuotaBytes,
    long QuotaRemainingBytes,
    int ObjectCount,
    int ObjectQuota,
    int ObjectQuotaRemaining,
    DateTimeOffset RefreshedAt)
{
    public const string ManagedBlobObjectsScope = "managed-blob-objects";

    public string MeasurementScope => ManagedBlobObjectsScope;
}
