using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notes;
using Pim.Module.NoteTaskSuggestions.Entities;

namespace Pim.Module.NoteTaskSuggestions.Services;

internal sealed class NoteTaskSuggestionPurgeContributor(
    PimDbContext db, NoteMaterialUploadStore? materials = null, TimeProvider? clock = null)
    : INotePurgeContributor
{
    internal const string RecycledCode = "note_recycled";
    internal const string RecycledMessage = "笔记已回收，任务建议提取已停止。恢复后请手动重新发起";

    public async Task StopQueuedAsync(Guid owner, Guid noteId, CancellationToken ct)
    {
        // Soft deletion has released the material ledger and owns a transaction. Wait for
        // any enqueue/claim that passed its ledger check to commit before reading the queue.
        if (db.Database.IsNpgsql() && db.Database.CurrentTransaction is not null)
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock({NoteTaskSuggestionService.NoteKey(noteId)})", ct);

        var pending = await db.Set<NoteTaskSuggestionExtractionEntity>()
            .Where(row => row.UserId == owner && row.NoteId == noteId &&
                (row.Status == NoteTaskSuggestionExtractionStatuses.Queued ||
                 (row.Status == NoteTaskSuggestionExtractionStatuses.Running && row.ErrorCode != RecycledCode)))
            .ToListAsync(ct);
        if (pending.Count == 0) return;

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        foreach (var row in pending)
        {
            if (row.Status == NoteTaskSuggestionExtractionStatuses.Running)
            {
                // Block a claimed-but-unsent request even after a quick restore. Keep the
                // revision and lease so the original worker can settle an actual response.
                row.ErrorCode = RecycledCode;
                row.ErrorMessage = "笔记已回收，正在核对原提取请求";
                continue;
            }

            MarkStopped(row, now);
        }
        await db.SaveChangesAsync(ct);
    }

    internal static void MarkStopped(NoteTaskSuggestionExtractionEntity row, DateTimeOffset now)
    {
        row.Status = NoteTaskSuggestionExtractionStatuses.Failed;
        row.ErrorCode = RecycledCode;
        row.ErrorMessage = RecycledMessage;
        row.UpdatedAt = now;
        row.FinishedAt = now;
        row.Revision = Guid.NewGuid();
    }

    public async Task<NotePurgeContribution> StagePurgeAsync(Guid owner, Guid noteId,
        CancellationToken ct)
    {
        var extractions = await db.Set<NoteTaskSuggestionExtractionEntity>()
            .Where(row => row.UserId == owner && row.NoteId == noteId)
            .ToListAsync(ct);
        // The first purge waits for the worker checkpoint. Once the ledger is fenced, no
        // worker can write that checkpoint, so recovery relies on the purge service's live
        // AI receipt check below the contributor inventory instead.
        if (extractions.Any(row => row.Status == NoteTaskSuggestionExtractionStatuses.Running) &&
            (materials is null || !await materials.IsPurgeStartedAsync(owner, noteId, ct)))
            throw new DomainException(40901,
                "笔记的任务建议仍在生成，请等待任务结束后重试永久删除");

        var suggestions = await db.Set<NoteTaskSuggestionEntity>()
            .Where(row => row.UserId == owner && row.NoteId == noteId)
            .ToListAsync(ct);
        var logIds = extractions
            .Where(row => row.AiCallLogId.HasValue)
            .Select(row => row.AiCallLogId!.Value)
            .ToHashSet();
        var artifactVersionIds = extractions.Select(row => row.ArtifactVersionId)
            .Distinct().Select(id => id.ToString("D")).ToArray();
        if (artifactVersionIds.Length > 0)
        {
            var logs = await db.AiRequestLogs.AsNoTracking()
                .Where(log => log.UserId == owner
                    && log.SourceObjectType == "note-derived-version"
                    && artifactVersionIds.Contains(log.SourceObjectId))
                .Select(log => log.Id)
                .ToListAsync(ct);
            logIds.UnionWith(logs);
        }

        db.Set<NoteTaskSuggestionEntity>().RemoveRange(suggestions);
        db.Set<NoteTaskSuggestionExtractionEntity>().RemoveRange(extractions);
        return new NotePurgeContribution(logIds);
    }
}
