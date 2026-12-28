using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Pim.Core.Ai;

namespace Pim.Core.Notes;

/// <summary>
/// User-visible receipt attached to every native-note MCP mutation. The caller-supplied
/// requestId is never echoed; <see cref="OperationId"/> is the stable external operation
/// identity. Replaying the same request returns the original receipt with
/// <see cref="Replayed"/> set instead of applying the mutation twice.
/// </summary>
public sealed record NativeNoteMcpReceiptDto(
    string OperationId,
    string Operation,
    Guid NoteId,
    Guid? Revision,
    string Status,
    bool Replayed,
    DateTimeOffset At,
    string Message,
    int? ErrorCode = null);

public sealed record NativeNoteMcpOperationResultDto<T>(
    NativeNoteMcpReceiptDto Receipt,
    T Result);

/// <summary>Structured failure payload so a caller can reconcile a requestId after an error.</summary>
public sealed record NativeNoteMcpOperationFailureDto(NativeNoteMcpReceiptDto Receipt);

/// <summary>
/// Result of looking up a caller-supplied requestId. Internal task, attempt, step, request,
/// log and receipt identifiers are never returned; <see cref="OperationId"/> is the stable
/// external operation identity.
/// </summary>
public sealed record NativeNoteMcpOperationStatusDto(
    string OperationId,
    string Operation,
    Guid NoteId,
    string State,
    NativeNoteMcpReceiptDto Receipt);

public sealed record NativeNoteMcpNoteSummaryDto(
    Guid NoteId,
    string Title,
    Guid? CurrentVersionId,
    Guid Revision,
    string Status,
    bool HasConflict,
    int VersionCount,
    int ConflictCount,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? RecycledAt = null);

public sealed record NativeNoteMcpPageDto(
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<NativeNoteMcpNoteSummaryDto> Items);

/// <summary>Owner-scoped material snapshot used by the aggregate read tools.</summary>
public sealed record NativeNoteMcpSnapshotDto(
    Guid NoteId,
    string Title,
    string Status,
    Guid Revision,
    Guid? CurrentVersionId,
    bool HasConflict,
    int TotalVersions,
    int ConflictCount,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<NoteMaterialUploadDto> Versions,
    IReadOnlyList<NoteMaterialUploadDto> ConflictCandidates,
    NoteMaterialUploadDto? Current = null,
    int VersionOffset = 0,
    int VersionLimit = 0,
    bool VersionHasMore = false,
    int? VersionNextOffset = null,
    int ConflictOffset = 0,
    int ConflictLimit = 0,
    bool ConflictHasMore = false,
    int? ConflictNextOffset = null);

/// <summary>Material-version view that omits upload-session limits and chunk state.</summary>
public sealed record NativeNoteMcpMaterialVersionDto(
    Guid VersionId,
    Guid NoteId,
    Guid? BaseVersionId,
    Guid? CurrentVersionId,
    string Phase,
    DateTimeOffset CreatedAt,
    bool IsCurrent,
    bool HasConflict,
    DateTimeOffset? LastModifiedAt,
    string? FailureReason,
    DateTimeOffset? FailedAt,
    IReadOnlyList<NativeNoteMcpMaterialDto> Files,
    int FilesOffset = 0,
    int TotalFiles = 0,
    bool FilesHaveMore = false,
    int? NextFilesOffset = null,
    int FilesLimit = 0);

public sealed record NativeNoteMcpDetailDto(
    Guid NoteId,
    string Title,
    string Status,
    Guid Revision,
    Guid? CurrentVersionId,
    bool HasConflict,
    int TotalVersions,
    DateTimeOffset UpdatedAt,
    NativeNoteMcpMaterialVersionDto? Current,
    IReadOnlyList<NativeNoteMcpMaterialVersionDto> Versions,
    IReadOnlyList<NativeNoteMcpMaterialVersionDto> ConflictCandidates,
    NativeNoteMcpProcessingDto? Processing,
    IReadOnlyList<NativeNoteMcpResultArtifactDto> DerivedArtifacts,
    NativeNoteMcpReceiptDto Receipt,
    int ConflictCount = 0,
    int VersionOffset = 0,
    int VersionLimit = 0,
    bool VersionHasMore = false,
    int? VersionNextOffset = null,
    int ConflictOffset = 0,
    int ConflictLimit = 0,
    bool ConflictHasMore = false,
    int? ConflictNextOffset = null);

/// <summary>Expanded aggregate returned only by the MCP tool's hidden internal route.</summary>
public sealed record NativeNoteMcpToolDetailDto(
    Guid NoteId,
    string Title,
    string Status,
    Guid Revision,
    Guid? CurrentVersionId,
    bool HasConflict,
    int TotalVersions,
    DateTimeOffset UpdatedAt,
    NativeNoteMcpMaterialVersionDto? Current,
    IReadOnlyList<NativeNoteMcpMaterialVersionDto> Versions,
    IReadOnlyList<NativeNoteMcpMaterialVersionDto> ConflictCandidates,
    NativeNoteMcpToolProcessingDto? Processing,
    IReadOnlyList<NativeNoteMcpResultArtifactDto> DerivedArtifacts,
    NativeNoteMcpReceiptDto Receipt,
    DateTimeOffset? CreatedAt = null,
    DateTimeOffset? LastModifiedAt = null,
    NativeNoteMcpContentDto? Content = null,
    NativeNoteMcpFolderViewDto? Folder = null,
    IReadOnlyList<NativeNoteTagSummaryDto>? Tags = null,
    IReadOnlyList<NativeNoteMcpTranscriptDto>? Transcripts = null,
    IReadOnlyList<NativeNoteMcpResultContentDto>? ResultContents = null,
    IReadOnlyList<NativeNoteMcpToolSuggestionDto>? Suggestions = null,
    IReadOnlyList<NativeNoteMcpToolSuggestionExtractionDto>? SuggestionExtractions = null,
    bool ResultContentsTruncated = false,
    string? ResultContentsReadTool = null,
    int TranscriptTotal = 0,
    int TranscriptOffset = 0,
    bool TranscriptHasMore = false,
    int? TranscriptNextOffset = null,
    int SuggestionTotal = 0,
    int SuggestionOffset = 0,
    bool SuggestionHasMore = false,
    int? SuggestionNextOffset = null,
    string? SuggestionReadTool = null,
    int ExtractionTotal = 0,
    int ExtractionOffset = 0,
    bool ExtractionHasMore = false,
    int? ExtractionNextOffset = null,
    string? ExtractionReadTool = null,
    int TagTotal = 0,
    int TagOffset = 0,
    int TagLimit = 0,
    bool TagHasMore = false,
    int? TagNextOffset = null,
    string? TagReadTool = null,
    int VersionTotal = 0,
    int VersionOffset = 0,
    int VersionLimit = 0,
    bool VersionHasMore = false,
    int? VersionNextOffset = null,
    int ConflictCandidateTotal = 0,
    int ConflictCandidateOffset = 0,
    int ConflictCandidateLimit = 0,
    bool ConflictCandidateHasMore = false,
    int? ConflictCandidateNextOffset = null,
    bool ResponseTruncated = false,
    bool TagReadTagsOnly = false);

public sealed record NativeNoteMcpContentDto(
    string Markdown,
    IReadOnlyList<NativeNoteMcpBlockDto> Blocks,
    IReadOnlyList<NativeNoteMcpRecordingDto> Recordings,
    int MarkdownOffset = 0,
    int TotalMarkdownCharacters = 0,
    bool MarkdownHasMore = false,
    int? NextMarkdownOffset = null,
    int BlocksOffset = 0,
    int TotalBlocks = 0,
    bool BlocksHaveMore = false,
    int? NextBlocksOffset = null,
    int RecordingsOffset = 0,
    int TotalRecordings = 0,
    bool RecordingsHaveMore = false,
    int? NextRecordingsOffset = null,
    bool BlockMetadataTruncated = false,
    string? BlockMetadataReadTool = null);

public sealed record NativeNoteMcpDetailPageRequest(
    int MarkdownOffset = 0,
    int MarkdownLimit = 10_000,
    int BlocksOffset = 0,
    int BlocksLimit = 50,
    int BlockTextOffset = 0,
    int BlockTextLimit = 2_000,
    int RecordingsOffset = 0,
    int RecordingsLimit = 50,
    int RecordingMaterialOffset = 0,
    int RecordingMaterialLimit = 50,
    int TranscriptOffset = 0,
    int TranscriptLimit = 20,
    int TranscriptTextOffset = 0,
    int TranscriptTextLimit = 2_000,
    int SuggestionOffset = 0,
    int SuggestionLimit = 25,
    int SuggestionDescriptionOffset = 0,
    int SuggestionDescriptionLimit = 2_000,
    int ExtractionOffset = 0,
    int ExtractionLimit = 25,
    int TagOffset = 0,
    int TagLimit = 100,
    int VersionOffset = 0,
    int ConflictOffset = 0,
    int ConflictLimit = 20,
    int MaterialFileOffset = 0,
    int MaterialFileLimit = 50);

public sealed record NativeNoteMcpBlockDto(
    Guid BlockId,
    string Kind,
    string? Text,
    Guid? AssetId,
    Guid? RecordingId,
    string? MimeType,
    string? Sha256,
    NativeNoteMcpMaterialDto? Material,
    JsonElement? LogicalMetadata = null,
    int TextOffset = 0,
    int TotalTextCharacters = 0,
    bool TextHasMore = false,
    int? NextTextOffset = null);

public sealed record NativeNoteMcpRecordingDto(
    Guid RecordingId,
    DateTimeOffset? CreatedAt,
    string? State,
    int SegmentCount,
    long SampleCount,
    long DurationMilliseconds,
    long SizeBytes,
    IReadOnlyList<NativeNoteMcpMaterialDto> Materials,
    string? Error,
    int MaterialOffset = 0,
    int TotalMaterials = 0,
    bool MaterialsHaveMore = false,
    int? NextMaterialOffset = null);

public sealed record NativeNoteMcpMaterialDto(
    Guid VersionId,
    int FileIndex,
    string Path,
    string Kind,
    string Sha256,
    long SizeBytes,
    string? ContentType,
    string ReadTool);

public sealed record NativeNoteMcpFolderViewDto(
    Guid? FolderId,
    IReadOnlyList<NativeNoteFolderPathSegmentDto> Path);

public sealed record NativeNoteMcpTranscriptDto(
    Guid RecordingId,
    int RecordingSegment,
    int ChunkIndex,
    int SegmentIndex,
    long OffsetMilliseconds,
    long DurationMilliseconds,
    string State,
    string? Text,
    string? Error,
    int TextOffset = 0,
    int TotalTextCharacters = 0,
    bool TextHasMore = false,
    int? NextTextOffset = null);

public sealed record NativeNoteMcpResultContentDto(
    Guid ArtifactId,
    string Kind,
    Guid VersionId,
    string Author,
    string ContentMarkdown,
    string ContentSha256,
    bool IsHead,
    bool HasConflict,
    DateTimeOffset CreatedAt,
    int ContentOffset = 0,
    int TotalContentCharacters = 0,
    bool HasMoreContent = false,
    int? NextContentOffset = null);

public sealed record NativeNoteMcpVersionsDto(
    Guid NoteId,
    Guid Revision,
    Guid? CurrentVersionId,
    int Total,
    bool HasConflict,
    IReadOnlyList<NativeNoteMcpMaterialVersionDto> Versions,
    IReadOnlyList<NativeNoteMcpMaterialVersionDto> ConflictCandidates,
    NativeNoteMcpReceiptDto Receipt,
    NativeNoteMcpMaterialVersionDto? Current = null,
    int VersionOffset = 0,
    int VersionLimit = 0,
    bool VersionHasMore = false,
    int? VersionNextOffset = null,
    int ConflictTotal = 0,
    int ConflictOffset = 0,
    int ConflictLimit = 0,
    bool ConflictHasMore = false,
    int? ConflictNextOffset = null);

public sealed record NativeNoteMcpResultsDto(
    Guid NoteId,
    Guid Revision,
    NativeNoteMcpProcessingDto? Processing,
    IReadOnlyList<NativeNoteMcpResultArtifactDto> Artifacts,
    NativeNoteMcpReceiptDto Receipt);

public sealed record NativeNoteMcpToolResultsDto(
    Guid NoteId,
    Guid Revision,
    NativeNoteMcpToolProcessingDto? Processing,
    IReadOnlyList<NativeNoteMcpResultArtifactDto> Artifacts,
    NativeNoteMcpReceiptDto Receipt,
    IReadOnlyList<NativeNoteMcpResultContentDto> Contents,
    bool ContentsTruncated = false);

public sealed record NativeNoteMcpPackageRequest(
    Guid RequestId,
    [property: Required] string PackageBase64,
    Guid? ExpectedCurrentVersionId,
    Guid? ExpectedRevision,
    // Retained for source compatibility with older callers. MCP bundle uploads always
    // publish when the conditional baseline still matches, so this value is ignored.
    bool Promote = true);

public sealed record NativeNoteMcpCreateRequest(
    Guid RequestId,
    [property: Required, MaxLength(500)] string Title,
    [property: Required, MaxLength(8_388_608)] string Markdown,
    Guid? FolderId = null,
    IReadOnlyList<string>? Tags = null);

public sealed record NativeNoteMcpUpdateRequest(
    Guid RequestId,
    Guid ExpectedCurrentVersionId,
    Guid ExpectedRevision,
    [property: MaxLength(500)] string? Title = null,
    [property: MaxLength(8_388_608)] string? Markdown = null,
    Guid? FolderId = null,
    bool ClearFolder = false,
    IReadOnlyList<string>? Tags = null);

public sealed record NativeNoteMcpPackageUploadDto(
    NativeNoteMcpMaterialVersionDto Upload,
    Guid? CurrentVersionId,
    Guid Revision,
    bool HasConflict,
    IReadOnlyList<NativeNoteMcpMaterialVersionDto> ConflictCandidates,
    long? PackageBytes = null,
    string? PackageSha256 = null);

public sealed record NativeNoteMcpPromoteRequest(
    Guid RequestId,
    Guid VersionId,
    Guid? ExpectedCurrentVersionId,
    Guid? ExpectedRevision);

public sealed record NativeNoteMcpVersionMutationDto(
    NativeNoteMcpMaterialVersionDto Upload,
    Guid? CurrentVersionId,
    Guid Revision,
    IReadOnlyList<NativeNoteMcpMaterialVersionDto> ConflictCandidates);

public sealed record NativeNoteMcpCancelUploadRequest(
    Guid RequestId,
    Guid VersionId,
    Guid? ExpectedRevision);

public sealed record NativeNoteMcpCancelUploadDto(
    Guid VersionId,
    bool Removed,
    Guid? Revision);

public sealed record NativeNoteMcpRecycleRequest(
    Guid RequestId,
    Guid? ExpectedRevision);

public sealed record NativeNoteMcpRecycleDto(
    string Status,
    Guid Revision,
    DateTimeOffset UpdatedAt);

public sealed record NativeNoteMcpProcessingStartRequest(
    Guid RequestId,
    Guid VersionId,
    Guid? ExpectedRevision);

public sealed record NativeNoteMcpToolProcessingStartRequest(
    Guid RequestId,
    Guid? VersionId,
    Guid? ExpectedRevision,
    string? RecordingScope = null,
    IReadOnlyList<string>? Domains = null,
    string? AsrModelId = null,
    string? AsrModelRevision = null,
    string? AsrRoute = null,
    Guid? AsrRouteConfigRevision = null,
    string? AsrRouteConsentVersion = null,
    string? AsrExecutionMode = null,
    bool? AsrBatchScopeConfirmed = null,
    Guid? OrganizationModelId = null,
    Guid? OrganizationModelRevision = null,
    NoteOrganizationMode? OrganizationMode = null,
    string? OrganizationInstruction = null);

public sealed record NativeNoteMcpProcessingRetryRequest(
    Guid RequestId,
    Guid? VersionId,
    // Optional optimistic-concurrency anchor: accept either the note material snapshot
    // revision (get_native_note_versions) or the organization task revision
    // (get_note_processing.organization.revision). A stale value must not retry.
    Guid? ExpectedRevision,
    [property: Required] IReadOnlyList<string> StepKeys,
    [property: Required] NoteDerivedGenerationConsent Consent,
    bool AcknowledgePossibleDuplicateCharge);

public sealed record NativeNoteMcpToolProcessingRetryRequest(
    Guid RequestId,
    Guid? VersionId,
    Guid? ExpectedRevision,
    IReadOnlyList<string>? Domains,
    IReadOnlyList<int>? SegmentIndexes,
    NoteDerivedGenerationConsent? Consent,
    bool AcknowledgePossibleDuplicateCharge,
    AiAsrDestinationConsent? AsrConsent = null,
    IReadOnlyList<string>? StepKeys = null);

/// <summary>
/// External, owner-scoped processing view. Internal task/attempt/step/request/log identifiers
/// stay on the server; callers receive logical domain states and stable external identifiers.
/// </summary>
public sealed record NativeNoteMcpProcessingDto(
    Guid NoteId,
    Guid VersionId,
    string State,
    bool AutoProcessingEnabled,
    bool AutoStarted,
    bool ManualStartAvailable,
    bool RecycleStopped,
    bool ResumePending,
    string Scope,
    bool IncrementalScopeSupported,
    string? PendingReason,
    NativeNoteMcpProcessingChainDto Asr,
    NativeNoteMcpProcessingChainDto Organization,
    IReadOnlyList<NativeNoteMcpProcessingArtifactDto> Artifacts,
    IReadOnlyList<NativeNoteMcpIssueDto> Issues,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record NativeNoteMcpToolProcessingDto(
    Guid NoteId,
    Guid VersionId,
    string State,
    bool AutoProcessingEnabled,
    bool AutoStarted,
    bool ManualStartAvailable,
    bool RecycleStopped,
    bool ResumePending,
    string Scope,
    bool IncrementalScopeSupported,
    string? PendingReason,
    NativeNoteMcpProcessingChainDto Asr,
    NativeNoteMcpProcessingChainDto Organization,
    IReadOnlyList<NativeNoteMcpProcessingArtifactDto> Artifacts,
    IReadOnlyList<NativeNoteMcpIssueDto> Issues,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    NativeNoteMcpRecommendationStatusDto? Recommendations = null);

/// <summary>
/// External processing chain view. <see cref="Revision"/> is the opaque task revision used as
/// the retry CAS anchor; internal task/attempt/step identifiers remain hidden.
/// </summary>
public sealed record NativeNoteMcpProcessingChainDto(
    string Domain,
    string State,
    Guid? Revision,
    int TotalItems,
    int CompletedItems,
    int FailedItems,
    bool HasResult,
    IReadOnlyList<string> Errors,
    string? WaitingReason,
    IReadOnlyList<NativeNoteMcpProcessingItemDto> Items,
    int ReusedItems = 0,
    int NewItems = 0);

public sealed record NativeNoteMcpProcessingItemDto(string Key, string State, string? Error);

public sealed record NativeNoteMcpProcessingArtifactDto(
    Guid ArtifactId,
    string Kind,
    Guid? HeadVersionId);

public sealed record NativeNoteMcpIssueDto(
    string Code,
    string Message,
    string? Domain);

public sealed record NativeNoteMcpRecommendationStatusDto(
    string State,
    Guid? SourceVersionId,
    int TaskSuggestionCount,
    int EventSuggestionCount,
    string? ErrorCode,
    string? ErrorMessage,
    IReadOnlyList<NativeNoteMcpToolSuggestionDto> Items,
    int Total = 0,
    int Offset = 0,
    bool HasMore = false,
    int? NextOffset = null);

/// <summary>Logical derived-result view with no generation task, request or log identifiers.</summary>
public sealed record NativeNoteMcpResultArtifactDto(
    Guid ArtifactId,
    string Kind,
    Guid? HeadVersionId,
    bool HasConflict,
    IReadOnlyList<NativeNoteMcpResultVersionDto> Versions);

public sealed record NativeNoteMcpResultVersionDto(
    Guid VersionId,
    string Author,
    Guid? ParentVersionId,
    Guid SourceVersionId,
    string ContentSha256,
    bool HasConflict,
    DateTimeOffset CreatedAt,
    bool IsHead);

public sealed record NativeNoteMcpRetryDto(NativeNoteMcpProcessingDto Processing);

public sealed record NativeNoteMcpToolRetryDto(
    NativeNoteMcpToolProcessingDto Processing,
    IReadOnlyList<NativeNoteMcpRetryFailureDto>? Failures = null);

public sealed record NativeNoteMcpRetryFailureDto(string Domain, int ErrorCode, string Message);

public sealed record NativeNoteMcpAdoptRequest(
    Guid RequestId,
    Guid VersionId,
    Guid ExpectedHeadRevision);

public sealed record NativeNoteMcpToolAdoptRequest(
    Guid RequestId,
    Guid VersionId,
    Guid ExpectedHeadRevision,
    [property: Required, MinLength(64), MaxLength(64)] string ExpectedContentSha256);

public sealed record NativeNoteMcpAdoptDto(
    NativeNoteMcpResultArtifactDto Artifact,
    Guid VersionId,
    bool HasConflict);

public sealed record NativeNoteMcpSuggestionConfirmRequest(
    Guid RequestId,
    Guid ExpectedRevision);

public sealed record NativeNoteMcpSuggestionDismissRequest(
    Guid RequestId,
    Guid ExpectedRevision);

public sealed record NativeNoteMcpSuggestionUpdateRequest(
    Guid RequestId,
    Guid ExpectedRevision,
    [property: Required, MaxLength(255)] string Title,
    [property: MaxLength(20_000)] string? Description,
    int Priority,
    DateTimeOffset? Due,
    Guid? TaskBookId,
    Guid? CalendarId,
    DateTimeOffset? Start = null,
    DateTimeOffset? End = null,
    [property: MaxLength(100)] string? TimeZoneId = null,
    bool AllDay = false,
    DateOnly? AllDayStartDate = null,
    DateOnly? AllDayEndDateExclusive = null,
    bool IsReminderOn = false,
    int? ReminderMinutesBeforeStart = null);

public sealed record NativeNoteMcpPurgeRequest(
    Guid RequestId,
    Guid ExpectedRevision,
    DateTimeOffset ExpectedDeletedAt,
    bool Confirm);

public sealed record NativeNoteMcpPurgePreviewDto(
    Guid NoteId,
    Guid Revision,
    DateTimeOffset DeletedAt,
    int MaterialVersions,
    int AsrTasks,
    int DerivedTasks,
    int SuggestedObjects,
    bool CanPurge);

public sealed record NativeNoteMcpPurgeResultDto(
    Guid NoteId,
    int MaterialVersions,
    int AsrTasks,
    int DerivedTasks,
    int AiCalls,
    int AiImages,
    int AiAudio);

public sealed record NativeNoteMcpDiscardVersionRequest(
    Guid RequestId,
    Guid ExpectedRevision,
    Guid ExpectedCurrentVersionId);

public sealed record NativeNoteMcpDiscardVersionDto(
    Guid DiscardedVersionId,
    Guid? CurrentVersionId,
    Guid Revision,
    bool Discarded);

public sealed record NativeNoteMcpCreateFolderRequest(
    Guid RequestId,
    string Name,
    Guid? ParentFolderId = null);

public sealed record NativeNoteMcpFolderMutationRequest(
    Guid RequestId,
    Guid? ParentFolderId = null,
    string? Name = null,
    DateTimeOffset? ExpectedUpdatedAt = null,
    string? ExpectedPreviewToken = null,
    DateTimeOffset? ExpectedDeletedAt = null,
    bool ConfirmRootFallback = false,
    string? ExpectedRestoredName = null);

public sealed record NativeNoteMcpTagMutationRequest(
    Guid RequestId,
    string? Name = null,
    DateTimeOffset? ExpectedUpdatedAt = null,
    bool MergeExisting = false,
    Guid? ExpectedTargetTagId = null,
    string? ExpectedPreviewToken = null,
    DateTimeOffset? ExpectedDeletedAt = null,
    bool ConfirmExistingTag = false);

public sealed record NativeNoteMcpTagAssignmentRequest(
    Guid RequestId,
    Guid ExpectedRevision,
    IReadOnlyList<string> Names);

public sealed record NativeNoteMcpOrganizationRecycleDto(
    IReadOnlyList<NativeNoteFolderRestoreEntryDto> Folders,
    IReadOnlyList<NativeNoteTagRestoreEntryDto> Tags);

public sealed record NativeNoteFolderRestoreEntryDto(
    NativeNoteFolderRecycleDto Folder,
    NativeNoteFolderRestorePreviewDto? Preview);

public sealed record NativeNoteTagRestoreEntryDto(
    NativeNoteTagRecycleDto Tag,
    NativeNoteTagRestorePreviewDto? Preview);

public sealed record NativeNoteMcpFolderCatalogItemDto(
    NativeNoteFolderDto Folder,
    NativeNoteFolderDeletePreviewDto DeletePreview);

public sealed record NativeNoteMcpFolderCatalogDto(
    IReadOnlyList<NativeNoteMcpFolderCatalogItemDto> Items);

public sealed record NativeNoteMcpTagCatalogDto(
    IReadOnlyList<NativeNoteTagDto> Items);

public sealed record NativeNoteMcpSuggestionExtractionRequest(
    Guid RequestId,
    Guid ArtifactId,
    Guid VersionId,
    [property: Required, MaxLength(64)] string ExpectedContentSha256,
    [property: Required] NoteDerivedGenerationConsent Consent,
    bool AcknowledgePossibleCharge);

/// <summary>External suggestion views. Extraction/request/source-task identifiers stay internal.</summary>
public sealed record NativeNoteMcpSuggestionDto(
    Guid Id,
    int Ordinal,
    string Title,
    string Kind,
    string? Description,
    int Priority,
    DateTimeOffset? Due,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    string? TimeZoneId,
    Guid? TaskBookId,
    Guid? CalendarId,
    string Status,
    Guid Revision,
    Guid? TaskId,
    Guid? EventId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ConfirmedAt,
    DateTimeOffset? DismissedAt,
    bool AllDay = false,
    DateOnly? AllDayStartDate = null,
    DateOnly? AllDayEndDateExclusive = null,
    bool IsReminderOn = false,
    int? ReminderMinutesBeforeStart = null);

public sealed record NativeNoteMcpSuggestionListDto(
    int Total,
    IReadOnlyList<NativeNoteMcpSuggestionDto> Items);

public sealed record NativeNoteMcpToolSuggestionDto(
    Guid Id,
    int Ordinal,
    Guid SourceVersionId,
    string Title,
    string Kind,
    string? Description,
    int Priority,
    DateTimeOffset? Due,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    string? TimeZoneId,
    Guid? TaskBookId,
    Guid? CalendarId,
    string Status,
    Guid Revision,
    Guid? TaskId,
    Guid? EventId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ConfirmedAt,
    DateTimeOffset? DismissedAt,
    int DescriptionOffset = 0,
    int TotalDescriptionCharacters = 0,
    bool DescriptionHasMore = false,
    int? NextDescriptionOffset = null,
    bool AllDay = false,
    DateOnly? AllDayStartDate = null,
    DateOnly? AllDayEndDateExclusive = null,
    bool IsReminderOn = false,
    int? ReminderMinutesBeforeStart = null);

public sealed record NativeNoteMcpToolSuggestionListDto(
    int Total,
    IReadOnlyList<NativeNoteMcpToolSuggestionDto> Items,
    int Offset = 0,
    bool HasMore = false,
    int? NextOffset = null);

public sealed record NativeNoteMcpSuggestionExtractionDto(
    string Status,
    int AttemptCount,
    int SuggestionCount,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);

public sealed record NativeNoteMcpToolSuggestionExtractionDto(
    Guid SourceVersionId,
    string Status,
    int AttemptCount,
    int SuggestionCount,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);

/// <summary>
/// Admin-only aggregate view of native-note MCP write-identity capacity. It exposes no caller
/// request identifiers, only per-owner counts already protected by the admin role.
/// </summary>
public sealed record NativeNoteMcpCapacityStatusDto(
    int MaxIdentitiesPerOwner,
    int IdentityWarningThreshold,
    int MaxRetainedResponsesPerOwner,
    int RetainedResponseWarningThreshold,
    bool ManualInterventionRequired,
    string Hint,
    IReadOnlyList<NativeNoteMcpOwnerCapacityDto> Owners);

public sealed record NativeNoteMcpOwnerCapacityDto(
    Guid OwnerId,
    long IdentityCount,
    long RetainedResponseCount,
    bool IdentityWarning,
    bool RetainedResponseWarning);
