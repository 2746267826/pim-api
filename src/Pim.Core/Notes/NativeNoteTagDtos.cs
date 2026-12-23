namespace Pim.Core.Notes;

public sealed record NativeNoteTagDto(
    Guid TagId,
    string Name,
    int NoteCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int RecycledNoteCount = 0);

public sealed record NativeNoteTagSummaryDto(Guid TagId, string Name);

public sealed record NativeNoteTagAssignmentDto(
    Guid NoteId,
    IReadOnlyList<NativeNoteTagSummaryDto> Tags);

public sealed record SetNativeNoteTagsRequest(IReadOnlyList<string> Names);

public sealed record RenameNativeNoteTagRequest(
    string Name,
    bool MergeExisting = false,
    Guid? ExpectedTargetTagId = null,
    string? ExpectedPreviewToken = null);

public sealed record NativeNoteTagRenamePreviewDto(
    Guid SourceTagId,
    string SourceName,
    Guid? TargetTagId,
    string? TargetName,
    int SourceNoteCount,
    int SourceRecycledNoteCount,
    int TargetNoteCount,
    int TargetRecycledNoteCount,
    bool RequiresMergeConfirmation,
    string PreviewToken);

public sealed record NativeNoteTagBrowsePageDto(
    NativeNoteTagDto Tag,
    int Total,
    int Offset,
    IReadOnlyList<NativeNoteDirectoryItemDto> Items,
    string? NextCursor = null);

public sealed record NativeNoteTagRecycleDto(
    Guid TagId,
    string Name,
    DateTimeOffset DeletedAt,
    int AssociatedNoteCount,
    bool Changed);

public sealed record NativeNoteTagRestorePreviewDto(
    Guid TagId,
    string Name,
    int AssociatedNoteCount,
    int RemainingNoteCount,
    int RecycledNoteCount,
    int AdditionalAssociationCount,
    Guid? ExistingTagId,
    string? ExistingTagName,
    bool RequiresReuseConfirmation);
