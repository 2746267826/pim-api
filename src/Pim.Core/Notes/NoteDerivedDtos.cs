using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Pim.Core.Notes;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteDerivedArtifactKind
{
    CompleteRecord,
    IndependentAnalysis
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteDerivedVersionAuthor
{
    Model,
    User
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteDerivedStepKind
{
    ImageEvidence,
    AudioBatchEvidence,
    TextEvidence,
    RecordSynthesis,
    AnalysisSynthesis
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteDerivedStepDisplayKind
{
    ImageEvidence,
    TextEvidence,
    RecordSynthesis,
    AnalysisSynthesis
}

public sealed record NoteDerivedGenerationConsent(
    Guid ModelId,
    Guid ModelRevision,
    string Endpoint,
    bool Confirmed);

public sealed record NoteDerivedOrganizationConfiguration(
    NoteOrganizationMode Mode,
    string Instruction);

public sealed record StartNoteDerivedTaskRequest(
    Guid TaskId,
    Guid ExpectedUserId,
    Guid VersionId,
    Guid? AsrTaskId,
    NoteDerivedGenerationConsent Consent,
    NoteDerivedOrganizationConfiguration? Organization = null);

public sealed record RetryNoteDerivedTaskRequest(
    Guid RetryId,
    Guid ExpectedUserId,
    Guid ExpectedRevision,
    IReadOnlyList<string> StepKeys,
    NoteDerivedGenerationConsent Consent,
    bool AcknowledgePossibleDuplicateCharge);

public sealed record NoteDerivedLimitsDto(
    int MaxImages,
    int MaxImagesPerVisionCall,
    int MaxImageBytes,
    int MaxVisionCallBytes,
    int MaxVisionCalls,
    int MaxEvidenceCharsPerStep,
    int MaxEvidenceSteps,
    int MaxSynthesisInputChars,
    int MaxDerivedContentCharacters,
    long ApplicationRequestBodyCeilingBytes,
    bool VisionBudgetsAreModelSpecific,
    bool RequiresCalibratedTextTokenEstimator);

public sealed record NoteDerivedIssueDto(
    string Code,
    string Message,
    string? SourcePath = null,
    string? BlockId = null,
    string? StepKey = null);

public sealed record NoteDerivedCoverageDto(
    int TextBlocks,
    int TranscriptSegments,
    int CompletedTranscriptSegments,
    int Photos,
    int CompletedPhotos,
    int InkPreviews,
    int CompletedInkPreviews,
    int VisionBatches,
    int CompletedVisionBatches,
    bool Complete,
    IReadOnlyList<NoteDerivedIssueDto> Issues);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteDerivedSourceKind
{
    TextBlock,
    DocumentMarkdown,
    TranscriptSegment,
    Photo,
    InkPreview,
    AudioSegment
}

public sealed record NoteDerivedReceiptBindingDto(
    string Stage,
    string? StepKey,
    Guid? RequestId,
    Guid? AiCallLogId,
    Guid? EvidenceId,
    string Status,
    string? ExpectedSourceObjectType,
    string? ExpectedSourceObjectId,
    string? ObservedSourceObjectType,
    string? ObservedSourceObjectId,
    string? ExpectedInputSha256,
    string? InputSha256,
    string? ExpectedOutputSha256,
    string? OutputSha256,
    bool Verified);

public sealed record NoteDerivedStepReceiptDto(
    string StepKey,
    NoteDerivedStepDisplayKind Kind,
    string Status,
    Guid? RequestId,
    Guid? AiCallLogId,
    Guid? EvidenceId,
    NoteDerivedReceiptBindingDto? Binding,
    IReadOnlyList<NoteDerivedIssueDto> Issues);

public sealed record NoteDerivedSourceReceiptDto(
    string SourceId,
    NoteDerivedSourceKind Kind,
    int Ordinal,
    Guid? BlockId,
    string? SourcePath,
    string? SourceSha256,
    string? TextSha256,
    long? SizeBytes,
    int? TextCharacters,
    string? AsrReceiptKind,
    string Status,
    IReadOnlyList<NoteDerivedReceiptBindingDto> Bindings,
    IReadOnlyList<NoteDerivedIssueDto> Issues,
    IReadOnlyList<NoteDerivedImageViewReceiptDto>? ImageViews = null,
    string? ContentType = null,
    string? EncodedOrigin = null,
    string? BeforeText = null,
    string? AfterText = null);

public sealed record NoteDerivedImageViewReceiptDto(
    string ViewId,
    string Kind,
    int RegionX,
    int RegionY,
    int RegionWidth,
    int RegionHeight,
    int WidthPixels,
    int HeightPixels,
    string ContentType,
    long SizeBytes,
    string Sha256,
    string ImageTokenEstimatorId,
    long EstimatedImageTokens,
    string SourceSha256 = "",
    string? InkRevisionSha256 = null,
    string AdapterPolicyRevision = "");

public sealed record NoteDerivedBatchReceiptDto(
    string StepKey,
    string Status,
    IReadOnlyList<string> SourceIds,
    int PlannedImages,
    int ActualImages,
    NoteDerivedReceiptBindingDto? Binding,
    IReadOnlyList<NoteDerivedIssueDto> Issues,
    string? ImageTokenEstimatorId = null,
    long? EstimatedImageTokens = null,
    int? ProviderPromptTokens = null,
    int? ProviderCompletionTokens = null,
    int? ProviderTotalTokens = null,
    long? ProviderRequestBodyBytes = null,
    string? ProviderRequestBodySha256 = null);

public sealed record NoteDerivedTaskReceiptDto(
    Guid TaskId,
    Guid NoteId,
    Guid SourceVersionId,
    Guid? AsrTaskId,
    string InputSha256,
    string ManifestSha256,
    string Phase,
    bool Complete,
    IReadOnlyList<NoteDerivedStepReceiptDto> Steps,
    IReadOnlyList<NoteDerivedSourceReceiptDto> Sources,
    IReadOnlyList<NoteDerivedBatchReceiptDto> Batches,
    IReadOnlyList<NoteDerivedIssueDto> Issues);

public sealed record NoteDerivedArtifactRefDto(
    Guid ArtifactId,
    NoteDerivedArtifactKind Kind,
    Guid? HeadVersionId);

public sealed record NoteDerivedAttemptDto(
    Guid RequestId,
    Guid? LogId,
    string Status,
    string? ErrorCode,
    string? ErrorMessage);

public sealed record NoteDerivedStepDto(
    string Key,
    NoteDerivedStepDisplayKind Kind,
    string Status,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<NoteDerivedAttemptDto> Attempts);

public sealed record NoteDerivedStepsDto(
    int Total,
    int Offset,
    IReadOnlyList<NoteDerivedStepDto> Items);

public sealed record NoteDerivedTaskDto(
    Guid TaskId,
    Guid Revision,
    Guid NoteId,
    Guid SourceVersionId,
    Guid? AsrTaskId,
    Guid? AsrRevision,
    string InputSha256,
    string ManifestSha256,
    string Phase,
    NoteDerivedGenerationConsent Destination,
    NoteDerivedCoverageDto Coverage,
    IReadOnlyList<NoteDerivedArtifactRefDto> Artifacts,
    IReadOnlyList<NoteDerivedIssueDto> Issues,
    IReadOnlyList<NoteDerivedStepDto> Steps,
    string PlanVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool StopRequested,
    bool IsCanonicalInitial,
    bool BackgroundProcessingAvailable = false,
    bool AwaitingAsr = false,
    Guid? CanonicalInitialTaskId = null,
    NoteOrganizationMode OrganizationMode = NoteOrganizationMode.Auto);

public sealed record NoteDerivedVersionSummaryDto(
    Guid VersionId,
    NoteDerivedVersionAuthor Author,
    Guid SourceVersionId,
    Guid? ParentVersionId,
    Guid? SourceCompleteRecordVersionId,
    Guid? GenerationTaskId,
    string ContentSha256,
    bool HasConflict,
    DateTimeOffset CreatedAt,
    bool IsHead);

public sealed record NoteDerivedOverviewModuleDto(
    string Key,
    string Kind,
    string Title,
    string ContentMarkdown);

public sealed record NoteDerivedArtifactDto(
    Guid ArtifactId,
    Guid NoteId,
    NoteDerivedArtifactKind Kind,
    Guid Revision,
    Guid? HeadVersionId,
    IReadOnlyList<NoteDerivedVersionSummaryDto> Versions);

public sealed record NoteDerivedVersionDto(
    Guid VersionId,
    Guid ArtifactId,
    NoteDerivedArtifactKind Kind,
    NoteDerivedVersionAuthor Author,
    Guid? ParentVersionId,
    Guid? ObservedHeadVersionId,
    Guid? SourceCompleteRecordVersionId,
    Guid SourceVersionId,
    Guid? GenerationTaskId,
    string ContentMarkdown,
    string ContentSha256,
    string InputSha256,
    string ManifestSha256,
    string PlanVersion,
    string PromptVersion,
    Guid? AiCallLogId,
    Guid? ModelProfileId,
    Guid? ModelRevision,
    string? ModelEndpoint,
    NoteDerivedCoverageDto? Coverage,
    bool HasConflict,
    DateTimeOffset CreatedAt,
    bool IsHead,
    string? TitleSuggestion = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<NoteDerivedOverviewModuleDto>? OverviewModules = null,
    string? OverviewHeadline = null,
    string? OverviewIntroduction = null,
    IReadOnlyList<NoteDerivedTaskSuggestionDraft>? Recommendations = null);

public sealed record NoteDerivedMutationDto(
    NoteDerivedArtifactDto Artifact,
    Guid VersionId,
    bool HasConflict,
    bool IsHead);

public sealed record SaveNoteDerivedManualRevisionRequest(
    Guid RevisionId,
    Guid ExpectedHeadRevision,
    Guid? ExpectedHeadVersionId,
    [property: Required, MaxLength(1_000_000)] string ContentMarkdown,
    IReadOnlyList<NoteDerivedOverviewModuleDto>? OverviewModules = null,
    [property: MaxLength(200)] string? OverviewHeadline = null,
    [property: MaxLength(4_000)] string? OverviewIntroduction = null,
    Guid? EditSessionId = null);

public sealed record SelectNoteDerivedVersionRequest(
    Guid ExpectedHeadRevision,
    Guid VersionId);

public sealed record NoteDerivedDestinationDto(
    Guid ModelId,
    Guid ModelRevision,
    string DisplayName,
    string Model,
    string Endpoint,
    IReadOnlyList<string> Capabilities,
    bool BackgroundProcessingAvailable,
    Pim.Core.Ai.AiModelInputCapabilityDto? InputCapabilities = null);

public sealed record NoteDerivedDestinationsDto(
    int Total,
    IReadOnlyList<NoteDerivedDestinationDto> Items,
    Guid? DefaultModelId = null,
    Pim.Core.Ai.AiPurpose? Purpose = null);
