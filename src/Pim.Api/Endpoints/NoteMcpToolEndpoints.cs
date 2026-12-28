using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Notes;
using Pim.Module.NoteTaskSuggestions.DTOs;
using Pim.Module.NoteTaskSuggestions.Services;

namespace Pim.Api.Endpoints;

public static partial class NoteMcpEndpoints
{
    private static void MapToolEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/tool/notes/{noteId:guid}", async (Guid noteId,
            bool? includeResults, bool? tagsOnly, int? versionLimit, int? versionOffset,
            int? conflictOffset, int? conflictLimit, int? materialFileOffset,
            int? materialFileLimit, int? markdownOffset,
            int? markdownLimit, int? blocksOffset, int? blocksLimit,
            int? blockTextOffset, int? blockTextLimit,
            int? recordingsOffset, int? recordingsLimit, int? transcriptOffset,
            int? recordingMaterialOffset, int? recordingMaterialLimit,
            int? transcriptLimit, int? transcriptTextOffset, int? transcriptTextLimit,
            int? suggestionOffset, int? suggestionLimit, int? suggestionDescriptionOffset,
            int? suggestionDescriptionLimit, int? extractionOffset, int? extractionLimit,
            int? tagOffset, int? tagLimit,
            NativeNoteMcpService service,
            NoteTaskSuggestionService suggestions, CancellationToken ct) =>
        {
            var page = new NativeNoteMcpDetailPageRequest(
                MarkdownOffset: markdownOffset ?? 0,
                MarkdownLimit: markdownLimit ?? 4_000,
                BlocksOffset: blocksOffset ?? 0,
                BlocksLimit: blocksLimit ?? 20,
                BlockTextOffset: blockTextOffset ?? 0,
                BlockTextLimit: blockTextLimit ?? 1_000,
                RecordingsOffset: recordingsOffset ?? 0,
                RecordingsLimit: recordingsLimit ?? 20,
                RecordingMaterialOffset: recordingMaterialOffset ?? 0,
                RecordingMaterialLimit: recordingMaterialLimit ?? 10,
                TranscriptOffset: transcriptOffset ?? 0,
                TranscriptLimit: transcriptLimit ?? 10,
                TranscriptTextOffset: transcriptTextOffset ?? 0,
                TranscriptTextLimit: transcriptTextLimit ?? 1_000,
                SuggestionOffset: suggestionOffset ?? 0,
                SuggestionLimit: suggestionLimit ?? 10,
                SuggestionDescriptionOffset: suggestionDescriptionOffset ?? 0,
                SuggestionDescriptionLimit: suggestionDescriptionLimit ?? 1_000,
                ExtractionOffset: extractionOffset ?? 0,
                ExtractionLimit: extractionLimit ?? 10,
                TagOffset: tagOffset ?? 0,
                TagLimit: tagLimit ?? 50,
                VersionOffset: versionOffset ?? 0,
                ConflictOffset: conflictOffset ?? 0,
                ConflictLimit: conflictLimit ?? 20,
                MaterialFileOffset: materialFileOffset ?? 0,
                MaterialFileLimit: materialFileLimit ?? 50);
            var detail = await service.GetToolDetailAsync(noteId, includeResults ?? true,
                versionLimit ?? 20, page, tagsOnly ?? false, ct);
            if (tagsOnly == true)
                return Results.Ok(ApiResponse<NativeNoteMcpToolDetailDto>.Ok(
                    NativeNoteMcpService.FitToolDetailResponse(detail)));
            var suggestionItems = await suggestions.ListForMcpAsync(noteId, null, ct,
                page.SuggestionOffset, page.SuggestionLimit);
            var extractions = await suggestions.ListExtractionsPageAsync(noteId,
                page.ExtractionOffset, page.ExtractionLimit, ct);
            var recommendations = await GetRecommendationStatusAsync(noteId, suggestions, ct,
                0, 1, page.SuggestionDescriptionOffset, page.SuggestionDescriptionLimit);
            var expanded = detail with
            {
                Suggestions = MapToolSuggestions(suggestionItems,
                    page.SuggestionDescriptionOffset, page.SuggestionDescriptionLimit).Items,
                SuggestionTotal = suggestionItems.Total,
                SuggestionHasMore = page.SuggestionOffset + suggestionItems.Items.Count <
                    suggestionItems.Total,
                SuggestionNextOffset = page.SuggestionOffset + suggestionItems.Items.Count <
                    suggestionItems.Total ? page.SuggestionOffset + suggestionItems.Items.Count : null,
                SuggestionExtractions = extractions.Items.Select(MapToolExtraction).ToArray(),
                ExtractionTotal = extractions.Total,
                ExtractionHasMore = page.ExtractionOffset + extractions.Items.Count < extractions.Total,
                ExtractionNextOffset = page.ExtractionOffset + extractions.Items.Count < extractions.Total
                    ? page.ExtractionOffset + extractions.Items.Count : null,
                Processing = detail.Processing is null
                    ? null
                    : detail.Processing with
                    {
                        Recommendations = recommendations with
                        {
                            Items = [],
                            Offset = page.SuggestionOffset,
                            HasMore = false,
                            NextOffset = null,
                        },
                    },
            };
            return Results.Ok(ApiResponse<NativeNoteMcpToolDetailDto>.Ok(
                NativeNoteMcpService.FitToolDetailResponse(expanded)));
        })
            .Produces<ApiResponse<NativeNoteMcpToolDetailDto>>()
            .Produces(400).Produces(401).Produces<ApiResponse<string>>(404)
            .ExcludeFromDescription();

        group.MapGet("/tool/notes/{noteId:guid}/results", async (Guid noteId,
            Guid? artifactId, Guid? versionId, int? contentOffset, int? contentLimit,
            NativeNoteMcpService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpToolResultsDto>.Ok(
                await service.GetToolResultsAsync(noteId, artifactId, versionId,
                    contentOffset, contentLimit, ct))))
            .Produces<ApiResponse<NativeNoteMcpToolResultsDto>>()
            .Produces(400).Produces(401).Produces<ApiResponse<string>>(404)
            .ExcludeFromDescription();

        group.MapGet("/tool/notes/{noteId:guid}/processing", async (Guid noteId,
            Guid? versionId, int? suggestionOffset, int? suggestionLimit,
            int? suggestionDescriptionOffset, int? suggestionDescriptionLimit,
            NativeNoteMcpService service,
            NoteTaskSuggestionService suggestions, CancellationToken ct) =>
        {
            var result = await service.GetToolProcessingAsync(noteId, versionId, ct);
            var recommendationStatus = await GetRecommendationStatusAsync(noteId, suggestions, ct,
                suggestionOffset ?? 0, suggestionLimit ?? 25,
                suggestionDescriptionOffset ?? 0, suggestionDescriptionLimit ?? 1_000);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpToolProcessingDto>>.Ok(
                result with
                {
                    Result = result.Result with { Recommendations = recommendationStatus },
                }));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpToolProcessingDto>>>()
            .Produces(401).Produces<ApiResponse<string>>(404).ExcludeFromDescription();

        group.MapGet("/tool/notes/{noteId:guid}/suggestions", async (Guid noteId,
            NoteTaskSuggestionStatusDto? status, int? offset, int? limit,
            int? suggestionDescriptionOffset, int? suggestionDescriptionLimit,
            NativeNoteMcpService service,
            NoteTaskSuggestionService suggestions, CancellationToken ct) =>
        {
            var snapshot = await service.GetVersionsAsync(noteId, 1, ct);
            var pageOffset = offset ?? 0;
            var pageLimit = limit ?? 50;
            var list = await suggestions.ListForMcpAsync(noteId, status, ct,
                pageOffset, pageLimit);
            var mapped = MapToolSuggestions(list, suggestionDescriptionOffset ?? 0,
                suggestionDescriptionLimit ?? 1_000);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpToolSuggestionListDto>>.Ok(
                new NativeNoteMcpOperationResultDto<NativeNoteMcpToolSuggestionListDto>(
                    service.ReadReceipt("list_note_suggestions", noteId, snapshot.Revision,
                        "已读取笔记任务与日程建议"),
                    mapped with
                    {
                        Offset = pageOffset,
                        HasMore = pageOffset + mapped.Items.Count < mapped.Total,
                        NextOffset = pageOffset + mapped.Items.Count < mapped.Total
                            ? pageOffset + mapped.Items.Count : null,
                    })));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpToolSuggestionListDto>>>()
            .Produces(400).Produces(401).Produces<ApiResponse<string>>(404)
            .ExcludeFromDescription();

        group.MapPost("/tool/notes/{noteId:guid}/processing/start", async (Guid noteId,
            NativeNoteMcpToolProcessingStartRequest request, NativeNoteMcpService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpToolProcessingDto>>.Ok(
                await service.StartProcessingToolAsync(noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpToolProcessingDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).Produces(503)
            .ExcludeFromDescription();

        group.MapPost("/tool/notes/{noteId:guid}/processing/retry", async (Guid noteId,
            NativeNoteMcpToolProcessingRetryRequest request, NativeNoteMcpService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpToolRetryDto>>.Ok(
                await service.RetryProcessingToolAsync(noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpToolRetryDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/tool/notes/{noteId:guid}/results/{artifactId:guid}/adopt", async (
            Guid noteId, Guid artifactId, NativeNoteMcpToolAdoptRequest request,
            NativeNoteMcpService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpAdoptDto>>.Ok(
                await service.AdoptToolResultAsync(noteId, artifactId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpAdoptDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapGet("/folders", async (NoteMaterialUploadStore materials,
            ICurrentUserService user, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var folders = await materials.ListFoldersAsync(owner, ct);
            var items = new List<NativeNoteMcpFolderCatalogItemDto>(folders.Count);
            foreach (var folder in folders)
            {
                var preview = await materials.GetFolderDeletePreviewAsync(owner, folder.FolderId, ct);
                items.Add(new NativeNoteMcpFolderCatalogItemDto(folder, preview));
            }
            return Results.Ok(ApiResponse<NativeNoteMcpFolderCatalogDto>.Ok(
                new NativeNoteMcpFolderCatalogDto(items)));
        })
            .Produces<ApiResponse<NativeNoteMcpFolderCatalogDto>>()
            .Produces(401).ExcludeFromDescription();

        group.MapGet("/tags", async (NoteMaterialUploadStore materials,
            ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpTagCatalogDto>.Ok(
                new NativeNoteMcpTagCatalogDto(await materials.ListTagsAsync(UserId(user), ct)))))
            .Produces<ApiResponse<NativeNoteMcpTagCatalogDto>>()
            .Produces(401).ExcludeFromDescription();

        group.MapGet("/organization-recycle", async (NoteMaterialUploadStore materials,
            NativeNoteRecycleService recycle, ICurrentUserService user, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var folders = await materials.ListDeletedFoldersAsync(owner, ct);
            var folderEntries = new List<NativeNoteFolderRestoreEntryDto>(folders.Count);
            foreach (var folder in folders)
            {
                var preview = await recycle.GetFolderRestorePreviewAsync(owner, folder.FolderId,
                    folder.DeletedAt, ct);
                folderEntries.Add(new NativeNoteFolderRestoreEntryDto(folder, preview));
            }

            var tags = await materials.ListDeletedTagsAsync(owner, ct);
            var tagEntries = new List<NativeNoteTagRestoreEntryDto>(tags.Count);
            foreach (var tag in tags)
            {
                var preview = await materials.GetTagRestorePreviewAsync(owner, tag.TagId,
                    tag.DeletedAt, ct);
                tagEntries.Add(new NativeNoteTagRestoreEntryDto(tag, preview));
            }

            return Results.Ok(ApiResponse<NativeNoteMcpOrganizationRecycleDto>.Ok(
                new NativeNoteMcpOrganizationRecycleDto(folderEntries, tagEntries)));
        })
            .Produces<ApiResponse<NativeNoteMcpOrganizationRecycleDto>>()
            .Produces(401).ExcludeFromDescription();

        group.MapGet("/tags/{tagId:guid}/rename-preview", async (Guid tagId, string name,
            NoteMaterialUploadStore materials, ICurrentUserService user, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteTagRenamePreviewDto>.Ok(
                await materials.GetTagRenamePreviewAsync(UserId(user), tagId, name, ct))))
            .Produces<ApiResponse<NativeNoteTagRenamePreviewDto>>()
            .Produces(400).Produces(401).Produces<ApiResponse<string>>(404)
            .ExcludeFromDescription();

        group.MapGet("/notes/{noteId:guid}/permanent-delete-preview", async (Guid noteId,
            NativeNoteMcpService service, NativeNoteRecycleService recycle, NoteAsrService asr,
            NoteDerivedService derived, NoteTaskSuggestionService suggestions,
            ICurrentUserService user, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var snapshot = await service.GetVersionsAsync(noteId, 1, ct);
            var deleted = (await recycle.ListDeletedAsync(owner, ct))
                .SingleOrDefault(item => item.NoteId == noteId)
                ?? throw new DomainException(40901, "笔记尚未进入回收站");
            var asrTasks = (await asr.ListAsync(ct)).Count(item => item.NoteId == noteId);
            var derivedTasks = (await derived.ListAsync(noteId, ct)).Count;
            var suggestedObjects = (await suggestions.ListForMcpAsync(noteId, null, ct)).Total;
            var preview = new NativeNoteMcpPurgePreviewDto(noteId, snapshot.Revision,
                deleted.DeletedAt, snapshot.Total, asrTasks, derivedTasks,
                suggestedObjects, true);
            return Results.Ok(ApiResponse<NativeNoteMcpPurgePreviewDto>.Ok(preview));
        })
            .Produces<ApiResponse<NativeNoteMcpPurgePreviewDto>>()
            .Produces(401).Produces<ApiResponse<string>>(404).Produces<ApiResponse<string>>(409)
            .ExcludeFromDescription();

        group.MapPost("/notes", async (NativeNoteMcpCreateRequest request,
            ICurrentUserService user, NativeNoteMcpService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>>.Ok(
                await service.CreateNoteAsync(request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>>>()
            .Produces(400).Produces(401).Produces(409).Produces(413)
            .ExcludeFromDescription();

        group.MapPatch("/notes/{noteId:guid}/content", async (Guid noteId,
            NativeNoteMcpUpdateRequest request, NativeNoteMcpService service, CancellationToken ct) =>
            Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>>.Ok(
                await service.UpdateNoteAsync(noteId, request, ct))))
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).Produces(413)
            .ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/versions/{versionId:guid}/discard", async (
            Guid noteId, Guid versionId, NativeNoteMcpDiscardVersionRequest request,
            ICurrentUserService user, NativeNoteMcpService service,
            NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var result = await operations.RunAsync(owner, request.RequestId, noteId,
                "discard_note_version", new { noteId, versionId, request.ExpectedRevision,
                    request.ExpectedCurrentVersionId }, async lockedCt =>
                {
                    var snapshot = await service.GetVersionsAsync(noteId, 1, lockedCt);
                    if (snapshot.Revision != request.ExpectedRevision ||
                        snapshot.CurrentVersionId != request.ExpectedCurrentVersionId)
                        throw new DomainException(40901, "笔记或当前版本已变化，请刷新冲突列表后重试");
                    var discarded = await service.DiscardConflictCandidateAsync(noteId, versionId,
                        request.ExpectedRevision, request.ExpectedCurrentVersionId, lockedCt);
                    var after = await service.GetVersionsAsync(noteId, 100, lockedCt);
                    var value = new NativeNoteMcpDiscardVersionDto(versionId,
                        after.CurrentVersionId, after.Revision, discarded);
                    return WriteResult(owner, request.RequestId, noteId,
                        "discard_note_version", after.Revision, value,
                        "冲突候选已按明确选择清理，当前版本保持不变");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpDiscardVersionDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpDiscardVersionDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409)
            .ExcludeFromDescription();

        group.MapPost("/notes/{noteId:guid}/purge", async (Guid noteId,
            NativeNoteMcpPurgeRequest request, ICurrentUserService user,
            NativeNoteMcpService service, NativeNoteRecycleService recycle,
            NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var result = await operations.RunAsync(owner, request.RequestId, noteId,
                "permanently_delete_note", new { noteId, request.ExpectedRevision,
                    request.ExpectedDeletedAt, request.Confirm }, async lockedCt =>
                {
                    if (!request.Confirm)
                        throw new DomainException(40001, "永久删除必须显式确认");
                    NativeNoteMcpVersionsDto snapshot;
                    try
                    {
                        snapshot = await service.GetVersionsAsync(noteId, 1, lockedCt);
                    }
                    catch (DomainException error) when (error.ErrorCode == 40401)
                    {
                        // A prior attempt may have committed the purge and removed the note
                        // before the MCP operation receipt was recorded. The exact generation
                        // in this request lets the durable purge intent finish that receipt.
                        var recovered = await recycle.PurgeAsync(owner, noteId,
                            request.ExpectedDeletedAt, lockedCt, request.RequestId);
                        var recoveredValue = new NativeNoteMcpPurgeResultDto(noteId,
                            recovered.MaterialVersions, recovered.AsrTasks, recovered.DerivedTasks,
                            recovered.AiCalls, recovered.AiImages, recovered.AiAudio);
                        return WriteResult(owner, request.RequestId, noteId,
                            "permanently_delete_note", request.ExpectedRevision, recoveredValue,
                            "永久删除协调已恢复完成，相关数据与材料已清理");
                    }
                    if (snapshot.Revision != request.ExpectedRevision)
                        throw new DomainException(40901, "笔记状态已变化，请重新读取永久删除预览");
                    var purged = await recycle.PurgeAsync(owner, noteId,
                        request.ExpectedDeletedAt, lockedCt, request.RequestId);
                    var value = new NativeNoteMcpPurgeResultDto(noteId, purged.MaterialVersions,
                        purged.AsrTasks, purged.DerivedTasks, purged.AiCalls, purged.AiImages,
                        purged.AiAudio);
                    return WriteResult(owner, request.RequestId, noteId,
                        "permanently_delete_note", snapshot.Revision, value,
                        "永久删除协调完成，原稿、材料、处理记录、建议和关联 AI 请求内容已清理");
                }, ct, purgeNoteResponses: true,
                canResumePurge: (requireCommitted, resumeCt) => recycle.CanResumeMcpPurgeAsync(
                    owner, noteId, request.ExpectedDeletedAt, requireCommitted, resumeCt));
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpPurgeResultDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpPurgeResultDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).Produces(503)
            .ExcludeFromDescription();

        group.MapPost("/folders", async (NativeNoteMcpCreateFolderRequest request,
            ICurrentUserService user, NoteMaterialUploadStore materials,
            NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var folderId = NativeNoteMcpService.StableIdentity(owner, request.RequestId,
                "create-native-note-folder");
            var result = await operations.RunAsync(owner, request.RequestId, folderId,
                "create_native_note_folder", request, async lockedCt =>
                {
                    var folder = await materials.CreateFolderAsync(owner,
                        new CreateNativeNoteFolderRequest(request.Name, request.ParentFolderId, folderId),
                        lockedCt);
                    return WriteResult(owner, request.RequestId, folderId,
                        "create_native_note_folder", null, folder, "笔记目录已创建");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteFolderDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteFolderDto>>>()
            .Produces(400).Produces(401).Produces(409).ExcludeFromDescription();

        group.MapPatch("/folders/{folderId:guid}", async (Guid folderId,
            NativeNoteMcpFolderMutationRequest request, ICurrentUserService user,
            NoteMaterialUploadStore materials, NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            var operation = "rename_native_note_folder";
            var result = await operations.RunAsync(owner, request.RequestId, folderId, operation,
                new { folderId, request.Name, request.ExpectedUpdatedAt }, async lockedCt =>
                {
                    if (string.IsNullOrWhiteSpace(request.Name))
                        throw new DomainException(40001, "目录名称不能为空");
                    if (request.ExpectedUpdatedAt is null)
                        throw new DomainException(40001, "目录改名需要最近读取的 updatedAt");
                    var folder = await materials.RenameFolderAsync(owner, folderId,
                        new RenameNativeNoteFolderRequest(request.Name), lockedCt,
                        request.ExpectedUpdatedAt);
                    return WriteResult(owner, request.RequestId, folderId, operation, null,
                        folder, "目录已改名");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteFolderDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteFolderDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/folders/{folderId:guid}/move", async (Guid folderId,
            NativeNoteMcpFolderMutationRequest request, ICurrentUserService user,
            NoteMaterialUploadStore materials, NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            const string operation = "move_native_note_folder";
            var result = await operations.RunAsync(owner, request.RequestId, folderId, operation,
                new { folderId, request.ParentFolderId, request.ExpectedUpdatedAt }, async lockedCt =>
                {
                    if (request.ExpectedUpdatedAt is null)
                        throw new DomainException(40001, "移动目录需要最近读取的 updatedAt");
                    var folder = await materials.MoveFolderAsync(owner, folderId,
                        new MoveNativeNoteFolderRequest(request.ParentFolderId), lockedCt,
                        request.ExpectedUpdatedAt);
                    return WriteResult(owner, request.RequestId, folderId, operation, null,
                        folder, "目录已移动");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteFolderDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteFolderDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/folders/{folderId:guid}/recycle", async (Guid folderId,
            NativeNoteMcpFolderMutationRequest request, ICurrentUserService user,
            NativeNoteRecycleService recycle, NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            const string operation = "delete_native_note_folder";
            var result = await operations.RunAsync(owner, request.RequestId, folderId, operation,
                new { folderId, request.ExpectedPreviewToken }, async lockedCt =>
                {
                    if (string.IsNullOrWhiteSpace(request.ExpectedPreviewToken))
                        throw new DomainException(40001, "删除目录前必须提供影响预览令牌");
                    var deleted = await recycle.SoftDeleteFolderAsync(owner, folderId, lockedCt,
                        request.ExpectedPreviewToken);
                    return WriteResult(owner, request.RequestId, folderId, operation, null,
                        deleted, "目录及其子目录和笔记已进入回收站");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteFolderRecycleDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteFolderRecycleDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/folders/{folderId:guid}/restore", async (Guid folderId,
            NativeNoteMcpFolderMutationRequest request, ICurrentUserService user,
            NativeNoteRecycleService recycle, NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            const string operation = "restore_native_note_folder";
            var result = await operations.RunAsync(owner, request.RequestId, folderId, operation,
                new { folderId, request.ExpectedDeletedAt, request.ConfirmRootFallback,
                    request.ExpectedRestoredName }, async lockedCt =>
                {
                    if (request.ExpectedDeletedAt is not { } deletedAt)
                        throw new DomainException(40001, "恢复目录需要回收代次");
                    var restored = await recycle.RestoreFolderAsync(owner, folderId, deletedAt,
                        request.ConfirmRootFallback, lockedCt, request.ExpectedRestoredName);
                    return WriteResult(owner, request.RequestId, folderId, operation, null,
                        restored, "目录已按预览恢复");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteFolderRecycleDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteFolderRecycleDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPut("/notes/{noteId:guid}/tags", async (Guid noteId,
            NativeNoteMcpTagAssignmentRequest request, ICurrentUserService user,
            NoteMaterialUploadStore materials, NativeNoteMcpService service,
            NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            const string operation = "set_native_note_tags";
            var result = await operations.RunAsync(owner, request.RequestId, noteId, operation,
                new { noteId, request.ExpectedRevision, request.Names }, async lockedCt =>
                {
                    var before = await service.GetVersionsAsync(noteId, 1, lockedCt);
                    if (before.Revision != request.ExpectedRevision)
                        throw new DomainException(40901, "笔记标签已变化，请刷新后重试");
                    var assignment = await materials.SetNoteTagsAsync(owner, noteId,
                        new SetNativeNoteTagsRequest(request.Names), lockedCt, request.ExpectedRevision);
                    var after = await service.GetVersionsAsync(noteId, 1, lockedCt);
                    return WriteResult(owner, request.RequestId, noteId, operation,
                        after.Revision, assignment, "笔记标签已更新");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteTagAssignmentDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteTagAssignmentDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPatch("/tags/{tagId:guid}", async (Guid tagId,
            NativeNoteMcpTagMutationRequest request, ICurrentUserService user,
            NoteMaterialUploadStore materials, NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            const string operation = "rename_native_note_tag";
            var result = await operations.RunAsync(owner, request.RequestId, tagId, operation,
                new { tagId, request.Name, request.MergeExisting, request.ExpectedTargetTagId,
                    request.ExpectedPreviewToken, request.ExpectedUpdatedAt }, async lockedCt =>
                {
                    if (string.IsNullOrWhiteSpace(request.Name))
                        throw new DomainException(40001, "标签名称不能为空");
                    if (request.ExpectedUpdatedAt is null)
                        throw new DomainException(40001, "标签改名需要最近读取的 updatedAt");
                    var renamed = await materials.RenameTagAsync(owner, tagId,
                        new RenameNativeNoteTagRequest(request.Name, request.MergeExisting,
                            request.ExpectedTargetTagId, request.ExpectedPreviewToken), lockedCt,
                        request.ExpectedUpdatedAt);
                    return WriteResult(owner, request.RequestId, tagId, operation, null,
                        renamed, request.MergeExisting ? "标签改名并合并关联已完成" : "标签已改名");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteTagDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteTagDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/tags/{tagId:guid}/recycle", async (Guid tagId,
            NativeNoteMcpTagMutationRequest request, ICurrentUserService user,
            NoteMaterialUploadStore materials, NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            const string operation = "delete_native_note_tag";
            var result = await operations.RunAsync(owner, request.RequestId, tagId, operation,
                new { tagId, request.ExpectedUpdatedAt }, async lockedCt =>
                {
                    if (request.ExpectedUpdatedAt is null)
                        throw new DomainException(40001, "删除标签需要最近读取的 updatedAt");
                    var deleted = await materials.DeleteTagAsync(owner, tagId, lockedCt,
                        request.ExpectedUpdatedAt);
                    return WriteResult(owner, request.RequestId, tagId, operation, null,
                        deleted, "标签及关联已进入回收站");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteTagRecycleDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteTagRecycleDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPost("/tags/{tagId:guid}/restore", async (Guid tagId,
            NativeNoteMcpTagMutationRequest request, ICurrentUserService user,
            NoteMaterialUploadStore materials, NoteMcpOperationStore operations, CancellationToken ct) =>
        {
            var owner = UserId(user);
            const string operation = "restore_native_note_tag";
            var result = await operations.RunAsync(owner, request.RequestId, tagId, operation,
                new { tagId, request.ExpectedDeletedAt, request.ConfirmExistingTag,
                    request.ExpectedTargetTagId }, async lockedCt =>
                {
                    if (request.ExpectedDeletedAt is not { } deletedAt)
                        throw new DomainException(40001, "恢复标签需要回收代次");
                    var restored = await materials.RestoreTagAsync(owner, tagId, deletedAt, lockedCt,
                        request.ConfirmExistingTag, request.ExpectedTargetTagId);
                    return WriteResult(owner, request.RequestId, tagId, operation, null,
                        restored, "标签关联已按预览恢复");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteTagRecycleDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteTagRecycleDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();

        group.MapPatch("/notes/{noteId:guid}/suggestions/{suggestionId:guid}", async (
            Guid noteId, Guid suggestionId, NativeNoteMcpSuggestionUpdateRequest request,
            ICurrentUserService user, NativeNoteMcpService service,
            NoteTaskSuggestionService suggestions, NoteMcpOperationStore operations,
            CancellationToken ct) =>
        {
            var owner = UserId(user);
            const string operation = "update_note_suggestion";
            var result = await operations.RunAsync(owner, request.RequestId, noteId, operation,
                new { noteId, suggestionId, request.ExpectedRevision, request.Title,
                    request.Description, request.Priority, request.Due, request.Start, request.End,
                    request.TimeZoneId, request.TaskBookId, request.CalendarId, request.AllDay,
                    request.AllDayStartDate, request.AllDayEndDateExclusive, request.IsReminderOn,
                    request.ReminderMinutesBeforeStart }, async lockedCt =>
                {
                    var note = await service.GetAsync(noteId, includeResults: false, 1, lockedCt);
                    if (note.Status != "Active")
                        throw new DomainException(40901, "笔记不在可用状态，请先恢复");
                    var existing = await suggestions.GetAsync(suggestionId, lockedCt);
                    if (existing.NoteId != noteId)
                        throw new DomainException(40401, "建议不存在或不属于当前笔记");
                    var updated = await suggestions.UpdateForMcpAsync(suggestionId,
                        new UpdateNoteTaskSuggestionMcpRequest(request.ExpectedRevision, request.Title,
                            request.Description, request.Priority, request.Due, request.TaskBookId,
                            request.CalendarId, request.Start, request.End, request.TimeZoneId,
                            request.AllDay, request.AllDayStartDate, request.AllDayEndDateExclusive,
                            request.IsReminderOn, request.ReminderMinutesBeforeStart), lockedCt);
                    return WriteResult(owner, request.RequestId, noteId, operation, note.Revision,
                        MapSuggestion(updated), "任务或日程建议已更新");
                }, ct);
            return Results.Ok(ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionDto>>.Ok(result));
        })
            .Produces<ApiResponse<NativeNoteMcpOperationResultDto<NativeNoteMcpSuggestionDto>>>()
            .Produces(400).Produces(401).Produces(404).Produces(409).ExcludeFromDescription();
    }

    private static NativeNoteMcpOperationResultDto<T> WriteResult<T>(Guid owner, Guid requestId,
        Guid resourceId, string operation, Guid? revision, T result, string message)
        => new(new NativeNoteMcpReceiptDto(
            NoteMcpOperationStore.BuildOperationId(owner, operation, requestId), operation,
            resourceId, revision, "applied", false, DateTimeOffset.UtcNow, message), result);
}
