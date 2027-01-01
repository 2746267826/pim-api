using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Pim.Api.Infrastructure;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Notifications;

namespace Pim.Api.Endpoints;

public static class NoteMaterialEndpoints
{
    public static IEndpointRouteBuilder MapNoteMaterialEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/native-notes").RequireAuthorization().WithTags("Native notes");
        group.MapGet("/upload-limits", async (NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteMaterialUploadLimitsDto>.Ok(await store.GetLimitsAsync(UserId(user), ct))))
            .Produces<ApiResponse<NoteMaterialUploadLimitsDto>>().Produces(401);
        group.MapGet("/{noteId:guid}/recordings/{recordingId:guid}/markers", async (
            Guid noteId, Guid recordingId, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteRecordingMarkersDto>.Ok(
                await store.GetRecordingMarkersAsync(UserId(user), noteId, recordingId, ct))))
            .Produces<ApiResponse<NativeNoteRecordingMarkersDto>>().Produces(401)
            .Produces<ApiResponse<string>>(404);
        group.MapPost("/{noteId:guid}/recordings/{recordingId:guid}/markers", async (
            Guid noteId, Guid recordingId, CreateNativeNoteRecordingMarkerRequest request,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteRecordingMarkerDto>.Ok(
                await store.CreateRecordingMarkerAsync(UserId(user), noteId, recordingId, request, ct))))
            .Produces<ApiResponse<NativeNoteRecordingMarkerDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        group.MapPut("/{noteId:guid}/recordings/{recordingId:guid}/markers/{markerId:guid}", async (
            Guid noteId, Guid recordingId, Guid markerId, UpdateNativeNoteRecordingMarkerRequest request,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteRecordingMarkerDto>.Ok(
                await store.UpdateRecordingMarkerAsync(UserId(user), noteId, recordingId, markerId, request, ct))))
            .Produces<ApiResponse<NativeNoteRecordingMarkerDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404);
        group.MapDelete("/{noteId:guid}/recordings/{recordingId:guid}/markers/{markerId:guid}", async (
            Guid noteId, Guid recordingId, Guid markerId, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
        {
            await store.DeleteRecordingMarkerAsync(UserId(user), noteId, recordingId, markerId, ct);
            return Results.Ok(ApiResponse<string>.Ok("录音标记已删除"));
        })
            .Produces<ApiResponse<string>>().Produces(401).Produces<ApiResponse<string>>(404);
        group.MapGet("", async (NoteMaterialUploadStore store, NoteProcessingService processing,
            ICurrentUserService user, HttpContext context, ILoggerFactory loggerFactory, CancellationToken ct,
            int offset = 0, int limit = 20, string? sort = null, string? cursor = null) =>
        {
            try
            {
                var page = await store.ListNativeNotesAsync(
                    UserId(user), offset, limit, ParseSort(sort), cursor,
                    processing.GetNativeNoteListSummaryAsync, ct);
                return Results.Ok(ApiResponse<NativeNotePageDto>.Ok(page));
            }
            catch (Exception error) when (error is JsonException or InvalidDataException
                or IOException or UnauthorizedAccessException)
            {
                var correlationId = context.Items[CorrelationIdMiddleware.HeaderName]?.ToString();
                loggerFactory.CreateLogger(nameof(NoteMaterialEndpoints)).LogError(
                    "Native note list storage read failed ({FailureType}) with correlation id {CorrelationId}",
                    error.GetType().Name, correlationId);
                throw new DomainException(50301, error is JsonException or InvalidDataException
                    ? "笔记列表的存储记录格式无效，请稍后重试"
                    : "暂时无法读取笔记列表的存储记录，请稍后重试");
            }
        })
            .Produces<ApiResponse<NativeNotePageDto>>().Produces(400).Produces(401)
            // 游标绑定签发时的可见集合指纹；集合或当前版本变化时返回 409/40901，
            // 提示从第一页重新开始。形状/账号/排序/offset 组合错误仍是 400/40001。
            .Produces<ApiResponse<string>>(409).Produces<ApiResponse<string>>(503);
        group.MapGet("/{noteId:guid}/current", async (Guid noteId, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteMaterialVersionDto>.Ok(await store.GetCurrentAsync(UserId(user), noteId, ct))))
            .Produces<ApiResponse<NoteMaterialVersionDto>>().Produces(401).Produces<ApiResponse<string>>(404);
        group.MapGet("/{noteId:guid}/members", async (Guid noteId, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMembersDto>.Ok(await store.GetMembersAsync(UserId(user), noteId, ct))))
            .Produces<ApiResponse<NativeNoteMembersDto>>().Produces(401).Produces<ApiResponse<string>>(404);
        group.MapPost("/{noteId:guid}/member-sync", async (Guid noteId,
            BeginNoteMemberSyncRequest request, NoteMaterialUploadStore store, ICurrentUserService user,
            CancellationToken ct) =>
        {
            var result = await store.BeginMemberSyncAsync(UserId(user), noteId, request, ct);
            return Results.Ok(ApiResponse<NoteMaterialUploadDto>.Ok(result));
        }).WithMetadata(new RequestSizeLimitAttribute(64L * 1024 * 1024))
            .Produces<ApiResponse<NoteMaterialUploadDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409).Produces<ApiResponse<string>>(413);
        group.MapGet("/member-sync/{versionId:guid}", async (Guid versionId,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteMaterialVersionDto>.Ok(
                await store.GetForReadOnlyAsync(UserId(user), versionId, ct))))
            .Produces<ApiResponse<NoteMaterialVersionDto>>().Produces(401).Produces<ApiResponse<string>>(404);
        group.MapPut("/member-sync/{versionId:guid}/members/{fileIndex:int}/parts/{partIndex:int}", async (
            Guid versionId, int fileIndex, int partIndex, [FromQuery] string sha256, HttpRequest request,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
        {
            await store.UploadPartAsync(UserId(user), versionId, fileIndex, partIndex, sha256, request.Body, ct);
            return Results.Ok(ApiResponse<string>.Ok("成员分块已保存"));
        }).Accepts<Stream>("application/octet-stream")
            .WithMetadata(new RequestSizeLimitAttribute(NoteMaterialUploadOptions.PartSizeBytes))
            .Produces<ApiResponse<string>>().Produces(401).Produces<ApiResponse<string>>(400)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409).Produces<ApiResponse<string>>(413);
        group.MapPost("/member-sync/{versionId:guid}/complete", async (Guid versionId,
            NoteMaterialUploadStore store, NoteProcessingService processing,
            NotificationEventWriter notifications, ICurrentUserService user, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var completed = await store.CompleteMemberSyncAsync(owner, versionId, ct);
            if (completed.Phase == "Conflict" && completed.HasConflict)
                _ = await notifications.TryEnqueueAsync(owner,
                    NotificationEventDrafts.UploadAttention(completed.VersionId, completed.NoteId,
                        "完整上传的笔记版本需要选择当前内容", completed.CreatedAt, owner), ct);
            var processedVersionId = completed.MergedVersionId ?? completed.VersionId;
            if (completed.Phase == "Uploaded" && !completed.HasConflict &&
                (completed.IsCurrent || completed.MergedVersionId is not null) &&
                !await store.HasRecordingInProgressAsync(owner, processedVersionId, ct))
                _ = await processing.TryAutoStartAfterCompletionAsync(owner, processedVersionId, ct);
            return Results.Ok(ApiResponse<NoteMaterialUploadDto>.Ok(completed));
        }).Produces<ApiResponse<NoteMaterialUploadDto>>().Produces(401)
            .Produces<ApiResponse<string>>(400).Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        group.MapPost("/{noteId:guid}/recordings/{recordingId:guid}/segments/{segmentIndex:int}/chunks/{chunkIndex:int}/uploads", async (
            Guid noteId, Guid recordingId, int segmentIndex, int chunkIndex,
            BeginNoteMemberSyncRequest request, NoteMaterialUploadStore store, ICurrentUserService user,
            CancellationToken ct) =>
        {
            var result = await store.BeginRecordingSegmentAsync(UserId(user), noteId, recordingId,
                segmentIndex, chunkIndex, request, ct);
            return Results.Ok(ApiResponse<NoteMaterialUploadDto>.Ok(result));
        }).WithMetadata(new RequestSizeLimitAttribute(64L * 1024 * 1024))
            .Produces<ApiResponse<NoteMaterialUploadDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409).Produces<ApiResponse<string>>(413);
        group.MapGet("/{noteId:guid}/edit-history", async (Guid noteId, Guid? operationId, NoteAsrService asr,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTranscriptHistoryDto>.Ok(await asr.NoteEditHistoryAsync(noteId, ct, operationId))))
            .Produces<ApiResponse<NoteAsrTranscriptHistoryDto>>().Produces(401).Produces<ApiResponse<string>>(404)
            .Produces<ApiResponse<string>>(409);
        group.MapPost("/{noteId:guid}/edit-history/undo", async (Guid noteId,
            NoteAsrTranscriptHistoryOperationRequest request, NoteAsrService asr, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTranscriptHistoryDto>.Ok(await asr.UndoNoteEditAsync(noteId, request, ct))))
            .Produces<ApiResponse<NoteAsrTranscriptHistoryDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(403).Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        group.MapPost("/{noteId:guid}/edit-history/redo", async (Guid noteId,
            NoteAsrTranscriptHistoryOperationRequest request, NoteAsrService asr, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteAsrTranscriptHistoryDto>.Ok(await asr.RedoNoteEditAsync(noteId, request, ct))))
            .Produces<ApiResponse<NoteAsrTranscriptHistoryDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(403).Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        group.MapPost("/versions/{sourceVersionId:guid}/clone", async (Guid sourceVersionId,
            CloneNoteMaterialVersionRequest request, NoteMaterialUploadStore store, ICurrentUserService user,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteMaterialUploadDto>.Ok(await store.CloneAsync(UserId(user), sourceVersionId, request, ct))))
            .WithMetadata(new RequestSizeLimitAttribute(64L * 1024 * 1024))
            .Produces<ApiResponse<NoteMaterialUploadDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409).Produces<ApiResponse<string>>(413);
        group.MapPost("/versions", async (BeginNoteMaterialUploadRequest request, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteMaterialUploadDto>.Ok(await store.BeginAsync(UserId(user), request, ct))))
            .WithMetadata(new RequestSizeLimitAttribute(64L * 1024 * 1024))
            .Produces<ApiResponse<NoteMaterialUploadDto>>().Produces(401)
            .Produces<ApiResponse<string>>(400).Produces<ApiResponse<string>>(404)
            .Produces<ApiResponse<string>>(409).Produces<ApiResponse<string>>(413);
        group.MapGet("/versions/{versionId:guid}", async (Guid versionId, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NoteMaterialVersionDto>.Ok(await store.GetForReadOnlyAsync(UserId(user), versionId, ct))))
            .Produces<ApiResponse<NoteMaterialVersionDto>>().Produces(401).Produces<ApiResponse<string>>(404);
        group.MapGet("/versions/{versionId:guid}/bundle", async (Guid versionId, HttpContext context,
            NoteMaterialUploadStore store, NoteDerivedService derived, NoteAsrService asr,
            ICurrentUserService user, CancellationToken ct) =>
        {
            var version = await store.GetForReadOnlyAsync(UserId(user), versionId, ct);
            var results = await ReadCurrentResultFilesAsync(version.Upload.NoteId, versionId, derived, asr, ct);
            return Results.Stream(async output =>
            {
                // ZipArchive writes its central directory synchronously when disposed.
                var bodyControl = context.Features.Get<IHttpBodyControlFeature>()
                    ?? throw new InvalidOperationException("ZIP export requires an HTTP body control feature");
                var allowSynchronousIo = bodyControl.AllowSynchronousIO;
                bodyControl.AllowSynchronousIO = true;
                try
                {
                    await store.WriteBundleAsync(UserId(user), versionId, output, context.RequestAborted, results);
                }
                finally
                {
                    bodyControl.AllowSynchronousIO = allowSynchronousIo;
                }
            }, "application/zip", $"{versionId:D}.pimnote.zip");
        })
            .Produces<Stream>(200, "application/zip").Produces(401).Produces<ApiResponse<string>>(404)
            .Produces<ApiResponse<string>>(409);
        group.MapGet("/versions/{versionId:guid}/complete-bundle", (Guid versionId, HttpContext context,
            NoteMaterialUploadStore store, NoteAsrService asr, ICurrentUserService user) =>
            Results.Stream(async output =>
            {
                var bodyControl = context.Features.Get<IHttpBodyControlFeature>()
                    ?? throw new InvalidOperationException("ZIP export requires an HTTP body control feature");
                var allowSynchronousIo = bodyControl.AllowSynchronousIO;
                bodyControl.AllowSynchronousIO = true;
                try
                {
                    var transcript = await asr.ExportTranscriptForVersionAsync(versionId,
                        context.RequestAborted);
                    await store.WriteCompleteBundleAsync(UserId(user), versionId, transcript,
                        output, context.RequestAborted);
                }
                finally
                {
                    bodyControl.AllowSynchronousIO = allowSynchronousIo;
                }
            }, "application/zip", $"{versionId:D}.pimnote.complete.zip"))
            .Produces<Stream>(200, "application/zip").Produces(401).Produces<ApiResponse<string>>(404)
            .Produces<ApiResponse<string>>(409);
        group.MapGet("/{noteId:guid}/versions", async (Guid noteId, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<IReadOnlyList<NoteMaterialUploadDto>>.Ok(await store.ListAsync(UserId(user), noteId, ct))))
            .Produces<ApiResponse<IReadOnlyList<NoteMaterialUploadDto>>>().Produces(401);
        group.MapPut("/versions/{versionId:guid}/files/{fileIndex:int}/parts/{partIndex:int}", async (
            Guid versionId, int fileIndex, int partIndex, [FromQuery] string sha256, HttpRequest request,
            NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
        {
            await store.UploadPartAsync(UserId(user), versionId, fileIndex, partIndex, sha256, request.Body, ct);
            return Results.Ok(ApiResponse<string>.Ok("分块已保存"));
        }).Accepts<Stream>("application/octet-stream")
            .WithMetadata(new RequestSizeLimitAttribute(NoteMaterialUploadOptions.PartSizeBytes))
            .Produces<ApiResponse<string>>().Produces(401).Produces<ApiResponse<string>>(400)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409).Produces<ApiResponse<string>>(413);
        group.MapPost("/versions/{versionId:guid}/complete", async (Guid versionId,
            NoteMaterialUploadStore store, NoteAsrService asr, NoteProcessingService processing,
            NotificationEventWriter notifications, ICurrentUserService user, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var completed = await asr.CompleteMaterialVersionAsync(versionId, ct);
            if (completed.Phase == "Conflict" && completed.HasConflict)
                _ = await notifications.TryEnqueueAsync(owner,
                    NotificationEventDrafts.UploadAttention(completed.VersionId, completed.NoteId,
                        "完整上传的笔记版本需要选择当前内容", completed.CreatedAt, owner), ct);
            if (completed.Phase == "Uploaded" && completed.IsCurrent &&
                !await store.HasRecordingInProgressAsync(owner, versionId, ct))
                _ = await processing.TryAutoStartAfterCompletionAsync(owner, versionId, ct);
            return Results.Ok(ApiResponse<NoteMaterialUploadDto>.Ok(completed));
        })
            .Produces<ApiResponse<NoteMaterialUploadDto>>().Produces(401).Produces<ApiResponse<string>>(400)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        group.MapDelete("/versions/{versionId:guid}/files/{fileIndex:int}/parts/{partIndex:int}", async (
            Guid versionId, int fileIndex, int partIndex, NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
        {
            await store.ResetPartAsync(UserId(user), versionId, fileIndex, partIndex, ct);
            return Results.Ok(ApiResponse<string>.Ok("未完成版本的此分块已清除，可以重新上传"));
        }).Produces<ApiResponse<string>>().Produces(401).Produces<ApiResponse<string>>(400)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        group.MapPost("/versions/{versionId:guid}/promote", async (Guid versionId,
            PromoteNoteMaterialVersionRequest request, NoteAsrService asr,
            NoteMaterialUploadStore store, NoteProcessingService processing,
            ICurrentUserService user, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var promoted = await asr.PromoteMaterialVersionAsync(
                versionId, request.ExpectedCurrentVersionId, request.OperationId, ct);
            if (promoted.Phase == "Uploaded" && promoted.IsCurrent &&
                !await store.HasRecordingInProgressAsync(owner, versionId, ct))
                _ = await processing.TryAutoStartAfterCompletionAsync(owner, versionId, ct);
            return Results.Ok(ApiResponse<NoteMaterialUploadDto>.Ok(promoted));
        })
            .Produces<ApiResponse<NoteMaterialUploadDto>>().Produces(401).Produces<ApiResponse<string>>(400)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        group.MapPost("/versions/{versionId:guid}/resolve-conflict", async (Guid versionId,
            ResolveNoteMaterialConflictRequest request, NoteAsrService asr,
            NoteMaterialUploadStore store, NoteProcessingService processing,
            ICurrentUserService user, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var resolved = await asr.ResolveMaterialConflictAsync(
                versionId, request.ExpectedCurrentVersionId, request.OperationId, ct,
                request.MemberResolutions);
            if (resolved.Phase == "Uploaded" && !resolved.HasConflict &&
                resolved.MergedVersionId is { } currentVersionId &&
                !await store.HasRecordingInProgressAsync(owner, currentVersionId, ct))
                _ = await processing.TryAutoStartAfterCompletionAsync(owner, currentVersionId, ct);
            return Results.Ok(ApiResponse<NoteMaterialUploadDto>.Ok(resolved));
        })
            .Produces<ApiResponse<NoteMaterialUploadDto>>().Produces(401).Produces<ApiResponse<string>>(400)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        group.MapGet("/versions/{versionId:guid}/files/{fileIndex:int}", async (Guid versionId, int fileIndex,
            HttpContext context, NoteMaterialUploadStore store, ICurrentUserService user, CancellationToken ct) =>
        {
            var userId = UserId(user);
            var version = await store.GetForReadOnlyAsync(userId, versionId, ct);
            if (version.Upload.Phase == "Uploading") throw new DomainException(40901, "材料尚未提交完整");
            if (fileIndex < 0 || fileIndex >= version.Upload.Files.Count) throw new DomainException(40401, "材料文件不存在");
            var file = version.Upload.Files[fileIndex];
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers["X-Content-SHA256"] = file.Sha256;
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.Stream(output => store.ReadFileForDownloadAsync(userId, versionId, fileIndex, output, ct),
                NoteMaterialUploadStore.ContentType(file.Path), fileDownloadName: Path.GetFileName(file.Path));
        }).Produces(200, contentType: NoteMaterialUploadStore.DownloadContentTypes[0],
                additionalContentTypes: NoteMaterialUploadStore.DownloadContentTypes.Skip(1).ToArray())
            .Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409);
        group.MapDelete("/versions/{versionId:guid}", async (Guid versionId, NoteMaterialUploadStore store,
            ICurrentUserService user, CancellationToken ct) =>
        {
            await store.CancelAsync(UserId(user), versionId, ct);
            return Results.Ok(ApiResponse<string>.Ok("未完成上传已取消，本机原材料不受影响"));
        }).Produces<ApiResponse<string>>().Produces(401).Produces<ApiResponse<string>>(409);
        group.MapDelete("/{noteId:guid}", async (Guid noteId, NativeNoteRecycleService recycle,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteDeletedItem>.Ok(
                await recycle.SoftDeleteAsync(UserId(user), noteId, ct))))
            .Produces<ApiResponse<NativeNoteDeletedItem>>()
            .Produces(401)
            .Produces<ApiResponse<string>>(404)
            .Produces<ApiResponse<string>>(409);
        return endpoints;
    }

    private static Guid UserId(ICurrentUserService user) => user.UserId ?? throw new DomainException(40101, "请先登录");

    private static async Task<IReadOnlyDictionary<string, string>> ReadCurrentResultFilesAsync(
        Guid noteId, Guid versionId, NoteDerivedService derived, NoteAsrService asr, CancellationToken ct)
    {
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var artifact in await derived.ListArtifactsAsync(noteId, ct))
        {
            if (artifact.HeadVersionId is not { } headVersionId) continue;
            var version = await derived.GetVersionAsync(artifact.ArtifactId, headVersionId, ct);
            if (version.SourceVersionId != versionId) continue;
            var path = artifact.Kind switch
            {
                NoteDerivedArtifactKind.CompleteRecord => "results/summary.md",
                NoteDerivedArtifactKind.IndependentAnalysis => "results/analysis.md",
                _ => throw new InvalidDataException("Unsupported native note result kind"),
            };
            results[path] = version.ContentMarkdown;
        }

        var transcriptTask = (await asr.ListAsync(ct))
            .Where(task => task.NoteId == noteId && task.VersionId == versionId)
            .OrderByDescending(task => task.UpdatedAt)
            .FirstOrDefault();
        if (transcriptTask is not null)
        {
            var segments = new List<NoteAsrSegmentDto>(transcriptTask.TotalSegments);
            for (var offset = 0; offset < transcriptTask.TotalSegments; offset += 20)
            {
                var page = await asr.SegmentsAsync(transcriptTask.TaskId, offset, 20, ct);
                segments.AddRange(page.Items);
            }
            results["results/transcript.md"] = string.Join("\n\n", segments.Select(segment =>
            {
                var content = string.IsNullOrWhiteSpace(segment.Transcript)
                    ? "（该片段没有可用转写）" : segment.Transcript;
                return $"## 录音片段 {segment.Index} · {segment.Status}\n\n{content}";
            }));
        }
        return results;
    }

    internal static NativeNoteSort ParseSort(string? sort) => sort switch
    {
        null or "" or "recent_edited" => NativeNoteSort.RecentEdited,
        "recent_created" => NativeNoteSort.RecentCreated,
        _ => throw new DomainException(40001, "sort 只支持 recent_edited 或 recent_created")
    };
}
