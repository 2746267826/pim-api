using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Ai.Asr.Mimo;

/// <summary>Each expected item is one request. A later retry job has its own submission identity.</summary>
internal static class AiBatchUsage
{
    internal const string SourceType = "note-asr-batch";

    internal static async Task<AiRequestLogEntity[]> SubmitAsync(PimDbContext db,
        NoteAsrBatchJobEntity job, AiModelProfileEntity model, string[] customIds, CancellationToken ct)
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
            InitiatedAt = submitted,
            ExecutionExpiresAt = submitted.AddHours(24),
            Status = "running",
            MetadataJson = """{"providerAttempted":true}""",
            BillingJson = pricing
        }).ToArray();
        db.AiRequestLogs.AddRange(rows);
        await db.SaveChangesAsync(ct);
        return rows;
    }

    internal static void FinishUnconfirmed(IEnumerable<AiRequestLogEntity> rows, bool rejected = false)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var row in rows.Where(x => x.Status == "running"))
        {
            row.FinishedAt = now;
            row.Status = rejected ? "failed" : "incomplete";
            row.ErrorCode = rejected ? "batch_create_rejected" : "outcome_unknown";
        }
    }

    internal static async Task PersistUnconfirmedAsync(PimDbContext db,
        IEnumerable<AiRequestLogEntity> rows, bool rejected, CancellationToken ct)
    {
        var ids = rows.Select(x => x.Id).Distinct().ToArray();
        if (ids.Length == 0) return;
        var now = DateTimeOffset.UtcNow;
        var status = rejected ? "failed" : "incomplete";
        var errorCode = rejected ? "batch_create_rejected" : "outcome_unknown";
        if (db.Database.IsRelational())
        {
            await db.AiRequestLogs.Where(x => ids.Contains(x.Id) && x.Status == "running")
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.FinishedAt, now)
                    .SetProperty(x => x.Status, status)
                    .SetProperty(x => x.ErrorCode, errorCode), ct);
            return;
        }
        foreach (var row in await db.AiRequestLogs.Where(x => ids.Contains(x.Id) && x.Status == "running")
                     .ToListAsync(ct))
        {
            row.FinishedAt = now;
            row.Status = status;
            row.ErrorCode = errorCode;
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
        MimoBatchReconciliation result, AiUsageLimitService? reminders, CancellationToken ct)
    {
        var rows = await Rows(db, job).ToDictionaryAsync(x => x.CorrelationId, ct);
        var now = DateTimeOffset.UtcNow;
        AiRequestLogEntity? receipt = null;
        foreach (var item in result.Items)
        {
            if (item.Disposition == MimoBatchItemDisposition.UnknownCustomId ||
                !rows.TryGetValue(Correlation(job.Id, item.CustomId), out var row)) continue;
            if (item.Disposition is MimoBatchItemDisposition.Duplicate or MimoBatchItemDisposition.Missing ||
                item.Occurrences != 1)
            {
                // A duplicate carries the first body only. Its identity is ambiguous.
                FinishUnconfirmed([row]);
                continue;
            }
            row.FinishedAt ??= now;
            row.Status = item.Disposition == MimoBatchItemDisposition.AsrSucceeded ? "succeeded" : "failed";
            row.ErrorCode = row.Status == "succeeded" ? null : "provider_error";
            AiRequestBilling.Record(row, item.RawBody ?? item.FailureUsageJson);
            receipt ??= row;
        }
        // Evidence import has a separate transaction and may fail or clear the change tracker.
        // Save the metering facts first, so a retry updates the same rows even after a restart.
        await db.SaveChangesAsync(ct);
        if (reminders is not null && receipt is not null) await reminders.EvaluateReceiptAsync(receipt);
    }

    private static string Correlation(Guid id, string customId) => $"{id:N}:{customId}";
}
