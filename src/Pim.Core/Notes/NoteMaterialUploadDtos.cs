using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Pim.Core.Notes;

public sealed record BeginNoteMaterialUploadRequest(
    Guid VersionId,
    Guid NoteId,
    Guid? BaseVersionId,
    [property: Required, MaxLength(8_388_608)] string InputJson,
    [property: Required, MaxLength(8_388_608)] string ManifestJson,
    bool StorageConsent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? FolderId = null);

public sealed record NoteMaterialUploadLimitsDto(
    int PartSizeBytes,
    int MaxMetadataCharacters,
    long MaxVersionBytes,
    long MaxUserReservedBytes,
    int MaxFiles,
    int MaxPendingVersions,
    int MaxVersionsPerUser,
    int UploadExpiryHours);

public sealed record NoteMaterialUploadFileDto(
    int Index,
    string Path,
    string Kind,
    string Sha256,
    long SizeBytes,
    int PartCount,
    IReadOnlyList<int> UploadedParts);

public sealed record NoteMaterialUploadDto(
    Guid VersionId,
    Guid NoteId,
    Guid? BaseVersionId,
    Guid? CurrentVersionId,
    string Phase,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    bool IsCurrent,
    bool HasConflict,
    NoteMaterialUploadLimitsDto Limits,
    IReadOnlyList<NoteMaterialUploadFileDto> Files)
{
    /// <summary>
    /// Server-resolved note-content edit clock. Null means the server cannot prove
    /// an edit time; clients must not substitute the upload/package timestamp.
    /// </summary>
    public DateTimeOffset? LastModifiedAt { get; init; }

    /// <summary>Sanitized short reason supplied when an incomplete upload was stopped.</summary>
    public string? FailureReason { get; init; }

    /// <summary>Server time at which the incomplete upload entered Failed.</summary>
    public DateTimeOffset? FailedAt { get; init; }
}

public sealed record NoteMaterialVersionDto(
    NoteMaterialUploadDto Upload,
    string InputJson,
    string ManifestJson);

public sealed record PromoteNoteMaterialVersionRequest(Guid? ExpectedCurrentVersionId, Guid OperationId = default);

public sealed record ResolveNoteMaterialConflictRequest(Guid ExpectedCurrentVersionId, Guid OperationId = default);

public sealed record CloneNoteMaterialVersionRequest(
    Guid? ExpectedCurrentVersionId,
    BeginNoteMaterialUploadRequest Material);

public sealed record NativeNoteRecordingSummaryDto(
    int RecordingCount,
    long TotalSamples,
    int SampleRate,
    long TotalDurationMilliseconds);

public sealed record NativeNoteProcessingSummaryDto(
    string UploadPhase,
    DateTimeOffset UploadCreatedAt,
    NoteProcessingState State,
    NoteProcessingChainState TranscriptionState,
    NoteProcessingChainState OrganizationState,
    DateTimeOffset? TranscriptionUpdatedAt,
    DateTimeOffset? OrganizationUpdatedAt);

public sealed record NativeNoteSummaryDto(
    Guid NoteId,
    string Title,
    Guid CurrentVersionId,
    bool HasConflict,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastModifiedAt,
    NativeNoteRecordingSummaryDto Audio,
    NativeNoteProcessingSummaryDto Processing,
    bool IsPinned = false,
    bool IsFavorite = false);

public sealed record NativeNotePageDto(int Total, int Offset, IReadOnlyList<NativeNoteSummaryDto> Items,
    string? NextCursor = null);
