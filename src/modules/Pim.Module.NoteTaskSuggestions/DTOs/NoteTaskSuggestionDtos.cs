using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Pim.Core.Notes;

namespace Pim.Module.NoteTaskSuggestions.DTOs;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteTaskSuggestionStatusDto
{
    Draft,
    Confirmed,
    Dismissed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteTaskSuggestionKindDto
{
    Task,
    Event
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteTaskSuggestionExtractionStatusDto
{
    Queued,
    Running,
    Succeeded,
    Failed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteTaskSuggestionSourceKindDto
{
    TextModel,
    DerivedRecommendations
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteTaskSuggestionObjectStateDto
{
    Active,
    Completed,
    Cancelled,
    Deleted,
    Missing
}

public sealed record StartNoteTaskSuggestionExtractionRequest(
    Guid RequestId,
    Guid ExpectedUserId,
    Guid NoteId,
    Guid ArtifactId,
    Guid VersionId,
    [property: Required, MaxLength(64)] string ExpectedContentSha256,
    NoteDerivedGenerationConsent Consent,
    bool AcknowledgePossibleCharge);

public sealed record NoteTaskSuggestionExtractionDto(
    Guid Id,
    Guid RequestId,
    Guid NoteId,
    Guid ArtifactId,
    Guid VersionId,
    string SourceContentSha256,
    string SourceInputSha256,
    string SourceManifestSha256,
    Guid? SourceGenerationTaskId,
    Guid ModelProfileId,
    Guid ModelRevision,
    string ModelEndpoint,
    string PromptVersion,
    NoteTaskSuggestionExtractionStatusDto Status,
    Guid Revision,
    int AttemptCount,
    int SuggestionCount,
    Guid? AiCallLogId,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    NoteTaskSuggestionSourceKindDto SourceKind = NoteTaskSuggestionSourceKindDto.TextModel);

public sealed record NoteTaskSuggestionDerivedImportDto(
    Guid Id,
    Guid RequestId,
    Guid NoteId,
    Guid ArtifactId,
    Guid VersionId,
    string SourceContentSha256,
    string SourceInputSha256,
    string SourceManifestSha256,
    Guid? SourceGenerationTaskId,
    string PromptVersion,
    NoteTaskSuggestionExtractionStatusDto Status,
    Guid Revision,
    int AttemptCount,
    int SuggestionCount,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    NoteTaskSuggestionSourceKindDto SourceKind);

public sealed record ImportNoteDerivedRecommendationsRequest(
    Guid RequestId,
    Guid ExpectedUserId,
    Guid NoteId,
    Guid ArtifactId,
    Guid VersionId,
    [property: Required, MaxLength(64)] string ExpectedContentSha256);

public sealed record NoteTaskSuggestionDto(
    Guid Id,
    Guid ExtractionId,
    int Ordinal,
    Guid NoteId,
    Guid ArtifactId,
    Guid VersionId,
    string SourceContentSha256,
    string SourceInputSha256,
    string SourceManifestSha256,
    Guid? SourceGenerationTaskId,
    string Title,
    NoteTaskSuggestionKindDto Kind,
    string? Description,
    int Priority,
    DateTimeOffset? Due,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    string? TimeZoneId,
    Guid? TaskBookId,
    Guid? CalendarId,
    NoteTaskSuggestionStatusDto Status,
    Guid Revision,
    Guid? TaskId,
    Guid? EventId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ConfirmedAt,
    DateTimeOffset? DismissedAt,
    string? StableItemKey = null,
    string? SourceReference = null,
    string? Resolution = null,
    NoteTaskSuggestionLinkedObjectDto? LinkedObject = null,
    IReadOnlyList<NoteTaskSuggestionLinkDto>? LinkHistory = null,
    IReadOnlyList<NoteTaskSuggestionDuplicateCandidateDto>? PossibleDuplicates = null,
    string? ActionReference = null);

public sealed record NoteTaskSuggestionLinkedObjectDto(
    NoteTaskSuggestionObjectStateDto State,
    string? Title,
    string? Description,
    int? Priority,
    DateTimeOffset? Due,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    Guid? TaskBookId,
    Guid? CalendarId,
    DateTimeOffset? CompletedAt,
    string? TimeZoneId = null,
    bool? IsAllDay = null,
    string? Location = null);

public sealed record NoteTaskSuggestionDuplicateCandidateDto(
    Guid SuggestionId,
    Guid TargetId,
    NoteTaskSuggestionKindDto Kind,
    string Resolution,
    DateTimeOffset? ConfirmedAt,
    NoteTaskSuggestionLinkedObjectDto LinkedObject);

public sealed record NoteTaskSuggestionLinkCandidateDto(
    Guid TargetId,
    NoteTaskSuggestionKindDto Kind,
    NoteTaskSuggestionLinkedObjectDto LinkedObject);

public sealed record NoteTaskSuggestionLinkCandidateListDto(
    IReadOnlyList<NoteTaskSuggestionLinkCandidateDto> Items);

public sealed record NoteTaskSuggestionLinkDto(
    Guid TargetId,
    NoteTaskSuggestionKindDto Kind,
    string Resolution,
    bool IsCurrent,
    DateTimeOffset LinkedAt,
    DateTimeOffset? ReplacedAt);

public sealed record NoteTaskSuggestionListDto(
    int Total,
    IReadOnlyList<NoteTaskSuggestionDto> Items);

[JsonConverter(typeof(UpdateNoteTaskSuggestionRequestJsonConverter))]
public sealed record UpdateNoteTaskSuggestionRequest(
    Guid ExpectedRevision,
    [property: Required, MaxLength(255)] string Title,
    [property: MaxLength(20000)] string? Description,
    int Priority,
    DateTimeOffset? Due,
    Guid? TaskBookId,
    Guid? CalendarId,
    DateTimeOffset? Start = null,
    DateTimeOffset? End = null,
    [property: MaxLength(100)] string? TimeZoneId = null)
{
    /// <summary>
    /// Raw ISO-8601 text retained so a wall-clock value without an offset can be
    /// converted with the declared IANA time zone instead of the server's local zone.
    /// </summary>
    [JsonIgnore] public string? StartRaw { get; init; }

    [JsonIgnore] public string? EndRaw { get; init; }
}

public sealed record ConfirmNoteTaskSuggestionRequest(
    Guid RequestId,
    Guid ExpectedRevision,
    bool CreateSeparate = false);

public sealed record RecreateNoteTaskSuggestionRequest(
    Guid RequestId,
    Guid ExpectedRevision,
    Guid ExpectedPreviousTargetId);

public sealed record LinkExistingNoteTaskSuggestionRequest(
    Guid RequestId,
    Guid ExpectedRevision,
    Guid TargetId);

public sealed record DismissNoteTaskSuggestionRequest(
    Guid ExpectedRevision);
