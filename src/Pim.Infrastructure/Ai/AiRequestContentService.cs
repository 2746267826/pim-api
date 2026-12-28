using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Exceptions;
using Pim.Core.Storage;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Storage;

namespace Pim.Infrastructure.Ai;

public sealed class AiRequestContentService(
    PimDbContext db,
    ICurrentUserService currentUser,
    NoteMaterialUploadStore materials,
    IFileAttachmentStore? attachments = null,
    TimeProvider? clock = null,
    ILogger<AiRequestContentService>? logger = null,
    ManagedBinaryStore? responseContentStore = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private TimeProvider Clock { get; } = clock ?? TimeProvider.System;

    public async Task<bool> ClearOwnedContentAsync(Guid logId, CancellationToken ct = default)
    {
        var ownerId = currentUser.UserId ?? throw new DomainException(1002, "请先登录");
        var row = await db.AiRequestLogs.SingleOrDefaultAsync(
            item => item.Id == logId && item.UserId == ownerId, ct)
            ?? throw new DomainException(40401, "AI 请求日志不存在");
        if (AiRequestContentPurger.IsPurged(row.MetadataJson))
        {
            await ClearBatchContentAsync(row, ct);
            await db.SaveChangesAsync(ct);
            return true;
        }
        if (row.FinishedAt is null || !AiRequestContentPurger.IsTerminal(row.Status))
            throw new DomainException(40901, "调用尚未结束，当前不能清理内容");

        await ClearAsync(row, "owner_requested", ct);
        return true;
    }

    public async Task<int> PurgeExpiredAsync(CancellationToken ct = default)
    {
        var retentionDays = await db.AiModelRuntime.AsNoTracking()
            .Select(row => (int?)row.CallContentRetentionDays).SingleOrDefaultAsync(ct) ?? 30;
        if (retentionDays is not (0 or 7 or 30 or 90)) retentionDays = 30;
        if (retentionDays == 0) return 0;

        var cutoff = Clock.GetUtcNow().AddDays(-retentionDays);
        var candidates = new List<Guid>(100);
        var offset = 0;
        // Purged rows remain terminal and expired. Page past them so they cannot monopolize
        // every future 100-record cleanup batch.
        while (candidates.Count < 100)
        {
            var page = await db.AiRequestLogs.AsNoTracking()
                .Where(row => row.FinishedAt != null && row.FinishedAt <= cutoff &&
                    (row.Status == "succeeded" || row.Status == "failed" || row.Status == "blocked" ||
                     row.Status == "timed_out" || row.Status == "failed_validation" ||
                     row.Status == "cancelled" || row.Status == "incomplete"))
                .OrderBy(row => row.FinishedAt).ThenBy(row => row.Id)
                .Skip(offset)
                .Take(100)
                .Select(row => new { row.Id, row.MetadataJson })
                .ToListAsync(ct);
            if (page.Count == 0) break;

            candidates.AddRange(page
                .Where(row => !AiRequestContentPurger.IsPurged(row.MetadataJson))
                .Take(100 - candidates.Count)
                .Select(row => row.Id));
            if (page.Count < 100) break;
            offset += page.Count;
        }

        var cleared = 0;
        foreach (var id in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var row = await db.AiRequestLogs.SingleOrDefaultAsync(item => item.Id == id, ct);
                if (row is null || row.FinishedAt > cutoff || !AiRequestContentPurger.IsTerminal(row.Status) ||
                    AiRequestContentPurger.IsPurged(row.MetadataJson))
                    continue;
                await ClearAsync(row, "retention_expired", ct);
                cleared++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                logger?.LogWarning(error, "Unable to clear expired AI request content for log {LogId}", id);
                db.ChangeTracker.Clear();
            }
        }

        return cleared;
    }

    private async Task ClearAsync(AiRequestLogEntity row, string reason, CancellationToken ct)
    {
        var images = await db.AiCallImages.Where(item => item.LogId == row.Id).ToListAsync(ct);
        var audio = await db.AiCallAudio.Where(item => item.LogId == row.Id).ToListAsync(ct);
        var references = images.Select(ImageReference).Concat(audio.Select(AudioReference))
            .Where(reference => reference is not null).Select(reference => reference!)
            .Distinct().ToArray();
        if (references.Length > 0)
        {
            if (row.UserId is not { } ownerId || ownerId == Guid.Empty ||
                attachments is not IPermanentFileAttachmentStore permanent)
                throw new DomainException(50301, "附件永久清理服务暂不可用，调用内容和附件记录均已保留");
            // Match permanent note deletion: serialize the account's attachment-reference
            // inventory until this log's rows are committed as removed. Two logs can share
            // the same provider object, so the lock must cover validation, remote deletion,
            // and the final database commit.
            await using var purgeLock = await materials.LockAttachmentPurgeAsync(ownerId, ct);
            foreach (var reference in references)
                await permanent.ValidatePurgeAsync(ownerId, reference, [row.Id], ct);
            foreach (var reference in references)
                await permanent.PurgeAsync(ownerId, reference, [row.Id], ct);

            db.AiCallImages.RemoveRange(images);
            db.AiCallAudio.RemoveRange(audio);
            await ClearLogAndJobAsync(row, images, audio, reason, ct);
            return;
        }

        db.AiCallImages.RemoveRange(images);
        db.AiCallAudio.RemoveRange(audio);
        await ClearLogAndJobAsync(row, images, audio, reason, ct);
    }

    private async Task ClearLogAndJobAsync(AiRequestLogEntity row,
        IReadOnlyCollection<AiCallImageEntity> images, IReadOnlyCollection<AiCallAudioEntity> audio,
        string reason, CancellationToken ct)
    {
        var observations = await db.AiAsrTransportObservations
            .Where(item => item.LogId == row.Id).ToListAsync(ct);
        db.AiAsrTransportObservations.RemoveRange(observations);
        var job = await db.AiAsrJobs.SingleOrDefaultAsync(item => item.LogId == row.Id, ct);
        if (job is not null) AiRequestContentPurger.ClearJob(job);

        await AiResponseContentAudit.DeleteAsync(responseContentStore, row, ct);
        AiRequestContentPurger.ClearLog(row, Clock.GetUtcNow(), reason);
        await ClearBatchContentAsync(row, ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task ClearBatchContentAsync(AiRequestLogEntity row, CancellationToken ct)
    {
        if (row.SourceObjectType != AiBatchUsage.SourceType ||
            !Guid.TryParse(row.SourceObjectId, out var batchJobId)) return;
        var batch = await db.NoteAsrBatchJobs.SingleOrDefaultAsync(item =>
            item.Id == batchJobId && item.OwnerId == row.UserId, ct);
        if (batch is null) return;

        var prefix = batch.Id.ToString("N") + ":";
        var customId = row.CorrelationId.StartsWith(prefix, StringComparison.Ordinal)
            ? row.CorrelationId[prefix.Length..]
            : null;
        batch.ResultJson = AiRequestContentPurger.ScrubBatchResultJson(batch.ResultJson, customId);
        await AiBatchUsage.ClearSensitiveSnapshotsIfEligibleAsync(db, batch, row.Id, ct);
    }

    private static FileAttachmentRef? ImageReference(AiCallImageEntity image) =>
        FileReference(image.ObjectKey, image.ProviderKey, image.ProviderId);

    private static FileAttachmentRef? AudioReference(AiCallAudioEntity audio) =>
        FileReference(audio.ObjectKey, audio.ProviderKey, audio.ProviderId);

    private static FileAttachmentRef? FileReference(string? objectKey, string? providerKey, Guid? providerId)
    {
        if (objectKey is null && providerKey is null && providerId is null) return null;
        if (string.IsNullOrWhiteSpace(objectKey) || string.IsNullOrWhiteSpace(providerKey) ||
            providerId is null || providerId == Guid.Empty)
            throw new DomainException(40901, "调用材料缺少原始存储账号或条目标识，无法核实永久清理范围");
        return new FileAttachmentRef(objectKey, providerKey, providerId);
    }
}

internal static class AiRequestContentPurger
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static bool IsTerminal(string status) => status is
        "succeeded" or "failed" or "blocked" or "timed_out" or "failed_validation" or
        "cancelled" or "incomplete";

    internal static bool IsPurged(string? metadataJson)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(metadataJson) ? "{}" : metadataJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("contentPurged", out var purged) &&
                purged.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string PreservePurgeMarker(string previousMetadata, string updatedMetadata)
    {
        if (!IsPurged(previousMetadata)) return updatedMetadata;
        try
        {
            if (JsonNode.Parse(updatedMetadata) is not JsonObject updated)
                updated = new JsonObject();
            using var previous = JsonDocument.Parse(previousMetadata);
            updated["contentPurged"] = true;
            foreach (var key in new[] { "contentPurgedAt", "reason" })
                if (previous.RootElement.TryGetProperty(key, out var value))
                    updated[key] = JsonNode.Parse(value.GetRawText());
            return updated.ToJsonString(Json);
        }
        catch (JsonException)
        {
            return updatedMetadata;
        }
    }

    internal static string? ScrubBatchResultJson(string? resultJson, string? customId)
    {
        if (string.IsNullOrWhiteSpace(resultJson) || string.IsNullOrWhiteSpace(customId)) return null;
        try
        {
            if (JsonNode.Parse(resultJson) is not JsonObject root ||
                root["Items"] is not JsonArray items) return null;
            var matches = 0;
            foreach (var item in items.OfType<JsonObject>())
            {
                if (!string.Equals(item["CustomId"]?.GetValue<string>(), customId, StringComparison.Ordinal))
                    continue;
                matches++;
                item["Content"] = null;
                item["RawBody"] = null;
                item["RawJsonl"] = null;
                item["ErrorMessage"] = null;
                item["FailureUsageJson"] = null;
                item["ContentPurged"] = true;
            }
            return matches == 1 ? root.ToJsonString(Json) : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static void ClearLog(AiRequestLogEntity row, DateTimeOffset purgedAt, string reason)
    {
        row.RequestMessagesJson = "[]";
        row.RequestPayloadJson = "{}";
        row.ResponseRawJson = "{}";
        row.ResponseText = null;
        row.ParsedOutputJson = null;
        row.SchemaName = null;
        row.SchemaVersion = null;
        row.SchemaJsonSnapshot = null;
        row.SchemaValidationErrorsJson = "[]";
        // Keep a bounded machine-readable failure code and the terminal classification
        // markers needed by usage reporting. Free-form errors may contain request data.
        row.ErrorMessage = null;
        row.InputChars = 0;
        row.OutputChars = 0;
        row.OutputHash = string.Empty;
        var metadata = new Dictionary<string, object?>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(row.MetadataJson) ? "{}" : row.MetadataJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[]
                {
                    "providerAttempted", "outcomeKnown", "recordFormat",
                    "requestBodyCaptured", "responseBodyComplete", "responseTruncated",
                    "finishReason", "transportObservationKind", "upstreamStatus",
                    // Keep only the Batch control identity needed to reconcile the original
                    // submission. The encrypted credential snapshot remains private metadata
                    // until that submission reaches a confirmed terminal result.
                    "probe", "capability", "executionMode", "submissionState",
                    "batchName", "batchId", "inputFileId", "outputFileId", "errorFileId",
                    "batchBaseUrl", "credentialSecretProtected", "dispatchConnectionId",
                    "dispatchRequestKey", "statusRaw", "malformedLines"
                })
                {
                    if (document.RootElement.TryGetProperty(key, out var value) &&
                        value.ValueKind is JsonValueKind.True or JsonValueKind.False or
                            JsonValueKind.String or JsonValueKind.Number)
                        metadata[key] = value.Clone();
                }
            }
        }
        catch (JsonException)
        {
            // The row's terminal status remains authoritative when old metadata is malformed.
        }
        metadata["contentPurged"] = true;
        metadata["contentPurgedAt"] = purgedAt;
        metadata["reason"] = reason;
        row.MetadataJson = JsonSerializer.Serialize(metadata, Json);
    }

    internal static void ClearJob(AiAsrJobEntity job)
    {
        job.PromptText = string.Empty;
        job.PromptSha256 = string.Empty;
        job.PromptTemplateSha256 = string.Empty;
        job.AudioName = string.Empty;
        job.AudioSha256 = string.Empty;
        job.ConsentJson = "{}";
        job.ErrorMessage = null;
        job.NextAction = null;
    }
}
