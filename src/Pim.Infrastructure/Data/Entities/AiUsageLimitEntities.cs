using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Pim.Core.Ai;
using Pim.Core.Data;

namespace Pim.Infrastructure.Data.Entities;

[Table("ai_model_pricing")]
public sealed class AiModelPricingEntity
{
    [Key, Column("model_id")] public Guid ModelId { get; set; }
    [Column("revision")] public Guid Revision { get; set; } = Guid.NewGuid();
    [Column("standard_json", TypeName = "jsonb")] public string? StandardJson { get; set; }
    [Column("batch_json", TypeName = "jsonb")] public string? BatchJson { get; set; }
}

[Table("ai_provider_connections")]
public sealed class AiProviderConnectionEntity
{
    [Key, Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("revision")] public Guid Revision { get; set; } = Guid.NewGuid();
    [Column("name"), MaxLength(120)] public string Name { get; set; } = "";
    [Column("normalized_name"), MaxLength(120)] public string NormalizedName { get; set; } = "";
    // G06 scheduling settings are deliberately independent from model revisions. A model
    // authorization may remain pinned while an administrator changes these limits.
    [Column("standard_concurrency_limit")] public int StandardConcurrencyLimit { get; set; } = 4;
    [Column("batch_concurrency_limit")] public int BatchConcurrencyLimit { get; set; } = 1;
    [Column("scheduling_revision")] public Guid SchedulingRevision { get; set; } = Guid.NewGuid();
    [Column("last_dispatch_group"), MaxLength(200)] public string? LastDispatchGroup { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

[Table("ai_provider_dispatch_leases")]
public sealed class AiProviderDispatchLeaseEntity
{
    [Key, Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("connection_id")] public Guid ConnectionId { get; set; }
    [Column("request_log_id")] public Guid? RequestLogId { get; set; }
    [Column("request_key"), MaxLength(200)] public string RequestKey { get; set; } = "";
    [Column("dispatch_group"), MaxLength(200)] public string DispatchGroup { get; set; } = "";
    [Column("kind"), MaxLength(16)] public string Kind { get; set; } = "standard";
    [Column("status"), MaxLength(16)] public string Status { get; set; } = "queued";
    [Column("scheduling_revision")] public Guid SchedulingRevision { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("started_at")] public DateTimeOffset? StartedAt { get; set; }
    [Column("lease_duration_seconds")] public int LeaseDurationSeconds { get; set; }
    [Column("lease_expires_at")] public DateTimeOffset? LeaseExpiresAt { get; set; }
    [Column("released_at")] public DateTimeOffset? ReleasedAt { get; set; }
}

[Table("ai_usage_limit_rules")]
public sealed class AiUsageLimitRuleEntity
{
    [Key, Column("connection_id")] public Guid ConnectionId { get; set; }
    [Column("revision")] public Guid Revision { get; set; } = Guid.NewGuid();
    [Column("enabled")] public bool Enabled { get; set; }
    [Column("period"), MaxLength(16)] public string Period { get; set; } = "month";
    [Column("warning_percent")] public int WarningPercent { get; set; } = 80;
    [Column("token_limit")] public long? TokenLimit { get; set; }
    [Column("cost_limit")] public decimal? CostLimit { get; set; }
    [Column("currency"), MaxLength(3)] public string? Currency { get; set; }
    [Column("cost_basis"), MaxLength(32)] public string CostBasis { get; set; } = AiUsageCostBases.Default;
    [Column("time_zone_id"), MaxLength(128)] public string TimeZoneId { get; set; } = "Asia/Shanghai";
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

[Table("ai_usage_limit_leases")]
public sealed class AiUsageLimitLeaseEntity
{
    [Key, Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("connection_id")] public Guid ConnectionId { get; set; }
    [Column("request_key"), MaxLength(200)] public string RequestKey { get; set; } = "";
    [Column("purpose"), MaxLength(128)] public string Purpose { get; set; } = "";
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
}

[Table("ai_usage_reminder_events")]
public sealed class AiUsageReminderEventEntity
{
    [Key, Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("connection_id")] public Guid ConnectionId { get; set; }
    [Column("period"), MaxLength(16)] public string Period { get; set; } = "month";
    [Column("cycle_key"), MaxLength(16)] public string CycleKey { get; set; } = "";
    [Column("level"), MaxLength(16)] public string Level { get; set; } = "warning";
    [Column("warning_percent")] public int WarningPercent { get; set; } = 80;
    [Column("time_zone_id"), MaxLength(128)] public string TimeZoneId { get; set; } = "Asia/Shanghai";
    [Column("metrics_json", TypeName = "jsonb")] public string MetricsJson { get; set; } = "[]";
    [Column("snapshot_json", TypeName = "jsonb")] public string SnapshotJson { get; set; } = "{}";
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

[Table("ai_usage_reminder_event_reads")]
public sealed class AiUsageReminderEventReadEntity : IUserOwnedEntity
{
    [Key, Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("event_id")] public Guid EventId { get; set; }
    [Column("user_id")] public Guid UserId { get; set; }
    [Column("read_at")] public DateTimeOffset ReadAt { get; set; } = DateTimeOffset.UtcNow;
}
