using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Ai;

public static class AiCallRecovery
{
    internal const string WorkerLostOutcomeUnknownMessage =
        "普通Provider请求在进程恢复时未确认服务商结果；请先核对调用记录，不要自动重发。";

    public static async Task RecoverExpiredAsync(PimDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var query = db.AiRequestLogs.Where(x => x.Status == "running" && x.ExecutionExpiresAt < now);
        const string message = "请求执行期限已过，结果未确认；请先核对记录，重新调用会产生新的请求。";
        if (db.Database.IsRelational())
            await query.ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, "incomplete")
                .SetProperty(x => x.ErrorCode, "outcome_unknown").SetProperty(x => x.ErrorMessage, message)
                .SetProperty(x => x.FinishedAt, x => x.ExecutionExpiresAt), ct);
        else
        {
            var rows = await query.ToListAsync(ct);
            foreach (var row in rows)
            { row.Status = "incomplete"; row.ErrorCode = "outcome_unknown"; row.ErrorMessage = message; row.FinishedAt = row.ExecutionExpiresAt; }
            if (rows.Count > 0) await db.SaveChangesAsync(ct);
        }
    }

    internal static bool IsStandardTextOrVision(AiRequestLogEntity row)
    {
        if (row.ProviderConnectionId is null) return false;
        return IsStandardTextOrVisionMetadata(row.MetadataJson);
    }

    private static bool IsStandardTextOrVisionMetadata(string? metadata)
    {
        try
        {
            using var document = JsonDocument.Parse(metadata ?? "{}");
            if (!document.RootElement.TryGetProperty("recordFormat", out var format) ||
                format.ValueKind != JsonValueKind.String) return false;
            return format.GetString() is "sdk-text-v1" or "sdk-vision-v1";
        }
        catch (JsonException)
        {
            return false;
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
        catch (JsonException)
        {
            return false;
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
        AiRequestLogEntity row, AiProviderDispatchLeaseEntity? lease)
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
            _ => NormalRequestRecoveryDisposition.Unknown
        };
    }

    internal static string SetProviderAttemptedMetadata(string? metadata, bool? attempted)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(string.IsNullOrWhiteSpace(metadata) ? "{}" : metadata)
                as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            root = new JsonObject();
        }
        root["providerAttempted"] = attempted;
        return root.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    internal static async Task<int> RecoverExpiredNormalProviderRequestsAsync(
        PimDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var candidates = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.Status == "running" && x.ProviderConnectionId != null &&
                        (x.ExecutionExpiresAt == null || x.ExecutionExpiresAt < now))
            .Select(x => new { x.Id, x.MetadataJson })
            .Take(200)
            .ToListAsync(ct);
        var ids = candidates
            .Where(x => IsStandardTextOrVisionMetadata(x.MetadataJson))
            .Select(x => x.Id)
            .ToArray();
        if (ids.Length == 0) return 0;

        if (!db.Database.IsRelational())
        {
            var rows = await db.AiRequestLogs.Where(x => ids.Contains(x.Id) && x.Status == "running")
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                row.Status = "incomplete";
                row.ErrorCode = "worker_lost_outcome_unknown";
                row.ErrorMessage = WorkerLostOutcomeUnknownMessage;
                row.FinishedAt = now;
                row.ExecutionExpiresAt = null;
                row.MetadataJson = SetProviderAttemptedMetadata(row.MetadataJson, true);
            }
            if (rows.Count > 0) await db.SaveChangesAsync(ct);
            return rows.Count;
        }

        var recovered = 0;
        foreach (var id in ids)
        {
            var candidate = candidates.Single(x => x.Id == id);
            var metadata = SetProviderAttemptedMetadata(candidate.MetadataJson, true);
            recovered += await db.AiRequestLogs
                .Where(x => x.Id == id && x.Status == "running")
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.Status, "incomplete")
                    .SetProperty(x => x.ErrorCode, "worker_lost_outcome_unknown")
                    .SetProperty(x => x.ErrorMessage, WorkerLostOutcomeUnknownMessage)
                    .SetProperty(x => x.FinishedAt, now)
                    .SetProperty(x => x.ExecutionExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.MetadataJson, metadata), ct);
        }
        return recovered;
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
    public void Exit(bool vision = false, bool asr = false) { _gate.Release(); if (vision) _visionGate.Release(); if (asr) _asrGate.Release(); }
}
