using System.ComponentModel.DataAnnotations;

namespace Pim.Core.Notes;

public sealed record BeginNoteMaterialUploadRequest(
    Guid VersionId,
    Guid NoteId,
    Guid? BaseVersionId,
    [property: Required, MaxLength(8_388_608)] string InputJson,
    [property: Required, MaxLength(8_388_608)] string ManifestJson,
    bool StorageConsent);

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
    IReadOnlyList<NoteMaterialUploadFileDto> Files);

public sealed record NoteMaterialVersionDto(
    NoteMaterialUploadDto Upload,
    string InputJson,
    string ManifestJson);

public sealed record NoteMaterialReceiptFileDto(
    int Index,
    string Path,
    string Kind,
    string Sha256,
    long SizeBytes,
    int PartCount,
    int CompleteParts,
    bool Complete);

public sealed record NoteMaterialConflictReceiptDto(
    Guid VersionId,
    // This is the immutable baseline, not the note head. The actual current version is
    // CurrentVersionId on the enclosing receipt.
    Guid? BaseVersionId,
    DateTimeOffset SavedAt,
    // Readable means this version's fixed bundle can be independently restored:
    // every declared part exists, has the expected length, and its SHA-256 verifies.
    bool Readable,
    string? InputSha256,
    string? ManifestSha256,
    int FileCount,
    long TotalBytes,
    IReadOnlyList<NoteMaterialReceiptFileDto> Files);

public sealed record NoteMaterialCleanupDto(
    bool Eligible,
    string State,
    IReadOnlyList<string> RetainReasons);

public sealed record NoteMaterialReceiptDto(
    Guid NoteId,
    Guid VersionId,
    // Immutable input baseline for this version; not the note head.
    Guid? BaseVersionId,
    // Actual note head in the same ledger snapshot. For a Conflict candidate, callers must
    // read this Uploaded version's own receipt before claiming both versions are recoverable.
    Guid? CurrentVersionId,
    string Phase,
    // Per-version material completeness. A Conflict candidate's Complete value proves only
    // the queried candidate; both-version recovery also requires receipt(CurrentVersionId).Complete.
    bool Complete,
    bool IsCurrent,
    bool HasConflict,
    DateTimeOffset SavedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset VerifiedAt,
    string InputSha256,
    string ManifestSha256,
    int FileCount,
    long TotalBytes,
    IReadOnlyList<NoteMaterialReceiptFileDto> Files,
    // Other unresolved Conflict candidates in this note. The actual current Uploaded version
    // is not included here.
    IReadOnlyList<NoteMaterialConflictReceiptDto> Conflicts,
    NoteMaterialCleanupDto Cleanup);

public sealed record PromoteNoteMaterialVersionRequest(Guid? ExpectedCurrentVersionId);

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
    DateTimeOffset LastModifiedAt,
    NativeNoteRecordingSummaryDto Audio,
    NativeNoteProcessingSummaryDto Processing);

public sealed record NativeNotePageDto(int Total, int Offset, IReadOnlyList<NativeNoteSummaryDto> Items);
