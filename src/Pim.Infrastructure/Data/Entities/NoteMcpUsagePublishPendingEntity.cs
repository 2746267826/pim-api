using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Pim.Infrastructure.Data.Entities;

/// <summary>
/// Durable per-owner marker set in the same transaction that changes the retained full-response
/// count. The background sweeper retries these owners until the level-1 gauge is published, even
/// when the account is idle and has no expired response left to fold.
/// </summary>
[Table("note_mcp_usage_publish_pending")]
[PrimaryKey(nameof(OwnerId))]
public sealed class NoteMcpUsagePublishPendingEntity
{
    [Column("owner_id")] public Guid OwnerId { get; set; }
    [Column("requested_at")] public DateTimeOffset RequestedAt { get; set; }
}
