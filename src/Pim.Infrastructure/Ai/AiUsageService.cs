using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Auth;

namespace Pim.Infrastructure.Ai;

public sealed class AiUsageService(PimDbContext db) : IAiUsageService
{
    private const int SummaryPageSize = 256;

    public async Task<PagedResult<AiRequestLogListItemDto>> ListRequestsAsync(
        AiRequestLogFilter filter,
        CancellationToken ct = default)
    {
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var query = ApplyFilter(db.AiRequestLogs.AsNoTracking(), filter);
        var total = await query.CountAsync(ct);
        var page = Math.Max(1, filter.Page);
        var pageSize = Math.Clamp(filter.PageSize, 1, 200);
        var items = await query
            .OrderByDescending(l => l.InitiatedAt ?? l.StartedAt)
            .ThenByDescending(l => l.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(l => new AiRequestLogListItemDto(
                l.Id,
                l.StartedAt,
                l.Module,
                l.Purpose,
                l.Model,
                FromStorageStatus(l.Status),
                l.TotalTokens,
                l.EstimatedCost,
                l.DurationMs,
                l.SourceObjectType,
                l.SourceObjectId,
                l.ErrorMessage,
                l.ModelProfileId,
                l.ModelProfileName,
                l.FinishReason,
                l.ContentRedacted,
                l.InitiatedAt))
            .ToListAsync(ct);

        return new PagedResult<AiRequestLogListItemDto>(
            items,
            page,
            pageSize,
            total,
            total == 0 ? 0 : (int)Math.Ceiling(total / (double)pageSize));
    }

    public async Task<AiRequestDetailView?> GetRequestDetailAsync(
        Guid id,
        Guid requesterUserId,
        CancellationToken ct = default)
    {
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        // First query: ownership + diagnostics only. The SELECT list is the
        // 15 diagnostic columns (id, user_id, purpose, model, status,
        // started_at, initiated_at, finished_at, duration_ms, the five usage
        // columns, error_code) — full-detail columns such as
        // request_messages_json, response_text or error_message are never
        // selected on this path, so a cross-account read cannot load them
        // into memory even before the view is chosen.
        var probe = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new AiRequestDetailProbe(
                x.Id,
                x.UserId,
                x.Purpose,
                x.Model,
                x.Status,
                x.StartedAt,
                x.InitiatedAt,
                x.FinishedAt,
                x.DurationMs,
                x.PromptTokens,
                x.CompletionTokens,
                x.TotalTokens,
                x.EstimatedCost,
                x.Currency,
                x.ErrorCode))
            .SingleOrDefaultAsync(ct);
        if (probe is null)
        {
            return null;
        }

        if (probe.UserId is Guid ownerUserId && ownerUserId == requesterUserId)
        {
            // Second query, reachable only after the minimal projection has
            // confirmed ownership: load the full detail columns.
            var l = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (l is null)
            {
                return null;
            }

            return new AiRequestDetailView(Complete(l, FromStorageStatus(l.Status)), null);
        }

        var requesterRole = await db.Users.AsNoTracking()
            .Where(x => x.Id == requesterUserId)
            .Select(x => x.Role)
            .SingleOrDefaultAsync(ct);
        return string.Equals(requesterRole, AdminBootstrap.AdminRole, StringComparison.Ordinal)
            ? new AiRequestDetailView(null, Diagnostic(probe))
            : null;
    }

    public async Task<AiRequestLogDetailDto?> GetOwnedRequestDetailAsync(
        Guid id,
        Guid requesterUserId,
        CancellationToken ct = default)
    {
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var row = await db.AiRequestLogs.AsNoTracking()
            .SingleOrDefaultAsync(log => log.Id == id && log.UserId == requesterUserId, ct);
        return row is null ? null : Complete(row, FromStorageStatus(row.Status));
    }

    private static AiRequestLogDetailDto Complete(AiRequestLogEntity l, AiRequestStatus status) =>
        new(
            l.Id,
            l.UserId,
            l.Module,
            l.Purpose,
            l.SourceObjectType,
            l.SourceObjectId,
            l.Provider,
            l.Model,
            l.LiteLlmRequestId,
            l.CorrelationId,
            status,
            l.AttemptNumber,
            l.MaxAttempts,
            l.StartedAt,
            l.FinishedAt,
            l.DurationMs,
            l.RequestMessagesJson,
            l.RequestPayloadJson,
            l.ResponseRawJson,
            l.ResponseText,
            l.ParsedOutputJson,
            l.SchemaName,
            l.SchemaVersion,
            l.SchemaJsonSnapshot,
            l.SchemaValidationErrorsJson,
            new AiTokenUsage(l.PromptTokens, l.CompletionTokens, l.TotalTokens, l.EstimatedCost, l.Currency),
            l.ErrorCode,
            l.ErrorMessage,
            PublicMetadataJson(l.MetadataJson),
            l.ClientRequestId,
            l.ModelProfileId,
            l.ModelProfileName,
            l.ModelEndpoint,
            l.ModelRevision,
            l.FinishReason,
            l.ContentRedacted,
            l.ProviderConnectionId,
            l.InitiatedAt);

    private static string PublicMetadataJson(string metadataJson)
    {
        try
        {
            if (JsonNode.Parse(metadataJson) is not JsonObject metadata) return metadataJson;
            metadata.Remove("credentialSecretProtected");
            return metadata.ToJsonString();
        }
        catch (JsonException)
        {
            return metadataJson;
        }
    }

    /// <summary>
    /// Minimal ownership/diagnostic projection. Only the whitelisted diagnostic
    /// columns are populated; full-detail columns do not exist on this type, so
    /// EF can only translate the SELECT to these properties.
    /// </summary>
    private sealed record AiRequestDetailProbe(
        Guid Id,
        Guid? UserId,
        string Purpose,
        string Model,
        string Status,
        DateTimeOffset StartedAt,
        DateTimeOffset? InitiatedAt,
        DateTimeOffset? FinishedAt,
        long? DurationMs,
        int? PromptTokens,
        int? CompletionTokens,
        int? TotalTokens,
        decimal? EstimatedCost,
        string? Currency,
        string? ErrorCode);

    private static AiRequestLogDiagnosticDto Diagnostic(AiRequestDetailProbe l)
    {
        var status = FromStorageStatus(l.Status);
        var succeeded = status == AiRequestStatus.Succeeded;
        return new AiRequestLogDiagnosticDto(
            l.Id,
            l.UserId,
            l.Purpose,
            l.Model,
            status,
            l.StartedAt,
            l.InitiatedAt,
            l.FinishedAt,
            l.DurationMs,
            new AiTokenUsage(l.PromptTokens, l.CompletionTokens, l.TotalTokens, l.EstimatedCost, l.Currency),
            succeeded ? null : PublicDiagnosticErrorCode(status, l.ErrorCode),
            succeeded ? null : PublicDiagnosticErrorMessage(status, l.ErrorCode));
    }

    /// <summary>
    /// Maps a stored error code to its confirmed-public diagnostic value.
    /// Only codes that <see cref="PublicDiagnosticErrorMessage"/> already maps
    /// to a fixed public reason are kept (normalized the same way: trimmed,
    /// lowercased, with the <c>upstream_http_</c> family collapsed to its
    /// three-digit status). Unknown upstream or historical internal codes
    /// return null so the field is omitted instead of leaking the raw code
    /// to another account; the fixed public reason still carries the
    /// diagnostic category. The owner path never calls this method.
    /// </summary>
    internal static string? PublicDiagnosticErrorCode(AiRequestStatus status, string? errorCode)
    {
        if (status == AiRequestStatus.Succeeded)
        {
            return null;
        }

        var code = errorCode?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        if (code.StartsWith("upstream_http_", StringComparison.Ordinal))
        {
            var upstreamStatus = code["upstream_http_".Length..];
            return upstreamStatus.Length == 3 && upstreamStatus.All(char.IsDigit)
                ? $"upstream_http_{upstreamStatus}"
                : null;
        }

        return code switch
        {
            "provider_timeout" or "provider_timeout_unknown" or "provider_timeout_outcome_unknown"
                or "worker_timeout" or "worker_timeout_before_send" or "url_preflight_timeout" or "timeout"
                or "provider_error" or "provider_incomplete" or "incomplete_output"
                or "output_limit_reached" or "response_too_large" or "asr_request_mismatch"
                or "audio_manifest_mismatch" or "image_manifest_mismatch"
                or "configuration_unavailable" or "busy" or "circuit_open"
                or "usage_limit_blocked" or "usage_limit_reached" or "usage_limit_unknown"
                or "usage_limit_busy"
                or "user_cancelled" or "user_cancelled_before_send" or "user_cancel_requested"
                or "user_cancel_outcome_unknown" or "user_cancel_late" or "caller_disconnect"
                or "outcome_unknown" or "preparation_interrupted" or "worker_lost_outcome_unknown"
                => code,
            _ => null
        };
    }

    /// <summary>
    /// Maps stored status/error codes to fixed public diagnostic text. Stored free text
    /// is deliberately never read here, so upstream/configuration/user content cannot reach
    /// another account's response.
    /// </summary>
    internal static string? PublicDiagnosticErrorMessage(AiRequestStatus status, string? errorCode)
    {
        if (status == AiRequestStatus.Succeeded)
        {
            return null;
        }

        var code = errorCode?.Trim().ToLowerInvariant();
        if (code is not null && code.StartsWith("upstream_http_", StringComparison.Ordinal))
        {
            var upstreamStatus = code["upstream_http_".Length..];
            return upstreamStatus switch
            {
                "401" or "403" => "AI 服务拒绝了本次调用。",
                "404" => "AI 服务未找到本次调用所需的资源。",
                "408" or "504" => "AI 服务响应超时，请稍后重试。",
                "429" => "AI 服务当前限流，请稍后重试。",
                _ when upstreamStatus.StartsWith('5') => "AI 服务暂时不可用，请稍后重试。",
                _ when upstreamStatus.StartsWith('4') => "AI 服务未能处理本次调用。",
                _ => "AI 调用未成功，请稍后重试。"
            };
        }

        var mapped = code switch
        {
            "provider_timeout" or "provider_timeout_unknown" or "provider_timeout_outcome_unknown"
                or "worker_timeout" or "worker_timeout_before_send" or "url_preflight_timeout" or "timeout"
                => "AI 调用超时，结果可能未确认。",
            "provider_error" or "provider_incomplete" or "incomplete_output" or "output_limit_reached"
                or "response_too_large" or "asr_request_mismatch" or "audio_manifest_mismatch"
                or "image_manifest_mismatch"
                => "AI 服务未能返回完整结果。",
            "configuration_unavailable" => "AI 模型配置当前不可用。",
            "busy" => "AI 服务繁忙，请稍后重试。",
            "circuit_open" => "AI 服务暂时熔断，请稍后重试。",
            "usage_limit_blocked" or "usage_limit_reached" or "usage_limit_unknown" or "usage_limit_busy"
                => "已达到 AI 用量限制。",
            "user_cancelled" or "user_cancelled_before_send" or "user_cancel_requested"
                or "user_cancel_outcome_unknown" or "user_cancel_late" or "caller_disconnect"
                => "调用已取消。",
            "outcome_unknown" or "preparation_interrupted" or "worker_lost_outcome_unknown"
                => "AI 调用结果未确认。",
            _ => null
        };

        return mapped ?? status switch
        {
            AiRequestStatus.TimedOut => "AI 调用超时，结果可能未确认。",
            AiRequestStatus.Cancelled => "调用已取消。",
            AiRequestStatus.Blocked => "AI 调用被阻止。",
            AiRequestStatus.FailedValidation => "AI 返回内容未通过校验。",
            AiRequestStatus.Incomplete => "AI 服务未能返回完整结果。",
            AiRequestStatus.Failed => "AI 调用未成功，请稍后重试。",
            _ => null
        };
    }

    public async Task<AiUsageSummaryDto> GetUsageSummaryAsync(
        DateTimeOffset? from,
        DateTimeOffset? to,
        CancellationToken ct = default,
        Guid? providerConnectionId = null,
        Guid? modelProfileId = null,
        string? purpose = null)
    {
        var query = db.AiRequestLogs.AsNoTracking();
        if (from is not null) query = query.Where(l => (l.InitiatedAt ?? l.StartedAt) >= from);
        if (to is not null) query = query.Where(l => (l.InitiatedAt ?? l.StartedAt) < to);
        if (providerConnectionId is not null) query = query.Where(l => l.ProviderConnectionId == providerConnectionId);
        if (modelProfileId is not null) query = query.Where(l => l.ModelProfileId == modelProfileId);
        if (!string.IsNullOrWhiteSpace(purpose)) query = query.Where(l => l.Purpose == purpose);
        var connectionNames = await db.AiProviderConnections.AsNoTracking()
            .Select(connection => new { connection.Id, connection.Name })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.Name, ct);
        var summary = new UsageAccumulator();
        var byModule = new Dictionary<string, UsageAccumulator>(StringComparer.Ordinal);
        var byPurpose = new Dictionary<string, UsageAccumulator>(StringComparer.Ordinal);
        var byStatus = new Dictionary<string, UsageAccumulator>(StringComparer.Ordinal);
        var byModel = new Dictionary<(string Model, Guid? ConnectionId, Guid? ProfileId), UsageAccumulator>();
        var byConnection = new Dictionary<Guid, UsageAccumulator>();
        var byProfile = new Dictionary<Guid, UsageAccumulator>();
        Guid? lastId = null;

        while (true)
        {
            var pageQuery = query;
            if (lastId is { } cursor) pageQuery = pageQuery.Where(log => log.Id.CompareTo(cursor) > 0);
            var page = await pageQuery.OrderBy(log => log.Id).Take(SummaryPageSize)
                .Select(l => new AiUsageSummaryRow(
                    l.Id, l.Module, l.Purpose, l.Model, l.Status, l.ModelProfileId, l.ModelProfileName,
                    l.ProviderConnectionId, l.PromptTokens, l.CompletionTokens, l.TotalTokens,
                    l.EstimatedCost, l.Currency, l.StartedAt, l.InitiatedAt,
                    l.FinishedAt, l.BillingJson, l.MetadataJson))
                .ToListAsync(ct);
            if (page.Count == 0) break;

            foreach (var log in page)
            {
                summary.Add(log);
                Add(byModule, log.Module, log);
                Add(byPurpose, log.Purpose, log);
                Add(byStatus, StatusGroup(log), log);
                Add(byModel, (log.Model, log.ProviderConnectionId, log.ModelProfileId), log);
                Add(byConnection, log.ProviderConnectionId ?? Guid.Empty, log);
                Add(byProfile, log.ModelProfileId ?? Guid.Empty, log);
            }

            lastId = page[^1].Id;
        }

        var moduleGroups = BuildGroups(byModule);
        var purposeGroups = BuildGroups(byPurpose);
        var statusGroups = BuildGroups(byStatus);
        var modelGroups = byModel.Select(pair => pair.Value.ToGroup(pair.Key.Model,
                pair.Key.ConnectionId, pair.Key.ProfileId))
            .OrderByDescending(group => group.RequestCount).ThenBy(group => group.GroupKey, StringComparer.Ordinal).ToArray();
        var connectionGroups = byConnection.Select(pair => pair.Value.ToGroup(
                pair.Key != Guid.Empty && connectionNames.TryGetValue(pair.Key, out var name) && !string.IsNullOrWhiteSpace(name)
                    ? name : pair.Key != Guid.Empty ? $"连接 {pair.Key.ToString("N")[..8]}" : "未关联服务连接",
                providerConnectionId: pair.Key == Guid.Empty ? null : pair.Key))
            .OrderByDescending(group => group.RequestCount).ThenBy(group => group.GroupKey, StringComparer.Ordinal).ToArray();
        var profileGroups = byProfile.Select(pair => pair.Value.ToGroup(
                pair.Key != Guid.Empty
                    ? pair.Value.ModelProfileName ?? $"模型配置 {pair.Key.ToString("N")[..8]}"
                    : "未关联模型配置", modelProfileId: pair.Key == Guid.Empty ? null : pair.Key))
            .OrderByDescending(group => group.RequestCount).ThenBy(group => group.GroupKey, StringComparer.Ordinal).ToArray();

        return summary.ToSummary(moduleGroups, purposeGroups, modelGroups, statusGroups,
            connectionGroups, profileGroups);
    }

    private static void Add<TKey>(Dictionary<TKey, UsageAccumulator> groups, TKey key, AiUsageSummaryRow log)
        where TKey : notnull
    {
        if (!groups.TryGetValue(key, out var accumulator))
            groups.Add(key, accumulator = new UsageAccumulator());
        accumulator.Add(log);
    }

    private static IReadOnlyList<AiUsageGroupDto> BuildGroups(Dictionary<string, UsageAccumulator> groups) => groups
        .Select(pair => pair.Value.ToGroup(pair.Key))
        .OrderByDescending(group => group.RequestCount)
        .ThenBy(group => group.GroupKey, StringComparer.Ordinal)
        .ToArray();

    private static IQueryable<AiRequestLogEntity> ApplyFilter(
        IQueryable<AiRequestLogEntity> query,
        AiRequestLogFilter filter)
    {
        if (filter.From is not null)
        {
            query = query.Where(l => (l.InitiatedAt ?? l.StartedAt) >= filter.From);
        }

        if (filter.To is not null)
        {
            query = query.Where(l => (l.InitiatedAt ?? l.StartedAt) < filter.To);
        }

        if (!string.IsNullOrWhiteSpace(filter.Module))
        {
            query = query.Where(l => l.Module == filter.Module);
        }

        if (!string.IsNullOrWhiteSpace(filter.Purpose))
        {
            query = query.Where(l => l.Purpose == filter.Purpose);
        }

        if (!string.IsNullOrWhiteSpace(filter.SourceObjectType))
        {
            query = query.Where(l => l.SourceObjectType == filter.SourceObjectType);
        }

        if (!string.IsNullOrWhiteSpace(filter.SourceObjectId))
        {
            query = query.Where(l => l.SourceObjectId == filter.SourceObjectId);
        }

        if (!string.IsNullOrWhiteSpace(filter.Model))
        {
            query = query.Where(l => l.Model == filter.Model);
        }

        if (filter.Status is not null)
        {
            query = query.Where(l => l.Status == ToStorageStatus(filter.Status.Value));
        }

        if (filter.UserId is not null)
        {
            query = query.Where(l => l.UserId == filter.UserId);
        }

        if (filter.ProviderConnectionId is not null)
        {
            query = query.Where(l => l.ProviderConnectionId == filter.ProviderConnectionId);
        }

        if (filter.ModelProfileId is not null)
        {
            query = query.Where(l => l.ModelProfileId == filter.ModelProfileId);
        }

        return query;
    }

    private sealed record AiUsageSummaryRow(
        Guid Id,
        string Module,
        string Purpose,
        string Model,
        string Status,
        Guid? ModelProfileId,
        string? ModelProfileName,
        Guid? ProviderConnectionId,
        int? PromptTokens,
        int? CompletionTokens,
        int? TotalTokens,
        decimal? EstimatedCost,
        string? Currency,
        DateTimeOffset StartedAt,
        DateTimeOffset? InitiatedAt,
        DateTimeOffset? FinishedAt,
        string? BillingJson,
        string MetadataJson)
    {
        public AiRequestBillingRow BillingRow => new(Id, Model, ModelProfileName, Status,
            StartedAt, InitiatedAt, PromptTokens, CompletionTokens, TotalTokens,
            EstimatedCost, Currency, BillingJson, MetadataJson);
    }

    private static bool IsSubmitted(AiUsageSummaryRow log)
    {
        var submissionState = MetadataString(log.MetadataJson, "submissionState");
        if (submissionState is not null)
            return submissionState == "accepted" || IsSuccess(log);
        return log.InitiatedAt is not null || ProviderAttempted(log) == true || IsSuccess(log);
    }

    private static bool IsPending(AiUsageSummaryRow log) =>
        log.Status is "preparing" or "queued" or "running" or "cancelling";

    private static bool IsCancelled(AiUsageSummaryRow log) => log.Status == "cancelled";

    private static bool IsOutcomeUnknown(AiUsageSummaryRow log) =>
        IsSubmitted(log) && !IsSuccess(log) && !IsCancelled(log) &&
        (MetadataBool(log.MetadataJson, "outcomeKnown") == false ||
         (log.Status is "incomplete" or "timed_out") &&
         MetadataBool(log.MetadataJson, "outcomeKnown") is not true);

    private static bool IsNotSubmitted(AiUsageSummaryRow log)
    {
        var submissionState = MetadataString(log.MetadataJson, "submissionState");
        if (submissionState is not null)
            return submissionState is "not_submitted" or "rejected";
        return !IsSubmitted(log) && (ProviderAttempted(log) == false ||
            (log.Status is "preparing" or "queued" or "blocked" or "cancelled"));
    }

    private static bool IsSubmissionUnknown(AiUsageSummaryRow log)
    {
        var submissionState = MetadataString(log.MetadataJson, "submissionState");
        if (submissionState is not null)
            return submissionState == "unknown" && ProviderAttempted(log) == true;
        return !IsSubmitted(log) && !IsNotSubmitted(log) && ProviderAttempted(log) is null &&
            (log.Status is "running" or "cancelling" or "incomplete" or "timed_out" or "failed" or "failed_validation");
    }

    private static bool IsConfirmedFailure(AiUsageSummaryRow log) =>
        IsSubmitted(log) && !IsSuccess(log) && !IsPending(log) && !IsCancelled(log) &&
        !IsOutcomeUnknown(log) &&
        (log.Status is "failed" or "blocked" or "timed_out" or "failed_validation" or "incomplete");

    private static string StatusGroup(AiUsageSummaryRow log) =>
        IsPending(log) ? "pending" : IsCancelled(log) ? "cancelled" :
        IsOutcomeUnknown(log) ? "outcome_unknown" : IsSubmissionUnknown(log) ? "submission_unknown" :
        IsNotSubmitted(log) ? "not_submitted" : log.Status;

    private static bool IsBatch(AiUsageSummaryRow log)
    {
        try
        {
            using var document = JsonDocument.Parse(log.BillingJson ?? "{}");
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("batch", out var value) &&
                value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    private static bool? MetadataBool(string json, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(name, out var value)) return null;
            return value.ValueKind switch
            { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
        }
        catch (JsonException) { return null; }
    }

    private static decimal? LegacySingleCost(IReadOnlyList<AiUsageCostTotalDto> totals) =>
        totals.Count == 1 ? totals[0].Amount : null;

    private static IEnumerable<(string Basis, AiUsageAmountDto Amount, bool Partial)> CostAmounts(AiUsageSummaryRow row)
    {
        var detail = AiRequestBilling.Describe(row.BillingRow);
        if (detail.ConfiguredEstimate is { } configured)
            yield return (AiUsageCostBases.ConfiguredEstimate, configured, detail.EstimatePartial);
        if (detail.ProviderActual is { } actual)
            yield return (AiUsageCostBases.ProviderActual, actual, false);
        if (detail.ProviderEstimate is { } estimate)
            yield return (AiUsageCostBases.ProviderEstimate, estimate, false);
    }

    private static double? MeasuredDuration(AiUsageSummaryRow log) =>
        log.InitiatedAt is { } initiated && log.FinishedAt is { } finished && finished >= initiated
            ? (finished - initiated).TotalMilliseconds
            : null;

    private sealed class UsageAccumulator
    {
        private readonly Dictionary<(string Basis, string Currency), CostAccumulator> _costs = [];
        private double _providerDurationTotal;
        private int _providerDurationCount;
        private double _batchWaitTotal;
        private int _batchWaitCount;
        private int _unknownTokenUsageCount;

        public int RequestCount { get; private set; }
        public int SuccessCount { get; private set; }
        public int FailureCount { get; private set; }
        public int PendingCount { get; private set; }
        public int ResultUnknownCount { get; private set; }
        public int CancelledCount { get; private set; }
        public int NotSubmittedCount { get; private set; }
        public int SubmissionUnknownCount { get; private set; }
        public int RunningCount { get; private set; }
        public int UnknownPromptTokenUsageCount { get; private set; }
        public int UnknownCompletionTokenUsageCount { get; private set; }
        public int UnknownTotalTokenUsageCount { get; private set; }
        public int KnownCostRequestCount { get; private set; }
        public long PromptTokens { get; private set; }
        public long CompletionTokens { get; private set; }
        public long TotalTokens { get; private set; }
        public string? ModelProfileName { get; private set; }

        public void Add(AiUsageSummaryRow log)
        {
            var submitted = IsSubmitted(log);
            var notSubmitted = IsNotSubmitted(log);
            var succeeded = IsSuccess(log);
            var batch = IsBatch(log);

            if (submitted) RequestCount++;
            if (succeeded) SuccessCount++;
            if (IsConfirmedFailure(log)) FailureCount++;
            if (IsPending(log)) PendingCount++;
            if (IsOutcomeUnknown(log)) ResultUnknownCount++;
            if (IsCancelled(log)) CancelledCount++;
            if (notSubmitted) NotSubmittedCount++;
            if (IsSubmissionUnknown(log)) SubmissionUnknownCount++;
            if (log.Status == "running") RunningCount++;
            if (!notSubmitted)
            {
                PromptTokens += log.PromptTokens ?? 0;
                CompletionTokens += log.CompletionTokens ?? 0;
                TotalTokens += log.TotalTokens ?? 0;
                if (log.PromptTokens is null) UnknownPromptTokenUsageCount++;
                if (log.CompletionTokens is null) UnknownCompletionTokenUsageCount++;
                if (log.TotalTokens is null) UnknownTotalTokenUsageCount++;
                if (log.PromptTokens is null || log.CompletionTokens is null || log.TotalTokens is null)
                    _unknownTokenUsageCount++;
            }

            var amounts = CostAmounts(log).ToArray();
            if (amounts.Length > 0) KnownCostRequestCount++;
            foreach (var (basis, amount, partial) in amounts)
            {
                var key = (basis, amount.Currency);
                if (!_costs.TryGetValue(key, out var total))
                    _costs.Add(key, total = new CostAccumulator());
                total.Amount += amount.Amount;
                if (partial) total.PartialRequestCount++;
                else total.CompleteRequestCount++;
            }

            if (succeeded && submitted && MeasuredDuration(log) is { } milliseconds)
            {
                if (batch)
                {
                    _batchWaitTotal += milliseconds;
                    _batchWaitCount++;
                }
                else
                {
                    _providerDurationTotal += milliseconds;
                    _providerDurationCount++;
                }
            }

            if (!string.IsNullOrWhiteSpace(log.ModelProfileName))
                ModelProfileName ??= log.ModelProfileName;
        }

        public AiUsageGroupDto ToGroup(string key, Guid? providerConnectionId = null, Guid? modelProfileId = null)
        {
            var costs = CostTotals();
            return new AiUsageGroupDto(
                key, RequestCount, SuccessCount, FailureCount, PromptTokens, CompletionTokens, TotalTokens,
                LegacySingleCost(costs), RunningCount, _unknownTokenUsageCount, KnownCostRequestCount,
                Average(_providerDurationTotal, _providerDurationCount), providerConnectionId, modelProfileId,
                PendingCount, ResultUnknownCount, CancelledCount, SubmissionUnknownCount, costs);
        }

        public AiUsageSummaryDto ToSummary(
            IReadOnlyList<AiUsageGroupDto> byModule, IReadOnlyList<AiUsageGroupDto> byPurpose,
            IReadOnlyList<AiUsageGroupDto> byModel, IReadOnlyList<AiUsageGroupDto> byStatus,
            IReadOnlyList<AiUsageGroupDto> byConnection, IReadOnlyList<AiUsageGroupDto> byProfile)
        {
            var costs = CostTotals();
            var providerAverage = Average(_providerDurationTotal, _providerDurationCount);
            return new AiUsageSummaryDto(
                RequestCount, SuccessCount, FailureCount, PromptTokens, CompletionTokens, TotalTokens,
                LegacySingleCost(costs), byModule, byPurpose, byModel, byStatus, RunningCount,
                _unknownTokenUsageCount, KnownCostRequestCount, providerAverage, RequestCount, PendingCount,
                ResultUnknownCount, CancelledCount, SuccessCount + FailureCount, FailureCount, costs,
                providerAverage, Average(_batchWaitTotal, _batchWaitCount), NotSubmittedCount,
                SubmissionUnknownCount, UnknownPromptTokenUsageCount, UnknownCompletionTokenUsageCount,
                UnknownTotalTokenUsageCount, byConnection, byProfile);
        }

        private IReadOnlyList<AiUsageCostTotalDto> CostTotals() => _costs
            .OrderBy(pair => pair.Key.Basis, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Currency, StringComparer.Ordinal)
            .Select(pair => new AiUsageCostTotalDto(pair.Key.Basis, pair.Key.Currency, pair.Value.Amount,
                pair.Value.CompleteRequestCount, pair.Value.PartialRequestCount))
            .ToArray();

        private static double? Average(double total, int count) => count == 0 ? null : total / count;

        private sealed class CostAccumulator
        {
            public decimal Amount { get; set; }
            public int CompleteRequestCount { get; set; }
            public int PartialRequestCount { get; set; }
        }
    }

    private static bool? ProviderAttempted(AiUsageSummaryRow log) =>
        MetadataBool(log.MetadataJson, "providerAttempted");

    private static string? MetadataString(string json, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool IsSuccess(AiUsageSummaryRow log) => log.Status == "succeeded";

    private static string ToStorageStatus(AiRequestStatus status) => status switch
    {
        AiRequestStatus.Succeeded => "succeeded",
        AiRequestStatus.Failed => "failed",
        AiRequestStatus.Blocked => "blocked",
        AiRequestStatus.TimedOut => "timed_out",
        AiRequestStatus.FailedValidation => "failed_validation",
        AiRequestStatus.Preparing => "preparing",
        AiRequestStatus.Queued => "queued",
        AiRequestStatus.Running => "running",
        AiRequestStatus.Cancelling => "cancelling",
        AiRequestStatus.Cancelled => "cancelled",
        AiRequestStatus.Incomplete => "incomplete",
        _ => "failed"
    };

    private static AiRequestStatus FromStorageStatus(string status) => status switch
    {
        "succeeded" => AiRequestStatus.Succeeded,
        "blocked" => AiRequestStatus.Blocked,
        "timed_out" => AiRequestStatus.TimedOut,
        "failed_validation" => AiRequestStatus.FailedValidation,
        "running" => AiRequestStatus.Running,
        "cancelled" => AiRequestStatus.Cancelled,
        "incomplete" => AiRequestStatus.Incomplete,
        "preparing" => AiRequestStatus.Preparing,
        "queued" => AiRequestStatus.Queued,
        "cancelling" => AiRequestStatus.Cancelling,
        _ => AiRequestStatus.Failed
    };
}
