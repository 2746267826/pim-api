using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Security.Cryptography;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Notes;
using Pim.Module.NoteTaskSuggestions.DTOs;
using Pim.Module.NoteTaskSuggestions.Services;

namespace Pim.Api.Endpoints;

/// <summary>
/// REST surface for the native-note MCP tools. Every route is owner-scoped through the
/// MCP-verified JWT and only exposes the current account's notes; the MCP write-token scope
/// additionally binds each tool to exactly one of these mutations.
/// </summary>
public static partial class NoteMcpEndpoints
{
    private const string GroupRoute = "/api/v1/native-notes/mcp";
    private const long MaxPackageRequestBytes = 96L * 1024 * 1024;

    public static IEndpointRouteBuilder MapNoteMcpEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(GroupRoute).RequireAuthorization()
            .WithTags("Native notes MCP")
            .ExcludeFromDescription()
            .WithMetadata(new ApiExplorerSettingsAttribute { IgnoreApi = true });

        MapToolEndpoints(group);

        group.MapGet("/notes", async (string? status, int? offset, int? limit,
            NativeNoteMcpService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpPageDto>.Ok(
                await service.ListAsync(status, offset ?? 0, limit ?? 20, ct))))
            .Produces<ApiResponse<NativeNoteMcpPageDto>>().Produces(400).Produces(401)
            .ExcludeFromDescription();

        group.MapGet("/notes/{noteId:guid}", async (Guid noteId, bool? includeResults,
            int? versionLimit, int? versionOffset, int? conflictOffset, int? conflictLimit,
            int? materialFileOffset, int? materialFileLimit,
            NativeNoteMcpService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpDetailDto>.Ok(
                await service.GetAsync(noteId, includeResults ?? true,
                    versionLimit ?? 20,
                    new NativeNoteMcpDetailPageRequest(
                        VersionOffset: versionOffset ?? 0,
                        ConflictOffset: conflictOffset ?? 0,
                        ConflictLimit: conflictLimit ?? 20,
                        MaterialFileOffset: materialFileOffset ?? 0,
                        MaterialFileLimit: materialFileLimit ?? 50),
                    ct))))
            .Produces<ApiResponse<NativeNoteMcpDetailDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).ExcludeFromDescription();

        group.MapGet("/notes/{noteId:guid}/versions", async (Guid noteId, int? offset,
            int? limit, int? conflictOffset, int? conflictLimit,
            int? materialFileOffset, int? materialFileLimit,
            NativeNoteMcpService service, CancellationToken ct) =>
        {
            var versions = await service.GetVersionsAsync(noteId, offset ?? 0, limit ?? 50,
                conflictOffset ?? 0, conflictLimit ?? 100,
                materialFileOffset ?? 0, materialFileLimit ?? 50, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpVersionsDto>.Ok(
                NativeNoteMcpService.FitVersionsResponse(versions)));
        })
            .Produces<ApiResponse<NativeNoteMcpVersionsDto>>().Produces(400).Produces(401)
            .Produces<ApiResponse<string>>(404).ExcludeFromDescription();

        group.MapGet("/notes/{noteId:guid}/results", async (Guid noteId,
            NativeNoteMcpService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpResultsDto>.Ok(
                await service.GetResultsAsync(noteId, ct))))
            .Produces<ApiResponse<NativeNoteMcpResultsDto>>().Produces(401)
            .Produces<ApiResponse<string>>(404).ExcludeFromDescription();

        group.MapGet("/notes/{noteId:guid}/processing", async (Guid noteId, Guid? versionId,
            NativeNoteMcpService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpProcessingDto>>.Ok(
                await service.GetProcessingAsync(noteId, versionId, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpProcessingDto>>>()
            .Produces(401).Produces<ApiResponse<string>>(404).ExcludeFromDescription();

        group.MapGet("/notes/{noteId:guid}/operations/{requestId:guid}", async (Guid noteId,
            Guid requestId, NativeNoteMcpService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationStatusDto>.Ok(
                await service.GetOperationAsync(noteId, requestId, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationStatusDto>>()
            .Produces(400).Produces(401).Produces<ApiResponse<string>>(404)
            .ExcludeFromDescription();

        group.MapGet("/notes/{noteId:guid}/suggestions", async (Guid noteId,
            NoteTaskSuggestionStatusDto? status, NativeNoteMcpService service,
            NoteTaskSuggestionService suggestions, CancellationToken ct) =>
        {
            var snapshot = await service.GetVersionsAsync(noteId, 1, ct);
            var list = await suggestions.ListForMcpAsync(noteId, status, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionListDto>>.Ok(
                new NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionListDto>(
                    service.ReadReceipt("list_note_suggestions", noteId, snapshot.Revision,
                        "已读取笔记任务与日程建议"),
                    MapSuggestions(list))));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionListDto>>>()
            .Produces(400).Produces(401).Produces<ApiResponse<string>>(404)
            .ExcludeFromDescription();

        group.MapGet("/notes/{noteId:guid}/package", async (Guid noteId, Guid? versionId,
            HttpContext context, NativeNoteMcpService service, CancellationToken ct) =>
        {
            var resolved = await service.ResolvePackageAsync(noteId, versionId, ct);
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers["X-PIM-Note-Id"] = resolved.NoteId.ToString("D");
            context.Response.Headers["X-PIM-Version-Id"] = resolved.VersionId.ToString("D");
            var tempPath = Path.Combine(Path.GetTempPath(),
                $"pim-native-note-{resolved.NoteId:D}-{Guid.NewGuid():N}.zip");
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.Read,
                BufferSize = 64 * 1024,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan |
                          FileOptions.DeleteOnClose,
            };
            if (!OperatingSystem.IsWindows())
            {
                streamOptions.UnixCreateMode =
                    UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            var stream = new FileStream(tempPath, streamOptions);
            try
            {
                // ZipArchive writes its central directory synchronously when disposed. Build the
                // ZIP on a seekable temp file first so this works in in-process MCP requests
                // where IHttpBodyControlFeature is unavailable, then stream the completed file.
                await service.WritePackageAsync(noteId, resolved.VersionId, stream, ct);
                await stream.FlushAsync(ct);
                var packageSha256 = await HashStreamAsync(stream, ct);
                context.Response.Headers["X-PIM-Package-Sha256"] = packageSha256;
                context.Response.Headers["X-PIM-Package-Byte-Length"] =
                    stream.Length.ToString(CultureInfo.InvariantCulture);
                stream.Position = 0;
                return Results.File(stream, "application/zip",
                    $"{noteId:D}.pimnote.zip", enableRangeProcessing: true);
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }
        })
            .Produces<Stream>(200, "application/zip").Produces(401)
            .Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409)
            .ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/package", async (Guid noteId,
            NativeNoteMcpPackageRequest request, NativeNoteMcpService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>>.Ok(
                await service.UploadPackageAsync(noteId, request, ct))))
            .WithMetadata(new RequestSizeLimitAttribute(MaxPackageRequestBytes))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>>>()
            .Produces(400).Produces(401).Produces(409).Produces(413)
            .ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/promote", async (Guid noteId,
            NativeNoteMcpPromoteRequest request, NativeNoteMcpService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpVersionMutationDto>>.Ok(
                await service.PromoteAsync(noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpVersionMutationDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/cancel-upload", async (Guid noteId,
            NativeNoteMcpCancelUploadRequest request, NativeNoteMcpService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpCancelUploadDto>>.Ok(
                await service.CancelUploadAsync(noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpCancelUploadDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/recycle", async (Guid noteId,
            NativeNoteMcpRecycleRequest request, NativeNoteMcpService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpRecycleDto>>.Ok(
                await service.RecycleAsync(noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpRecycleDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/restore", async (Guid noteId,
            NativeNoteMcpRecycleRequest request, NativeNoteMcpService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpRecycleDto>>.Ok(
                await service.RestoreAsync(noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpRecycleDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/processing/start", async (Guid noteId,
            NativeNoteMcpProcessingStartRequest request, NativeNoteMcpService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpProcessingDto>>.Ok(
                await service.StartProcessingAsync(noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpProcessingDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).Produces(503)
            .ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/processing/retry", async (Guid noteId,
            NativeNoteMcpProcessingRetryRequest request, NativeNoteMcpService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpRetryDto>>.Ok(
                await service.RetryProcessingAsync(noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpRetryDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/results/{artifactId:guid}/adopt", async (
            Guid noteId, Guid artifactId, NativeNoteMcpAdoptRequest request,
            NativeNoteMcpService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpAdoptDto>>.Ok(
                await service.AdoptResultAsync(noteId, artifactId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpAdoptDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/suggestions/extractions", async (Guid noteId,
            NativeNoteMcpSuggestionExtractionRequest request, ICurrentUserService user,
            NativeNoteMcpService service, NoteTaskSuggestionService suggestions,
            NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var result = await operations.RunAsync(
                owner,
                request.RequestId,
                noteId,
                "generate_note_suggestions",
                new
                {
                    noteId,
                    request.ArtifactId,
                    request.VersionId,
                    request.ExpectedContentSha256,
                    request.AcknowledgePossibleCharge,
                    Consent = request.Consent,
                },
                async lockedCt =>
                {
                    var note = await service.GetAsync(noteId, includeResults: false,
                        versionLimit: 1, ct: lockedCt);
                    if (note.Status != "Active")
                        throw new DomainException(40901, "笔记不在可用状态，请先恢复");
                    if (note.CurrentVersionId is null)
                        throw new DomainException(40901, "当前笔记没有完整版本，不能提取建议");
                    var extraction = await suggestions.StartExtractionAsync(
                        new StartNoteTaskSuggestionExtractionRequest(
                            request.RequestId,
                            owner,
                            noteId,
                            request.ArtifactId,
                            request.VersionId,
                            request.ExpectedContentSha256,
                            request.Consent,
                            request.AcknowledgePossibleCharge),
                        lockedCt);
                    return new NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionExtractionDto>(
                        new NativeNoteMcpReceiptDto(
                            NoteMcpOperationStore.BuildOperationId(owner,
                                "generate_note_suggestions", request.RequestId),
                            "generate_note_suggestions",
                            noteId,
                            note.Revision,
                            "applied",
                            false,
                            DateTimeOffset.UtcNow,
                            "建议提取已按固定结果版本入队；完成后可读取并采用任务或日程建议"),
                        MapExtraction(extraction));
                },
                ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionExtractionDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionExtractionDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).Produces(503)
            .ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/suggestions/{suggestionId:guid}/confirm", async (
            Guid noteId, Guid suggestionId, NativeNoteMcpSuggestionConfirmRequest request,
            ICurrentUserService user, NativeNoteMcpService service,
            NoteTaskSuggestionService suggestions, NoteMcpOperationStore operations,
            CancellationToken ct) =>
        {
            var owner = UserId(user);
            var result = await operations.RunAsync(
                owner,
                request.RequestId,
                noteId,
                "confirm_note_suggestion",
                new { noteId, suggestionId, request.ExpectedRevision },
                async lockedCt =>
                {
                    var note = await service.GetAsync(noteId, includeResults: false,
                        versionLimit: 1, ct: lockedCt);
                    if (note.Status != "Active")
                        throw new DomainException(40901, "笔记不在可用状态，请先恢复");
                    var existing = await suggestions.GetAsync(suggestionId, lockedCt);
                    if (existing.NoteId != noteId)
                        throw new DomainException(40401, "建议不存在或不属于当前笔记");
                    await suggestions.ConfirmAsync(suggestionId,
                        new ConfirmNoteTaskSuggestionRequest(request.RequestId, request.ExpectedRevision),
                        lockedCt);
                    var confirmed = await suggestions.GetForMcpAsync(suggestionId, lockedCt);
                    return new NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionDto>(
                        new NativeNoteMcpReceiptDto(
                            NoteMcpOperationStore.BuildOperationId(owner,
                                "confirm_note_suggestion", request.RequestId),
                            "confirm_note_suggestion",
                            noteId,
                            note.Revision,
                            "applied",
                            false,
                            DateTimeOffset.UtcNow,
                            "建议已采用并生成对应的任务或日程；相同 requestId 会返回同一结果"),
                        MapSuggestion(confirmed));
                },
                ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/suggestions/{suggestionId:guid}/dismiss", async (
            Guid noteId, Guid suggestionId, NativeNoteMcpSuggestionDismissRequest request,
            ICurrentUserService user, NativeNoteMcpService service,
            NoteTaskSuggestionService suggestions, NoteMcpOperationStore operations,
            CancellationToken ct) =>
        {
            var owner = UserId(user);
            var result = await operations.RunAsync(
                owner,
                request.RequestId,
                noteId,
                "dismiss_note_suggestion",
                new { noteId, suggestionId, request.ExpectedRevision },
                async lockedCt =>
                {
                    var note = await service.GetAsync(noteId, includeResults: false,
                        versionLimit: 1, ct: lockedCt);
                    if (note.Status != "Active")
                        throw new DomainException(40901, "笔记不在可用状态，请先恢复");
                    var existing = await suggestions.GetAsync(suggestionId, lockedCt);
                    if (existing.NoteId != noteId)
                        throw new DomainException(40401, "建议不存在或不属于当前笔记");
                    await suggestions.DismissAsync(suggestionId,
                        new DismissNoteTaskSuggestionRequest(request.ExpectedRevision), lockedCt);
                    var dismissed = await suggestions.GetForMcpAsync(suggestionId, lockedCt);
                    return new NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionDto>(
                        new NativeNoteMcpReceiptDto(
                            NoteMcpOperationStore.BuildOperationId(owner,
                                "dismiss_note_suggestion", request.RequestId),
                            "dismiss_note_suggestion",
                            noteId,
                            note.Revision,
                            "applied",
                            false,
                            DateTimeOffset.UtcNow,
                            "建议已忽略；相同 requestId 会返回同一结果"),
                        MapSuggestion(dismissed));
                },
                ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        return endpoints;
    }

    private static Guid UserId(ICurrentUserService user)
        => user.UserId ?? throw new DomainException(40101, "请先登录");

    internal static NativeNoteMcpSuggestionListDto MapSuggestions(
        NoteTaskSuggestionMcpListDto list)
        => new(list.Total, list.Items.Select(MapSuggestion).ToArray());

    internal static NativeNoteMcpToolSuggestionListDto MapToolSuggestions(
        NoteTaskSuggestionMcpListDto list, int descriptionOffset = 0,
        int descriptionLimit = 2_000)
    {
        if (descriptionOffset < 0 || descriptionLimit is < 1 or > 10_000)
            throw new DomainException(40001, "建议说明分页范围无效");
        return new(list.Total, list.Items.Select(item =>
            MapToolSuggestion(item, descriptionOffset, descriptionLimit)).ToArray());
    }

    internal static NativeNoteMcpSuggestionDto MapSuggestion(NoteTaskSuggestionMcpDto suggestion)
        => new(
            suggestion.Id,
            suggestion.Ordinal,
            suggestion.Title,
            suggestion.Kind.ToString(),
            suggestion.Description,
            suggestion.Priority,
            suggestion.Due,
            suggestion.Start,
            suggestion.End,
            suggestion.TimeZoneId,
            suggestion.TaskBookId,
            suggestion.CalendarId,
            suggestion.Status.ToString(),
            suggestion.Revision,
            suggestion.TaskId,
            suggestion.EventId,
            suggestion.CreatedAt,
            suggestion.UpdatedAt,
            suggestion.ConfirmedAt,
            suggestion.DismissedAt,
            suggestion.AllDay,
            suggestion.AllDayStartDate,
            suggestion.AllDayEndDateExclusive,
            suggestion.IsReminderOn,
            suggestion.ReminderMinutesBeforeStart);

    internal static NativeNoteMcpToolSuggestionDto MapToolSuggestion(
        NoteTaskSuggestionMcpDto suggestion, int descriptionOffset = 0,
        int descriptionLimit = 2_000)
    {
        var description = suggestion.Description;
        var start = description is null ? 0 : Math.Min(descriptionOffset, description.Length);
        if (description is not null && start > 0 && start < description.Length &&
            char.IsLowSurrogate(description[start]) && char.IsHighSurrogate(description[start - 1]))
            start--;
        var end = description is null
            ? 0
            : (int)Math.Min(description.Length, (long)start + descriptionLimit);
        if (description is not null && end < description.Length && end > start &&
            char.IsHighSurrogate(description[end - 1]) && char.IsLowSurrogate(description[end]))
            end++;
        return new(
            suggestion.Id,
            suggestion.Ordinal,
            suggestion.VersionId,
            suggestion.Title,
            suggestion.Kind.ToString(),
            description is null ? null : description[start..end],
            suggestion.Priority,
            suggestion.Due,
            suggestion.Start,
            suggestion.End,
            suggestion.TimeZoneId,
            suggestion.TaskBookId,
            suggestion.CalendarId,
            suggestion.Status.ToString(),
            suggestion.Revision,
            suggestion.TaskId,
            suggestion.EventId,
            suggestion.CreatedAt,
            suggestion.UpdatedAt,
            suggestion.ConfirmedAt,
            suggestion.DismissedAt,
            start,
            description?.Length ?? 0,
            description is not null && end < description.Length,
            description is not null && end < description.Length ? end : null,
            suggestion.AllDay,
            suggestion.AllDayStartDate,
            suggestion.AllDayEndDateExclusive,
            suggestion.IsReminderOn,
            suggestion.ReminderMinutesBeforeStart);
    }

    internal static NativeNoteMcpSuggestionExtractionDto MapExtraction(
        NoteTaskSuggestionExtractionDto extraction)
        => new(
            extraction.Status.ToString(),
            extraction.AttemptCount,
            extraction.SuggestionCount,
            extraction.ErrorCode,
            NoteErrorSanitizer.SanitizeOperationMessage(extraction.ErrorMessage, 40901),
            extraction.CreatedAt,
            extraction.UpdatedAt,
            extraction.StartedAt,
            extraction.FinishedAt);

    internal static NativeNoteMcpToolSuggestionExtractionDto MapToolExtraction(
        NoteTaskSuggestionExtractionDto extraction)
        => new(
            extraction.VersionId,
            extraction.Status.ToString(),
            extraction.AttemptCount,
            extraction.SuggestionCount,
            extraction.ErrorCode,
            NoteErrorSanitizer.SanitizeOperationMessage(extraction.ErrorMessage, 40901),
            extraction.CreatedAt,
            extraction.UpdatedAt,
            extraction.StartedAt,
            extraction.FinishedAt);

    private static async Task<NativeNoteMcpRecommendationStatusDto> GetRecommendationStatusAsync(
        Guid noteId, NoteTaskSuggestionService suggestions, CancellationToken ct,
        int offset, int limit, int descriptionOffset, int descriptionLimit)
    {
        var rawList = await suggestions.ListForMcpAsync(noteId, null, ct, offset, limit);
        var list = MapToolSuggestions(rawList, descriptionOffset, descriptionLimit);
        var counts = await suggestions.CountForMcpAsync(noteId, ct);
        var extractions = await suggestions.ListExtractionsAsync(noteId, ct);
        var latest = extractions.FirstOrDefault();
        var state = latest?.Status switch
        {
            NoteTaskSuggestionExtractionStatusDto.Queued => "queued",
            NoteTaskSuggestionExtractionStatusDto.Running => "running",
            NoteTaskSuggestionExtractionStatusDto.Succeeded => "succeeded",
            NoteTaskSuggestionExtractionStatusDto.Failed when list.Total > 0 => "partial",
            NoteTaskSuggestionExtractionStatusDto.Failed => "needs_action",
            _ when list.Total > 0 => "succeeded",
            _ => "idle",
        };
        return new NativeNoteMcpRecommendationStatusDto(
            state,
            latest?.VersionId,
            counts.TaskCount,
            counts.EventCount,
            latest?.ErrorCode,
            latest is null ? null : NoteErrorSanitizer.SanitizeOperationMessage(
                latest.ErrorMessage, 40901),
            list.Items,
            rawList.Total,
            offset,
            offset + list.Items.Count < rawList.Total,
            offset + list.Items.Count < rawList.Total ? offset + list.Items.Count : null);
    }

    private static async Task<string> HashStreamAsync(FileStream stream, CancellationToken ct)
    {
        var position = stream.Position;
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            hash.AppendData(buffer, 0, read);
        }
        stream.Position = position;
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}
