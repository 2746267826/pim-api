using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Ai.Asr.Mimo;

/// <summary>Each expected item is one request. A later retry job has its own submission identity.</summary>
internal static class AiBatchUsage
{
    internal const string SourceType = "note-asr-batch";

    internal static async Task<AiRequestLogEntity[]> SubmitAsync(PimDbContext db,
        NoteAsrBatchJobEntity job, AiModelProfileEntity model, string[] customIds,
        IReadOnlyDictionary<string, string> requestPayloads, string secret, CancellationToken ct)
    {
        // Only the winner of the durable create claim reaches this boundary. Uploading a file
        // or replaying an existing intent does not start a billable item.
        var pricing = await AiPricingService.FreezeAsync(db, model.Id, true, ct);
        var submitted = DateTimeOffset.UtcNow;
        var rows = customIds.Select(id => new AiRequestLogEntity
        {
            UserId = job.OwnerId,
            SourceObjectType = SourceType,
            SourceObjectId = job.Id.ToString("D"),
            CorrelationId = Correlation(job.Id, id),
            ProviderConnectionId = model.ProviderConnectionId,
            ModelProfileId = model.Id,
            ModelProfileName = model.Name,
            ModelRevision = job.ProfileRevision,
            Provider = MimoMultimodalPreset.PresetId,
            Model = job.Model,
            Module = "notes",
            Purpose = "ai.asr-batch",
            AttemptNumber = 1,
            MaxAttempts = 1,
            StartedAt = submitted,
            InitiatedAt = null,
            ExecutionExpiresAt = submitted.AddHours(24),
            Status = "preparing",
            RequestPayloadJson = SafeRequest(requestPayloads, id, secret),
            RequestMessagesJson = RequestMessages(SafeRequest(requestPayloads, id, secret)),
            MetadataJson = Metadata(providerAttempted: false, submissionState: "not_submitted",
                requestBodyCaptured: requestPayloads.ContainsKey(id), responseBodyComplete: false),
            BillingJson = pricing
        }).ToArray();
        db.AiRequestLogs.AddRange(rows);
        await db.SaveChangesAsync(ct);
        return rows;
    }

    internal static async Task MarkCreateStartedAsync(PimDbContext db,
        IEnumerable<AiRequestLogEntity> rows, DateTimeOffset initiatedAt, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            row.InitiatedAt = initiatedAt;
            row.Status = "running";
            row.MetadataJson = Metadata(providerAttempted: true, submissionState: "unknown",
                requestBodyCaptured: true, responseBodyComplete: false);
        }
        await db.SaveChangesAsync(ct);
    }

    internal static async Task MarkCreateAcceptedAsync(PimDbContext db,
        IEnumerable<AiRequestLogEntity> rows, string? responseBody, string secret, CancellationToken ct)
    {
        var safeResponse = responseBody is null ? null : SafeJson(responseBody, secret, out _);
        foreach (var row in rows)
        {
            row.Status = "running";
            row.ErrorCode = null;
            row.ErrorMessage = null;
            row.MetadataJson = Metadata(providerAttempted: true, submissionState: "accepted",
                requestBodyCaptured: true, responseBodyComplete: false,
                batchCreateResponseJson: safeResponse);
        }
        await db.SaveChangesAsync(ct);
    }

    internal static void FinishUnconfirmed(IEnumerable<AiRequestLogEntity> rows, bool rejected = false,
        bool submissionAccepted = false, string? errorMessage = null, string? secret = null)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var row in rows.Where(x => x.Status is "running" or "preparing" or "incomplete"))
        {
            var previousMetadata = row.MetadataJson;
            var contentPurged = AiRequestContentPurger.IsPurged(previousMetadata);
            row.FinishedAt ??= now;
            row.Status = rejected ? "failed" : "incomplete";
            row.ErrorCode = rejected ? "batch_create_rejected" : "outcome_unknown";
            var errorRedacted = false;
            row.ErrorMessage = contentPurged ? null : Safe(errorMessage, secret, out errorRedacted);
            if (!contentPurged) row.ContentRedacted = row.ContentRedacted == true || errorRedacted;
            row.MetadataJson = AiRequestContentPurger.PreservePurgeMarker(previousMetadata,
                Metadata(providerAttempted: row.InitiatedAt is not null,
                submissionState: submissionAccepted ? "accepted" : rejected ? "rejected" : "unknown",
                requestBodyCaptured: row.RequestPayloadJson != "{}", responseBodyComplete: false,
                outcomeKnown: rejected ? true : null));
        }
    }

    internal static async Task PersistUnconfirmedAsync(PimDbContext db,
        IEnumerable<AiRequestLogEntity> rows, bool rejected, CancellationToken ct,
        bool submissionAccepted = false, string? errorMessage = null, string? secret = null)
    {
        var snapshots = rows.DistinctBy(x => x.Id).ToArray();
        var ids = snapshots.Select(x => x.Id).ToArray();
        if (ids.Length == 0) return;
        var persisted = await db.AiRequestLogs.Where(x => ids.Contains(x.Id))
            .ToListAsync(ct);
        var byId = snapshots.ToDictionary(x => x.Id);
        foreach (var row in persisted)
        {
            if (row.Status is not ("running" or "preparing" or "incomplete")) continue;
            var previousMetadata = row.MetadataJson;
            var contentPurged = AiRequestContentPurger.IsPurged(previousMetadata);
            var source = byId[row.Id];
            row.FinishedAt ??= DateTimeOffset.UtcNow;
            row.Status = rejected ? "failed" : "incomplete";
            row.ErrorCode = rejected ? "batch_create_rejected" : "outcome_unknown";
            var errorRedacted = false;
            row.ErrorMessage = contentPurged ? null : Safe(errorMessage, secret, out errorRedacted);
            if (!contentPurged) row.ContentRedacted = row.ContentRedacted == true || errorRedacted;
            row.MetadataJson = AiRequestContentPurger.PreservePurgeMarker(previousMetadata,
                Metadata(providerAttempted: source.InitiatedAt is not null,
                submissionState: submissionAccepted ? "accepted" : rejected ? "rejected" : "unknown",
                requestBodyCaptured: row.RequestPayloadJson != "{}", responseBodyComplete: false,
                outcomeKnown: rejected ? true : null));
        }
        await db.SaveChangesAsync(ct);
    }

    internal static IQueryable<AiRequestLogEntity> Rows(PimDbContext db, NoteAsrBatchJobEntity job)
    {
        var id = job.Id.ToString("D");
        return db.AiRequestLogs.Where(x => x.SourceObjectType == SourceType && x.SourceObjectId == id &&
            x.UserId == job.OwnerId);
    }

    internal static async Task RecordAsync(PimDbContext db, NoteAsrBatchJobEntity job,
        MimoBatchReconciliation result, AiUsageLimitService? reminders, string secret,
        CancellationToken ct)
    {
        var rows = await Rows(db, job).ToDictionaryAsync(x => x.CorrelationId, ct);
        var now = DateTimeOffset.UtcNow;
        AiRequestLogEntity? receipt = null;
        foreach (var item in result.Items)
        {
            if (item.Disposition == MimoBatchItemDisposition.UnknownCustomId ||
                !rows.TryGetValue(Correlation(job.Id, item.CustomId), out var row)) continue;
            var previousMetadata = row.MetadataJson;
            var contentPurged = AiRequestContentPurger.IsPurged(previousMetadata);
            if (item.Disposition is MimoBatchItemDisposition.Duplicate or MimoBatchItemDisposition.Missing ||
                item.Occurrences != 1)
            {
                // A duplicate carries the first body only. Its identity is ambiguous.
                FinishUnconfirmed([row], submissionAccepted: true,
                    errorMessage: item.ErrorMessage, secret: secret);
                row.ErrorCode = "batch_result_ambiguous";
                row.MetadataJson = AiRequestContentPurger.PreservePurgeMarker(previousMetadata,
                    Metadata(providerAttempted: true, submissionState: "accepted",
                    requestBodyCaptured: row.RequestPayloadJson != "{}", responseBodyComplete: false,
                    outcomeKnown: false));
                continue;
            }
            row.FinishedAt ??= now;
            row.Status = item.Disposition == MimoBatchItemDisposition.AsrSucceeded ? "succeeded" : "failed";
            row.ErrorCode = row.Status == "succeeded" ? null : item.ErrorCode ?? "provider_error";
            if (contentPurged)
            {
                row.RequestMessagesJson = "[]";
                row.RequestPayloadJson = "{}";
                row.ResponseText = null;
                row.ResponseRawJson = "{}";
                row.ErrorMessage = null;
            }
            else
            {
                row.ResponseText = Safe(item.Content, secret, out var textRedacted);
                row.ErrorMessage = Safe(item.ErrorMessage, secret, out var errorRedacted);
                row.ResponseRawJson = item.RawJsonl is { } rawLine
                    ? SafeJson(rawLine, secret, out var rawRedacted)
                    : SafeJson(item.RawBody ?? item.FailureUsageJson ?? "{}", secret, out rawRedacted);
                row.ContentRedacted = row.ContentRedacted == true || item.ContentRedacted ||
                    textRedacted || errorRedacted || rawRedacted;
            }
            row.MetadataJson = AiRequestContentPurger.PreservePurgeMarker(previousMetadata,
                Metadata(providerAttempted: true, submissionState: "accepted",
                requestBodyCaptured: row.RequestPayloadJson != "{}", responseBodyComplete: item.RawJsonl is not null,
                outcomeKnown: true));
            AiRequestBilling.Record(row, item.RawBody ?? item.FailureUsageJson);
            receipt ??= row;
        }
        // Evidence import has a separate transaction and may fail or clear the change tracker.
        // Save the metering facts first, so a retry updates the same rows even after a restart.
        await db.SaveChangesAsync(ct);
        if (reminders is not null && receipt is not null) await reminders.EvaluateReceiptAsync(receipt);
    }

    internal static async Task<MimoBatchReconciliation> RedactPurgedItemsAsync(PimDbContext db,
        NoteAsrBatchJobEntity job, MimoBatchReconciliation result, CancellationToken ct)
    {
        var purgedCustomIds = await Rows(db, job).AsNoTracking()
            .Where(row => row.MetadataJson.Contains("\"contentPurged\":true"))
            .Select(row => row.CorrelationId)
            .ToListAsync(ct);
        var prefix = job.Id.ToString("N") + ":";
        var purged = purgedCustomIds.Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
            .Select(id => id[prefix.Length..]).ToHashSet(StringComparer.Ordinal);
        if (purged.Count == 0) return result;
        var items = result.Items.Select(item => !purged.Contains(item.CustomId) ? item : item with
        {
            Content = null,
            RawBody = null,
            ErrorMessage = null,
            FailureUsageJson = null,
            RawJsonl = null,
            ContentPurged = true
        }).ToArray();
        return result with { Items = items };
    }

    internal static async Task ClearSensitiveSnapshotsIfEligibleAsync(PimDbContext db,
        NoteAsrBatchJobEntity job, Guid? pendingPurgedLogId, CancellationToken ct)
    {
        var settled = job.OutputImportedAt is not null && MimoBatchStatus.IsTerminal(
            MimoBatchStatus.Normalize(job.StatusRaw)) ||
            job.BatchId is null && job.Status == "Failed" && job.LastErrorCode is not
                ("batch_create_unknown" or "batch_upload_unknown" or "batch_upload_reference_unpersisted" or
                 "batch_task_checkpoint_pending");
        if (!settled) return;

        var rows = await Rows(db, job).AsNoTracking()
            .Select(row => new { row.Id, row.MetadataJson }).ToListAsync(ct);
        if (rows.Count == 0 || rows.Any(row => row.Id != pendingPurgedLogId &&
                !AiRequestContentPurger.IsPurged(row.MetadataJson))) return;

        job.CredentialSecret = string.Empty;
        job.IntentJson = "{}";
        job.ResultJson = null;
        job.LastErrorMessage = null;
        job.Revision = Guid.NewGuid();
        job.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private static string Correlation(Guid id, string customId) => $"{id:N}:{customId}";

    private static string SafeRequest(IReadOnlyDictionary<string, string> payloads, string customId, string secret) =>
        payloads.TryGetValue(customId, out var payload)
            ? SafeJson(payload, secret, out _)
            : "{}";

    private static string RequestMessages(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty("body", out var body) &&
                body.TryGetProperty("messages", out var messages) ? messages.GetRawText() : "[]";
        }
        catch (JsonException) { return "[]"; }
    }

    private static string Metadata(bool providerAttempted, string submissionState,
        bool requestBodyCaptured, bool responseBodyComplete, bool? outcomeKnown = null,
        string? batchCreateResponseJson = null) =>
        JsonSerializer.Serialize(new
        {
            batch = true,
            providerAttempted,
            submissionState,
            requestBodyCaptured,
            responseBodyComplete,
            outcomeKnown,
            batchCreateResponseJson
        });

    private static string? Safe(string? value, string? secret, out bool redacted)
    {
        if (value is null) { redacted = false; return null; }
        return SafeJson(JsonSerializer.Serialize(value), secret, out redacted) is { } safeJson
            ? JsonSerializer.Deserialize<string>(safeJson)
            : value;
    }

    private static string SafeJson(string? value, string? secret, out bool redacted)
    {
        var safe = AiCallAudit.SafeJson(value ?? "{}", secret, out redacted);
        return safe;
    }
}
