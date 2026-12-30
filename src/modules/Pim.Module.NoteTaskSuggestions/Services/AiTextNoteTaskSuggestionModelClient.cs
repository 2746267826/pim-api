using Microsoft.EntityFrameworkCore;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notes;
using Pim.Module.NoteTaskSuggestions.Entities;

namespace Pim.Module.NoteTaskSuggestions.Services;

internal sealed class AiTextNoteTaskSuggestionModelClient(
    AiTextCallService calls, PimDbContext db, NoteMaterialUploadStore materials)
    : INoteTaskSuggestionModelClient
{
    public async Task<NoteTaskSuggestionModelResult> ExtractAsync(
        Guid owner, NoteTaskSuggestionExtractionEntity extraction, CancellationToken ct)
    {
        var modelId = extraction.ModelProfileId ??
            throw new InvalidDataException("文本模型提取记录缺少模型标识");
        var modelRevision = extraction.ModelRevision ??
            throw new InvalidDataException("文本模型提取记录缺少模型修订");
        var endpoint = extraction.ModelEndpoint ??
            throw new InvalidDataException("文本模型提取记录缺少服务地址");
        var consent = new AiVisionDestinationConsent(
            modelId,
            modelRevision,
            endpoint,
            Confirmed: true);
        var request = new AiTextCallRequest(
            extraction.Id,
            owner,
            NoteTaskSuggestionPrompt.BuildUserPrompt(extraction.SourceContentMarkdown),
            NoteTaskSuggestionPrompt.SystemPrompt,
            modelId);

        var result = await calls.CallForOwnerAsync(
            owner,
            request,
            consent,
            "note-derived-version",
            extraction.ArtifactVersionId.ToString("D"),
            "note.task-suggestion.extract",
            ct,
            (token, dispatch) => DispatchAsync(owner, extraction, token, dispatch));
        return new(result.LogId, result.Status, result.ResponseText, result.ErrorMessage);
    }

    private async Task<HttpResponseMessage> DispatchAsync(Guid owner,
        NoteTaskSuggestionExtractionEntity extraction, CancellationToken ct,
        Func<Task<HttpResponseMessage>> dispatch)
    {
        Task<HttpResponseMessage> response;
        try
        {
            // The model service may have waited for capacity since the claim. Check both
            // the current ledger and the durable stop marker at the actual HTTP boundary.
            await using var lifecycle = await materials.LockActiveNoteAsync(owner, extraction.NoteId, ct);
            var allowed = await db.Set<NoteTaskSuggestionExtractionEntity>().AsNoTracking()
                .AnyAsync(x => x.UserId == owner && x.NoteId == extraction.NoteId &&
                    x.Id == extraction.Id && x.Revision == extraction.Revision &&
                    x.Status == NoteTaskSuggestionExtractionStatuses.Running &&
                    x.ErrorCode != NoteTaskSuggestionPurgeContributor.RecycledCode &&
                    db.AiRequestLogs.Any(log => log.UserId == owner && log.ClientRequestId == x.Id &&
                        log.Status == "running"), ct);
            if (!allowed) throw new AiProviderSendRejectedException();
            ct.ThrowIfCancellationRequested();
            var receipt = await db.AiRequestLogs.SingleOrDefaultAsync(x =>
                x.UserId == owner && x.ClientRequestId == extraction.Id && x.Status == "running", ct);
            if (receipt is null) throw new AiProviderSendRejectedException();
            await AiPricingService.MarkSentAsync(db, receipt, DateTimeOffset.UtcNow, ct,
                providerAttempted: true);
            response = dispatch();
        }
        catch (DomainException error) when (error.ErrorCode is 40401 or 40901)
        {
            throw new AiProviderSendRejectedException();
        }

        // A reply can arrive after recycling. Never hold the ledger while waiting for it.
        return await response;
    }
}
