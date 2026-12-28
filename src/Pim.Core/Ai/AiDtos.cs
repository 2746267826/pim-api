using System.Text.Json.Serialization;

namespace Pim.Core.Ai;

public sealed record AiTokenUsage(
    int? PromptTokens,
    int? CompletionTokens,
    int? TotalTokens,
    decimal? EstimatedCost,
    string? Currency);

public sealed record AiSchemaDefinition(
    string Name,
    string Version,
    string JsonSchema,
    string Description);

public sealed record AiRequestLogFilter(
    DateTimeOffset? From,
    DateTimeOffset? To,
    string? Module,
    string? Purpose,
    string? SourceObjectType,
    string? SourceObjectId,
    string? Model,
    AiRequestStatus? Status,
    Guid? UserId,
    int Page = 1,
    int PageSize = 50,
    Guid? ProviderConnectionId = null,
    Guid? ModelProfileId = null);

public sealed record AiRequestLogListItemDto(
    Guid Id,
    DateTimeOffset StartedAt,
    string Module,
    string Purpose,
    string Model,
    AiRequestStatus Status,
    int? TotalTokens,
    decimal? EstimatedCost,
    long? DurationMs,
    string SourceObjectType,
    string SourceObjectId,
    string? ErrorSummary,
    Guid? ModelProfileId = null,
    string? ModelProfileName = null,
    string? FinishReason = null,
    bool? ContentRedacted = null,
    DateTimeOffset? InitiatedAt = null);

public sealed record AiRequestLogDetailDto(
    Guid Id,
    Guid? UserId,
    string Module,
    string Purpose,
    string SourceObjectType,
    string SourceObjectId,
    string Provider,
    string Model,
    string? LiteLlmRequestId,
    string CorrelationId,
    AiRequestStatus Status,
    int AttemptNumber,
    int MaxAttempts,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    long? DurationMs,
    string RequestMessagesJson,
    string RequestPayloadJson,
    string ResponseRawJson,
    string? ResponseText,
    string? ParsedOutputJson,
    string? SchemaName,
    string? SchemaVersion,
    string? SchemaJsonSnapshot,
    string SchemaValidationErrorsJson,
    AiTokenUsage Usage,
    string? ErrorCode,
    string? ErrorMessage,
    string MetadataJson,
    Guid? ClientRequestId = null,
    Guid? ModelProfileId = null,
    string? ModelProfileName = null,
    string? ModelEndpoint = null,
    Guid? ModelRevision = null,
    string? FinishReason = null,
    bool? ContentRedacted = null,
    Guid? ProviderConnectionId = null,
    DateTimeOffset? InitiatedAt = null);

/// <summary>
/// Cross-account diagnostics for an AI request. Every property is either in the
/// approved public field matrix or nullable and omitted when unknown.
/// </summary>
public sealed record AiRequestLogDiagnosticDto(
    Guid Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? UserId,
    string Purpose,
    string Model,
    AiRequestStatus Status,
    DateTimeOffset StartedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? InitiatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? FinishedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? DurationMs,
    AiTokenUsage Usage,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ErrorCode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ErrorMessage);

/// <summary>Server-selected view of an AI request detail response.</summary>
public sealed record AiRequestDetailView(
    AiRequestLogDetailDto? Complete,
    AiRequestLogDiagnosticDto? Diagnostic);

public sealed record AiUsageGroupDto(
    string GroupKey,
    int RequestCount,
    int SuccessCount,
    int FailureCount,
    long PromptTokens,
    long CompletionTokens,
    long TotalTokens,
    decimal? EstimatedCost,
    int RunningCount = 0,
    int UnknownTokenUsageCount = 0,
    int KnownCostRequestCount = 0,
    double? AverageDurationMs = null,
    Guid? ProviderConnectionId = null,
    Guid? ModelProfileId = null,
    int PendingCount = 0,
    int ResultUnknownCount = 0,
    int CancelledCount = 0,
    int SubmissionUnknownCount = 0,
    IReadOnlyList<AiUsageCostTotalDto>? CostTotals = null);

public sealed record AiUsageSummaryDto(
    int RequestCount,
    int SuccessCount,
    int FailureCount,
    long PromptTokens,
    long CompletionTokens,
    long TotalTokens,
    decimal? EstimatedCost,
    IReadOnlyList<AiUsageGroupDto> ByModule,
    IReadOnlyList<AiUsageGroupDto> ByPurpose,
    IReadOnlyList<AiUsageGroupDto> ByModel,
    IReadOnlyList<AiUsageGroupDto> ByStatus,
    int RunningCount = 0,
    int UnknownTokenUsageCount = 0,
    int KnownCostRequestCount = 0,
    double? AverageDurationMs = null,
    int SubmittedCount = 0,
    int PendingCount = 0,
    int ResultUnknownCount = 0,
    int CancelledCount = 0,
    int ConfirmedRequestCount = 0,
    int ConfirmedFailureCount = 0,
    IReadOnlyList<AiUsageCostTotalDto>? CostTotals = null,
    double? AverageProviderDurationMs = null,
    double? AverageBatchWaitMs = null,
    int NotSubmittedCount = 0,
    int SubmissionUnknownCount = 0,
    int UnknownPromptTokenUsageCount = 0,
    int UnknownCompletionTokenUsageCount = 0,
    int UnknownTotalTokenUsageCount = 0,
    IReadOnlyList<AiUsageGroupDto>? ByConnection = null,
    IReadOnlyList<AiUsageGroupDto>? ByModelProfile = null);
