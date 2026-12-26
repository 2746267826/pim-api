namespace Pim.Infrastructure.Storage;

/// <summary>Each physical object contributes to exactly one category.</summary>
public enum StorageObjectKind { File, Note, Recycled, Share, Shared, Transfer, LegacyNote, Other }

public sealed record StorageUsageBreakdown(
    long FileBytes,
    long NoteBytes,
    long RecycledBytes,
    long ShareBytes,
    long SharedBytes,
    long TransferBytes,
    long LegacyNoteBytes,
    long OtherBytes);

public sealed record AccountStorageUsage(
    long UsedBytes,
    long? QuotaBytes,
    long ReservedBytes,
    int ObjectCount,
    int ObjectQuota,
    int Revision,
    DateTimeOffset RefreshedAt,
    StorageUsageBreakdown Breakdown,
    string? VerificationIssue)
{
    public long? RemainingBytes => VerificationIssue is null && QuotaBytes is long quota
        ? Math.Max(0, quota - UsedBytes) : null;

    public long? AllocatableBytes => RemainingBytes is long remaining
        ? Math.Max(0, remaining - ReservedBytes) : null;
}

/// <summary>Compare the exact snapshot the administrator confirmed, including in-flight reservations.</summary>
public sealed record StorageQuotaChange(
    Guid OperationId,
    int ExpectedRevision,
    long? ExpectedQuotaBytes,
    long ExpectedUsedBytes,
    long ExpectedReservedBytes,
    int ExpectedObjectCount,
    int ExpectedObjectQuota,
    long? QuotaBytes,
    bool Unlimited,
    bool ConfirmPause);

public sealed record StorageQuotaResult(AccountStorageUsage Usage, bool? OperationApplied);

// Resume and accounting use the same durable session, including pre-upgrade uploads.
public sealed record LocalUploadState(string ParentId, string ParentPath, string Name, long Expires,
    long? Total = null, string? SealedHash = null, string? CompletedId = null);

internal sealed class StorageInventory
{
    private readonly long[] _categories = new long[Enum.GetValues<StorageObjectKind>().Length];
    public int ObjectCount { get; private set; }
    public long ReservedBytes { get; private set; }
    public string? VerificationIssue { get; set; }
    public Dictionary<Guid, Dictionary<string, long>> NoteParts { get; } = [];
    public Dictionary<Guid, long> Uploads { get; } = [];
    public Dictionary<Guid, long> UploadReservations { get; } = [];
    public Dictionary<Guid, long> NoteReservations { get; } = [];
    public Dictionary<(Guid Version, string Key), long> ReservedParts { get; } = [];

    public void Count(StorageObjectKind kind, long bytes, bool countObject = true)
    {
        _categories[(int)kind] = checked(_categories[(int)kind] + bytes);
        if (countObject) ObjectCount = checked(ObjectCount + 1);
    }

    public void Move(StorageObjectKind from, StorageObjectKind to, long bytes)
    {
        _categories[(int)from] = checked(_categories[(int)from] - bytes);
        _categories[(int)to] = checked(_categories[(int)to] + bytes);
    }

    public void Reserve(Dictionary<Guid, long> reservations, Guid id, long bytes)
    {
        reservations.Add(id, bytes);
        ReservedBytes = checked(ReservedBytes + bytes);
    }

    public AccountStorageUsage Snapshot(long? quota, int limit, int revision, DateTimeOffset now)
    {
        var breakdown = new StorageUsageBreakdown(
            _categories[(int)StorageObjectKind.File],
            _categories[(int)StorageObjectKind.Note],
            _categories[(int)StorageObjectKind.Recycled],
            _categories[(int)StorageObjectKind.Share],
            _categories[(int)StorageObjectKind.Shared],
            _categories[(int)StorageObjectKind.Transfer],
            _categories[(int)StorageObjectKind.LegacyNote],
            _categories[(int)StorageObjectKind.Other]);
        return new(_categories.Sum(), quota, ReservedBytes, ObjectCount, limit, revision, now,
            breakdown, VerificationIssue);
    }
}
