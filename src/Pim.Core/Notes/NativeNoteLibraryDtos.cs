using System.Text.Json.Serialization;

namespace Pim.Core.Notes;

public sealed record SetNativeNoteMarkersRequest(bool? IsPinned = null, bool? IsFavorite = null);

public sealed record NativeNoteOrganizationDto(
    Guid NoteId,
    Guid? FolderId,
    IReadOnlyList<NativeNoteFolderPathSegmentDto> FolderPath,
    bool IsPinned,
    bool IsFavorite,
    string? RecordingDevice = null);

/// <summary>Send active=false only after the session has stopped and its audio and manifest are saved.</summary>
public sealed record SetNativeNoteRecordingLeaseRequest(
    Guid SessionId, [property: JsonRequired] bool Active, string? DeviceName = null);

public sealed record NativeNoteRecordingLeaseDto(Guid NoteId, Guid SessionId, bool Active);

/// <summary>Scope is directory, tag, favorites or search. Search uses the global note search parameters.</summary>
public sealed record NativeNoteBulkScopeRequest(
    string Scope,
    Guid? FolderId = null,
    bool IncludeDescendants = true,
    Guid? TagId = null,
    string? Q = null,
    string? Match = null,
    string? NoteFields = null);

public sealed record NativeNoteBulkScopeDto(IReadOnlyList<Guid> FolderIds, IReadOnlyList<Guid> NoteIds);

/// <summary>Kind is folder or note. NewName applies only to a folder moving to a different parent.</summary>
public sealed record NativeNoteBulkItem(string Kind, Guid Id, string? NewName = null);

/// <summary>Action is selection, move or recycle. A null move target is the root directory.</summary>
public sealed record NativeNoteBulkPreviewRequest(
    string Action,
    IReadOnlyList<NativeNoteBulkItem> Items,
    Guid? TargetFolderId = null);

public sealed record NativeNoteBulkMemberDto(
    string Kind,
    Guid Id,
    string Name,
    IReadOnlyList<NativeNoteFolderPathSegmentDto> Path);

/// <summary>Path is the current parent path. Members exclude the root itself. Counts include it.</summary>
public sealed record NativeNoteBulkPreviewItemDto(
    string Kind,
    Guid Id,
    string Name,
    IReadOnlyList<NativeNoteFolderPathSegmentDto> Path,
    int FolderCount,
    int NoteCount,
    IReadOnlyList<NativeNoteBulkMemberDto> Members,
    string Status,
    string? Message = null,
    string? NewName = null);

public sealed record NativeNoteBulkPreviewDto(
    string PreviewToken,
    IReadOnlyList<NativeNoteBulkPreviewItemDto> Items,
    int FolderCount,
    int NoteCount,
    IReadOnlyList<NativeNoteFolderPathSegmentDto> TargetPath,
    bool CanSubmit,
    string? Message = null);

public sealed record NativeNoteBulkExecuteRequest(
    Guid OperationId,
    Guid AttemptId,
    string PreviewToken,
    string Action,
    IReadOnlyList<NativeNoteBulkItem> Items,
    Guid? TargetFolderId = null);

/// <summary>Status is succeeded, unchanged, failed or processing.</summary>
public sealed record NativeNoteBulkResultDto(string Kind, Guid Id, string Status, string? Message = null);

/// <summary>
/// Status is completed (inspect each result), processing, stale (review the latest scope) or
/// closed (fenced before execution). Only a terminal receipt authorizes a new attempt.
/// </summary>
public sealed record NativeNoteBulkReceiptDto(
    Guid OperationId,
    Guid AttemptId,
    string Status,
    IReadOnlyList<NativeNoteBulkResultDto> Items,
    DateTimeOffset RecordedAt);
