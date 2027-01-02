using System.Text.Json.Serialization;
using Pim.Core.Ai;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

internal static class NoteDerivedLimits
{
    internal const string PlanVersion = "note-derived-v12";
    internal const long ApplicationRequestBodyCeilingBytes = 64L * 1024 * 1024;
    // Retained in /limits for older clients while the adaptive planner no longer uses them.
    internal const int LegacyMaxImages = 32;
    internal const int LegacyMaxImagesPerVisionCall = 4;
    internal const int LegacyMaxImageBytes = 4 * 1024 * 1024;
    internal const int LegacyMaxVisionCallBytes = 8 * 1024 * 1024;
    internal const int LegacyMaxVisionCalls = 8;
    // Server-side decode/render allocation ceiling, independent of provider/model pixel limits.
    internal const long MaxImageProcessingPixels = 24_000_000;
    internal const int MaxEvidenceCharsPerStep = 50_000;
    // 64 audio batches + 8 vision batches + record/analysis must stay admissible.
    internal const int MaxEvidenceSteps = 80;
    // Keep this aligned with AiTextCallService's actual SDK input limit.
    internal const int MaxSynthesisInputChars = 200_000;
    internal const int MaxDerivedContentCharacters = 1_000_000;

    internal static NoteDerivedLimitsDto Describe() => new(
        LegacyMaxImages, LegacyMaxImagesPerVisionCall, LegacyMaxImageBytes,
        LegacyMaxVisionCallBytes, LegacyMaxVisionCalls, MaxEvidenceCharsPerStep,
        MaxEvidenceSteps, MaxSynthesisInputChars, MaxDerivedContentCharacters,
        ApplicationRequestBodyCeilingBytes, VisionBudgetsAreModelSpecific: true,
        RequiresCalibratedTextTokenEstimator: true);
}

internal sealed record NoteDerivedTextInput(int Ordinal, Guid BlockId, string Text);

internal sealed record NoteDerivedTextRange(int BlockOrdinal, Guid BlockId, int Start, int Length,
    string Sha256);

internal sealed record NoteDerivedTranscriptSentenceInput(
    string Id, double StartSeconds, double EndSeconds, string Text,
    string? ModelSpeaker = null, string? SpeakerName = null, bool HasSpeakerOverride = false);

internal sealed record NoteDerivedTranscriptInput(
    int Ordinal,
    int AsrSegmentIndex,
    Guid RecordingId,
    int RecordingSegment,
    int ChunkIndex,
    int SourceFileIndex,
    string SourcePath,
    string SourceSha256,
    long SourceOffsetSamples,
    long Samples,
    string Text,
    Guid? LogId,
    Guid? EvidenceId = null,
    string? ReceiptKind = null,
    string? ProviderHandle = null,
    long RecordingOffsetSamples = 0,
    long TimelineOffsetSamples = 0,
    IReadOnlyList<NoteAsrSourceSpanDto>? SourceSpans = null,
    string? MachineText = null,
    IReadOnlyList<NoteDerivedTranscriptSentenceInput>? Sentences = null);

internal sealed record NoteDerivedImageInput(
    int Ordinal,
    int FileIndex,
    string Path,
    string Kind,
    string Sha256,
    long SizeBytes,
    string ContentType,
    string? BlockId,
    string? BeforeText = null,
    string? AfterText = null,
    string? InkRevisionSha256 = null)
{
    public int WidthPixels { get; init; }
    public int HeightPixels { get; init; }
    public string EncodedOrigin { get; init; } = "TopLeft";
    public IReadOnlyList<NoteDerivedImageView> Views { get; init; } = [];
    public NoteDerivedImageView? View { get; init; }
}

internal sealed record NoteDerivedImageView(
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

internal sealed record NoteDerivedAudioInput(
    int Ordinal,
    Guid RecordingId,
    int RecordingSegment,
    int ChunkIndex,
    int FileIndex,
    string Path,
    string SourceSha256,
    long SourceOffsetSamples,
    long Samples,
    long SizeBytes,
    string Name,
    long RecordingOffsetSamples = 0,
    long TimelineOffsetSamples = 0,
    IReadOnlyList<NoteAsrSourceSpanDto>? SourceSpans = null,
    string? Sha256 = null);

internal sealed record NoteDerivedInputSnapshot(
    Guid Owner,
    Guid NoteId,
    Guid SourceVersionId,
    Guid? AsrTaskId,
    Guid? AsrRevision,
    string InputSha256,
    string ManifestSha256,
    string NoteTitle,
    string NoteMarkdown,
    IReadOnlyList<NoteDerivedTextInput> TextBlocks,
    IReadOnlyList<NoteDerivedTranscriptInput> Transcripts,
    IReadOnlyList<NoteDerivedImageInput> Images,
    IReadOnlyList<NoteDerivedIssueDto> Issues)
{
    public IReadOnlyList<NoteDerivedAudioInput> Audio { get; init; } = [];
    public NoteOrganizationMode OrganizationMode { get; init; } = NoteOrganizationMode.Auto;
    public string OrganizationInstruction { get; init; } = string.Empty;
    public bool StructuredOutput { get; init; }
    public AiModelInputCapabilityDto? InputCapabilities { get; init; }
    public int? DocumentFileIndex { get; init; }
    public string? DocumentSha256 { get; init; }
}

internal sealed record NoteDerivedPlanStep(
    string Key,
    NoteDerivedStepKind Kind,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<NoteDerivedImageInput> Images,
    int InputCharacters,
    IReadOnlyList<NoteDerivedAudioInput>? Audio = null,
    IReadOnlyList<int>? TranscriptOrdinals = null,
    int MaxOutputCharacters = 0,
    IReadOnlyList<NoteDerivedTextRange>? TextRanges = null,
    bool SingleCall = false);

internal sealed record NoteDerivedPlan(
    string PlanVersion,
    NoteDerivedInputSnapshot Input,
    IReadOnlyList<NoteDerivedPlanStep> Steps,
    NoteDerivedCoverageDto InitialCoverage);

internal interface INoteDerivedPlanner
{
    NoteDerivedPlan Build(NoteDerivedInputSnapshot input);
}

internal sealed class NoteDerivedTaskState
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Owner { get; set; }
    public required StartNoteDerivedTaskRequest Request { get; set; }
    public required string Fingerprint { get; set; }
    public Guid NoteId { get; set; }
    public required string InputSha256 { get; set; }
    public required string ManifestSha256 { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool StopRequested { get; set; }
    public bool Blocked { get; set; }
    public bool AwaitingAsr { get; set; }
    public NoteDerivedPlan Plan { get; set; } = null!;
    public NoteDerivedCoverageDto Coverage { get; set; } = EmptyCoverage();
    public List<NoteDerivedIssueDto> Issues { get; set; } = [];
    public Dictionary<Guid, string> Retries { get; set; } = [];
    public List<NoteDerivedStepState> Steps { get; set; } = [];
    public Guid CompleteRecordArtifactId { get; set; }
    public Guid IndependentAnalysisArtifactId { get; set; }

    internal static NoteDerivedCoverageDto EmptyCoverage(IReadOnlyList<NoteDerivedIssueDto>? issues = null) =>
        new(0, 0, 0, 0, 0, 0, 0, 0, 0, false, issues ?? []);
}

internal sealed class NoteDerivedStepState
{
    public required string Key { get; set; }
    public NoteDerivedStepKind Kind { get; set; }
    public IReadOnlyList<string> DependsOn { get; set; } = [];
    public IReadOnlyList<NoteDerivedImageInput> Images { get; set; } = [];
    public IReadOnlyList<NoteDerivedAudioInput> Audio { get; set; } = [];
    public IReadOnlyList<NoteDerivedTextRange> TextRanges { get; set; } = [];
    public IReadOnlyList<int> TranscriptOrdinals { get; set; } = [];
    public int MaxOutputCharacters { get; set; }
    public bool SingleCall { get; set; }
    public int InputCharacters { get; set; }
    public List<NoteDerivedAttemptState> Attempts { get; set; } = [new()];
    [JsonIgnore]
    public NoteDerivedAttemptState Current => Attempts[^1];
}

internal sealed class NoteDerivedAttemptState
{
    public Guid RequestId { get; set; } = Guid.NewGuid();
    public Guid? LogId { get; set; }
    public string Status { get; set; } = "Queued";
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ResultSha256 { get; set; }
}

internal sealed class NoteDerivedArtifactState
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Owner { get; set; }
    public Guid ArtifactId { get; set; }
    public Guid NoteId { get; set; }
    public NoteDerivedArtifactKind Kind { get; set; }
    public Guid HeadRevision { get; set; } = Guid.NewGuid();
    public Guid? HeadVersionId { get; set; }
    // Set only by a shared-history operation that successfully moved the head. Older
    // artifact files omit this optional field and therefore remain readable.
    public Guid? HeadOperationId { get; set; }
    public Guid? ModelBaselineVersionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class NoteDerivedVersionState
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Owner { get; set; }
    public Guid ArtifactId { get; set; }
    public Guid NoteId { get; set; }
    public NoteDerivedArtifactKind Kind { get; set; }
    public Guid VersionId { get; set; }
    public NoteDerivedVersionAuthor Author { get; set; }
    public required string IdempotencyHash { get; set; }
    public Guid? ParentVersionId { get; set; }
    public Guid? ObservedHeadVersionId { get; set; }
    public Guid? SourceCompleteRecordVersionId { get; set; }
    public Guid SourceVersionId { get; set; }
    public Guid? GenerationTaskId { get; set; }
    public required string ContentMarkdown { get; set; }
    public string? TitleSuggestion { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<NoteDerivedOverviewModuleDto> OverviewModules { get; set; } = [];
    public string? OverviewHeadline { get; set; }
    public string? OverviewIntroduction { get; set; }
    public string? OverviewFingerprint { get; set; }
    public List<NoteDerivedTaskSuggestionDraft>? Recommendations { get; set; }
    public required string ContentSha256 { get; set; }
    public required string InputSha256 { get; set; }
    public required string ManifestSha256 { get; set; }
    public required string PlanVersion { get; set; }
    public required string PromptVersion { get; set; }
    public Guid? AiCallLogId { get; set; }
    public Guid? ModelProfileId { get; set; }
    public Guid? ModelRevision { get; set; }
    public string? ModelEndpoint { get; set; }
    public NoteDerivedCoverageDto? Coverage { get; set; }
    public bool HasConflict { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed record NoteDerivedVersionDraft(
    Guid VersionId,
    NoteDerivedArtifactKind Kind,
    Guid? ParentVersionId,
    Guid? SourceCompleteRecordVersionId,
    Guid SourceVersionId,
    Guid? GenerationTaskId,
    string ContentMarkdown,
    string InputSha256,
    string ManifestSha256,
    string PlanVersion,
    string PromptVersion,
    Guid? AiCallLogId,
    Guid? ModelProfileId,
    Guid? ModelRevision,
    string? ModelEndpoint,
    NoteDerivedCoverageDto? Coverage)
{
    public string? TitleSuggestion { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyList<NoteDerivedOverviewModuleDto> OverviewModules { get; init; } = [];
    public string? OverviewHeadline { get; init; }
    public string? OverviewIntroduction { get; init; }
    public IReadOnlyList<NoteDerivedTaskSuggestionDraft>? Recommendations { get; init; }
}

internal sealed record NoteDerivedManualRevisionDraft(
    Guid VersionId,
    Guid? ParentVersionId,
    Guid? ObservedHeadVersionId,
    Guid SourceVersionId,
    string ContentMarkdown,
    string InputSha256,
    string ManifestSha256,
    string PlanVersion,
    bool HasConflict);
