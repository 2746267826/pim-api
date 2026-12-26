using Microsoft.AspNetCore.Mvc;
using Pim.Core.Common;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;

namespace Pim.Api.Endpoints;

public static class NoteAsrEndpoints
{
    public static void MapNoteAsrEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/native-notes/asr-tasks")
            .RequireAuthorization().WithTags("Native note ASR");
        group.MapPost("/", async (StartNoteAsrRequest request, [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.StartAsync(request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(413);
        group.MapGet("/", async ([FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<NoteAsrTaskDto>>.Ok(await service.ListAsync(ct))))
            .Produces<ApiResponse<IReadOnlyList<NoteAsrTaskDto>>>().Produces(401).Produces(403);
        group.MapGet("/destinations", async ([FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrDestinationsDto>.Ok(await service.DestinationsAsync(ct))))
            .Produces<ApiResponse<NoteAsrDestinationsDto>>().Produces(401).Produces(403);
        group.MapGet("/sources", async ([FromServices] NoteAsrService service, CancellationToken ct,
            int offset = 0, int limit = 20, bool includeUploading = false) =>
            Results.Ok(ApiResponse<NoteAsrSourcesSnapshotDto>.Ok(await service.SourcesAsync(offset, limit,
                includeUploading, ct))))
            .Produces<ApiResponse<NoteAsrSourcesSnapshotDto>>().Produces(400).Produces(401).Produces(403);
        group.MapGet("/{taskId:guid}", async (Guid taskId, [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.GetAsync(taskId, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(401).Produces(403).Produces(404);
        group.MapGet("/{taskId:guid}/segments", async (Guid taskId, [FromServices] NoteAsrService service,
            CancellationToken ct, int offset = 0, int limit = 10) =>
            Results.Ok(ApiResponse<NoteAsrSegmentsDto>.Ok(await service.SegmentsAsync(taskId, offset, limit, ct))))
            .Produces<ApiResponse<NoteAsrSegmentsDto>>().Produces(400).Produces(401).Produces(403).Produces(404);
        group.MapGet("/{taskId:guid}/speakers", async (Guid taskId, [FromServices] NoteAsrService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrSpeakersDto>.Ok(await service.SpeakersAsync(taskId, ct))))
            .Produces<ApiResponse<NoteAsrSpeakersDto>>().Produces(401).Produces(403).Produces(404);
        group.MapGet("/{taskId:guid}/transcript-history", async (Guid taskId,
            [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTranscriptHistoryDto>.Ok(
                await service.TranscriptEditHistoryAsync(taskId, ct))))
            .Produces<ApiResponse<NoteAsrTranscriptHistoryDto>>().Produces(401).Produces(403).Produces(404);
        group.MapPost("/{taskId:guid}/transcript-history/undo", async (Guid taskId,
            NoteAsrTranscriptHistoryOperationRequest request, [FromServices] NoteAsrService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTranscriptHistoryDto>.Ok(
                await service.UndoTranscriptEditAsync(taskId, request, ct))))
            .Produces<ApiResponse<NoteAsrTranscriptHistoryDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/transcript-history/redo", async (Guid taskId,
            NoteAsrTranscriptHistoryOperationRequest request, [FromServices] NoteAsrService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTranscriptHistoryDto>.Ok(
                await service.RedoTranscriptEditAsync(taskId, request, ct))))
            .Produces<ApiResponse<NoteAsrTranscriptHistoryDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/stop", async (Guid taskId, [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.StopAsync(taskId, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(401).Produces(403).Produces(404);
        group.MapPost("/{taskId:guid}/retry", async (Guid taskId, RetryNoteAsrRequest request,
            [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.RetryAsync(taskId, request, ct))))
            .WithMetadata(new RequestSizeLimitAttribute(128 * 1024))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(413);
        group.MapPost("/{taskId:guid}/segments/{segmentIndex:int}/retranscribe", async (Guid taskId, int segmentIndex,
            RetryNoteAsrRequest request, [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.RetranscribeSegmentAsync(taskId, segmentIndex, request, ct))))
            .WithMetadata(new RequestSizeLimitAttribute(128 * 1024))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(413);
        group.MapPost("/{taskId:guid}/segments/{segmentIndex:int}/no-content", async (Guid taskId, int segmentIndex,
            NoteAsrSegmentDispositionRequest request, [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.MarkNoContentAsync(taskId, segmentIndex, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/segments/{segmentIndex:int}/restore-no-content", async (Guid taskId, int segmentIndex,
            NoteAsrSegmentDispositionRequest request, [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.RestoreNoContentAsync(taskId, segmentIndex, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/segments/{segmentIndex:int}/transcript", async (Guid taskId, int segmentIndex,
            NoteAsrSegmentTranscriptRequest request, [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.EditSegmentTranscriptAsync(taskId, segmentIndex, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/segments/{segmentIndex:int}/transcript-edit-session", async (Guid taskId,
            int segmentIndex, NoteAsrTranscriptEditSessionRequest request,
            [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.BeginTranscriptEditAsync(taskId,
                segmentIndex, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/segments/{segmentIndex:int}/transcript-edit-session/end", async (Guid taskId,
            int segmentIndex, NoteAsrTranscriptEditSessionRequest request,
            [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.EndTranscriptEditAsync(taskId,
                segmentIndex, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/segments/{segmentIndex:int}/transcript-edit-session/{sessionId:guid}/renew",
            async (Guid taskId, int segmentIndex, Guid sessionId, [FromServices] NoteAsrService service,
                CancellationToken ct) =>
                Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.RenewTranscriptEditAsync(taskId,
                    segmentIndex, sessionId, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/segments/{segmentIndex:int}/sentences/{sentenceId}/transcript", async (
            Guid taskId, int segmentIndex, string sentenceId, NoteAsrSegmentSentenceRequest request,
            [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.EditSegmentSentenceAsync(taskId, segmentIndex,
                sentenceId, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/speakers", async (Guid taskId, NoteAsrSpeakerRenameRequest request,
            [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.CreateSpeakerAsync(taskId, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPut("/{taskId:guid}/speakers/{speakerId:guid}", async (Guid taskId, Guid speakerId,
            NoteAsrSpeakerRenameRequest request, [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.RenameSpeakerAsync(taskId, speakerId, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/speakers/{speakerId:guid}/merge", async (Guid taskId, Guid speakerId,
            NoteAsrSpeakerMergeRequest request, [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.MergeSpeakersAsync(taskId, speakerId, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/segments/{segmentIndex:int}/sentences/{sentenceId}/speaker", async (
            Guid taskId, int segmentIndex, string sentenceId, NoteAsrSpeakerAssignmentRequest request,
            [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.AssignSpeakerAsync(taskId, segmentIndex,
                sentenceId, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{taskId:guid}/segments/{segmentIndex:int}/transcript-result", async (Guid taskId, int segmentIndex,
            NoteAsrSegmentResultRequest request, [FromServices] NoteAsrService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTaskDto>.Ok(await service.ResolveSegmentTranscriptAsync(taskId, segmentIndex, request, ct))))
            .Produces<ApiResponse<NoteAsrTaskDto>>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
    }
}
