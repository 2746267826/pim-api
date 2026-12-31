using System.Text.Json.Serialization;
using Pim.Core.Notes;

namespace Pim.Core.Modules;

public interface ISearchProvider
{
    string Domain { get; }
    Task<SearchProviderResponse> SearchAsync(SearchProviderQuery query, CancellationToken ct);
}

public sealed record SearchProviderQuery(
    string RawQuery,
    IReadOnlyList<string> Terms,
    SearchMatchMode Match,
    IReadOnlySet<string>? NoteFields = null,
    Guid? SearchIndexId = null);

public enum SearchMatchMode
{
    All,
    Any
}

public enum SearchSort
{
    Relevance,
    RecentEdited,
    RecentCreated
}

public interface ISearchIndexProvider
{
    string Domain { get; }
    Task<IReadOnlyList<SearchIndexDocument>> BuildIndexAsync(Guid ownerId, CancellationToken ct);
}

public sealed record SearchProviderResponse(
    string Domain,
    int Total,
    IReadOnlyList<SearchResult> Items,
    Guid? SearchIndexId = null,
    SearchGroupFailure? Failure = null);

public record SearchResult(
    string ModuleName,
    string Type,
    string Id,
    string Title,
    string Snippet,
    string Url,
    string Domain = "",
    double Score = 0,
    IReadOnlyList<string>? MatchedFields = null,
    IReadOnlyList<SearchFieldLocation>? FieldLocations = null,
    SearchEventOccurrence? EventOccurrence = null,
    string SourceState = "server",
    DateTimeOffset? UpdatedAt = null,
    DateTimeOffset? CreatedAt = null,
    string? SortKey = null,
    bool HasConflict = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsPinned = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsFavorite = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<NativeNoteFolderPathSegmentDto>? FolderPath = null,
    SearchGroupFailure? Failure = null
);

public sealed record SearchFieldLocation(
    string Field,
    string Label,
    int? Index = null,
    string? SourceId = null,
    string? Excerpt = null,
    Guid? VersionId = null,
    Guid? TaskId = null,
    int? SegmentIndex = null,
    Guid? EvidenceId = null,
    bool Pending = false
);

public sealed record SearchEventOccurrence(
    Guid EventId,
    string? RecurrenceId,
    Guid? SeriesMasterId,
    DateTimeOffset StartsAt
);

public sealed record SearchGroup(
    string Domain,
    string Label,
    int TotalCount,
    IReadOnlyList<SearchResult> Items,
    SearchGroupFailure? Failure = null
);

public sealed record SearchGroupFailure(
    string Code,
    string Message,
    string CorrelationId,
    bool Retryable
);

public sealed record GlobalSearchResult(
    IReadOnlyList<SearchResult> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages,
    string Query,
    string Scope,
    string Match,
    string Sort,
    IReadOnlyList<SearchGroup> Groups,
    DateTimeOffset GeneratedAt,
    string NoteFields = "all",
    string? ResultSetRevision = null,
    int? RetainedThroughPage = null
);

public sealed record SearchIndexField(
    string Name,
    string Label,
    string Text,
    double Score,
    int? Index = null,
    string? SourceId = null,
    Guid? VersionId = null,
    Guid? TaskId = null,
    int? SegmentIndex = null,
    Guid? EvidenceId = null,
    bool Pending = false);

public sealed record SearchIndexDocument(
    string DocumentId,
    string ObjectId,
    string Domain,
    string ModuleName,
    string Type,
    string Title,
    string Url,
    IReadOnlyList<SearchIndexField> Fields,
    DateTimeOffset? UpdatedAt = null,
    DateTimeOffset? CreatedAt = null,
    SearchEventOccurrence? EventOccurrence = null,
    bool IsCurrent = true,
    bool HasConflict = false,
    bool? IsPinned = null,
    bool? IsFavorite = null,
    IReadOnlyList<NativeNoteFolderPathSegmentDto>? FolderPath = null);

public sealed record SearchIndexStatus(
    string Domain,
    string State,
    bool HasUsableIndex,
    Guid? SearchIndexId,
    Guid? RunningSearchIndexId,
    string? Mode,
    int Attempt,
    string? RequestId,
    string? CorrelationId,
    DateTimeOffset? StartedAt,
    DateTimeOffset? LastSucceededAt,
    DateTimeOffset? LastFailedAt,
    string? ErrorCode,
    string? ErrorMessage,
    int AffectedCount);

public sealed record SearchStatusResult(
    string Component,
    IReadOnlyList<SearchIndexStatus> Domains,
    DateTimeOffset GeneratedAt);

public sealed record SearchReindexRequest(string Domain, string Mode);

public sealed record SearchReindexDomainResult(
    string Domain,
    string Mode,
    bool Succeeded,
    Guid? SearchIndexId,
    int Attempt,
    int AffectedCount,
    string? ErrorCode,
    string? ErrorMessage,
    string RequestId,
    string CorrelationId,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt);

public sealed record SearchReindexResult(
    IReadOnlyList<SearchReindexDomainResult> Domains,
    DateTimeOffset CompletedAt);

public sealed record SearchSnapshotDomain(
    string Domain,
    int TotalCount,
    SearchGroupFailure? Failure,
    Guid? SearchIndexId,
    int ContentRevision);

public sealed record SearchSnapshotPayload(
    string RequestHash,
    int TotalCount,
    IReadOnlyList<SearchResult> Items,
    IReadOnlyList<SearchSnapshotDomain> Domains,
    DateTimeOffset GeneratedAt);
