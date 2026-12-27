using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Auth;
using Npgsql;
using NpgsqlTypes;
using Pim.Infrastructure.Storage;

namespace Pim.Infrastructure.Ai;

public sealed class AiUsageService(PimDbContext db, ManagedBinaryStore? responseContentStore = null) : IAiUsageService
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

            return new AiRequestDetailView(
                await CompleteAsync(l, FromStorageStatus(l.Status), ct), null);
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
        return row is null ? null : await CompleteAsync(row, FromStorageStatus(row.Status), ct);
    }

    private async Task<AiRequestLogDetailDto> CompleteAsync(AiRequestLogEntity l,
        AiRequestStatus status, CancellationToken ct)
    {
        var responseRawJson = await ReadStoredResponseContentAsync(l, ct);
        return new AiRequestLogDetailDto(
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
            responseRawJson,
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
    }

    private async Task<string> ReadStoredResponseContentAsync(AiRequestLogEntity row, CancellationToken ct)
    {
        if (AiRequestContentPurger.IsPurged(row.MetadataJson)) return row.ResponseRawJson;
        if (!AiResponseContentAudit.TryReadReference(row, out var reference))
            return AiResponseContentAudit.DeclaresReference(row.MetadataJson)
                ? UnavailableResponseBody("content_reference_invalid")
                : row.ResponseRawJson;
        if (responseContentStore is null || row.UserId is not { } ownerId)
            return UnavailableResponseBody("content_store_unavailable");

        string path;
        try
        {
            path = responseContentStore.ObjectPath(ownerId, reference.Scope, reference.CollectionId,
                reference.Key);
            await using (var verify = File.OpenRead(path))
            {
                if (verify.Length != reference.SizeBytes ||
                    !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(verify, ct))
                        .ToLowerInvariant(), reference.Sha256, StringComparison.Ordinal))
                    return UnavailableResponseBody("content_integrity_check_failed");
            }

            await using var body = File.OpenRead(path);
            using var reader = new StreamReader(body, System.Text.Encoding.UTF8,
                detectEncodingFromByteOrderMarks: false, leaveOpen: false);
            return await reader.ReadToEndAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            Pim.Core.Exceptions.DomainException)
        {
            return UnavailableResponseBody("content_unavailable");
        }
    }

    private static string UnavailableResponseBody(string reason) =>
        JsonSerializer.Serialize(new { responseBodyUnavailable = reason });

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
        if (from is { } fromAt)
            query = query.Where(l => l.InitiatedAt.HasValue && l.InitiatedAt.Value >= fromAt);
        if (to is { } toAt)
            query = query.Where(l => l.InitiatedAt.HasValue && l.InitiatedAt.Value < toAt);
        if (providerConnectionId is not null) query = query.Where(l => l.ProviderConnectionId == providerConnectionId);
        if (modelProfileId is not null) query = query.Where(l => l.ModelProfileId == modelProfileId);
        if (!string.IsNullOrWhiteSpace(purpose)) query = query.Where(l => l.Purpose == purpose);
        if (db.Database.IsNpgsql())
        {
            return await GetPostgresUsageSummaryAsync(
                query, from, to, providerConnectionId, modelProfileId, purpose, ct);
        }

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

    private Task<AiUsageSummaryDto> GetPostgresUsageSummaryAsync(
        IQueryable<AiRequestLogEntity> query,
        DateTimeOffset? from,
        DateTimeOffset? to,
        Guid? providerConnectionId,
        Guid? modelProfileId,
        string? purpose,
        CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            return BuildPostgresUsageSummaryAsync(
                query, from, to, providerConnectionId, modelProfileId, purpose, ct);
        }

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var snapshot = await db.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead, token);
            var result = await BuildPostgresUsageSummaryAsync(
                query, from, to, providerConnectionId, modelProfileId, purpose, token);
            await snapshot.CommitAsync(token);
            return result;
        }, ct);
    }

    private async Task<AiUsageSummaryDto> BuildPostgresUsageSummaryAsync(
        IQueryable<AiRequestLogEntity> query,
        DateTimeOffset? from,
        DateTimeOffset? to,
        Guid? providerConnectionId,
        Guid? modelProfileId,
        string? purpose,
        CancellationToken ct)
    {
        var connectionNames = await db.AiProviderConnections.AsNoTracking()
            .Select(connection => new { connection.Id, connection.Name })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.Name, ct);
        var aggregateRows = await db.Database.SqlQueryRaw<AiUsageAggregateDbRow>(
            PostgresUsageSummarySql,
            new NpgsqlParameter("from", NpgsqlDbType.TimestampTz) { Value = (object?)from ?? DBNull.Value },
            new NpgsqlParameter("to", NpgsqlDbType.TimestampTz) { Value = (object?)to ?? DBNull.Value },
            new NpgsqlParameter("connection_id", NpgsqlDbType.Uuid)
                { Value = (object?)providerConnectionId ?? DBNull.Value },
            new NpgsqlParameter("profile_id", NpgsqlDbType.Uuid)
                { Value = (object?)modelProfileId ?? DBNull.Value },
            new NpgsqlParameter("purpose", NpgsqlDbType.Text)
                { Value = string.IsNullOrWhiteSpace(purpose) ? DBNull.Value : purpose })
            .ToListAsync(ct);

        var summary = new UsageAccumulator();
        var byModule = new Dictionary<string, UsageAccumulator>(StringComparer.Ordinal);
        var byPurpose = new Dictionary<string, UsageAccumulator>(StringComparer.Ordinal);
        var byStatus = new Dictionary<string, UsageAccumulator>(StringComparer.Ordinal);
        var byModel = new Dictionary<(string Model, Guid? ConnectionId, Guid? ProfileId), UsageAccumulator>();
        var byConnection = new Dictionary<Guid, UsageAccumulator>();
        var byProfile = new Dictionary<Guid, UsageAccumulator>();

        foreach (var row in aggregateRows)
        {
            switch (row.Dimension)
            {
                case "summary":
                    summary.AddAggregate(row);
                    break;
                case "module":
                    AddAggregate(byModule, row.GroupKey!, row);
                    break;
                case "purpose":
                    AddAggregate(byPurpose, row.GroupKey!, row);
                    break;
                case "status":
                    AddAggregate(byStatus, row.GroupKey!, row);
                    break;
                case "model":
                    AddAggregate(byModel, (row.Model!, row.ProviderConnectionId, row.ModelProfileId), row);
                    break;
                case "connection":
                    AddAggregate(byConnection, row.ProviderConnectionId ?? Guid.Empty, row);
                    break;
                case "profile":
                    AddAggregate(byProfile, row.ModelProfileId ?? Guid.Empty, row);
                    break;
            }
        }

        // Billing snapshots can contain frozen provider-specific rates and overlapping
        // cached/audio token subsets. Reuse the shared calculator, while the database
        // aggregates request counts, status, token totals, durations and every group.
        var costRows = query.Select(l => new AiUsageSummaryRow(
            l.Id, l.Module, l.Purpose, l.Model, l.Status, l.ModelProfileId, l.ModelProfileName,
            l.ProviderConnectionId, l.PromptTokens, l.CompletionTokens, l.TotalTokens,
            l.EstimatedCost, l.Currency, l.StartedAt, l.InitiatedAt, l.FinishedAt,
            l.BillingJson, l.MetadataJson));
        await foreach (var log in costRows.AsAsyncEnumerable().WithCancellation(ct))
        {
            summary.AddCosts(log);
            AddCosts(byModule, log.Module, log);
            AddCosts(byPurpose, log.Purpose, log);
            AddCosts(byStatus, StatusGroup(log), log);
            AddCosts(byModel, (log.Model, log.ProviderConnectionId, log.ModelProfileId), log);
            AddCosts(byConnection, log.ProviderConnectionId ?? Guid.Empty, log);
            AddCosts(byProfile, log.ModelProfileId ?? Guid.Empty, log);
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

    private static void AddAggregate<TKey>(
        Dictionary<TKey, UsageAccumulator> groups, TKey key, AiUsageAggregateDbRow row)
        where TKey : notnull
    {
        if (!groups.TryGetValue(key, out var accumulator))
            groups.Add(key, accumulator = new UsageAccumulator());
        accumulator.AddAggregate(row);
    }

    private static void AddCosts<TKey>(
        Dictionary<TKey, UsageAccumulator> groups, TKey key, AiUsageSummaryRow log)
        where TKey : notnull
    {
        if (groups.TryGetValue(key, out var accumulator)) accumulator.AddCosts(log);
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
        if (filter.From is { } fromAt)
        {
            query = query.Where(l => l.InitiatedAt.HasValue && l.InitiatedAt.Value >= fromAt);
        }

        if (filter.To is { } toAt)
        {
            query = query.Where(l => l.InitiatedAt.HasValue && l.InitiatedAt.Value < toAt);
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

    private const string PostgresUsageSummarySql = """
        WITH filtered AS (
            SELECT
                l.id,
                l.module,
                l.purpose,
                l.model,
                l.model_profile_id,
                l.model_profile_name,
                l.provider_connection_id,
                l.status,
                l.prompt_tokens,
                l.completion_tokens,
                l.total_tokens,
                l.initiated_at,
                l.finished_at,
                CASE
                    WHEN jsonb_typeof(l.metadata_json -> 'providerAttempted') = 'boolean'
                    THEN (l.metadata_json ->> 'providerAttempted')::boolean
                END AS provider_attempted,
                CASE
                    WHEN jsonb_typeof(l.metadata_json -> 'outcomeKnown') = 'boolean'
                    THEN (l.metadata_json ->> 'outcomeKnown')::boolean
                END AS outcome_known,
                CASE
                    WHEN jsonb_typeof(l.metadata_json -> 'submissionState') = 'string'
                    THEN l.metadata_json ->> 'submissionState'
                END AS submission_state,
                CASE
                    WHEN jsonb_typeof(l.billing_json -> 'batch') = 'boolean'
                    THEN (l.billing_json ->> 'batch')::boolean
                    ELSE FALSE
                END AS is_batch
            FROM ai_request_logs AS l
            WHERE (@from IS NULL OR (l.initiated_at IS NOT NULL AND l.initiated_at >= @from))
              AND (@to IS NULL OR (l.initiated_at IS NOT NULL AND l.initiated_at < @to))
              AND (@connection_id IS NULL OR l.provider_connection_id = @connection_id)
              AND (@profile_id IS NULL OR l.model_profile_id = @profile_id)
              AND (@purpose IS NULL OR l.purpose = @purpose)
        ), submitted AS (
            SELECT filtered.*,
                CASE
                    WHEN submission_state IS NOT NULL
                    THEN submission_state = 'accepted' OR status = 'succeeded'
                    ELSE initiated_at IS NOT NULL OR provider_attempted IS TRUE OR status = 'succeeded'
                END AS is_submitted
            FROM filtered
        ), classified AS (
            SELECT submitted.*,
                CASE
                    WHEN submission_state IS NOT NULL
                    THEN submission_state IN ('not_submitted', 'rejected')
                    ELSE NOT is_submitted AND
                        (provider_attempted IS FALSE OR status IN ('preparing', 'queued', 'blocked', 'cancelled'))
                END AS is_not_submitted,
                status IN ('preparing', 'queued', 'running', 'cancelling') AS is_pending,
                status = 'cancelled' AS is_cancelled,
                is_submitted AND status <> 'succeeded' AND status <> 'cancelled' AND
                    (outcome_known IS FALSE OR
                        status IN ('incomplete', 'timed_out') AND outcome_known IS DISTINCT FROM TRUE)
                    AS is_outcome_unknown
            FROM submitted
        ), classified_with_unknown AS (
            SELECT classified.*,
                CASE
                    WHEN submission_state IS NOT NULL
                    THEN submission_state = 'unknown' AND provider_attempted IS TRUE
                    ELSE NOT is_submitted AND NOT is_not_submitted AND provider_attempted IS NULL AND
                        status IN ('running', 'cancelling', 'incomplete', 'timed_out', 'failed', 'failed_validation')
                END AS is_submission_unknown
            FROM classified
        ), grouped_rows AS (
            SELECT classified_with_unknown.*,
                CASE
                    WHEN is_pending THEN 'pending'
                    WHEN is_cancelled THEN 'cancelled'
                    WHEN is_outcome_unknown THEN 'outcome_unknown'
                    WHEN is_submission_unknown THEN 'submission_unknown'
                    WHEN is_not_submitted THEN 'not_submitted'
                    ELSE status
                END AS status_group,
                is_submitted AND status <> 'succeeded' AND NOT is_pending AND NOT is_cancelled AND
                    NOT is_outcome_unknown AND
                    status IN ('failed', 'blocked', 'timed_out', 'failed_validation', 'incomplete')
                    AS is_confirmed_failure
            FROM classified_with_unknown
        )
        SELECT
            CASE
                WHEN GROUPING(module) = 0 THEN 'module'
                WHEN GROUPING(purpose) = 0 THEN 'purpose'
                WHEN GROUPING(status_group) = 0 THEN 'status'
                WHEN GROUPING(model) = 0 THEN 'model'
                WHEN GROUPING(provider_connection_id) = 0 THEN 'connection'
                WHEN GROUPING(model_profile_id) = 0 THEN 'profile'
                ELSE 'summary'
            END AS "Dimension",
            CASE
                WHEN GROUPING(module) = 0 THEN module
                WHEN GROUPING(purpose) = 0 THEN purpose
                WHEN GROUPING(status_group) = 0 THEN status_group
                WHEN GROUPING(model) = 0 THEN model
                WHEN GROUPING(provider_connection_id) = 0 THEN COALESCE(provider_connection_id::text, 'unlinked')
                WHEN GROUPING(model_profile_id) = 0 THEN COALESCE(
                    (ARRAY_AGG(model_profile_name ORDER BY id)
                        FILTER (WHERE model_profile_name IS NOT NULL))[1],
                    'unlinked')
            END AS "GroupKey",
            CASE WHEN GROUPING(model) = 0 THEN model END AS "Model",
            CASE WHEN GROUPING(provider_connection_id) = 0 THEN provider_connection_id END AS "ProviderConnectionId",
            CASE WHEN GROUPING(model_profile_id) = 0 THEN model_profile_id END AS "ModelProfileId",
            (ARRAY_AGG(model_profile_name ORDER BY id)
                FILTER (WHERE model_profile_name IS NOT NULL))[1] AS "ModelProfileName",
            (COUNT(*) FILTER (WHERE is_submitted))::integer AS "RequestCount",
            (COUNT(*) FILTER (WHERE status = 'succeeded'))::integer AS "SuccessCount",
            (COUNT(*) FILTER (WHERE is_confirmed_failure))::integer AS "FailureCount",
            (COUNT(*) FILTER (WHERE is_pending))::integer AS "PendingCount",
            (COUNT(*) FILTER (WHERE is_outcome_unknown))::integer AS "ResultUnknownCount",
            (COUNT(*) FILTER (WHERE is_cancelled))::integer AS "CancelledCount",
            (COUNT(*) FILTER (WHERE is_not_submitted))::integer AS "NotSubmittedCount",
            (COUNT(*) FILTER (WHERE is_submission_unknown))::integer AS "SubmissionUnknownCount",
            (COUNT(*) FILTER (WHERE status = 'running'))::integer AS "RunningCount",
            (COUNT(*) FILTER (WHERE NOT is_not_submitted AND
                (prompt_tokens IS NULL OR completion_tokens IS NULL OR total_tokens IS NULL)))::integer
                AS "UnknownTokenUsageCount",
            (COUNT(*) FILTER (WHERE NOT is_not_submitted AND prompt_tokens IS NULL))::integer
                AS "UnknownPromptTokenUsageCount",
            (COUNT(*) FILTER (WHERE NOT is_not_submitted AND completion_tokens IS NULL))::integer
                AS "UnknownCompletionTokenUsageCount",
            (COUNT(*) FILTER (WHERE NOT is_not_submitted AND total_tokens IS NULL))::integer
                AS "UnknownTotalTokenUsageCount",
            COALESCE(SUM(CASE WHEN NOT is_not_submitted THEN COALESCE(prompt_tokens, 0) ELSE 0 END), 0)::bigint
                AS "PromptTokens",
            COALESCE(SUM(CASE WHEN NOT is_not_submitted THEN COALESCE(completion_tokens, 0) ELSE 0 END), 0)::bigint
                AS "CompletionTokens",
            COALESCE(SUM(CASE WHEN NOT is_not_submitted THEN COALESCE(total_tokens, 0) ELSE 0 END), 0)::bigint
                AS "TotalTokens",
            COALESCE(SUM(CASE WHEN status = 'succeeded' AND is_submitted AND NOT is_batch AND
                initiated_at IS NOT NULL AND finished_at >= initiated_at
                THEN (EXTRACT(EPOCH FROM (finished_at - initiated_at)) * 1000.0)::double precision
                ELSE 0.0 END), 0.0)::double precision AS "ProviderDurationTotalMs",
            (COUNT(*) FILTER (WHERE status = 'succeeded' AND is_submitted AND NOT is_batch AND
                initiated_at IS NOT NULL AND finished_at >= initiated_at))::integer AS "ProviderDurationCount",
            COALESCE(SUM(CASE WHEN status = 'succeeded' AND is_submitted AND is_batch AND
                initiated_at IS NOT NULL AND finished_at >= initiated_at
                THEN (EXTRACT(EPOCH FROM (finished_at - initiated_at)) * 1000.0)::double precision
                ELSE 0.0 END), 0.0)::double precision AS "BatchWaitTotalMs",
            (COUNT(*) FILTER (WHERE status = 'succeeded' AND is_submitted AND is_batch AND
                initiated_at IS NOT NULL AND finished_at >= initiated_at))::integer AS "BatchWaitCount"
        FROM grouped_rows
        GROUP BY GROUPING SETS (
            (),
            (module),
            (purpose),
            (status_group),
            (model, provider_connection_id, model_profile_id),
            (provider_connection_id),
            (model_profile_id)
        )
        """;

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

        public int RequestCount { get; private set; }
        public int SuccessCount { get; private set; }
        public int FailureCount { get; private set; }
        public int PendingCount { get; private set; }
        public int ResultUnknownCount { get; private set; }
        public int CancelledCount { get; private set; }
        public int NotSubmittedCount { get; private set; }
        public int SubmissionUnknownCount { get; private set; }
        public int RunningCount { get; private set; }
        public int UnknownTokenUsageCount { get; private set; }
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
                    UnknownTokenUsageCount++;
            }

            AddCosts(log);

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

        public void AddAggregate(AiUsageAggregateDbRow row)
        {
            RequestCount += row.RequestCount;
            SuccessCount += row.SuccessCount;
            FailureCount += row.FailureCount;
            PendingCount += row.PendingCount;
            ResultUnknownCount += row.ResultUnknownCount;
            CancelledCount += row.CancelledCount;
            NotSubmittedCount += row.NotSubmittedCount;
            SubmissionUnknownCount += row.SubmissionUnknownCount;
            RunningCount += row.RunningCount;
            UnknownTokenUsageCount += row.UnknownTokenUsageCount;
            UnknownPromptTokenUsageCount += row.UnknownPromptTokenUsageCount;
            UnknownCompletionTokenUsageCount += row.UnknownCompletionTokenUsageCount;
            UnknownTotalTokenUsageCount += row.UnknownTotalTokenUsageCount;
            PromptTokens += row.PromptTokens;
            CompletionTokens += row.CompletionTokens;
            TotalTokens += row.TotalTokens;
            _providerDurationTotal += row.ProviderDurationTotalMs;
            _providerDurationCount += row.ProviderDurationCount;
            _batchWaitTotal += row.BatchWaitTotalMs;
            _batchWaitCount += row.BatchWaitCount;
            if (!string.IsNullOrWhiteSpace(row.ModelProfileName))
                ModelProfileName ??= row.ModelProfileName;
        }

        public void AddCosts(AiUsageSummaryRow log)
        {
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
        }

        public AiUsageGroupDto ToGroup(string key, Guid? providerConnectionId = null, Guid? modelProfileId = null)
        {
            var costs = CostTotals();
            return new AiUsageGroupDto(
                key, RequestCount, SuccessCount, FailureCount, PromptTokens, CompletionTokens, TotalTokens,
                LegacySingleCost(costs), RunningCount, UnknownTokenUsageCount, KnownCostRequestCount,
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
                UnknownTokenUsageCount, KnownCostRequestCount, providerAverage, RequestCount, PendingCount,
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

internal sealed class AiUsageAggregateDbRow
{
    public AiUsageAggregateDbRow() { }

    public string Dimension { get; set; } = string.Empty;
    public string? GroupKey { get; set; }
    public string? Model { get; set; }
    public Guid? ProviderConnectionId { get; set; }
    public Guid? ModelProfileId { get; set; }
    public string? ModelProfileName { get; set; }
    public int RequestCount { get; set; }
    public int SuccessCount { get; set; }
    public int FailureCount { get; set; }
    public int PendingCount { get; set; }
    public int ResultUnknownCount { get; set; }
    public int CancelledCount { get; set; }
    public int NotSubmittedCount { get; set; }
    public int SubmissionUnknownCount { get; set; }
    public int RunningCount { get; set; }
    public int UnknownTokenUsageCount { get; set; }
    public int UnknownPromptTokenUsageCount { get; set; }
    public int UnknownCompletionTokenUsageCount { get; set; }
    public int UnknownTotalTokenUsageCount { get; set; }
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long TotalTokens { get; set; }
    public double ProviderDurationTotalMs { get; set; }
    public int ProviderDurationCount { get; set; }
    public double BatchWaitTotalMs { get; set; }
    public int BatchWaitCount { get; set; }
}
