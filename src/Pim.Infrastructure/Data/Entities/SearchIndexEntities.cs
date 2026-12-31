using Microsoft.EntityFrameworkCore;

namespace Pim.Infrastructure.Data.Entities;

[PrimaryKey(nameof(OwnerId), nameof(Domain))]
public sealed class SearchIndexStateEntity
{
    public Guid OwnerId { get; set; }
    public string Domain { get; set; } = string.Empty;
    public Guid? ActiveSearchIndexId { get; set; }
    public Guid? RunningSearchIndexId { get; set; }
    public string? Mode { get; set; }
    public int Attempt { get; set; }
    public string? RequestId { get; set; }
    public string? CorrelationId { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? LastSucceededAt { get; set; }
    public DateTimeOffset? LastFailedAt { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public int AffectedCount { get; set; }
    public int ContentRevision { get; set; }
    public int Revision { get; set; }
}

[PrimaryKey(nameof(OwnerId), nameof(Domain), nameof(SearchIndexId), nameof(DocumentId))]
public sealed class SearchIndexDocumentEntity
{
    public Guid OwnerId { get; set; }
    public string Domain { get; set; } = string.Empty;
    public Guid SearchIndexId { get; set; }
    public string DocumentId { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public string ContentHash { get; set; } = string.Empty;
    public DateTimeOffset IndexedAt { get; set; }
}

[PrimaryKey(nameof(Id))]
public sealed class SearchIndexRunEntity
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public string Domain { get; set; } = string.Empty;
    public Guid SearchIndexId { get; set; }
    public string Mode { get; set; } = string.Empty;
    public int Attempt { get; set; }
    public string RequestId { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int AffectedCount { get; set; }
}

[PrimaryKey(nameof(Revision))]
public sealed class SearchResultSnapshotEntity
{
    public string Revision { get; set; } = string.Empty;
    public Guid OwnerId { get; set; }
    public string RequestHash { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
