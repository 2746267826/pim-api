using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Ai;

public static class AiCallRecovery
{
    private const long DispatchLockSalt = 0x4730365F53434844L; // "G06_SCHD"
    private const int ScanPageSize = 200;
    private const int RecoveryBatchSize = 200;
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> DispatchLocks = new();
    internal const string NativeNoteDerivedSourceObjectType = "native-note-derived-task";
    internal const string NativeNoteAsrSourceObjectType = "native-note-asr-task";
    internal const string NoteAsrBatchSourceObjectType = "note-asr-batch";
    internal const string WorkerLostOutcomeUnknownMessage =
        "普通Provider请求在进程恢复时未确认服务商结果；请先核对调用记录，不要自动重发。";
    internal const string PreparationOwnerTokenProperty = "preparationOwnerToken";
    internal const string PreparationHeartbeatProperty = "preparationHeartbeatAt";
    internal const string DispatchOwnerTokenProperty = "dispatchOwnerToken";
    internal const string DispatchOwnerKindProperty = "dispatchOwnerKind";
    internal const string DispatchOwnerExpiresProperty = "dispatchOwnerExpiresAt";
    internal static readonly TimeSpan PreparationLeaseDuration = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan PreparationHeartbeatInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan DispatchClaimDuration = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan DispatchClaimHeartbeatInterval = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> RequestLocks = new();

    public static async Task RecoverExpiredAsync(PimDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await RecoverExpiredNormalProviderRequestsAsync(db, now, ct);
        await RecoverExpiredSpecializedRequestsAsync(db, now, ct);
    }

    internal static bool IsStandardTextOrVision(AiRequestLogEntity row)
    {
        if (row.ProviderConnectionId is null || IsExcludedFromGenericWorker(row)) return false;
        return IsStandardTextOrVisionMetadata(row.MetadataJson);
    }

    internal static bool IsNormalTextOrVision(AiRequestLogEntity row) =>
        !IsExcludedFromGenericWorker(row) && IsStandardTextOrVisionMetadata(row.MetadataJson);

    internal static bool IsNormalVision(AiRequestLogEntity row) =>
        !IsExcludedFromGenericWorker(row) && GetRecordFormat(row.MetadataJson) == "sdk-vision-v1";

    internal static bool IsStandardVision(AiRequestLogEntity row)
    {
        if (!IsStandardTextOrVision(row)) return false;
        try
        {
            using var document = JsonDocument.Parse(row.MetadataJson ?? "{}");
            return document.RootElement.TryGetProperty("recordFormat", out var format) &&
                format.ValueKind == JsonValueKind.String && format.GetString() == "sdk-vision-v1";
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool IsMalformedGenericQueued(AiRequestLogEntity row) =>
        row.Status == "queued" && IsMalformedGeneric(row);

    internal static bool IsMalformedGeneric(AiRequestLogEntity row)
    {
        if (IsExcludedFromGenericWorker(row))
            return false;
        try
        {
            using var document = JsonDocument.Parse(row.MetadataJson ?? "{}");
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("recordFormat", out var format) ||
                format.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(format.GetString()))
                return true;
            // A valid non-text/vision format belongs to another recovery state machine.
            // The generic worker may close malformed generic metadata, but it must not
            // classify a durable audio or future specialized format as malformed.
            return string.IsNullOrWhiteSpace(format.GetString());
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return true;
        }
    }

    private static bool IsExcludedFromGenericWorker(AiRequestLogEntity row) =>
        row.SourceObjectType is NativeNoteDerivedSourceObjectType or NativeNoteAsrSourceObjectType or
            NoteAsrBatchSourceObjectType or "note-derived-version" ||
        row.Purpose is "ai.asr-call" or "ai.asr-url-call" or "ai.asr-job" or "ai.asr-batch" or
            "ai.connection-test" or "note.task-suggestion.extract";

    private static bool IsSpecializedRecoverySource(AiRequestLogEntity row) =>
        row.SourceObjectType is not (NativeNoteDerivedSourceObjectType or NativeNoteAsrSourceObjectType or NoteAsrBatchSourceObjectType);

    internal static IQueryable<AiRequestLogEntity> WhereGenericWorkerEligible(
        IQueryable<AiRequestLogEntity> query) => query.Where(x =>
        x.SourceObjectType != NativeNoteDerivedSourceObjectType &&
        x.SourceObjectType != NativeNoteAsrSourceObjectType &&
        x.SourceObjectType != NoteAsrBatchSourceObjectType &&
        x.SourceObjectType != "note-derived-version" &&
        x.Purpose != "ai.asr-call" &&
        x.Purpose != "ai.asr-url-call" &&
        x.Purpose != "ai.asr-job" &&
        x.Purpose != "ai.asr-batch" &&
        x.Purpose != "ai.connection-test" &&
        x.Purpose != "note.task-suggestion.extract");

    private static bool IsStandardTextOrVisionMetadata(string? metadata)
        => GetRecordFormat(metadata) is "sdk-text-v1" or "sdk-vision-v1";

    private static string? GetRecordFormat(string? metadata)
    {
        try
        {
            using var document = JsonDocument.Parse(metadata ?? "{}");
            if (!document.RootElement.TryGetProperty("recordFormat", out var format) ||
                format.ValueKind != JsonValueKind.String) return null;
            return format.GetString();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static bool ProviderAttemptDefinitelyFalse(AiRequestLogEntity row)
    {
        if (row.InitiatedAt is not null) return false;
        try
        {
            using var document = JsonDocument.Parse(row.MetadataJson ?? "{}");
            return document.RootElement.TryGetProperty("providerAttempted", out var attempted) &&
                attempted.ValueKind == JsonValueKind.False;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool ProviderAttemptDefinitelyTrue(AiRequestLogEntity row)
    {
        if (row.InitiatedAt is not null) return true;
        try
        {
            using var document = JsonDocument.Parse(row.MetadataJson ?? "{}");
            return document.RootElement.TryGetProperty("providerAttempted", out var attempted) &&
                attempted.ValueKind == JsonValueKind.True;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool PreparationDefinitelyNotAttempted(AiRequestLogEntity row)
    {
        if (row.InitiatedAt is not null) return false;
        try
        {
            using var document = JsonDocument.Parse(row.MetadataJson ?? "{}");
            if (!document.RootElement.TryGetProperty("providerAttempted", out var attempted))
                return true;
            return attempted.ValueKind == JsonValueKind.False;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool IsPreparationHeartbeatFresh(AiRequestLogEntity row, DateTimeOffset now)
    {
        if (!TryGetPreparationHeartbeat(row, out var heartbeat)) return false;
        return heartbeat.Add(PreparationLeaseDuration) > now;
    }

    internal static bool TryGetPreparationOwnerToken(AiRequestLogEntity row, out string? token) =>
        TryGetStringProperty(row.MetadataJson, PreparationOwnerTokenProperty, out token);

    internal static bool IsPreparationOwner(AiRequestLogEntity row, string ownerToken) =>
        TryGetPreparationOwnerToken(row, out var token) &&
        string.Equals(token, ownerToken, StringComparison.Ordinal);

    internal static bool TryGetDispatchClaim(AiRequestLogEntity row, out string? token, out DateTimeOffset expires) =>
        TryGetDispatchClaim(row, out token, out _, out expires);

    internal static bool TryGetDispatchClaim(AiRequestLogEntity row, out string? token, out string? ownerKind,
        out DateTimeOffset expires)
    {
        token = null;
        ownerKind = null;
        expires = default;
        if (!TryGetStringProperty(row.MetadataJson, DispatchOwnerTokenProperty, out token) ||
            !TryGetDateProperty(row.MetadataJson, DispatchOwnerExpiresProperty, out expires))
            return false;
        TryGetStringProperty(row.MetadataJson, DispatchOwnerKindProperty, out ownerKind);
        return !string.IsNullOrWhiteSpace(token);
    }

    internal static bool IsDispatchOwner(AiRequestLogEntity row, string ownerToken) =>
        TryGetDispatchClaim(row, out var token, out _) &&
        string.Equals(token, ownerToken, StringComparison.Ordinal);

    internal static string SetPreparationLeaseMetadata(string? metadata, string ownerToken, DateTimeOffset heartbeat)
    {
        var root = ParseObject(metadata);
        root[PreparationOwnerTokenProperty] = ownerToken;
        root[PreparationHeartbeatProperty] = heartbeat.ToString("O", CultureInfo.InvariantCulture);
        return root.ToJsonString(Json);
    }

    internal static string ClearPreparationLeaseMetadata(string? metadata)
    {
        var root = ParseObject(metadata);
        root.Remove(PreparationOwnerTokenProperty);
        root.Remove(PreparationHeartbeatProperty);
        return root.ToJsonString(Json);
    }

    internal static string SetDispatchClaimMetadata(string? metadata, string ownerToken, string ownerKind,
        DateTimeOffset expires)
    {
        var root = ParseObject(metadata);
        root[DispatchOwnerTokenProperty] = ownerToken;
        root[DispatchOwnerKindProperty] = ownerKind;
        root[DispatchOwnerExpiresProperty] = expires.ToString("O", CultureInfo.InvariantCulture);
        return root.ToJsonString(Json);
    }

    internal static string ClearDispatchClaimMetadata(string? metadata)
    {
        var root = ParseObject(metadata);
        root.Remove(DispatchOwnerTokenProperty);
        root.Remove(DispatchOwnerKindProperty);
        root.Remove(DispatchOwnerExpiresProperty);
        return root.ToJsonString(Json);
    }

    internal static string SetProviderAttemptedMetadata(string? metadata, bool? attempted)
    {
        var root = ParseObject(metadata);
        root["providerAttempted"] = attempted;
        return root.ToJsonString(Json);
    }

    internal static async Task<T> WithDispatchLockAsync<T>(PimDbContext db, Guid connectionId,
        Func<Task<T>> operation, CancellationToken ct)
    {
        var mutex = DispatchLocks.GetOrAdd(connectionId, static _ => new SemaphoreSlim(1, 1));
        await mutex.WaitAsync(ct);
        try
        {
            return await AdvisoryLock.RunAsync(db, DispatchLockKey(connectionId), operation, ct);
        }
        finally
        {
            mutex.Release();
        }
    }

    internal static async Task<T> WithRequestLockAsync<T>(Guid requestId, Func<Task<T>> operation,
        CancellationToken ct)
    {
        var mutex = RequestLocks.GetOrAdd(requestId, static _ => new SemaphoreSlim(1, 1));
        await mutex.WaitAsync(ct);
        try
        {
            return await operation();
        }
        finally
        {
            mutex.Release();
        }
    }

    internal enum NormalRequestRecoveryDisposition
    {
        Ignore,
        Resume,
        Cancel,
        Unknown
    }

    internal static NormalRequestRecoveryDisposition ClassifyQueuedNormalRequest(
        AiRequestLogEntity row, AiProviderDispatchLeaseEntity? lease, DateTimeOffset? now = null)
    {
        if (row.Status != "queued" || !IsStandardTextOrVision(row))
            return NormalRequestRecoveryDisposition.Ignore;
        if (!ProviderAttemptDefinitelyFalse(row))
            return NormalRequestRecoveryDisposition.Unknown;
        if (lease is null)
            return NormalRequestRecoveryDisposition.Resume;
        if (lease.Kind != AiProviderDispatchKinds.Standard)
            return NormalRequestRecoveryDisposition.Ignore;
        return lease.Status switch
        {
            "queued" => NormalRequestRecoveryDisposition.Resume,
            "cancelled" => NormalRequestRecoveryDisposition.Cancel,
            "running" when lease.LeaseExpiresAt is { } expires && expires > (now ?? DateTimeOffset.UtcNow)
                => NormalRequestRecoveryDisposition.Ignore,
            _ => NormalRequestRecoveryDisposition.Unknown
        };
    }

    internal static async Task<IReadOnlyList<AiRequestLogEntity>> ReadQueuedGenericCandidatesAsync(
        PimDbContext db, int maximum, CancellationToken ct, DateTimeOffset? now = null)
    {
        var currentNow = now ?? DateTimeOffset.UtcNow;
        var query = WhereGenericWorkerEligible(db.AiRequestLogs.AsNoTracking())
            .Where(x => x.Status == "queued")
            .Where(x => !db.AiProviderDispatchLeases.Any(lease =>
                lease.RequestLogId == x.Id && lease.ConnectionId == x.ProviderConnectionId &&
                lease.Kind == AiProviderDispatchKinds.Standard && lease.Status == "running" &&
                lease.LeaseExpiresAt != null && lease.LeaseExpiresAt > currentNow));
        return await ScanPagesAsync(query, row =>
        {
            // A live foreground claim is allowed to finish or expire before recovery
            // considers this row. Excluding it from the result lets the ordered scan
            // advance to later requests in the same pass.
            if (TryGetDispatchClaim(row, out _, out var claimExpires) && claimExpires > currentNow)
                return false;
            return IsNormalTextOrVision(row) || IsMalformedGenericQueued(row);
        }, maximum, ct);
    }

    private static async Task<IReadOnlyList<AiRequestLogEntity>> ReadExpiredNormalCandidatesAsync(
        PimDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var query = WhereGenericWorkerEligible(db.AiRequestLogs.AsNoTracking())
            .Where(x =>
                ((x.Status == "running" && (x.ExecutionExpiresAt == null || x.ExecutionExpiresAt < now)) ||
                 (x.Status == "preparing" && (x.ExecutionExpiresAt == null || x.ExecutionExpiresAt < now))))
            // A lease that is still valid is an active foreground admission. It must
            // not occupy the first scan page while unrelated expired rows wait behind it.
            .Where(x => !db.AiProviderDispatchLeases.Any(lease =>
                lease.RequestLogId == x.Id && lease.ConnectionId == x.ProviderConnectionId &&
                lease.Kind == AiProviderDispatchKinds.Standard && lease.Status == "running" &&
                lease.LeaseExpiresAt != null && lease.LeaseExpiresAt > now));
        return await ScanPagesAsync(query, row =>
        {
            if (TryGetDispatchClaim(row, out _, out var claimExpires) && claimExpires > now)
                return false;
            if (row.Status == "preparing" && IsPreparationHeartbeatFresh(row, now))
                return false;
            return IsNormalTextOrVision(row) || IsMalformedGeneric(row);
        }, RecoveryBatchSize, ct);
    }

    internal static async Task<IReadOnlyList<AiRequestLogEntity>> ReadVisionPreparationCleanupCandidatesAsync(
        PimDbContext db, int maximum, CancellationToken ct)
    {
        var query = WhereGenericWorkerEligible(db.AiRequestLogs.AsNoTracking())
            .Where(x => (x.Status == "failed" || x.Status == "cancelled" || x.Status == "blocked" ||
                         x.Status == "incomplete") &&
                x.UserId != null &&
                x.InitiatedAt == null &&
                db.AiCallImages.Any(image => image.LogId == x.Id && image.ObjectKey != null));
        return await ScanPagesAsync(query,
            row => (IsNormalVision(row) || IsMalformedGeneric(row)) && ProviderAttemptDefinitelyFalse(row),
            maximum, ct);
    }

    private static async Task<IReadOnlyList<AiRequestLogEntity>> ScanPagesAsync(
        IQueryable<AiRequestLogEntity> query, Func<AiRequestLogEntity, bool> include, int maximum,
        CancellationToken ct)
    {
        var result = new List<AiRequestLogEntity>();
        if (maximum <= 0) return result;
        var skipped = 0;
        while (true)
        {
            // Keep the deterministic ordering while advancing past every SQL-eligible row.
            // The in-memory predicate intentionally handles JSON shape and live owner claims,
            // so a page containing only unrelated formats must not make the worker repeat the
            // same first 200 rows forever. Offset pagination is directly translated by EF/Npgsql
            // and avoids relying on Guid.CompareTo translation for the composite cursor.
            var page = await query.OrderBy(x => x.StartedAt).ThenBy(x => x.Id)
                .Skip(skipped)
                .Take(ScanPageSize).ToListAsync(ct);
            if (page.Count == 0) break;
            skipped += page.Count;
            result.AddRange(page.Where(include));
            if (result.Count >= maximum)
            {
                result.RemoveRange(maximum, result.Count - maximum);
                break;
            }
            if (page.Count < ScanPageSize) break;
        }
        return result;
    }

    internal static async Task<int> RecoverExpiredNormalProviderRequestsAsync(
        PimDbContext db, DateTimeOffset now, CancellationToken ct) =>
        (await RecoverExpiredNormalProviderRequestsWithIdsAsync(db, now, ct)).Count;

    internal static async Task<IReadOnlyList<Guid>> RecoverExpiredNormalProviderRequestsWithIdsAsync(
        PimDbContext db, DateTimeOffset now, CancellationToken ct, ILogger? logger = null)
    {
        var candidates = await ReadExpiredNormalCandidatesAsync(db, now, ct);
        var recovered = new List<Guid>();
        foreach (var candidate in candidates)
        {
            var connectionId = candidate.ProviderConnectionId;
            async Task<bool> CloseCandidateAsync()
            {
                var row = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == candidate.Id, ct);
                if (row is null || row.ProviderConnectionId != connectionId ||
                    row.Status is not ("running" or "preparing") ||
                    (!IsNormalTextOrVision(row) && !IsMalformedGeneric(row)) ||
                    TryGetDispatchClaim(row, out _, out var claimExpires) && claimExpires > now ||
                    row.Status == "running" && row.ExecutionExpiresAt is { } runningExpiry && runningExpiry >= now ||
                    row.Status == "preparing" && row.ExecutionExpiresAt is { } preparingExpiry && preparingExpiry >= now ||
                    row.Status == "preparing" && IsPreparationHeartbeatFresh(row, now))
                    return false;

                var runningLeaseWithoutExpiry = false;
                if (connectionId is { } providerConnectionId)
                {
                    var activeLease = await db.AiProviderDispatchLeases.AsNoTracking()
                        .AnyAsync(x => x.RequestLogId == row.Id && x.ConnectionId == providerConnectionId &&
                            x.Kind == AiProviderDispatchKinds.Standard && x.Status == "running" &&
                            x.LeaseExpiresAt != null && x.LeaseExpiresAt > now, ct);
                    if (activeLease) return false;
                    runningLeaseWithoutExpiry = await db.AiProviderDispatchLeases.AsNoTracking()
                        .AnyAsync(x => x.RequestLogId == row.Id && x.ConnectionId == providerConnectionId &&
                            x.Kind == AiProviderDispatchKinds.Standard && x.Status == "running" &&
                            x.LeaseExpiresAt == null, ct);
                }

                var definitelyNotAttempted = row.Status == "preparing"
                    ? PreparationDefinitelyNotAttempted(row)
                    : ProviderAttemptDefinitelyFalse(row);
                var outcomeUnknown = !definitelyNotAttempted || runningLeaseWithoutExpiry;
                var preparing = row.Status == "preparing";
                var status = outcomeUnknown ? "incomplete" : "failed";
                var errorCode = outcomeUnknown ? "worker_lost_outcome_unknown"
                    : preparing ? "preparing_interrupted" : "provider_not_started";
                var errorMessage = outcomeUnknown ? WorkerLostOutcomeUnknownMessage
                    : preparing ? "普通Provider请求材料尚未完成持久化，进程已中断；未发送模型，请重新发起调用"
                    : "普通Provider请求在Provider调用前中断，模型未发送；请明确发起新调用";
                var metadata = SetProviderAttemptedMetadata(
                    ClearPreparationLeaseMetadata(ClearDispatchClaimMetadata(row.MetadataJson)), outcomeUnknown);
                var expectedStatus = row.Status;
                var expectedMetadata = row.MetadataJson;
                var expectedExecutionExpiresAt = row.ExecutionExpiresAt;
                Expression<Func<AiRequestLogEntity, bool>> expiresCondition = expectedStatus == "running"
                    ? x => x.ExecutionExpiresAt == expectedExecutionExpiresAt &&
                        (x.ExecutionExpiresAt == null || x.ExecutionExpiresAt < now)
                    : x => x.ExecutionExpiresAt == expectedExecutionExpiresAt &&
                        (x.ExecutionExpiresAt == null || x.ExecutionExpiresAt < now);

                int updated;
                if (db.Database.IsRelational())
                {
                    await using var transaction = db.Database.CurrentTransaction is null
                        ? await db.Database.BeginTransactionAsync(ct)
                        : null;
                    var updateQuery = db.AiRequestLogs
                        .Where(x => x.Id == row.Id &&
                            x.SourceObjectType == row.SourceObjectType && x.Purpose == row.Purpose &&
                            x.Status == expectedStatus && x.AttemptNumber == row.AttemptNumber &&
                            x.MetadataJson == expectedMetadata &&
                            x.InitiatedAt == row.InitiatedAt);
                    updateQuery = connectionId is { } providerConnectionId
                        ? updateQuery.Where(x => x.ProviderConnectionId == providerConnectionId)
                        : updateQuery.Where(x => x.ProviderConnectionId == null);
                    updated = await updateQuery
                        .Where(expiresCondition)
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(x => x.Status, status)
                            .SetProperty(x => x.ErrorCode, errorCode)
                            .SetProperty(x => x.ErrorMessage, errorMessage)
                            .SetProperty(x => x.FinishedAt, now)
                            .SetProperty(x => x.ExecutionExpiresAt, (DateTimeOffset?)null)
                            .SetProperty(x => x.MetadataJson, metadata), ct);
                    if (updated != 1) return false;
                    if (connectionId is { } providerConnectionId)
                        await SettleStandardLeasesAsync(db, row.Id, providerConnectionId, now, outcomeUnknown, ct);
                    if (transaction is not null) await transaction.CommitAsync(ct);
                    return true;
                }
                else
                {
                    var current = await db.AiRequestLogs.SingleOrDefaultAsync(x => x.Id == row.Id, ct);
                    if (current is null || current.ProviderConnectionId != connectionId ||
                        current.SourceObjectType != row.SourceObjectType || current.Purpose != row.Purpose ||
                        current.Status != expectedStatus || current.AttemptNumber != row.AttemptNumber ||
                        current.MetadataJson != expectedMetadata ||
                        current.InitiatedAt != row.InitiatedAt ||
                        current.ExecutionExpiresAt != expectedExecutionExpiresAt ||
                        expectedStatus == "running" && current.ExecutionExpiresAt is { } currentExpiry && currentExpiry >= now ||
                        expectedStatus == "preparing" && current.ExecutionExpiresAt is { } currentPreparingExpiry && currentPreparingExpiry >= now ||
                        expectedStatus == "preparing" && IsPreparationHeartbeatFresh(current, now))
                        return false;
                    current.Status = status; current.ErrorCode = errorCode; current.ErrorMessage = errorMessage;
                    current.FinishedAt = now; current.ExecutionExpiresAt = null; current.MetadataJson = metadata;
                    await db.SaveChangesAsync(ct);
                    updated = 1;
                }
                if (updated != 1) return false;
                if (connectionId is { } providerConnectionId)
                    await SettleStandardLeasesAsync(db, row.Id, providerConnectionId, now, outcomeUnknown, ct);
                return true;
            }
            try
            {
                var closed = connectionId is { } providerConnectionId
                    ? await WithDispatchLockAsync(db, providerConnectionId, CloseCandidateAsync, ct)
                    : await WithRequestLockAsync(candidate.Id, CloseCandidateAsync, ct);
                if (closed)
                    recovered.Add(candidate.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                db.ChangeTracker.Clear();
                logger?.LogWarning(error, "普通Provider请求过期收敛失败 {RequestLogId}", candidate.Id);
            }
        }
        return recovered;
    }

    private static async Task RecoverExpiredSpecializedRequestsAsync(
        PimDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.Status == "running" && (x.ExecutionExpiresAt == null || x.ExecutionExpiresAt < now) &&
                (x.Purpose == "ai.connection-test" || x.Purpose == "ai.asr-url-call") &&
                !db.AiProviderDispatchLeases.Any(lease =>
                    lease.RequestLogId == x.Id && lease.ConnectionId == x.ProviderConnectionId &&
                    lease.Kind == AiProviderDispatchKinds.Standard && lease.Status == "running" &&
                    lease.LeaseExpiresAt != null && lease.LeaseExpiresAt > now))
            .OrderBy(x => x.StartedAt).ThenBy(x => x.Id).ToListAsync(ct);
        foreach (var candidate in rows)
        {
            if (!IsSpecializedRecoverySource(candidate)) continue;
            var close = async () =>
            {
                var row = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == candidate.Id, ct);
                if (row is null || row.Status != "running" ||
                    row.Purpose is not ("ai.connection-test" or "ai.asr-url-call") ||
                    row.ExecutionExpiresAt is { } expires && expires >= now) return false;
                if (row.ProviderConnectionId is { } providerConnectionId)
                {
                    var activeLease = await db.AiProviderDispatchLeases.AsNoTracking().AnyAsync(x =>
                        x.RequestLogId == row.Id && x.ConnectionId == providerConnectionId &&
                        x.Kind == AiProviderDispatchKinds.Standard && x.Status == "running" &&
                        x.LeaseExpiresAt != null && x.LeaseExpiresAt > now, ct);
                    if (activeLease) return false;
                }
                var metadata = SetProviderAttemptedMetadata(ClearDispatchClaimMetadata(row.MetadataJson), true);
                int updated;
                if (db.Database.IsRelational())
                {
                    updated = await db.AiRequestLogs.Where(x => x.Id == row.Id &&
                            x.ProviderConnectionId == row.ProviderConnectionId && x.SourceObjectType == row.SourceObjectType &&
                            x.Purpose == row.Purpose && x.Status == "running" && x.MetadataJson == row.MetadataJson &&
                            (x.ExecutionExpiresAt == null || x.ExecutionExpiresAt < now))
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(x => x.Status, "incomplete")
                            .SetProperty(x => x.ErrorCode, "outcome_unknown")
                            .SetProperty(x => x.ErrorMessage, WorkerLostOutcomeUnknownMessage)
                            .SetProperty(x => x.FinishedAt, now)
                            .SetProperty(x => x.ExecutionExpiresAt, (DateTimeOffset?)null)
                            .SetProperty(x => x.MetadataJson, metadata), ct);
                }
                else
                {
                    var tracked = db.AiRequestLogs.Local.SingleOrDefault(x => x.Id == row.Id);
                    var target = tracked ?? row;
                    target.Status = "incomplete"; target.ErrorCode = "outcome_unknown";
                    target.ErrorMessage = WorkerLostOutcomeUnknownMessage; target.FinishedAt = now;
                    target.ExecutionExpiresAt = null; target.MetadataJson = metadata;
                    if (tracked is null) db.AiRequestLogs.Update(target);
                    await db.SaveChangesAsync(ct); updated = 1;
                }
                if (updated != 1) return false;
                if (row.ProviderConnectionId is { } connectionId)
                    await SettleStandardLeasesAsync(db, row.Id, connectionId, now, true, ct);
                return true;
            };
            try
            {
                if (candidate.ProviderConnectionId is { } connectionId)
                    await WithDispatchLockAsync(db, connectionId, close, ct);
                else
                    await WithRequestLockAsync(candidate.Id, close, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                db.ChangeTracker.Clear();
                // One specialized record must not prevent the next expired record from
                // reaching its own recovery state machine.
            }
        }
    }

    internal static async Task<string?> RenewPreparingLeaseAsync(
        PimDbContext db, Guid owner, Guid logId, string ownerToken, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == logId, ct);
        if (row is null || row.UserId != owner || row.Status != "preparing" || row.InitiatedAt is not null ||
            !ProviderAttemptDefinitelyFalse(row) || !IsPreparationOwner(row, ownerToken) ||
            row.ExecutionExpiresAt is not { } expires || expires <= now) return null;
        async Task<string?> RenewAsync()
        {
            var expectedMetadata = row.MetadataJson;
            var expectedExpiry = row.ExecutionExpiresAt;
            var metadata = SetPreparationLeaseMetadata(expectedMetadata, ownerToken, now);
            var executionExpiresAt = now.Add(PreparationLeaseDuration);
            int updated;
            if (db.Database.IsRelational())
            {
                updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE ai_request_logs
                    SET metadata_json = {metadata}, execution_expires_at = {executionExpiresAt}
                    WHERE id = {logId}
                      AND user_id = {owner}
                      AND status = 'preparing'
                      AND initiated_at IS NULL
                      AND metadata_json = {expectedMetadata}
                      AND execution_expires_at = {expectedExpiry}
                      AND execution_expires_at > clock_timestamp()
                    """, ct);
            }
            else
            {
                var current = await db.AiRequestLogs.SingleOrDefaultAsync(x => x.Id == logId, ct);
                if (current is not null) await db.Entry(current).ReloadAsync(ct);
                if (current is null || db.Entry(current).State == EntityState.Detached ||
                    current.UserId != owner || current.Status != "preparing" ||
                    current.InitiatedAt is not null || current.MetadataJson != expectedMetadata ||
                    current.ExecutionExpiresAt != expectedExpiry ||
                    current.ExecutionExpiresAt is not { } currentExpiry || currentExpiry <= now) return null;
                current.MetadataJson = metadata; current.ExecutionExpiresAt = executionExpiresAt;
                await db.SaveChangesAsync(ct); updated = 1;
            }
            return updated == 1 ? metadata : null;
        }

        return row.ProviderConnectionId is { } connectionId
            ? await WithDispatchLockAsync(db, connectionId, RenewAsync, ct)
            : await WithRequestLockAsync(logId, RenewAsync, ct);
    }

    internal static async Task<bool> TryClaimDispatchAsync(
        PimDbContext db, AiRequestLogEntity row, string ownerToken, string ownerKind,
        DateTimeOffset now, CancellationToken ct)
    {
        if (row.ProviderConnectionId is not { } connectionId) return true;
        return await WithDispatchLockAsync(db, connectionId, async () =>
        {
            var current = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (current is null || current.Status != "queued" || current.ProviderConnectionId != connectionId ||
                current.InitiatedAt is not null ||
                !ProviderAttemptDefinitelyFalse(current)) return false;
            // Specialized callers have their own durable task authorization and recovery
            // state machine. They still use the provider admission lease, but must not be
            // forced through the generic text/vision recovery claim.
            if (!IsStandardTextOrVision(current))
            {
                row.MetadataJson = current.MetadataJson;
                return true;
            }
            if (TryGetDispatchClaim(current, out _, out var expires) && expires > now) return false;
            var metadata = SetDispatchClaimMetadata(current.MetadataJson, ownerToken, ownerKind,
                now.Add(DispatchClaimDuration));
            int updated;
            if (db.Database.IsRelational())
            {
                updated = await db.AiRequestLogs.Where(x => x.Id == current.Id && x.Status == "queued" &&
                        x.ProviderConnectionId == connectionId && x.InitiatedAt == null &&
                        x.SourceObjectType == current.SourceObjectType && x.Purpose == current.Purpose &&
                        x.MetadataJson == current.MetadataJson)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.MetadataJson, metadata), ct);
            }
            else
            {
                var tracked = db.AiRequestLogs.Local.SingleOrDefault(x => x.Id == current.Id);
                var target = tracked ?? current;
                target.MetadataJson = metadata;
                if (tracked is null) db.AiRequestLogs.Update(target);
                await db.SaveChangesAsync(ct); updated = 1;
            }
            if (updated != 1) return false;
            row.MetadataJson = metadata;
            return true;
        }, ct);
    }

    /// <summary>
    /// Releases an admission that was acquired by a foreground/recovery owner but could
    /// not be promoted. The request claim must still belong to that owner. If recovery has
    /// already taken over the claim, this method leaves the lease untouched so the new owner
    /// can finish the admission instead of losing capacity underneath an in-flight call.
    /// </summary>
    internal static async Task<bool> ReleaseUnpromotedDispatchAsync(
        PimDbContext db, AiRequestLogEntity expectedRow, AiProviderDispatchLease lease,
        string ownerToken, string ownerKind, DateTimeOffset now, CancellationToken ct)
    {
        if (lease.Kind != AiProviderDispatchKinds.Standard ||
            expectedRow.ProviderConnectionId != lease.ConnectionId)
            return false;

        return await WithDispatchLockAsync(db, lease.ConnectionId, async () =>
        {
            var current = await db.AiRequestLogs.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == expectedRow.Id, ct);
            var currentLease = await db.AiProviderDispatchLeases.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == lease.Id, ct);
            if (current is null || currentLease is null || current.Status != "queued" ||
                current.ProviderConnectionId != lease.ConnectionId || current.InitiatedAt is not null ||
                current.SourceObjectType != expectedRow.SourceObjectType ||
                current.Purpose != expectedRow.Purpose ||
                !ProviderAttemptDefinitelyFalse(current) ||
                currentLease.ConnectionId != lease.ConnectionId || currentLease.RequestLogId != current.Id ||
                currentLease.Kind != AiProviderDispatchKinds.Standard || currentLease.Status != "running" ||
                currentLease.SchedulingRevision != lease.SchedulingRevision ||
                currentLease.LeaseExpiresAt is not { } leaseExpires || leaseExpires <= now)
                return false;
            if (IsStandardTextOrVision(current) &&
                (!TryGetDispatchClaim(current, out var currentOwner, out var currentKind, out _) ||
                 !string.Equals(currentOwner, ownerToken, StringComparison.Ordinal) ||
                 !string.Equals(currentKind, ownerKind, StringComparison.Ordinal)))
                return false;

            if (db.Database.IsRelational())
            {
                await using var transaction = db.Database.CurrentTransaction is null
                    ? await db.Database.BeginTransactionAsync(ct)
                    : null;
                var updated = await db.AiProviderDispatchLeases
                    .Where(x => x.Id == lease.Id && x.ConnectionId == lease.ConnectionId &&
                        x.RequestLogId == current.Id && x.Kind == AiProviderDispatchKinds.Standard &&
                        x.Status == "running" && x.SchedulingRevision == lease.SchedulingRevision &&
                        x.LeaseExpiresAt != null && x.LeaseExpiresAt > now)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(x => x.Status, "cancelled")
                        .SetProperty(x => x.ReleasedAt, now), ct);
                if (updated != 1) return false;
                var clearedMetadata = ClearDispatchClaimMetadata(current.MetadataJson);
                var requestUpdated = await db.AiRequestLogs
                    .Where(x => x.Id == current.Id && x.Status == "queued" &&
                        x.ProviderConnectionId == lease.ConnectionId && x.SourceObjectType == expectedRow.SourceObjectType &&
                        x.Purpose == expectedRow.Purpose && x.AttemptNumber == current.AttemptNumber &&
                        x.ExecutionExpiresAt == current.ExecutionExpiresAt && x.InitiatedAt == null &&
                        x.MetadataJson == current.MetadataJson)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.MetadataJson, clearedMetadata), ct);
                if (requestUpdated != 1) return false;
                if (transaction is not null) await transaction.CommitAsync(ct);
                return true;
            }

            var tracked = await db.AiProviderDispatchLeases.SingleOrDefaultAsync(x => x.Id == lease.Id, ct);
            if (tracked is not null)
            {
                await db.Entry(tracked).ReloadAsync(ct);
                if (db.Entry(tracked).State == EntityState.Detached) return false;
            }
            tracked = db.AiProviderDispatchLeases.Local.SingleOrDefault(x => x.Id == lease.Id);
            if (tracked is null || tracked.Status != "running" || tracked.ConnectionId != lease.ConnectionId ||
                tracked.RequestLogId != current.Id || tracked.Kind != AiProviderDispatchKinds.Standard ||
                tracked.SchedulingRevision != lease.SchedulingRevision ||
                tracked.LeaseExpiresAt is not { } trackedExpiry || trackedExpiry <= now)
                return false;
            var trackedRequest = db.AiRequestLogs.Local.SingleOrDefault(x => x.Id == current.Id);
            if (trackedRequest is not null)
            {
                await db.Entry(trackedRequest).ReloadAsync(ct);
                if (db.Entry(trackedRequest).State == EntityState.Detached) return false;
            }
            trackedRequest = db.AiRequestLogs.Local.SingleOrDefault(x => x.Id == current.Id);
            if (trackedRequest is not null && (trackedRequest.Status != "queued" ||
                trackedRequest.ProviderConnectionId != lease.ConnectionId || trackedRequest.InitiatedAt is not null ||
                trackedRequest.AttemptNumber != current.AttemptNumber ||
                trackedRequest.ExecutionExpiresAt != current.ExecutionExpiresAt ||
                trackedRequest.MetadataJson != current.MetadataJson ||
                !TryGetDispatchClaim(trackedRequest, out var trackedOwner, out var trackedKind, out _) ||
                !string.Equals(trackedOwner, ownerToken, StringComparison.Ordinal) ||
                !string.Equals(trackedKind, ownerKind, StringComparison.Ordinal)))
                return false;
            tracked.Status = "cancelled";
            tracked.ReleasedAt = now;
            var request = trackedRequest ?? current;
            request.MetadataJson = ClearDispatchClaimMetadata(current.MetadataJson);
            if (trackedRequest is null) db.AiRequestLogs.Update(request);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }

    internal static async Task<string?> RenewDispatchClaimAsync(
        PimDbContext db, Guid logId, Guid connectionId, string ownerToken, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == logId, ct);
        if (row is null || row.Status != "queued" || row.ProviderConnectionId != connectionId ||
            row.InitiatedAt is not null || !ProviderAttemptDefinitelyFalse(row) ||
            !TryGetDispatchClaim(row, out var currentToken, out var expires) ||
            !string.Equals(currentToken, ownerToken, StringComparison.Ordinal) || expires <= now) return null;
        async Task<string?> RenewAsync()
        {
            var expectedMetadata = row.MetadataJson;
            var metadata = SetDispatchClaimMetadata(expectedMetadata, ownerToken,
                GetDispatchClaimKind(expectedMetadata), now.Add(DispatchClaimDuration));
            int updated;
            if (db.Database.IsRelational())
            {
                updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE ai_request_logs
                    SET metadata_json = {metadata}
                    WHERE id = {logId}
                      AND status = 'queued'
                      AND provider_connection_id = {connectionId}
                      AND initiated_at IS NULL
                      AND metadata_json = {expectedMetadata}
                      AND metadata_json ->> 'providerAttempted' = 'false'
                      AND metadata_json ->> 'dispatchOwnerToken' = {ownerToken}
                      AND (metadata_json ->> 'dispatchOwnerExpiresAt')::timestamptz > clock_timestamp()
                    """, ct);
            }
            else
            {
                var current = await db.AiRequestLogs.SingleOrDefaultAsync(x => x.Id == logId, ct);
                if (current is not null) await db.Entry(current).ReloadAsync(ct);
                if (current is null || db.Entry(current).State == EntityState.Detached ||
                    current.Status != "queued" || current.ProviderConnectionId != connectionId ||
                    current.InitiatedAt is not null || current.MetadataJson != expectedMetadata ||
                    !ProviderAttemptDefinitelyFalse(current) ||
                    !TryGetDispatchClaim(current, out var currentOwner, out var currentExpires) ||
                    !string.Equals(currentOwner, ownerToken, StringComparison.Ordinal) || currentExpires <= now)
                    return null;
                current.MetadataJson = metadata;
                await db.SaveChangesAsync(ct);
                updated = 1;
            }
            return updated == 1 ? metadata : null;
        }

        return await WithDispatchLockAsync(db, connectionId, RenewAsync, ct);
    }

    private static string GetDispatchClaimKind(string metadata)
    {
        try
        {
            using var document = JsonDocument.Parse(metadata);
            return document.RootElement.TryGetProperty(DispatchOwnerKindProperty, out var kind) &&
                kind.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(kind.GetString())
                ? kind.GetString()! : "foreground";
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return "foreground";
        }
    }

    internal static async Task SettleStandardLeasesAsync(
        PimDbContext db, Guid requestId, Guid connectionId, DateTimeOffset now, bool providerAttempted, CancellationToken ct)
    {
        var runningStatus = providerAttempted ? "unknown" : "cancelled";
        var query = db.AiProviderDispatchLeases.Where(x => x.RequestLogId == requestId &&
            x.ConnectionId == connectionId && x.Kind == AiProviderDispatchKinds.Standard &&
            (x.Status == "running" || x.Status == "queued"));
        if (db.Database.IsRelational())
        {
            await query.Where(x => x.Status == "running").ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Status, runningStatus).SetProperty(x => x.ReleasedAt, now), ct);
            await query.Where(x => x.Status == "queued").ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Status, "cancelled").SetProperty(x => x.ReleasedAt, now), ct);
            return;
        }
        var rows = await query.ToListAsync(ct);
        foreach (var row in rows)
        {
            row.Status = row.Status == "running" ? runningStatus : "cancelled";
            row.ReleasedAt = now;
        }
        if (rows.Count > 0) await db.SaveChangesAsync(ct);
    }

    private static bool TryGetPreparationHeartbeat(AiRequestLogEntity row, out DateTimeOffset heartbeat) =>
        TryGetDateProperty(row.MetadataJson, PreparationHeartbeatProperty, out heartbeat);

    private static bool TryGetStringProperty(string? metadata, string property, out string? value)
    {
        value = null;
        try
        {
            using var document = JsonDocument.Parse(metadata ?? "{}");
            if (!document.RootElement.TryGetProperty(property, out var element) ||
                element.ValueKind != JsonValueKind.String) return false;
            value = element.GetString();
            return !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryGetDateProperty(string? metadata, string property, out DateTimeOffset value)
    {
        value = default;
        return TryGetStringProperty(metadata, property, out var raw) &&
            DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);
    }

    private static JsonObject ParseObject(string? metadata)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(metadata) ? "{}" : metadata) as JsonObject
                ?? new JsonObject();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return new JsonObject();
        }
    }

    private static long DispatchLockKey(Guid connectionId)
    {
        var bytes = connectionId.ToByteArray();
        return BitConverter.ToInt64(bytes, 0) ^ BitConverter.ToInt64(bytes, 8) ^ DispatchLockSalt;
    }
}

public sealed class AiTextCallGate
{
    private readonly SemaphoreSlim _gate = new(4, 4);
    private readonly SemaphoreSlim _visionGate = new(2, 2);
    private readonly SemaphoreSlim _asrGate = new(2, 2);
    // Keep the legacy in-process busy signal observable while provider scheduling is enabled.
    // The durable provider pool remains the normal capacity control.
    public bool IsAsrAtCapacity => _asrGate.CurrentCount == 0;
    public bool TryEnter(bool vision = false, bool asr = false)
    {
        if (vision && asr) throw new ArgumentException("A call has one media kind");
        if (vision && !_visionGate.Wait(0)) return false;
        if (asr && !_asrGate.Wait(0)) return false;
        if (_gate.Wait(0)) return true;
        if (vision) _visionGate.Release();
        if (asr) _asrGate.Release();
        return false;
    }
    public void Exit(bool vision = false, bool asr = false)
    {
        _gate.Release();
        if (vision) _visionGate.Release();
        if (asr) _asrGate.Release();
    }
}
