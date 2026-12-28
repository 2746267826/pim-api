using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Auth;

namespace Pim.Infrastructure.Notes;

/// <summary>
/// Owner-scoped orchestration for the native-note MCP tools. Every operation runs through the
/// current user from the MCP-scoped JWT; the material, processing and derived stores keep their
/// own owner boundaries, so one account can never address another account's note by id.
/// </summary>
public sealed partial class NativeNoteMcpService(
    NoteMaterialUploadStore materials,
    NoteProcessingService processing,
    NoteDerivedService derived,
    NoteAsrService asr,
    NoteAsrTaskStore asrTasks,
    NoteMcpOperationStore operations,
    NativeNoteRecycleService recycle,
    ICurrentUserService user,
    TimeProvider? clock = null)
{
    public const int MaxPackageBytes = 64 * 1024 * 1024;
    // Keep the MCP package at the same file-count ceiling as the material manifest. A 15-second
    // recording chunk can legitimately produce hundreds of entries, so a smaller transport cap
    // would reject packages the REST material contract accepts.
    internal const int MaxPackageEntries = 20_000;
    private const int MaxBase64Characters = ((MaxPackageBytes + 2) / 3) * 4 + 16;
    private static readonly string[] PackageMetadataPaths = ["material-version.json", "materials.json"];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private Guid Owner => user.UserId ?? throw new DomainException(40101, "请先登录");

    public Task<NativeNoteMcpPageDto> ListAsync(string? status, int offset, int limit,
        CancellationToken ct) =>
        materials.ListMcpNotesAsync(Owner, status, offset, limit, ct);

    public Task<NativeNoteMcpDetailDto> GetAsync(Guid noteId, bool includeResults,
        int versionLimit, CancellationToken ct) =>
        GetAsync(noteId, includeResults, versionLimit, new NativeNoteMcpDetailPageRequest(), ct);

    public async Task<NativeNoteMcpDetailDto> GetAsync(Guid noteId, bool includeResults,
        int versionLimit, NativeNoteMcpDetailPageRequest page, CancellationToken ct)
    {
        ValidateDetailPage(page);
        var owner = Owner;
        var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId,
            page.VersionOffset, versionLimit, page.ConflictOffset, page.ConflictLimit, ct);
        NoteProcessingStatusDto? processingStatus = null;
        IReadOnlyList<NoteDerivedArtifactDto> artifacts = [];
        if (includeResults)
        {
            if (snapshot.CurrentVersionId is { } versionId)
                processingStatus = await processing.GetForMcpAsync(noteId, versionId, ct);
            artifacts = await derived.ListArtifactsAsync(noteId, ct);
        }
        return new NativeNoteMcpDetailDto(
            snapshot.NoteId,
            snapshot.Title,
            snapshot.Status,
            snapshot.Revision,
            snapshot.CurrentVersionId,
            snapshot.HasConflict,
            snapshot.TotalVersions,
            snapshot.UpdatedAt,
            snapshot.Current is null ? null : MapMaterialVersion(snapshot.Current,
                page.MaterialFileOffset, page.MaterialFileLimit),
            snapshot.Versions.Select(version => MapMaterialVersion(version,
                page.MaterialFileOffset, page.MaterialFileLimit)).ToArray(),
            snapshot.ConflictCandidates.Select(version => MapMaterialVersion(version,
                page.MaterialFileOffset, page.MaterialFileLimit)).ToArray(),
            processingStatus is null ? null : MapProcessing(processingStatus),
            artifacts.Select(MapArtifact).ToArray(),
            ReadReceipt("get_note", noteId, snapshot.Revision, "已读取笔记版本摘要"),
            ConflictCount: snapshot.ConflictCount,
            VersionOffset: snapshot.VersionOffset,
            VersionLimit: snapshot.VersionLimit,
            VersionHasMore: snapshot.VersionHasMore,
            VersionNextOffset: snapshot.VersionNextOffset,
            ConflictOffset: snapshot.ConflictOffset,
            ConflictLimit: snapshot.ConflictLimit,
            ConflictHasMore: snapshot.ConflictHasMore,
            ConflictNextOffset: snapshot.ConflictNextOffset);
    }

    public async Task<NativeNoteMcpToolDetailDto> GetToolDetailAsync(Guid noteId,
        bool includeResults, int versionLimit, NativeNoteMcpDetailPageRequest page,
        bool tagsOnly,
        CancellationToken ct)
    {
        ValidateDetailPage(page);
        if (tagsOnly) return await GetTagsOnlyDetailAsync(noteId, page, ct);
        var detail = await GetAsync(noteId, includeResults, versionLimit, page, ct);
        IReadOnlyList<NativeNoteMcpTranscriptDto> transcripts = [];
        var transcriptTotal = 0;
        IReadOnlyList<NativeNoteMcpResultContentDto> resultContents = [];
        var resultContentsTruncated = false;
        NativeNoteMcpContentDto? content = null;
        NativeNoteMcpFolderViewDto? folder = null;
        IReadOnlyList<NativeNoteTagSummaryDto> tags = [];
        var tagTotal = 0;
        DateTimeOffset? createdAt = null;
        DateTimeOffset? lastModifiedAt = detail.Current?.LastModifiedAt;
        if (detail.CurrentVersionId is { } currentVersionId)
        {
            var material = await materials.GetForMcpAsync(Owner, currentVersionId, ct);
            var metadata = NoteMaterialUploadStore.ReadMetadata(material.InputJson);
            createdAt = metadata.CreatedAt;
            lastModifiedAt = material.Upload.LastModifiedAt;
            content = BuildContent(material, page);
            var assignment = await materials.GetNoteFolderAsync(Owner, noteId, ct);
            folder = new NativeNoteMcpFolderViewDto(assignment.FolderId, assignment.FolderPath);
            var allTags = (await materials.GetNoteTagsAsync(Owner, noteId, ct)).Tags;
            tagTotal = allTags.Count;
            if (page.TagOffset > tagTotal)
                throw new DomainException(40001, "标签分页偏移超过总数");
            tags = allTags.Skip(page.TagOffset).Take(page.TagLimit).ToArray();
            if (includeResults)
            {
                var allTranscripts = await ReadTranscriptsAsync(noteId, currentVersionId, ct);
                transcriptTotal = allTranscripts.Count;
                if (page.TranscriptOffset > transcriptTotal)
                    throw new DomainException(40001, "转写分页偏移超过总数");
                transcripts = allTranscripts.Skip(page.TranscriptOffset)
                    .Take(page.TranscriptLimit).ToArray();
                transcripts = transcripts.Select(transcript =>
                {
                    var textPage = SliceText(transcript.Text, page.TranscriptTextOffset,
                        page.TranscriptTextLimit);
                    return transcript with
                    {
                        Text = textPage.Text,
                        TextOffset = textPage.Offset,
                        TotalTextCharacters = textPage.Total,
                        TextHasMore = textPage.HasMore,
                        NextTextOffset = textPage.NextOffset,
                    };
                }).ToArray();
            }
        }
        if (includeResults)
        {
            var artifacts = await derived.ListArtifactsAsync(noteId, ct);
            var resultPage = await ReadResultContentsAsync(artifacts, null, null,
                null, null, ct);
            resultContents = resultPage.Contents;
            resultContentsTruncated = resultPage.Truncated;
        }
        if (page.TagOffset > tagTotal)
            throw new DomainException(40001, "标签分页偏移超过总数");
        if (includeResults && page.TranscriptOffset > transcriptTotal)
            throw new DomainException(40001, "转写分页偏移超过总数");

        return new NativeNoteMcpToolDetailDto(
            detail.NoteId,
            detail.Title,
            detail.Status,
            detail.Revision,
            detail.CurrentVersionId,
            detail.HasConflict,
            detail.TotalVersions,
            detail.UpdatedAt,
            detail.Current,
            detail.Versions,
            detail.ConflictCandidates,
            detail.Processing is null ? null : ExpandProcessing(detail.Processing),
            detail.DerivedArtifacts,
            detail.Receipt,
            createdAt,
            lastModifiedAt,
            content,
            folder,
            tags,
            transcripts,
            resultContents,
            ResultContentsTruncated: resultContentsTruncated,
            ResultContentsReadTool: resultContentsTruncated ? "get_note_result" : null,
            TranscriptTotal: transcriptTotal,
            TranscriptOffset: page.TranscriptOffset,
            TranscriptHasMore: page.TranscriptOffset + transcripts.Count < transcriptTotal,
            TranscriptNextOffset: page.TranscriptOffset + transcripts.Count < transcriptTotal
                ? page.TranscriptOffset + transcripts.Count : null,
            SuggestionOffset: page.SuggestionOffset,
            ExtractionOffset: page.ExtractionOffset,
            TagTotal: tagTotal,
            TagOffset: page.TagOffset,
            TagLimit: page.TagLimit,
            TagHasMore: page.TagOffset + tags.Count < tagTotal,
            TagNextOffset: page.TagOffset + tags.Count < tagTotal
                ? page.TagOffset + tags.Count : null,
            TagReadTool: page.TagOffset + tags.Count < tagTotal ? "get_note" : null,
            VersionTotal: detail.TotalVersions,
            VersionOffset: detail.VersionOffset,
            VersionLimit: detail.VersionLimit,
            VersionHasMore: detail.VersionHasMore,
            VersionNextOffset: detail.VersionNextOffset,
            ConflictCandidateTotal: detail.ConflictCount,
            ConflictCandidateOffset: detail.ConflictOffset,
            ConflictCandidateLimit: detail.ConflictLimit,
            ConflictCandidateHasMore: detail.ConflictHasMore,
            ConflictCandidateNextOffset: detail.ConflictNextOffset,
            ResponseTruncated: resultContentsTruncated);
    }

    private async Task<NativeNoteMcpToolDetailDto> GetTagsOnlyDetailAsync(Guid noteId,
        NativeNoteMcpDetailPageRequest page, CancellationToken ct)
    {
        var snapshot = await materials.GetMcpSnapshotAsync(Owner, noteId, 0, 1, 0, 1, ct);
        var assignment = await materials.GetNoteTagsAsync(Owner, noteId, ct);
        var tags = assignment.Tags;
        if (page.TagOffset > tags.Count)
            throw new DomainException(40001, "标签分页偏移超过总数");
        var tagPage = tags.Skip(page.TagOffset).Take(page.TagLimit).ToArray();
        var hasMore = page.TagOffset + tagPage.Length < tags.Count;
        return new NativeNoteMcpToolDetailDto(
            snapshot.NoteId, snapshot.Title, snapshot.Status, snapshot.Revision,
            snapshot.CurrentVersionId, snapshot.HasConflict, snapshot.TotalVersions,
            snapshot.UpdatedAt, null, [], [], null, [],
            ReadReceipt("get_note", noteId, snapshot.Revision, "已读取笔记标签"),
            Tags: tagPage,
            TagTotal: tags.Count,
            TagOffset: page.TagOffset,
            TagLimit: page.TagLimit,
            TagHasMore: hasMore,
            TagNextOffset: hasMore ? page.TagOffset + tagPage.Length : null,
            TagReadTool: hasMore ? "get_note" : null,
            TagReadTagsOnly: true);
    }

    private static void ValidateDetailPage(NativeNoteMcpDetailPageRequest page)
    {
        if (page.MarkdownOffset < 0 || page.MarkdownLimit is < 1 or > 10_000 ||
            page.BlocksOffset < 0 || page.BlocksLimit is < 1 or > 100 ||
            page.BlockTextOffset < 0 || page.BlockTextLimit is < 1 or > 10_000 ||
            page.RecordingsOffset < 0 || page.RecordingsLimit is < 1 or > 100 ||
            page.RecordingMaterialOffset < 0 || page.RecordingMaterialLimit is < 1 or > 100 ||
            page.TranscriptOffset < 0 || page.TranscriptLimit is < 1 or > 100 ||
            page.TranscriptTextOffset < 0 || page.TranscriptTextLimit is < 1 or > 10_000 ||
            page.SuggestionOffset < 0 || page.SuggestionLimit is < 1 or > 100 ||
            page.SuggestionDescriptionOffset < 0 ||
            page.SuggestionDescriptionLimit is < 1 or > 10_000 ||
            page.ExtractionOffset < 0 || page.ExtractionLimit is < 1 or > 100 ||
            page.TagOffset < 0 || page.TagLimit is < 1 or > 200 ||
            page.VersionOffset < 0 || page.ConflictOffset < 0 ||
            page.ConflictLimit is < 1 or > 100 ||
            page.MaterialFileOffset < 0 || page.MaterialFileLimit is < 1 or > 500)
            throw new DomainException(40001, "笔记聚合分页范围无效");
    }

    public async Task<NativeNoteMcpVersionsDto> GetVersionsAsync(Guid noteId, int limit,
        CancellationToken ct)
    {
        return await GetVersionsAsync(noteId, 0, limit, 0, 100, 0, 50, ct);
    }

    public async Task<NativeNoteMcpVersionsDto> GetVersionsAsync(Guid noteId, int versionOffset,
        int limit, int conflictOffset, int conflictLimit, int materialFileOffset,
        int materialFileLimit, CancellationToken ct)
    {
        var page = new NativeNoteMcpDetailPageRequest(
            VersionOffset: versionOffset,
            ConflictOffset: conflictOffset,
            ConflictLimit: conflictLimit,
            MaterialFileOffset: materialFileOffset,
            MaterialFileLimit: materialFileLimit);
        ValidateDetailPage(page);
        var snapshot = await materials.GetMcpSnapshotAsync(Owner, noteId,
            versionOffset, limit, conflictOffset, conflictLimit, ct);
        return new NativeNoteMcpVersionsDto(
            snapshot.NoteId,
            snapshot.Revision,
            snapshot.CurrentVersionId,
            snapshot.TotalVersions,
            snapshot.HasConflict,
            snapshot.Versions.Select(version => MapMaterialVersion(version,
                materialFileOffset, materialFileLimit)).ToArray(),
            snapshot.ConflictCandidates.Select(version => MapMaterialVersion(version,
                materialFileOffset, materialFileLimit)).ToArray(),
            ReadReceipt("get_native_note_versions", noteId, snapshot.Revision,
                "已读取当前版本与冲突候选"),
            snapshot.Current is null ? null : MapMaterialVersion(snapshot.Current,
                materialFileOffset, materialFileLimit),
            snapshot.VersionOffset,
            snapshot.VersionLimit,
            snapshot.VersionHasMore,
            snapshot.VersionNextOffset,
            snapshot.ConflictCount,
            snapshot.ConflictOffset,
            snapshot.ConflictLimit,
            snapshot.ConflictHasMore,
            snapshot.ConflictNextOffset);
    }

    public async Task<NativeNoteMcpResultsDto> GetResultsAsync(Guid noteId,
        CancellationToken ct)
    {
        var snapshot = await materials.GetMcpSnapshotAsync(Owner, noteId, 1, ct);
        return new NativeNoteMcpResultsDto(
            noteId,
            snapshot.Revision,
            snapshot.CurrentVersionId is { } currentVersion
                ? MapProcessing(await processing.GetForMcpAsync(noteId, currentVersion, ct))
                : null,
            (await derived.ListArtifactsAsync(noteId, ct)).Select(MapArtifact).ToArray(),
            ReadReceipt("get_note_result", noteId, snapshot.Revision,
                "已读取处理状态、结果与回执"));
    }

    public async Task<NativeNoteMcpToolResultsDto> GetToolResultsAsync(Guid noteId,
        Guid? artifactId, Guid? versionId, int? contentOffset, int? contentLimit,
        CancellationToken ct)
    {
        var snapshot = await materials.GetMcpSnapshotAsync(Owner, noteId, 1, ct);
        var artifacts = await derived.ListArtifactsAsync(noteId, ct);
        var resultPage = await ReadResultContentsAsync(artifacts, artifactId, versionId,
            contentOffset, contentLimit, ct);
        return new NativeNoteMcpToolResultsDto(
            noteId,
            snapshot.Revision,
            snapshot.CurrentVersionId is { } currentVersion
                ? await MapToolProcessingAsync(
                    await processing.GetForMcpAsync(noteId, currentVersion, ct),
                    noteId, currentVersion, ct)
                : null,
            artifacts.Select(MapArtifact).ToArray(),
            ReadReceipt("get_note_result", noteId, snapshot.Revision,
                "已读取处理状态、结果与回执"),
            resultPage.Contents,
            resultPage.Truncated);
    }

    public async Task<NativeNoteMcpOperationResultDto<NativeNoteMcpProcessingDto>>
        GetProcessingAsync(Guid noteId, Guid? versionId, CancellationToken ct)
    {
        var owner = Owner;
        var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, ct);
        var targetVersionId = versionId ?? snapshot.CurrentVersionId
            ?? throw new DomainException(40401, "当前完整笔记不存在，无法读取处理状态");
        var version = await materials.GetForMcpAsync(owner, targetVersionId, ct);
        if (version.Upload.NoteId != noteId)
            throw new DomainException(40401, "材料版本不存在或不属于当前笔记");
        var status = await processing.GetForMcpAsync(noteId, targetVersionId, ct);
        return new NativeNoteMcpOperationResultDto<NativeNoteMcpProcessingDto>(
            ReadReceipt("get_note_processing", noteId, snapshot.Revision,
                "已读取处理任务、结果链条与回执状态"),
            MapProcessing(status));
    }

    public async Task<NativeNoteMcpOperationResultDto<NativeNoteMcpToolProcessingDto>>
        GetToolProcessingAsync(Guid noteId, Guid? versionId, CancellationToken ct)
    {
        var owner = Owner;
        var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, ct);
        var targetVersionId = versionId ?? snapshot.CurrentVersionId
            ?? throw new DomainException(40401, "当前完整笔记不存在，无法读取处理状态");
        var version = await materials.GetForMcpAsync(owner, targetVersionId, ct);
        if (version.Upload.NoteId != noteId)
            throw new DomainException(40401, "材料版本不存在或不属于当前笔记");
        var status = await processing.GetForMcpAsync(noteId, targetVersionId, ct);
        return new NativeNoteMcpOperationResultDto<NativeNoteMcpToolProcessingDto>(
            ReadReceipt("get_note_processing", noteId, snapshot.Revision,
                "已读取处理任务、结果链条与回执状态"),
            await MapToolProcessingAsync(status, noteId, targetVersionId, ct));
    }

    public async Task<(Guid NoteId, Guid VersionId)> ResolvePackageAsync(Guid noteId,
        Guid? versionId, CancellationToken ct)
    {
        var owner = Owner;
        var status = await materials.GetMcpNoteStatusAsync(owner, noteId, ct);
        if (status != "Active")
            throw new DomainException(40901, "笔记在回收站，请先恢复后再下载整包材料");
        if (versionId is { } requested)
        {
            var version = await materials.GetAsync(owner, requested, ct);
            if (version.Upload.NoteId != noteId)
                throw new DomainException(40401, "材料版本不存在或不属于当前笔记");
            if (version.Upload.Phase == "Uploading")
                throw new DomainException(40901, "未完成的材料版本不能导出");
            return (noteId, requested);
        }
        var current = await materials.GetCurrentAsync(owner, noteId, ct);
        return (noteId, current.Upload.VersionId);
    }

    public Task WritePackageAsync(Guid noteId, Guid versionId, Stream output, CancellationToken ct)
        => materials.WriteBundleAsync(Owner, versionId, output, ct);

    public async Task<NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>>
        UploadPackageAsync(Guid noteId, NativeNoteMcpPackageRequest request, CancellationToken ct)
    {
        var owner = Owner;
        var packageBase64 = request.PackageBase64 ?? string.Empty;
        byte[]? packageBytes = null;
        DomainException? packageDecodeError = null;
        try
        {
            packageBytes = DecodePackageBase64(packageBase64);
        }
        catch (DomainException error)
        {
            packageDecodeError = error;
        }
        var packageFingerprint = packageBytes is null
            ? Hash(Encoding.UTF8.GetBytes(packageBase64))
            : Hash(packageBytes);
        return await operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            "upload_note_bundle",
            new
            {
                noteId,
                packageSha256 = packageFingerprint,
                packageByteLength = packageBytes?.LongLength ?? packageBase64.Length,
                ExpectedCurrentVersionId = request.ExpectedCurrentVersionId,
                ExpectedRevision = request.ExpectedRevision,
            },
            async lockedCt =>
            {
                if (packageDecodeError is not null) throw packageDecodeError;
                var validatedPackageBytes = packageBytes!;
                var package = ParsePackage(noteId, validatedPackageBytes,
                    StableVersionId(owner, noteId, request.RequestId));
                NativeNoteMcpSnapshotDto? snapshot = null;
                try
                {
                    snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                }
                catch (DomainException error) when (error.ErrorCode == 40401)
                {
                    // A note does not exist until its first material package is committed. Allow
                    // that first upload, but never let explicit CAS inputs silently pass when there
                    // is no server-side head to compare against.
                }
                if (snapshot is null)
                {
                    if (request.ExpectedCurrentVersionId is not null || request.ExpectedRevision is not null)
                        throw new DomainException(40901,
                            "笔记尚不存在当前版本，不能校验 expectedCurrentVersionId 或 expectedRevision；请重新读取后使用新的 requestId 创建首版本");
                }
                else
                {
                    EnsureActive(snapshot, "上传整包材料");
                    if (snapshot.CurrentVersionId is null ||
                        request.ExpectedCurrentVersionId is null ||
                        request.ExpectedRevision is null ||
                        request.ExpectedCurrentVersionId == Guid.Empty ||
                        request.ExpectedRevision == Guid.Empty)
                        throw new DomainException(40001,
                            "更新笔记整包必须携带 expectedCurrentVersionId 和 expectedRevision");
                    CheckRevision(snapshot, request.ExpectedRevision);
                    if (snapshot.CurrentVersionId != request.ExpectedCurrentVersionId)
                        throw new DomainException(40901,
                            "当前材料版本已变化，请先重新读取 get_native_note_versions 后再上传");
                }
                var baseVersionId = request.ExpectedCurrentVersionId;
                var beginRequest = new BeginNoteMaterialUploadRequest(
                    package.VersionId,
                    noteId,
                    baseVersionId,
                    package.InputJson,
                    package.ManifestJson,
                    StorageConsent: true);
                var begun = await materials.BeginAsync(owner, beginRequest, lockedCt);
                foreach (var file in begun.Files)
                {
                    if (!package.Files.TryGetValue(file.Path, out var bytes) ||
                        bytes.Length != file.SizeBytes)
                        throw new DomainException(40001, "材料包文件缺失或大小与材料清单不一致");
                    for (var part = 0; part < file.PartCount; part++)
                    {
                        var offset = part * begun.Limits.PartSizeBytes;
                        var length = Math.Min(begun.Limits.PartSizeBytes, bytes.Length - offset);
                        var chunk = bytes.AsSpan(offset, length).ToArray();
                        await UploadPackagePartWithRetryAsync(owner, begun.VersionId, file.Index,
                            part, chunk, lockedCt);
                    }
                }
                var completed = await materials.CompleteMcpPackageAsync(owner, begun.VersionId,
                    request.ExpectedRevision, baseVersionId, lockedCt);
                var after = await materials.GetMcpSnapshotAsync(owner, noteId, 100, lockedCt);
                var upload = after.Versions.FirstOrDefault(item => item.VersionId == begun.VersionId)
                    ?? completed;
                var conflict = upload.HasConflict || upload.Phase == "Conflict";
                var isCurrent = after.CurrentVersionId == begun.VersionId;
                var result = new NativeNoteMcpPackageUploadDto(
                    MapMaterialVersion(upload),
                    after.CurrentVersionId,
                    after.Revision,
                    conflict,
                    after.ConflictCandidates.Select(candidate => MapMaterialVersion(candidate)).ToArray(),
                    validatedPackageBytes.LongLength,
                    packageFingerprint);
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpPackageUploadDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "upload_note_bundle", request.RequestId),
                        "upload_note_bundle",
                        noteId,
                        after.Revision,
                        conflict ? "conflict" : "applied",
                        false,
                        _clock.GetUtcNow(),
                        conflict
                            ? "整包材料已保存为完整冲突候选；请读取冲突版本并明确选择后续处理"
                            : isCurrent
                                ? "整包材料已保存并设为当前版本"
                                : "整包材料已验证并提交"),
                    result);
            },
            ct);
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpVersionMutationDto>>
        PromoteAsync(Guid noteId, NativeNoteMcpPromoteRequest request, CancellationToken ct)
    {
        var owner = Owner;
        return operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            "promote_note_version",
            new
            {
                noteId,
                request.VersionId,
                ExpectedCurrentVersionId = request.ExpectedCurrentVersionId,
                ExpectedRevision = request.ExpectedRevision,
            },
            async lockedCt =>
            {
                var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                EnsureActive(snapshot, "选择当前材料版本");
                if (request.ExpectedCurrentVersionId is null ||
                    request.ExpectedRevision is null ||
                    request.ExpectedCurrentVersionId == Guid.Empty ||
                    request.ExpectedRevision == Guid.Empty)
                    throw new DomainException(40001,
                        "提升材料版本需要 expectedCurrentVersionId 和 expectedRevision");
                CheckRevision(snapshot, request.ExpectedRevision);
                if (snapshot.CurrentVersionId != request.ExpectedCurrentVersionId)
                    throw new DomainException(40901, "当前材料版本已变化，请刷新后重试");
                var version = await materials.GetAsync(owner, request.VersionId, lockedCt);
                if (version.Upload.NoteId != noteId)
                    throw new DomainException(40401, "材料版本不存在或不属于当前笔记");
                var promoted = await materials.PromoteAsync(owner, request.VersionId,
                    request.ExpectedCurrentVersionId, lockedCt);
                var after = await materials.GetMcpSnapshotAsync(owner, noteId, 100, lockedCt);
                var result = new NativeNoteMcpVersionMutationDto(
                    MapMaterialVersion(promoted),
                    after.CurrentVersionId,
                    after.Revision,
                    after.ConflictCandidates.Select(candidate => MapMaterialVersion(candidate)).ToArray());
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpVersionMutationDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "promote_note_version", request.RequestId),
                        "promote_note_version",
                        noteId,
                        after.Revision,
                        "applied",
                        false,
                        _clock.GetUtcNow(),
                        "已选择该材料版本为当前版本；旧版本仍保留"),
                    result);
            },
            ct);
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpCancelUploadDto>>
        CancelUploadAsync(Guid noteId, NativeNoteMcpCancelUploadRequest request, CancellationToken ct)
    {
        var owner = Owner;
        return operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            "cancel_native_note_upload",
            new
            {
                noteId,
                request.VersionId,
                ExpectedRevision = request.ExpectedRevision,
            },
            async lockedCt =>
            {
                var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 100, lockedCt);
                if (snapshot.Status == "Recycled")
                    throw new DomainException(40901, "笔记在回收站，请先恢复后再处理未完成上传");
                CheckRevision(snapshot, request.ExpectedRevision);
                var known = snapshot.Versions.FirstOrDefault(item => item.VersionId == request.VersionId);
                var removed = known is { Phase: "Uploading" };
                if (removed)
                    await materials.CancelAsync(owner, request.VersionId, lockedCt);
                NativeNoteMcpSnapshotDto? after = null;
                try
                {
                    after = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                }
                catch (DomainException error) when (error.ErrorCode == 40401)
                {
                    // The cancelled version was the note's only version.
                }
                var result = new NativeNoteMcpCancelUploadDto(
                    request.VersionId,
                    removed,
                    after?.Revision);
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpCancelUploadDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "cancel_native_note_upload", request.RequestId),
                        "cancel_native_note_upload",
                        noteId,
                        after?.Revision,
                        "applied",
                        false,
                        _clock.GetUtcNow(),
                        removed ? "未完成上传已取消，本机原材料不受影响" : "该版本不在上传中，未做改动"),
                    result);
            },
            ct);
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpRecycleDto>>
        RecycleAsync(Guid noteId, NativeNoteMcpRecycleRequest request, CancellationToken ct)
    {
        const string operation = "delete_note";
        var owner = Owner;
        return operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            operation,
            new { noteId, ExpectedRevision = request.ExpectedRevision },
            async lockedCt =>
            {
                var before = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                if (request.ExpectedRevision is not { } expectedRevision ||
                    expectedRevision == Guid.Empty)
                    throw new DomainException(40001, "回收笔记需要最近读取的 note revision");
                CheckRevision(before, request.ExpectedRevision);
                var status = before.Status;
                await recycle.SoftDeleteAsync(owner, noteId, request.ExpectedRevision, lockedCt);
                var after = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                var result = new NativeNoteMcpRecycleDto(
                    after.Status,
                    after.Revision,
                    after.UpdatedAt);
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpRecycleDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner, operation, request.RequestId),
                        operation,
                        noteId,
                        result.Revision,
                        "applied",
                        false,
                        _clock.GetUtcNow(),
                        status == "Recycled"
                            ? "笔记已在回收站；材料与处理结果仍保留"
                            : "笔记已移入回收站；排队的处理已停止，材料与结果仍保留，可恢复后手动继续"),
                    result);
            },
            ct);
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpRecycleDto>>
        RestoreAsync(Guid noteId, NativeNoteMcpRecycleRequest request, CancellationToken ct)
    {
        const string operation = "restore_note";
        var owner = Owner;
        return operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            operation,
            new { noteId, ExpectedRevision = request.ExpectedRevision },
            async lockedCt =>
            {
                var before = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                if (request.ExpectedRevision is not { } expectedRevision ||
                    expectedRevision == Guid.Empty)
                    throw new DomainException(40001, "恢复笔记需要最近读取的 note revision");
                CheckRevision(before, request.ExpectedRevision);
                var deleted = await materials.GetDeletedAsync(owner, noteId, lockedCt);
                await recycle.RestoreAsync(
                    owner, noteId, deleted?.DeletedAt, request.ExpectedRevision, lockedCt);
                var after = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                var message = after.CurrentVersionId is null && after.Versions.Any(item => item.Phase == "Uploading")
                    ? "笔记已恢复，上传进度已保留，请手动继续上传"
                    : "笔记已恢复为可用状态；此前停止的处理不会自动继续，请手动确认后继续";
                var result = new NativeNoteMcpRecycleDto(
                    after.Status,
                    after.Revision,
                    after.UpdatedAt);
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpRecycleDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner, operation, request.RequestId),
                        operation,
                        noteId,
                        result.Revision,
                        "applied",
                        false,
                        _clock.GetUtcNow(),
                        message),
                    result);
            },
            ct);
    }

    public async Task<NativeNoteMcpOperationStatusDto> GetOperationAsync(Guid noteId,
        Guid requestId, CancellationToken ct)
    {
        var result = await operations.GetAsync(Owner, noteId, requestId, ct);
        if (result.NoteId != noteId)
            throw new DomainException(40401, "该 requestId 没有对应当前笔记的操作记录");
        return result;
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpProcessingDto>>
        StartProcessingAsync(Guid noteId, NativeNoteMcpProcessingStartRequest request,
            CancellationToken ct)
    {
        var owner = Owner;
        return operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            "process_note",
            new { noteId, request.VersionId, ExpectedRevision = request.ExpectedRevision },
            async lockedCt =>
            {
                var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                EnsureActive(snapshot, "发起笔记处理");
                CheckRevision(snapshot, request.ExpectedRevision);
                var version = await materials.GetAsync(owner, request.VersionId, lockedCt);
                if (version.Upload.NoteId != noteId)
                    throw new DomainException(40401, "材料版本不存在或不属于当前笔记");
                if (version.Upload.Phase == "Uploading")
                    throw new DomainException(40901, "请先完成整包材料上传，再发起处理");
                var status = await processing.StartWithStandingAuthorizationAsync(
                    noteId, request.VersionId, lockedCt);
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpProcessingDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "process_note", request.RequestId),
                        "process_note",
                        noteId,
                        snapshot.Revision,
                        "applied",
                        false,
                        _clock.GetUtcNow(),
                        "处理任务已按其固定材料版本入队；重复请求会返回同一处理编排"),
                    MapProcessing(status));
            },
            ct);
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpToolProcessingDto>>
        StartProcessingToolAsync(Guid noteId, NativeNoteMcpToolProcessingStartRequest request,
            CancellationToken ct)
    {
        var owner = Owner;
        var recordingScope = request.RecordingScope ?? "new_recordings";
        var domains = (request.Domains ?? ["asr", "organization"])
            .Select(domain => (domain ?? string.Empty).Trim().ToLowerInvariant())
            .OrderBy(domain => domain, StringComparer.Ordinal)
            .ToArray();
        var targetOverrides = new NoteProcessingTargetOverrides(
            request.AsrModelId, request.AsrModelRevision, request.AsrRoute,
            request.AsrRouteConfigRevision, request.AsrRouteConsentVersion,
            request.AsrExecutionMode, request.AsrBatchScopeConfirmed,
            request.OrganizationModelId, request.OrganizationModelRevision,
            request.OrganizationMode, request.OrganizationInstruction);
        return operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            "process_note",
            new
            {
                noteId,
                request.VersionId,
                ExpectedRevision = request.ExpectedRevision,
                recordingScope,
                domains,
                targetOverrides,
            },
            async lockedCt =>
            {
                var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                EnsureActive(snapshot, "发起笔记处理");
                CheckRevision(snapshot, request.ExpectedRevision);
                if (recordingScope is not ("all_recordings" or "new_recordings"))
                    throw new DomainException(40001, "录音处理范围无效，请选择 new_recordings 或 all_recordings");
                if (domains.Length is < 1 or > 2 ||
                    domains.Any(domain => domain is not ("asr" or "organization")) ||
                    domains.Distinct(StringComparer.Ordinal).Count() != domains.Length)
                    throw new DomainException(40001, "处理领域无效，请选择 asr、organization 或两者");
                if (targetOverrides.HasAsrOverride && !domains.Contains("asr",
                        StringComparer.Ordinal))
                    throw new DomainException(40001, "ASR 配置覆盖只能用于 asr 处理领域");
                if (targetOverrides.HasOrganizationOverride && !domains.Contains("organization",
                        StringComparer.Ordinal))
                    throw new DomainException(40001, "整理配置覆盖只能用于 organization 处理领域");
                var versionId = request.VersionId ?? snapshot.CurrentVersionId
                    ?? throw new DomainException(40401, "当前完整笔记不存在，无法发起处理");
                var version = await materials.GetAsync(owner, versionId, lockedCt);
                if (version.Upload.NoteId != noteId)
                    throw new DomainException(40401, "材料版本不存在或不属于当前笔记");
                if (version.Upload.Phase == "Uploading")
                    throw new DomainException(40901, "请先完成整包材料上传，再发起处理");
                var status = await processing.StartWithStandingAuthorizationAsync(
                    noteId, versionId, lockedCt, recordingScope,
                    domains.Contains("asr", StringComparer.Ordinal),
                    domains.Contains("organization", StringComparer.Ordinal),
                    targetOverrides);
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpToolProcessingDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "process_note", request.RequestId),
                        "process_note",
                        noteId,
                        snapshot.Revision,
                        "applied",
                        false,
                        _clock.GetUtcNow(),
                        $"已按 {string.Join("、", domains)} 领域发起处理；ASR 范围为 {recordingScope}，重复请求会返回同一处理编排"),
                    await MapToolProcessingAsync(status, noteId, versionId, lockedCt));
            },
            ct);
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpRetryDto>>
        RetryProcessingAsync(Guid noteId, NativeNoteMcpProcessingRetryRequest request,
            CancellationToken ct)
    {
        var stepKeys = request.StepKeys.OrderBy(key => key, StringComparer.Ordinal).ToArray();
        var owner = Owner;
        return operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            "retry_note_processing",
            new
            {
                noteId,
                request.VersionId,
                ExpectedRevision = request.ExpectedRevision,
                stepKeys,
                Consent = request.Consent,
                AcknowledgePossibleDuplicateCharge = request.AcknowledgePossibleDuplicateCharge,
            },
            async lockedCt =>
            {
                if (stepKeys.Length is 0 or > 20 ||
                    stepKeys.Distinct(StringComparer.Ordinal).Count() != stepKeys.Length ||
                    stepKeys.Any(string.IsNullOrWhiteSpace))
                    throw new DomainException(40001, "请选择待恢复步骤并核对处理目标");
                var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                EnsureActive(snapshot, "恢复笔记处理步骤");
                var versionId = request.VersionId ?? snapshot.CurrentVersionId
                    ?? throw new DomainException(40401, "当前完整笔记不存在，无法恢复处理步骤");
                var version = await materials.GetAsync(owner, versionId, lockedCt);
                if (version.Upload.NoteId != noteId)
                    throw new DomainException(40401, "材料版本不存在或不属于当前笔记");
                var tasks = await derived.ListAsync(noteId, lockedCt);
                var task = tasks
                    .Where(item => item.SourceVersionId == versionId &&
                        item.IsCanonicalInitial)
                    .FirstOrDefault()
                    ?? throw new DomainException(40401, "该材料版本尚无当前整理任务可恢复");
                if (request.ExpectedRevision is { } expectedRevision)
                {
                    var matchesSnapshot = expectedRevision == snapshot.Revision;
                    var matchesTask = expectedRevision == task.Revision;
                    if (!matchesSnapshot && !matchesTask)
                        throw new DomainException(40901,
                            "笔记或处理任务版本已变化，请先重新读取 get_native_note_versions 或 get_note_processing 后再试");
                }
                var expectedTaskRevision = request.ExpectedRevision is { } expected &&
                                           expected == task.Revision
                    ? expected
                    : task.Revision;
                var retryId = StableRetryId(owner, noteId, versionId, request.RequestId);
                _ = await derived.RetryAsync(task.TaskId,
                    new RetryNoteDerivedTaskRequest(
                        retryId,
                        owner,
                        expectedTaskRevision,
                        stepKeys,
                        request.Consent,
                        request.AcknowledgePossibleDuplicateCharge),
                    lockedCt);
                var status = await processing.GetAsync(noteId, versionId, lockedCt);
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpRetryDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "retry_note_processing", request.RequestId),
                        "retry_note_processing",
                        noteId,
                        snapshot.Revision,
                        "applied",
                        false,
                        _clock.GetUtcNow(),
                        "已恢复所选处理步骤；请核对可能的重复计费提示与最新回执"),
                    new NativeNoteMcpRetryDto(MapProcessing(status)));
            },
            ct);
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpToolRetryDto>>
        RetryProcessingToolAsync(Guid noteId, NativeNoteMcpToolProcessingRetryRequest request,
            CancellationToken ct)
    {
        var stepKeys = (request.StepKeys ?? []).OrderBy(key => key, StringComparer.Ordinal).ToArray();
        var domains = (request.Domains ?? [])
            .Select(domain => (domain ?? string.Empty).Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(domain => domain, StringComparer.Ordinal)
            .ToArray();
        var owner = Owner;
        return operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            "retry_note_processing",
            new
            {
                noteId,
                request.VersionId,
                ExpectedRevision = request.ExpectedRevision,
                domains,
                request.SegmentIndexes,
                stepKeys,
                Consent = request.Consent,
                AsrConsent = request.AsrConsent,
                AcknowledgePossibleDuplicateCharge = request.AcknowledgePossibleDuplicateCharge,
            },
            async lockedCt =>
            {
                if (request.ExpectedRevision is not { } expectedRevision ||
                    expectedRevision == Guid.Empty)
                    throw new DomainException(40001, "恢复处理需要当前 note revision 或 processing revision");
                if (domains.Any(domain => domain is not ("asr" or "organization")) ||
                    domains.Length > 2 || stepKeys.Length > 20 ||
                    stepKeys.Distinct(StringComparer.Ordinal).Count() != stepKeys.Length ||
                    stepKeys.Any(key => string.IsNullOrWhiteSpace(key) ||
                        !IsPublicOrganizationStepSelector(key)) ||
                    stepKeys.Length > 0 && domains.Length > 0 &&
                        !domains.Contains("organization", StringComparer.Ordinal) ||
                    request.SegmentIndexes is { Count: > 0 } && domains.Length > 0 &&
                        !domains.Contains("asr", StringComparer.Ordinal) ||
                    request.SegmentIndexes is { Count: > 5_000 } ||
                    request.SegmentIndexes is { } indexes &&
                    (indexes.Distinct().Count() != indexes.Count || indexes.Any(index => index < 0)))
                    throw new DomainException(40001, "处理领域、录音片段或整理步骤无效");
                var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                EnsureActive(snapshot, "恢复笔记处理步骤");
                var versionId = request.VersionId ?? snapshot.CurrentVersionId
                    ?? throw new DomainException(40401, "当前完整笔记不存在，无法恢复处理步骤");
                var version = await materials.GetAsync(owner, versionId, lockedCt);
                if (version.Upload.NoteId != noteId)
                    throw new DomainException(40401, "材料版本不存在或不属于当前笔记");

                var currentStatus = await processing.GetForMcpAsync(noteId, versionId, lockedCt);
                if (request.ExpectedRevision is { } suppliedRevision &&
                    suppliedRevision != snapshot.Revision && suppliedRevision != currentStatus.Asr.Revision &&
                    suppliedRevision != currentStatus.Derived.Revision)
                    throw new DomainException(40901,
                        "笔记或处理任务版本已变化，请先重新读取处理状态");

                domains = ResolveToolRetryDomains(domains, request.SegmentIndexes, stepKeys,
                    currentStatus.Asr.State, currentStatus.Derived.State);

                if (domains.Length == 0)
                    throw new DomainException(40901, "当前没有失败或待处理的处理领域需要恢复");
                if (domains.Contains("organization", StringComparer.Ordinal) &&
                    (request.Consent is null || !request.AcknowledgePossibleDuplicateCharge))
                    throw new DomainException(40001, "整理恢复需要核对处理目标并确认可能重复计费");

                var failures = new List<NativeNoteMcpRetryFailureDto>();
                var completedDomains = 0;
                if (domains.Contains("asr", StringComparer.Ordinal))
                {
                    try
                    {
                        var asrTask = (await asr.ListAsync(lockedCt))
                            .Where(item => item.NoteId == noteId && item.VersionId == versionId &&
                                item.IsCanonicalInitial)
                            .OrderByDescending(item => item.UpdatedAt)
                            .FirstOrDefault()
                            ?? throw new DomainException(40901,
                                "该版本尚无 ASR 任务，请先调用 process_note");
                        var expectedAsrRevision = request.ExpectedRevision == snapshot.Revision
                            ? currentStatus.Asr.Revision ?? asrTask.Revision
                            : request.ExpectedRevision.Value;
                        if (expectedAsrRevision != asrTask.Revision)
                            throw new DomainException(40901,
                                "ASR 处理状态已变化，请重新读取后重试");
                        var segments = await ReadAllAsrSegmentsAsync(asrTask.TaskId, lockedCt);
                        var selectedIndexes = request.SegmentIndexes?.ToArray() ?? segments
                            .Where(segment => !segment.NoContentMarked &&
                                !segment.AwaitingExplicitRetranscription &&
                                segment.Status is "Failed" or "Blocked" or "Incomplete" or
                                    "Cancelled" or "TimedOut")
                            .Select(segment => segment.Index)
                            .ToArray();
                        if (selectedIndexes.Length == 0)
                            throw new DomainException(40901, "没有失败或待处理的录音片段需要恢复");
                        if (selectedIndexes.Distinct().Count() != selectedIndexes.Length)
                            throw new DomainException(40001, "录音片段索引不能重复");
                        if (selectedIndexes.Any(index => index < 0 || index >= segments.Count ||
                            segments[index].Index != index))
                            throw new DomainException(40901, "所选录音片段已变化，请重新读取处理状态");
                        var selectedSegments = selectedIndexes.Select(index => segments[index]).ToArray();
                        var qualitySegments = selectedSegments.Where(segment =>
                            segment.Status == "Succeeded" || segment.AwaitingExplicitRetranscription)
                            .ToArray();
                        var ordinaryEligibleStatuses = new HashSet<string>(StringComparer.Ordinal)
                        { "Failed", "Blocked", "Incomplete", "Cancelled", "TimedOut" };
                        if (selectedSegments.Any(segment => !segment.NoContentMarked &&
                            segment.Status != "Succeeded" && !segment.AwaitingExplicitRetranscription &&
                            !ordinaryEligibleStatuses.Contains(segment.Status)))
                            throw new DomainException(40901,
                                "所选片段仍在处理或需要先核对未知回执；请读取最新状态后再重试");
                        if (selectedSegments.Any(segment => segment.NoContentMarked))
                            throw new DomainException(40901,
                                "无内容片段必须先撤销无内容处置，再单独重试");
                        if (qualitySegments.Length > 1)
                            throw new DomainException(40001,
                                "每次只能质量重转一个已成功录音片段；请为每片使用独立 requestId");
                        if (qualitySegments.Any(segment => segment.NoContentMarked ||
                            segment.PendingTranscript is not null))
                            throw new DomainException(40901,
                                "所选成功片段有待确认转写或无内容处置，请先完成当前核对");
                        if (asrTask.Route != NoteAsrRoute.Local &&
                            (request.AsrConsent?.Confirmed != true ||
                             !request.AcknowledgePossibleDuplicateCharge))
                            throw new DomainException(40001, "云端 ASR 恢复需要重新确认目标和可能重复计费");
                        if (asrTask.Route == NoteAsrRoute.Local && request.AsrConsent is not null)
                            throw new DomainException(40001, "本机 ASR 恢复不接受云端目标确认");
                        if (qualitySegments.Length == 1)
                        {
                            var segmentIndex = qualitySegments[0].Index;
                            _ = await asr.RetranscribeSegmentAsync(asrTask.TaskId, segmentIndex,
                                new RetryNoteAsrRequest(
                                    StableSegmentRetryId(owner, noteId, versionId,
                                        request.RequestId, segmentIndex),
                                    owner, expectedAsrRevision, [segmentIndex], request.AsrConsent,
                                    request.AcknowledgePossibleDuplicateCharge), lockedCt);
                            completedDomains++;
                        }

                        var ordinaryIndexes = selectedSegments
                            .Where(segment => segment.Status != "Succeeded" &&
                                !segment.AwaitingExplicitRetranscription)
                            .Select(segment => segment.Index)
                            .ToArray();
                        if (ordinaryIndexes.Length > 0)
                        {
                            var currentAsrTask = qualitySegments.Length == 0
                                ? asrTask
                                : await asr.GetAsync(asrTask.TaskId, lockedCt);
                            _ = await asr.RetryAsync(currentAsrTask.TaskId, new RetryNoteAsrRequest(
                                StableRetryId(owner, noteId, versionId, request.RequestId),
                                owner, currentAsrTask.Revision, ordinaryIndexes, request.AsrConsent,
                                request.AcknowledgePossibleDuplicateCharge), lockedCt);
                            completedDomains++;
                        }
                    }
                    catch (DomainException error)
                    {
                        failures.Add(new NativeNoteMcpRetryFailureDto("asr", error.ErrorCode,
                            SanitizePendingReason(error.Message) ?? "ASR 恢复失败"));
                    }
                }

                if (domains.Contains("organization", StringComparer.Ordinal))
                {
                    try
                    {
                        var task = (await derived.ListAsync(noteId, lockedCt))
                            .Where(item => item.SourceVersionId == versionId &&
                                item.IsCanonicalInitial)
                            .FirstOrDefault()
                            ?? throw new DomainException(40401,
                                "该材料版本尚无当前整理任务可恢复");
                        var expectedTaskRevision = request.ExpectedRevision == snapshot.Revision
                            ? currentStatus.Derived.Revision ?? task.Revision
                            : request.ExpectedRevision.Value;
                        if (expectedTaskRevision != task.Revision)
                            throw new DomainException(40901,
                                "整理处理状态已变化，请重新读取后重试");
                        var requestedSelectors = stepKeys.ToHashSet(StringComparer.Ordinal);
                        var selectedStepKeys = task.Steps
                            .Where(step => step.Status is not ("Succeeded" or "Running") &&
                                (stepKeys.Length == 0 || requestedSelectors.Contains(
                                    MapProcessingItemKey("organization", step.Key))))
                            .Select(step => step.Key)
                            .OrderBy(key => key, StringComparer.Ordinal)
                            .ToArray();
                        if (selectedStepKeys.Length == 0)
                            throw new DomainException(40901, "没有失败或待处理的整理步骤需要恢复");
                        if (selectedStepKeys.Length > 20)
                            throw new DomainException(40001,
                                "待恢复整理步骤超过20项，请明确选择一组步骤");
                        if (request.Consent is not { } consent)
                            throw new DomainException(40001,
                                "整理恢复需要核对处理目标并确认可能重复计费");
                        var retryId = StableRetryId(owner, noteId, versionId, request.RequestId);
                        _ = await derived.RetryAsync(task.TaskId,
                            new RetryNoteDerivedTaskRequest(
                                retryId,
                                owner,
                                expectedTaskRevision,
                                selectedStepKeys,
                                consent,
                                request.AcknowledgePossibleDuplicateCharge),
                            lockedCt);
                        completedDomains++;
                    }
                    catch (DomainException error)
                    {
                        failures.Add(new NativeNoteMcpRetryFailureDto("organization",
                            error.ErrorCode, SanitizePendingReason(error.Message) ?? "整理恢复失败"));
                    }
                }
                if (failures.Count > 0 && completedDomains == 0)
                    throw new DomainException(failures[0].ErrorCode, failures[0].Message);

                var status = await processing.GetAsync(noteId, versionId, lockedCt);
                var receiptStatus = failures.Count == 0 ? "applied" : "partial";
                var message = failures.Count == 0
                    ? "已恢复所选处理步骤；请核对可能的重复计费提示与最新回执"
                    : "部分处理领域恢复失败；其余领域已独立提交，请读取处理状态和具体错误";
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpToolRetryDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "retry_note_processing", request.RequestId),
                        "retry_note_processing",
                        noteId,
                        snapshot.Revision,
                        receiptStatus,
                        false,
                        _clock.GetUtcNow(),
                        message),
                    new NativeNoteMcpToolRetryDto(
                        await MapToolProcessingAsync(status, noteId, versionId, lockedCt), failures));
            },
            ct);
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpAdoptDto>>
        AdoptResultAsync(Guid noteId, Guid artifactId, NativeNoteMcpAdoptRequest request,
            CancellationToken ct)
    {
        var owner = Owner;
        return operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            "adopt_note_result",
            new { noteId, artifactId, request.VersionId,
                ExpectedHeadRevision = request.ExpectedHeadRevision },
            async lockedCt =>
            {
                var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                EnsureActive(snapshot, "采用处理结果");
                var artifact = await derived.GetArtifactAsync(artifactId, lockedCt);
                if (artifact.NoteId != noteId)
                    throw new DomainException(40401, "处理结果不存在或不属于当前笔记");
                var selected = await derived.SelectAsync(artifactId,
                    new SelectNoteDerivedVersionRequest(request.ExpectedHeadRevision, request.VersionId),
                    lockedCt);
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpAdoptDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "adopt_note_result", request.RequestId),
                        "adopt_note_result",
                        noteId,
                        snapshot.Revision,
                        "applied",
                        false,
                        _clock.GetUtcNow(),
                        "已采用所选处理结果版本；其他版本仍保留"),
                    new NativeNoteMcpAdoptDto(MapArtifact(selected), request.VersionId,
                        selected.HeadVersionId != request.VersionId));
            },
            ct);
    }

    public Task<NativeNoteMcpOperationResultDto<NativeNoteMcpAdoptDto>>
        AdoptToolResultAsync(Guid noteId, Guid artifactId, NativeNoteMcpToolAdoptRequest request,
            CancellationToken ct)
    {
        var owner = Owner;
        return operations.RunAsync(
            owner,
            request.RequestId,
            noteId,
            "adopt_note_result",
            new
            {
                noteId,
                artifactId,
                request.VersionId,
                ExpectedHeadRevision = request.ExpectedHeadRevision,
                request.ExpectedContentSha256,
            },
            async lockedCt =>
            {
                var snapshot = await materials.GetMcpSnapshotAsync(owner, noteId, 1, lockedCt);
                EnsureActive(snapshot, "采用处理结果");
                var artifact = await derived.GetArtifactAsync(artifactId, lockedCt);
                if (artifact.NoteId != noteId)
                    throw new DomainException(40401, "处理结果不存在或不属于当前笔记");
                if (!IsSha256(request.ExpectedContentSha256))
                    throw new DomainException(40001, "采用结果需要提供读取时的64位内容 SHA-256");
                var candidate = await derived.GetVersionAsync(artifactId, request.VersionId, lockedCt);
                if (!string.Equals(candidate.ContentSha256, request.ExpectedContentSha256,
                        StringComparison.OrdinalIgnoreCase))
                    throw new DomainException(40901, "候选结果内容摘要已变化，请重新读取后再采用");
                var selected = await derived.SelectAsync(artifactId,
                    new SelectNoteDerivedVersionRequest(request.ExpectedHeadRevision, request.VersionId),
                    lockedCt);
                return new NativeNoteMcpOperationResultDto<NativeNoteMcpAdoptDto>(
                    new NativeNoteMcpReceiptDto(
                        NoteMcpOperationStore.BuildOperationId(owner,
                            "adopt_note_result", request.RequestId),
                        "adopt_note_result",
                        noteId,
                        snapshot.Revision,
                        "applied",
                        false,
                        _clock.GetUtcNow(),
                        "已采用所选处理结果版本；其他版本仍保留"),
                    new NativeNoteMcpAdoptDto(MapArtifact(selected), request.VersionId,
                        selected.HeadVersionId != request.VersionId));
            },
            ct);
    }

    public Task<bool> DiscardConflictCandidateAsync(Guid noteId, Guid versionId,
        Guid expectedRevision, Guid expectedCurrentVersionId, CancellationToken ct)
        => materials.DiscardConflictCandidateAsync(Owner, noteId, versionId,
            expectedRevision, expectedCurrentVersionId, ct);

    public NativeNoteMcpReceiptDto ReadReceipt(string operation, Guid noteId, Guid? revision,
        string message) =>
        new(NoteMcpOperationStore.BuildReadOperationId(Owner, operation, noteId, revision),
            operation, noteId, revision, "ok", false, _clock.GetUtcNow(), message);

    private static void EnsureActive(NativeNoteMcpSnapshotDto snapshot, string operation)
    {
        if (snapshot.Status == "Active") return;
        throw new DomainException(40901, $"笔记在回收站，请先恢复后再{operation}");
    }

    internal static NativeNoteMcpProcessingDto MapProcessing(NoteProcessingStatusDto status)
        => new(
            status.NoteId,
            status.VersionId,
            status.State.ToString(),
            status.AutoProcessingEnabled,
            status.AutoStarted,
            status.ManualStartAvailable,
            status.RecycleStopped,
            status.ResumePending,
            status.Scope,
            true,
            SanitizePendingReason(status.PendingReason),
            MapChain("asr", status.Asr),
            MapChain("organization", status.Derived),
            status.Artifacts
                .Select(item => new NativeNoteMcpProcessingArtifactDto(item.ArtifactId,
                    item.Kind.ToString(), item.HeadVersionId))
                .ToArray(),
            status.Issues
                .Select(item => new NativeNoteMcpIssueDto(item.Code,
                    SanitizePendingReason(item.Message) ?? string.Empty,
                    item.Task?.ToString().ToLowerInvariant()))
                .ToArray(),
            status.CreatedAt,
            status.UpdatedAt);

    internal static NativeNoteMcpToolProcessingDto MapToolProcessing(
        NoteProcessingStatusDto status, NoteAsrState? asrState = null)
    {
        var processing = ExpandProcessing(MapProcessing(status));
        if (asrState is null) return processing;
        var reused = asrState.Steps.Count(step => step.ReusedFromBaseVersion);
        return processing with
        {
            Asr = processing.Asr with
            {
                ReusedItems = reused,
                NewItems = asrState.Steps.Count - reused
            }
        };
    }

    private async Task<NativeNoteMcpToolProcessingDto> MapToolProcessingAsync(
        NoteProcessingStatusDto status, Guid noteId, Guid versionId, CancellationToken ct)
    {
        var task = (await asr.ListAsync(ct)).FirstOrDefault(item =>
            item.NoteId == noteId && item.VersionId == versionId && item.IsCanonicalInitial);
        var state = task is null ? null : await asrTasks.ReadAsync(Owner, task.TaskId, ct);
        return MapToolProcessing(status, state);
    }

    private static NativeNoteMcpToolProcessingDto ExpandProcessing(
        NativeNoteMcpProcessingDto processing,
        NativeNoteMcpRecommendationStatusDto? recommendations = null)
        => new(
            processing.NoteId,
            processing.VersionId,
            MapToolProcessingState(processing),
            processing.AutoProcessingEnabled,
            processing.AutoStarted,
            processing.ManualStartAvailable,
            processing.RecycleStopped,
            processing.ResumePending,
            processing.Scope,
            processing.IncrementalScopeSupported,
            processing.PendingReason,
            ExpandProcessingChain(processing.Asr),
            ExpandProcessingChain(processing.Organization),
            processing.Artifacts,
            processing.Issues,
            processing.CreatedAt,
            processing.UpdatedAt,
            recommendations);

    private static string? SanitizePendingReason(string? message)
        => string.IsNullOrWhiteSpace(message)
            ? message
            : NoteErrorSanitizer.SanitizeOperationMessage(message, 40901);

    private static string MapToolProcessingState(NativeNoteMcpProcessingDto processing)
    {
        if (processing.RecycleStopped) return "stopped";
        if (processing.ResumePending) return "needs_action";
        var states = new[] { processing.Asr.State, processing.Organization.State };
        if (states.Contains("Running", StringComparer.Ordinal)) return "running";
        if (states.Contains("Succeeded", StringComparer.Ordinal))
            return states.Any(state => state is "NeedsAttention" or "Stopped" or
                "WaitingForMaterial" or "WaitingForAsr" or "PendingStart" or "Queued")
                ? "partial"
                : "succeeded";
        if (states.Any(state => state is "NeedsAttention" or "Stopped"))
            return "needs_action";
        if (states.Any(state => state is "Queued" or "WaitingForAsr" or "WaitingForMaterial"))
            return "queued";
        return "idle";
    }

    private static string MapToolProcessingChainState(string state) => state switch
    {
        "NotApplicable" or "PendingStart" => "idle",
        "WaitingForMaterial" or "WaitingForAsr" or "Queued" => "queued",
        "Running" => "running",
        "Succeeded" => "succeeded",
        "NeedsAttention" => "needs_action",
        "Stopped" => "stopped",
        _ => "needs_action",
    };

    private static NativeNoteMcpProcessingChainDto ExpandProcessingChain(
        NativeNoteMcpProcessingChainDto chain)
        => new(
            chain.Domain,
            MapToolProcessingChainState(chain.State),
            chain.Revision,
            chain.TotalItems,
            chain.CompletedItems,
            chain.FailedItems,
            chain.HasResult,
            chain.Errors.Select(SanitizePendingReason).Where(error => error is not null)
                .Cast<string>().Distinct(StringComparer.Ordinal).ToArray(),
            SanitizePendingReason(chain.WaitingReason),
            chain.Items.Select(item => new NativeNoteMcpProcessingItemDto(
                MapProcessingItemKey(chain.Domain, item.Key), item.State,
                SanitizePendingReason(item.Error))).ToArray(),
            chain.ReusedItems,
            chain.NewItems);

    internal static NativeNoteMcpProcessingChainDto MapChain(string domain,
        NoteProcessingChainDto chain) => new(
            domain,
            chain.State.ToString(),
            chain.Revision,
            chain.TotalItems,
            chain.CompletedItems,
            chain.FailedItems,
            chain.HasResult,
            chain.Errors,
            chain.WaitingReason,
            (chain.Items ?? [])
                .Select(item => new NativeNoteMcpProcessingItemDto(item.Key, item.State, item.Error))
                .ToArray());

    internal static string MapProcessingItemKey(string domain, string internalKey)
    {
        if (string.Equals(domain, "asr", StringComparison.OrdinalIgnoreCase))
            return "transcription";
        if (string.Equals(internalKey, "record-synthesis", StringComparison.Ordinal))
            return "complete_record";
        if (string.Equals(internalKey, "analysis-synthesis", StringComparison.Ordinal))
            return "independent_analysis";
        if (TryMapBatchKey(internalKey, "image-batch:", "photo_material_", out var photoKey))
            return photoKey;
        if (TryMapBatchKey(internalKey, "audio-batch:", "recording_material_", out var audioKey))
            return audioKey;
        return "organization";
    }

    internal static string[] ResolveToolRetryDomains(IReadOnlyList<string> requestedDomains,
        IReadOnlyList<int>? segmentIndexes, IReadOnlyList<string> stepKeys,
        NoteProcessingChainState asrState, NoteProcessingChainState organizationState)
    {
        if (requestedDomains.Count > 0) return requestedDomains.ToArray();

        var selectedDomains = new List<string>(2);
        if (segmentIndexes is { Count: > 0 }) selectedDomains.Add("asr");
        if (stepKeys.Count > 0) selectedDomains.Add("organization");
        if (selectedDomains.Count > 0) return selectedDomains.ToArray();

        if (asrState is NoteProcessingChainState.NeedsAttention or
            NoteProcessingChainState.PendingStart or NoteProcessingChainState.Stopped)
            selectedDomains.Add("asr");
        if (organizationState is NoteProcessingChainState.NeedsAttention or
            NoteProcessingChainState.PendingStart or NoteProcessingChainState.Stopped)
            selectedDomains.Add("organization");
        return selectedDomains.ToArray();
    }

    private static bool IsPublicOrganizationStepSelector(string selector)
        => selector is "complete_record" or "independent_analysis" ||
           IsNumberedSelector(selector, "photo_material_") ||
           IsNumberedSelector(selector, "recording_material_");

    private static bool IsNumberedSelector(string selector, string prefix)
        => selector.StartsWith(prefix, StringComparison.Ordinal) &&
           int.TryParse(selector.AsSpan(prefix.Length), NumberStyles.None,
               CultureInfo.InvariantCulture, out var value) && value > 0;

    private static bool TryMapBatchKey(string internalKey, string internalPrefix,
        string publicPrefix, out string publicKey)
    {
        publicKey = string.Empty;
        if (!internalKey.StartsWith(internalPrefix, StringComparison.Ordinal) ||
            !int.TryParse(internalKey.AsSpan(internalPrefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out var batch) || batch <= 0)
            return false;
        publicKey = publicPrefix + batch.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static NativeNoteMcpMaterialVersionDto MapMaterialVersion(
        NoteMaterialUploadDto upload, int fileOffset = 0, int fileLimit = int.MaxValue)
    {
        var totalFiles = upload.Files.Count;
        if (fileOffset < 0 || fileLimit < 1)
            throw new DomainException(40001, "材料文件分页范围无效");
        var effectiveFileOffset = Math.Min(fileOffset, totalFiles);
        var files = upload.Files.Skip(effectiveFileOffset).Take(fileLimit).ToArray();
        int? nextFilesOffset = effectiveFileOffset + files.Length < totalFiles
            ? effectiveFileOffset + files.Length : null;
        return new(
            upload.VersionId,
            upload.NoteId,
            upload.BaseVersionId,
            upload.CurrentVersionId,
            upload.Phase,
            upload.CreatedAt,
            upload.IsCurrent,
            upload.HasConflict,
            upload.LastModifiedAt,
            upload.FailureReason,
            upload.FailedAt,
            files.Select(file => new NativeNoteMcpMaterialDto(
                upload.VersionId,
                file.Index,
                file.Path,
                file.Kind,
                file.Sha256,
                file.SizeBytes,
                NoteMaterialUploadStore.ContentType(file.Path),
                MaterialReadTool)).ToArray(),
            effectiveFileOffset,
            totalFiles,
            nextFilesOffset.HasValue,
            nextFilesOffset,
            fileLimit);
    }

    internal static NativeNoteMcpResultArtifactDto MapArtifact(NoteDerivedArtifactDto artifact)
        => new(
            artifact.ArtifactId,
            artifact.Kind.ToString(),
            artifact.HeadVersionId,
            artifact.Versions.Any(version => version.HasConflict),
            artifact.Versions
                .Select(version => new NativeNoteMcpResultVersionDto(
                    version.VersionId,
                    version.Author.ToString(),
                    version.ParentVersionId,
                    version.SourceVersionId,
                    version.ContentSha256,
                    version.HasConflict,
                    version.CreatedAt,
                    version.IsHead))
                .ToArray());

    private static void CheckRevision(NativeNoteMcpSnapshotDto snapshot, Guid? expected)
    {
        if (expected is { } value && value != snapshot.Revision)
            throw new DomainException(40901, "笔记版本已变化，请先重新读取 get_native_note_versions 后再试");
    }

    private static bool IsSha256(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private async Task UploadPackagePartWithRetryAsync(Guid owner, Guid versionId, int fileIndex,
        int partIndex, byte[] chunk, CancellationToken ct)
    {
        var sha256 = Hash(chunk);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await materials.UploadPartAsync(owner, versionId, fileIndex, partIndex, sha256,
                    new MemoryStream(chunk, writable: false), ct);
                return;
            }
            catch (Exception error) when (attempt < 3 &&
                error is (IOException or HttpRequestException or TimeoutException))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(attempt * 100), ct);
            }
        }
    }

    internal static PackageContents ParsePackage(Guid noteId, string packageBase64, Guid versionId)
        => ParsePackage(noteId, DecodePackageBase64(packageBase64), versionId);

    internal static PackageContents ParsePackage(Guid noteId, byte[] zipBytes, Guid versionId)
    {
        if (zipBytes.Length == 0) throw new DomainException(40001, "材料包为空");
        if (zipBytes.Length > MaxPackageBytes)
            throw new DomainException(41301, "材料包超过 MCP 单次 64 MB 上限，请改用 REST 分块上传");

        Dictionary<string, byte[]> entries;
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zipBytes, writable: false),
                ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count == 0)
                throw new DomainException(40001, "材料包为空");
            // Bound the central directory before per-entry decompression/caching so a ZIP with
            // an unreasonable number of tiny entries cannot exhaust CPU or the file ledger.
            if (archive.Entries.Count > MaxPackageEntries)
                throw new DomainException(41301,
                    $"材料包条目数超过 {MaxPackageEntries} 个上限");
            entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                var path = entry.FullName.Replace('\\', '/');
                if (path.Length == 0 || path.EndsWith('/') ||
                    path.Length > 512 ||
                    path.StartsWith('/') || path.Contains(':') ||
                    path.Split('/').Any(segment => segment is "" or "." or ".."))
                    throw new DomainException(40001, "材料包包含无效路径");
                if (!entries.TryAdd(path, []))
                    throw new DomainException(40001, "材料包包含重复路径");
                if (entry.Length is < 0 or > MaxPackageBytes ||
                    total > MaxPackageBytes - entry.Length)
                    throw new DomainException(41301, "材料包解压后超过 64 MB 上限");
                using var source = entry.Open();
                using var target = new MemoryStream(checked((int)entry.Length));
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var read = source.Read(buffer, 0, buffer.Length);
                    if (read == 0) break;
                    if (target.Length + read > MaxPackageBytes - total)
                        throw new DomainException(41301, "材料包解压后超过 64 MB 上限");
                    target.Write(buffer, 0, read);
                }
                total += target.Length;
                entries[path] = target.ToArray();
            }
        }
        catch (DomainException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException
                                               or NotSupportedException)
        {
            throw new DomainException(40001, "材料包不是有效的 ZIP 文件");
        }

        if (!entries.TryGetValue("material-version.json", out var inputBytes) ||
            !entries.TryGetValue("materials.json", out var manifestBytes))
            throw new DomainException(40001, "材料包缺少 material-version.json 或 materials.json");

        try
        {
            var inputText = Encoding.UTF8.GetString(inputBytes);
            var manifestText = Encoding.UTF8.GetString(manifestBytes);
            var manifest = JsonNode.Parse(manifestText)?.AsObject()
                ?? throw new DomainException(40001, "materials.json 不是 JSON 对象");
            var manifestNoteId = manifest["noteId"]?.GetValue<string>();
            if (!string.Equals(manifestNoteId, noteId.ToString("D"), StringComparison.Ordinal))
                throw new DomainException(40001, "材料包不属于当前笔记");
            if (manifest["files"] is not JsonArray manifestFiles)
                throw new DomainException(40001, "materials.json 缺少文件清单");
            var expectedPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in manifestFiles)
            {
                var path = file?["path"]?.GetValue<string>();
                if (string.IsNullOrEmpty(path) || !expectedPaths.Add(path))
                    throw new DomainException(40001, "材料清单包含无效或重复路径");
            }
            if (entries.Keys.Any(path => !expectedPaths.Contains(path) &&
                    !PackageMetadataPaths.Contains(path, StringComparer.Ordinal)))
                throw new DomainException(40001, "材料包包含清单之外的文件");
            if (expectedPaths.Any(path => !entries.ContainsKey(path)))
                throw new DomainException(40001, "材料包缺少材料清单中的文件");

            manifest["versionId"] = versionId.ToString("D");
            var rewrittenInput = RewriteInputVersionId(inputText, versionId);
            manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(rewrittenInput));
            var rewrittenManifest = manifest.ToJsonString();
            return new PackageContents(versionId, zipBytes, rewrittenInput, rewrittenManifest,
                expectedPaths.ToDictionary(path => path, path => entries[path], StringComparer.Ordinal));
        }
        catch (DomainException)
        {
            throw;
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException
            or FormatException or ArgumentException)
        {
            throw new DomainException(40001, "材料包元数据格式无效");
        }
    }

    private static byte[] DecodePackageBase64(string packageBase64)
    {
        if (string.IsNullOrWhiteSpace(packageBase64))
            throw new DomainException(40001, "材料包为空");
        if (packageBase64.Length > MaxBase64Characters)
            throw new DomainException(41301, "材料包超过 MCP 单次 64 MB 上限，请改用 REST 分块上传");
        byte[] zipBytes;
        try
        {
            zipBytes = Convert.FromBase64String(packageBase64);
        }
        catch (FormatException)
        {
            throw new DomainException(40001, "packageBase64 不是有效的 Base64 材料包");
        }
        if (zipBytes.Length == 0) throw new DomainException(40001, "材料包为空");
        if (zipBytes.Length > MaxPackageBytes)
            throw new DomainException(41301, "材料包超过 MCP 单次 64 MB 上限，请改用 REST 分块上传");
        return zipBytes;
    }

    private static string RewriteInputVersionId(string inputText, Guid versionId)
    {
        using var document = JsonDocument.Parse(inputText);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new DomainException(40001, "material-version.json 不是 JSON 对象");

        var builder = new StringBuilder(inputText.Length + 64);
        builder.Append('{');
        var first = true;
        var wroteId = false;
        foreach (var property in root.EnumerateObject())
        {
            if (!first) builder.Append(',');
            first = false;
            builder.Append(JsonSerializer.Serialize(property.Name)).Append(':');
            if (property.NameEquals("id"))
            {
                builder.Append(JsonSerializer.Serialize(versionId.ToString("D")));
                wroteId = true;
            }
            else
            {
                // Preserve each nested token verbatim. The manifest hashes note.json and the
                // recording manifests from these raw representations, so reserializing the
                // enclosing document would change escaping/whitespace and reject valid packages.
                builder.Append(property.Value.GetRawText());
            }
        }
        if (!wroteId)
        {
            if (!first) builder.Append(',');
            builder.Append("\"id\":").Append(JsonSerializer.Serialize(versionId.ToString("D")));
        }
        builder.Append('}');
        return builder.ToString();
    }

    private static Guid StableVersionId(Guid owner, Guid noteId, Guid requestId)
    {
        if (requestId == Guid.Empty)
            throw new DomainException(40001, "requestId 不能为空");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{owner:D}:{noteId:D}:{requestId:D}:native-note-package"));
        var identity = bytes.AsSpan(0, 16).ToArray();
        identity[6] = (byte)((identity[6] & 0x0f) | 0x50);
        identity[8] = (byte)((identity[8] & 0x3f) | 0x80);
        return new Guid(identity);
    }

    private static Guid StableRetryId(Guid owner, Guid noteId, Guid versionId, Guid requestId)
    {
        if (requestId == Guid.Empty)
            throw new DomainException(40001, "requestId 不能为空");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{owner:D}:{noteId:D}:{versionId:D}:{requestId:D}:native-note-retry"));
        var identity = bytes.AsSpan(0, 16).ToArray();
        identity[6] = (byte)((identity[6] & 0x0f) | 0x50);
        identity[8] = (byte)((identity[8] & 0x3f) | 0x80);
        return new Guid(identity);
    }

    private static Guid StableSegmentRetryId(Guid owner, Guid noteId, Guid versionId,
        Guid requestId, int segmentIndex)
    {
        if (requestId == Guid.Empty || segmentIndex < 0)
            throw new DomainException(40001, "requestId 或片段索引无效");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{owner:D}:{noteId:D}:{versionId:D}:{requestId:D}:native-note-quality-retry:{segmentIndex}"));
        var identity = bytes.AsSpan(0, 16).ToArray();
        identity[6] = (byte)((identity[6] & 0x0f) | 0x50);
        identity[8] = (byte)((identity[8] & 0x3f) | 0x80);
        return new Guid(identity);
    }

    private static string Hash(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Hash(string text)
        => Hash(Encoding.UTF8.GetBytes(text));

    internal sealed record PackageContents(
        Guid VersionId,
        byte[] ZipBytes,
        string InputJson,
        string ManifestJson,
        IReadOnlyDictionary<string, byte[]> Files);
}
