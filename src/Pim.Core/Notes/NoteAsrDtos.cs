using Pim.Core.Ai;

namespace Pim.Core.Notes;

public sealed record StartNoteAsrRequest(Guid TaskId, Guid ExpectedUserId, Guid VersionId,
    AiAsrDestinationConsent? Consent, string Language = "auto", NoteAsrRouteConsent? Route = null,
    Guid? ParentTaskId = null, string? ReprocessReason = null);

public sealed record RetryNoteAsrRequest(Guid RetryId, Guid ExpectedUserId, Guid ExpectedRevision,
    IReadOnlyList<int> SegmentIndexes, AiAsrDestinationConsent? Consent, bool AcknowledgePossibleDuplicateCharge,
    NoteAsrRouteConsent? Route = null);

public sealed record NoteAsrSegmentDispositionRequest(Guid OperationId, Guid ExpectedUserId,
    Guid ExpectedRevision);

public sealed record NoteAsrSegmentTranscriptRequest(Guid OperationId, Guid ExpectedUserId,
    Guid ExpectedRevision, string Transcript, Guid? EditSessionId = null);

public sealed record NoteAsrSegmentSentenceRequest(Guid OperationId, Guid ExpectedUserId,
    Guid ExpectedRevision, string Text, Guid? EditSessionId = null);

public sealed record NoteAsrTranscriptEditSessionRequest(Guid OperationId, Guid ExpectedUserId,
    Guid ExpectedRevision, Guid SessionId);

public sealed record NoteAsrTranscriptHistoryOperationRequest(Guid OperationId, Guid ExpectedUserId,
    Guid ExpectedHistoryRevision);

public sealed record NoteAsrTranscriptHistoryDto(Guid Revision, bool CanUndo, bool CanRedo,
    Guid? ConfirmedOperationId = null);

public sealed record NoteAsrSpeakerAssignmentRequest(Guid OperationId, Guid ExpectedUserId,
    Guid ExpectedRevision, Guid ExpectedSpeakerRevision, Guid? SpeakerId = null, string? Name = null,
    bool ApplyToMatchingModelSpeaker = false, bool RestoreModelSpeaker = false);

public sealed record NoteAsrSpeakerRenameRequest(Guid OperationId, Guid ExpectedUserId,
    Guid ExpectedRevision, Guid ExpectedSpeakerRevision, string Name);

public sealed record NoteAsrSpeakerMergeRequest(Guid OperationId, Guid ExpectedUserId,
    Guid ExpectedRevision, Guid ExpectedSpeakerRevision, Guid TargetSpeakerId);

public sealed record NoteAsrSegmentResultRequest(Guid OperationId, Guid ExpectedUserId,
    Guid ExpectedRevision, string Choice);

public sealed record NoteAsrTaskDto(Guid TaskId, Guid Revision, Guid NoteId, Guid VersionId,
    string InputSha256, string ManifestSha256, string Phase, string Language,
    AiAsrDestinationConsent? Destination, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    int TotalSegments, int CompletedSegments, int FailedSegments, long TotalSamples, long CompletedSamples,
    int SampleRate, bool StopRequested, bool IsCanonicalInitial,
    bool BackgroundProcessingAvailable = false,
    string? Route = null, Guid? AttemptId = null, Guid RouteConfigRevision = default,
    string RouteConsentVersion = "", string? ExecutionMode = null,
    Guid? CanonicalInitialTaskId = null, int NoContentSegments = 0, int? SourceSegmentIndex = null);

public sealed record NoteAsrAttemptDto(Guid RequestId, Guid? LogId, string Status, string? ErrorMessage,
    Guid? EvidenceId = null, string? ReceiptKind = null, string? ProviderHandle = null,
    string? ProviderAudioSha256 = null, string? DecoderVersion = null, string? ProviderAudioFormat = null);

public sealed record NoteAsrSegmentDto(int Index, Guid RecordingId, int RecordingSegment, int ChunkIndex,
    int SourceFileIndex, string SourcePath, string SourceSha256, long SourceOffsetSamples,
    long RecordingOffsetSamples, long TimelineOffsetSamples, long Samples, string Status,
    string? Transcript, IReadOnlyList<NoteAsrAttemptDto> Attempts, Guid? EvidenceId = null,
    string? ReceiptKind = null, string? ProviderHandle = null, string? CoverageJson = null,
    IReadOnlyList<NoteAsrSourceSpanDto>? SourceSpans = null, string? ProviderAudioSha256 = null,
    string? DecoderVersion = null, string? ProviderAudioFormat = null,
    bool TranscriptManuallyModified = false, string? PendingTranscript = null,
    bool NoContentMarked = false, bool HasPreviousTranscript = false,
    Guid? RetranscriptionTaskId = null, string? RetranscriptionStatus = null,
    string? RetranscriptionError = null, bool AwaitingExplicitRetranscription = false,
    AiAsrDestinationConsent? AdoptedDestination = null, string? AdoptedExecutionMode = null,
    string? AdoptedRoute = null, IReadOnlyList<NoteAsrTranscriptSentenceDto>? Sentences = null,
    string? SentenceTimelineIssue = null, bool SentenceTimelineHasGaps = false,
    bool SentenceTimelineHasOverlaps = false, IReadOnlyList<NoteAsrSpeakerDto>? Speakers = null,
    bool TranscriptManuallyCleared = false,
    IReadOnlyList<NoteAsrTranscriptSentenceDto>? PendingSentences = null,
    bool TranscriptEditing = false, string? PendingSentenceTimelineIssue = null,
    bool PendingSentenceTimelineHasGaps = false, bool PendingSentenceTimelineHasOverlaps = false,
    string? TranscriptResultIdentity = null);

public sealed record NoteAsrTranscriptSentenceDto(string Id, int Ordinal, double StartSeconds,
    double EndSeconds, string Text, string? ModelSpeaker = null, Guid? SpeakerId = null,
    string? SpeakerName = null, bool TimestampEstimated = true, Guid? SourceRequestId = null,
    bool HasSpeakerOverride = false);

public sealed record NoteAsrSpeakerDto(Guid SpeakerId, string Name, int SentenceCount);

public sealed record NoteAsrSpeakersDto(Guid Revision, IReadOnlyList<NoteAsrSpeakerDto> Items);

public sealed record NoteAsrTranscriptExportResult(NoteAsrTranscriptExportDto Transcript, string Markdown);

public sealed record NoteAsrTranscriptExportDto(int SchemaVersion, Guid NoteId, Guid VersionId,
    Guid? TaskId, int SampleRate, string TimeBasis,
    IReadOnlyList<NoteAsrTranscriptExportSpeakerDto> Speakers,
    IReadOnlyList<NoteAsrTranscriptExportSegmentDto> Segments);

public sealed record NoteAsrTranscriptExportSpeakerDto(Guid SpeakerId, string Name);

public sealed record NoteAsrTranscriptExportSegmentDto(int Index, Guid RecordingId,
    long RecordingOffsetSamples, long TimelineOffsetSamples, long Samples, string Status,
    string? Transcript, bool TranscriptManuallyModified, bool TranscriptManuallyCleared,
    string? SentenceTimelineIssue, bool SentenceTimelineHasGaps, bool SentenceTimelineHasOverlaps,
    IReadOnlyList<NoteAsrSourceSpanDto> SourceSpans,
    IReadOnlyList<NoteAsrTranscriptExportSentenceDto> Sentences);

public sealed record NoteAsrTranscriptExportSentenceDto(string Id, int Ordinal,
    long RecordingStartSamplesEstimate, long RecordingEndSamplesEstimate, string Text,
    string? ModelSpeaker, Guid? SpeakerId, string? SpeakerName, string SpeakerSource,
    Guid? SourceRequestId, bool HasSpeakerOverride);

public sealed record NoteAsrSourceSpanDto(int RecordingSegment, int ChunkIndex, int SourceFileIndex,
    string SourcePath, string SourceSha256, string SourceFormat, long SourceOffsetSamples,
    long StepOffsetSamples, long RecordingOffsetSamples, long TimelineOffsetSamples, long Samples,
    string? Codec = null, string? Container = null, int? SampleRateHz = null, int? Channels = null,
    int? BitrateBps = null, string? EncoderVersion = null, int? PreSkip48kSamples = null,
    long? GranulePosition48kSamples = null, int? TailPadding48kSamples = null);

public sealed record NoteAsrSegmentsDto(int Total, int Offset, IReadOnlyList<NoteAsrSegmentDto> Items);

public sealed record NoteAsrSourceDto(Guid NoteId, Guid VersionId, string Title, DateTimeOffset CreatedAt,
    bool IsCurrent, bool HasConflict, int Recordings, long TotalSamples, int SampleRate, string Phase,
    string? FailureReason = null, DateTimeOffset? FailedAt = null);
public sealed record NoteAsrSourcesDto(int Total, int Offset, IReadOnlyList<NoteAsrSourceDto> Items);
public sealed record NoteAsrSourcesSnapshotDto(int Total, int Offset, IReadOnlyList<NoteAsrSourceDto> Items,
    string SnapshotId);

public sealed record NoteAsrDestinationDto(Guid ModelId, Guid ModelRevision, string DisplayName, string Model,
    string Endpoint, string PresetId, string PresetVersion, IReadOnlyList<string> Languages,
    bool BackgroundProcessingAvailable);

public sealed record NoteAsrDestinationsDto(int Total, IReadOnlyList<NoteAsrDestinationDto> Items);
