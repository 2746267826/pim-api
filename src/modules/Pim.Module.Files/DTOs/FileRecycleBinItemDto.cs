namespace Pim.Module.Files.DTOs;

/// <summary>
/// A PIM-side soft-deleted file item. This DTO does not represent provider recycle-bin
/// state or guarantee that OneDrive or Google Drive can restore the item.
/// </summary>
public sealed record FileRecycleBinItemDto(
    Guid Id,
    string Type,
    string Title,
    DateTimeOffset? RecycledAt,
    string Path,
    string Provider,
    string? AccountName,
    int AffectedCount,
    string RestoreScope,
    Guid ProviderId,
    DateTimeOffset ExpectedDeletedAt);

public sealed record FileRecycleBinRestoreStateDto(
    string Provider,
    bool IsDeleted);
