namespace Pim.Core.Notes;

public sealed record NativeNoteFolderDto(
    Guid FolderId,
    Guid? ParentFolderId,
    string Name,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record NativeNoteFolderPathSegmentDto(Guid FolderId, string Name);

public sealed record NativeNoteDirectoryItemDto(
    Guid NoteId,
    string Title,
    Guid CurrentVersionId,
    bool HasConflict,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastModifiedAt,
    NativeNoteRecordingSummaryDto Audio,
    NativeNoteProcessingSummaryDto Processing,
    Guid? FolderId,
    IReadOnlyList<NativeNoteFolderPathSegmentDto> FolderPath,
    IReadOnlyList<NativeNoteTagSummaryDto>? Tags = null,
    bool IsPinned = false,
    bool IsFavorite = false);

public sealed record NativeNoteDirectoryPageDto(
    NativeNoteFolderDto? Folder,
    IReadOnlyList<NativeNoteFolderPathSegmentDto> Path,
    IReadOnlyList<NativeNoteFolderDto> Folders,
    int Total,
    int Offset,
    IReadOnlyList<NativeNoteDirectoryItemDto> Items,
    string? NextCursor = null);

public sealed record CreateNativeNoteFolderRequest(
    string Name,
    Guid? ParentFolderId = null,
    Guid? FolderId = null);

public sealed record RenameNativeNoteFolderRequest(string Name);

public sealed record MoveNativeNoteFolderRequest(Guid? ParentFolderId);

public sealed record MoveNativeNoteToFolderRequest(Guid? FolderId);

public sealed record NativeNoteFolderRecycleDto(
    Guid FolderId,
    string Name,
    DateTimeOffset DeletedAt,
    int FolderCount,
    int NoteCount,
    bool Changed,
    bool Pending = false);

public sealed record NativeNoteFolderRestorePreviewDto(
    Guid FolderId,
    string Name,
    Guid? TargetParentFolderId,
    IReadOnlyList<NativeNoteFolderPathSegmentDto> TargetPath,
    int FolderCount,
    int NoteCount,
    bool ParentMissing,
    bool NameWillChange,
    string? ProposedName);

public sealed record NativeNoteFolderDeletePreviewDto(
    Guid FolderId,
    string Name,
    IReadOnlyList<NativeNoteFolderPathSegmentDto> Path,
    int FolderCount,
    int NoteCount,
    string PreviewToken);

public sealed record RestoreNativeNoteFolderRequest(
    DateTimeOffset ExpectedDeletedAt,
    bool ConfirmRootFallback = false,
    string? ExpectedRestoredName = null);

public sealed record NativeNoteFolderAssignmentDto(
    Guid NoteId,
    Guid? FolderId,
    IReadOnlyList<NativeNoteFolderPathSegmentDto> FolderPath);
