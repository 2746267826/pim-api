using Microsoft.EntityFrameworkCore;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Ai;

public sealed class AiUsageService(PimDbContext db) : IAiUsageService
{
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
            .OrderByDescending(l => l.StartedAt)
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
                l.ContentRedacted))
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

        return new AiRequestDetailView(null, Diagnostic(probe));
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
            l.MetadataJson,
            l.ClientRequestId,
            l.ModelProfileId,
            l.ModelProfileName,
            l.ModelEndpoint,
            l.ModelRevision,
            l.FinishReason,
            l.ContentRedacted,
            l.ProviderConnectionId,
            l.InitiatedAt);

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
        CancellationToken ct = default)
    {
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var filter = new AiRequestLogFilter(from, to, null, null, null, null, null, null, null);
        var logs = await ApplyFilter(db.AiRequestLogs.AsNoTracking(), filter)
            .Select(l => new AiUsageSummaryRow(
                l.Module,
                l.Purpose,
                l.Model,
                l.Status,
                l.PromptTokens,
                l.CompletionTokens,
                l.TotalTokens,
                l.EstimatedCost,
                l.DurationMs))
            .ToListAsync(ct);

        return new AiUsageSummaryDto(
            logs.Count,
            logs.Count(IsSuccess),
            logs.Count(l => !IsSuccess(l) && l.Status != "running"),
            logs.Sum(l => l.PromptTokens ?? 0),
            logs.Sum(l => l.CompletionTokens ?? 0),
            logs.Sum(l => l.TotalTokens ?? 0),
            logs.Sum(l => l.EstimatedCost ?? 0),
            Group(logs, l => l.Module),
            Group(logs, l => l.Purpose),
            Group(logs, l => l.Model),
            Group(logs, l => l.Status),
            logs.Count(l => l.Status == "running"),
            logs.Count(l => l.PromptTokens is null || l.CompletionTokens is null || l.TotalTokens is null),
            logs.Count(l => l.EstimatedCost is not null),
            logs.Average(l => (double?)l.DurationMs));
    }

    private static IQueryable<AiRequestLogEntity> ApplyFilter(
        IQueryable<AiRequestLogEntity> query,
        AiRequestLogFilter filter)
    {
        if (filter.From is not null)
        {
            query = query.Where(l => l.StartedAt >= filter.From);
        }

        if (filter.To is not null)
        {
            query = query.Where(l => l.StartedAt <= filter.To);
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

        return query;
    }

    private sealed record AiUsageSummaryRow(
        string Module,
        string Purpose,
        string Model,
        string Status,
        int? PromptTokens,
        int? CompletionTokens,
        int? TotalTokens,
        decimal? EstimatedCost,
        long? DurationMs);

    private static IReadOnlyList<AiUsageGroupDto> Group(
        IEnumerable<AiUsageSummaryRow> logs,
        Func<AiUsageSummaryRow, string> keySelector)
        => logs.GroupBy(keySelector)
            .OrderByDescending(g => g.Count())
            .Select(g => new AiUsageGroupDto(
                g.Key,
                g.Count(),
                g.Count(IsSuccess),
                g.Count(l => !IsSuccess(l) && l.Status != "running"),
                g.Sum(l => l.PromptTokens ?? 0),
                g.Sum(l => l.CompletionTokens ?? 0),
                g.Sum(l => l.TotalTokens ?? 0),
                g.Sum(l => l.EstimatedCost ?? 0),
                g.Count(l => l.Status == "running"),
                g.Count(l => l.PromptTokens is null || l.CompletionTokens is null || l.TotalTokens is null),
                g.Count(l => l.EstimatedCost is not null),
                g.Average(l => (double?)l.DurationMs)))
            .ToList();

    private static bool IsSuccess(AiRequestLogEntity log) => log.Status == "succeeded";

    private static bool IsSuccess(AiUsageSummaryRow log) => log.Status == "succeeded";

    private static string ToStorageStatus(AiRequestStatus status) => status switch
    {
        AiRequestStatus.Succeeded => "succeeded",
        AiRequestStatus.Failed => "failed",
        AiRequestStatus.Blocked => "blocked",
        AiRequestStatus.TimedOut => "timed_out",
        AiRequestStatus.FailedValidation => "failed_validation",
        AiRequestStatus.Running => "running",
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
        _ => AiRequestStatus.Failed
    };
}
