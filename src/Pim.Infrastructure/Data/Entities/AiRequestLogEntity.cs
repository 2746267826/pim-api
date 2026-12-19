using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Pim.Infrastructure.Data.Entities;

[Table("ai_request_logs")]
public sealed class AiRequestLogEntity
{
    [Column("client_request_id")] public Guid? ClientRequestId { get; set; }
    [Column("model_profile_id")] public Guid? ModelProfileId { get; set; }
    [Column("provider_connection_id")] public Guid? ProviderConnectionId { get; set; }
    [Column("model_profile_name"), MaxLength(120)] public string? ModelProfileName { get; set; }
    [Column("model_endpoint"), MaxLength(2048)] public string? ModelEndpoint { get; set; }
    [Column("model_revision")] public Guid? ModelRevision { get; set; }
    [Column("finish_reason"), MaxLength(80)] public string? FinishReason { get; set; }
    [Column("content_redacted")] public bool? ContentRedacted { get; set; }
    [Column("execution_expires_at")] public DateTimeOffset? ExecutionExpiresAt { get; set; }
    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Column("user_id")]
    public Guid? UserId { get; set; }

    [Column("module")]
    [MaxLength(128)]
    public string Module { get; set; } = string.Empty;

    [Column("purpose")]
    [MaxLength(128)]
    public string Purpose { get; set; } = string.Empty;

    [Column("source_object_type")]
    [MaxLength(128)]
    public string SourceObjectType { get; set; } = string.Empty;

    [Column("source_object_id")]
    [MaxLength(256)]
    public string SourceObjectId { get; set; } = string.Empty;

    [Column("provider")]
    [MaxLength(32)]
    public string Provider { get; set; } = "litellm";

    [Column("model")]
    [MaxLength(128)]
    public string Model { get; set; } = string.Empty;

    [Column("litellm_request_id")]
    [MaxLength(128)]
    public string? LiteLlmRequestId { get; set; }

    [Column("correlation_id")]
    [MaxLength(128)]
    public string CorrelationId { get; set; } = string.Empty;

    [Column("status")]
    [MaxLength(32)]
    public string Status { get; set; } = string.Empty;

    [Column("attempt_number")]
    public int AttemptNumber { get; set; }

    [Column("max_attempts")]
    public int MaxAttempts { get; set; }

    [Column("started_at")]
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Stable period attribution captured at the first provider send or original batch submission.
    /// Background queue claims must never overwrite it. Legacy rows leave it null and
    /// usage queries fall back to <see cref="StartedAt"/>.
    /// </summary>
    [Column("initiated_at")]
    public DateTimeOffset? InitiatedAt { get; set; }

    [Column("finished_at")]
    public DateTimeOffset? FinishedAt { get; set; }

    [Column("duration_ms")]
    public long? DurationMs { get; set; }

    [Column("request_messages_json", TypeName = "jsonb")]
    public string RequestMessagesJson { get; set; } = "[]";

    [Column("request_payload_json", TypeName = "jsonb")]
    public string RequestPayloadJson { get; set; } = "{}";

    [Column("response_raw_json", TypeName = "jsonb")]
    public string ResponseRawJson { get; set; } = "{}";

    [Column("response_text")]
    public string? ResponseText { get; set; }

    [Column("parsed_output_json", TypeName = "jsonb")]
    public string? ParsedOutputJson { get; set; }

    [Column("schema_name")]
    [MaxLength(128)]
    public string? SchemaName { get; set; }

    [Column("schema_version")]
    [MaxLength(32)]
    public string? SchemaVersion { get; set; }

    [Column("schema_json_snapshot", TypeName = "jsonb")]
    public string? SchemaJsonSnapshot { get; set; }

    [Column("schema_validation_errors_json", TypeName = "jsonb")]
    public string SchemaValidationErrorsJson { get; set; } = "[]";

    [Column("prompt_tokens")]
    public int? PromptTokens { get; set; }

    [Column("completion_tokens")]
    public int? CompletionTokens { get; set; }

    [Column("total_tokens")]
    public int? TotalTokens { get; set; }

    [Column("estimated_cost")]
    public decimal? EstimatedCost { get; set; }

    [Column("currency")]
    [MaxLength(16)]
    public string? Currency { get; set; }

    // Only the frozen rate and allowlisted metering facts survive here, independently of raw content.
    [Column("billing_json", TypeName = "jsonb")] public string? BillingJson { get; set; }

    // A receipt and its retryable reminder work are committed together. A newer receipt gets a new id.
    [Column("reminder_pending_id")] public Guid? ReminderPendingId { get; set; }

    [Column("input_chars")]
    public int InputChars { get; set; }

    [Column("output_chars")]
    public int OutputChars { get; set; }

    [Column("input_hash")]
    [MaxLength(128)]
    public string InputHash { get; set; } = string.Empty;

    [Column("output_hash")]
    [MaxLength(128)]
    public string OutputHash { get; set; } = string.Empty;

    [Column("error_code")]
    [MaxLength(128)]
    public string? ErrorCode { get; set; }

    [Column("error_message")]
    public string? ErrorMessage { get; set; }

    [Column("metadata_json", TypeName = "jsonb")]
    public string MetadataJson { get; set; } = "{}";
}
