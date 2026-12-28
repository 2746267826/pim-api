using System.Globalization;
using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NativeNoteMcpService
{
    private const string MaterialReadTool = "get_native_note_package";

    private static NativeNoteMcpContentDto BuildContent(NoteMaterialVersionDto version,
        NativeNoteMcpDetailPageRequest page)
    {
        using var input = JsonDocument.Parse(version.InputJson);
        using var manifest = JsonDocument.Parse(version.ManifestJson);
        var root = input.RootElement;
        var note = root.GetProperty("note");
        var manifestFiles = ReadManifestFiles(manifest.RootElement);
        var markdown = new List<string>();
        var blocks = new List<NativeNoteMcpBlockDto>();
        if (note.TryGetProperty("blocks", out var blockArray) &&
            blockArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blockArray.EnumerateArray())
            {
                var blockId = ReadGuid(block, "id");
                if (blockId == Guid.Empty) continue;
                var kind = ReadString(block, "kind") ?? "unknown";
                var text = ReadString(block, "text");
                if (kind == "markdown") markdown.Add(text ?? string.Empty);
                var textPage = SliceText(text, page.BlockTextOffset, page.BlockTextLimit);
                var assetId = ReadGuid(block, "assetId");
                var recordingId = ReadGuid(block, "recordingId");
                var file = manifestFiles.FirstOrDefault(candidate =>
                    candidate.BlockId == blockId ||
                    assetId != Guid.Empty && candidate.Path.StartsWith(
                        $"assets/{assetId:D}.", StringComparison.Ordinal));
                blocks.Add(new NativeNoteMcpBlockDto(
                    blockId,
                    kind,
                    textPage.Text,
                    assetId == Guid.Empty ? null : assetId,
                    recordingId == Guid.Empty ? null : recordingId,
                    ReadString(block, "mimeType"),
                    ReadString(block, "sha256") ?? file?.Sha256,
                    file is null ? null : MaterialReference(version.Upload, file.FileIndex),
                    block.TryGetProperty("ink", out var ink) ? ink.Clone() : null,
                    textPage.Offset,
                    textPage.Total,
                    textPage.HasMore,
                    textPage.NextOffset));
            }
        }

        var metadata = NoteMaterialUploadStore.ReadMetadata(version.InputJson);
        var recordings = new List<NativeNoteMcpRecordingDto>();
        if (root.TryGetProperty("recordings", out var recordingArray) &&
            recordingArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var recording in recordingArray.EnumerateArray())
            {
                var recordingId = ReadGuid(recording, "id");
                if (recordingId == Guid.Empty) continue;
                var chunks = recording.TryGetProperty("chunks", out var chunkArray) &&
                    chunkArray.ValueKind == JsonValueKind.Array
                    ? chunkArray.EnumerateArray().ToArray()
                    : [];
                var samples = chunks.Sum(chunk => ReadInt64(chunk, "samples"));
                var allMaterials = manifestFiles
                    .Where(file => file.RecordingId == recordingId)
                    .Select(file => MaterialReference(version.Upload, file.FileIndex))
                    .ToArray();
                var materialOffset = Math.Min(page.RecordingMaterialOffset, allMaterials.Length);
                var materialPage = allMaterials.Skip(materialOffset)
                    .Take(page.RecordingMaterialLimit).ToArray();
                var createdMillis = ReadInt64(recording, "createdAtMillis");
                recordings.Add(new NativeNoteMcpRecordingDto(
                    recordingId,
                    createdMillis >= 0 ? DateTimeOffset.FromUnixTimeMilliseconds(createdMillis) : null,
                    ReadString(recording, "phase"),
                    chunks.Select(chunk => ReadInt64(chunk, "segment")).Distinct().Count(),
                    samples,
                    samples * 1000L / Math.Max(1, metadata.Audio.SampleRate),
                    allMaterials.Sum(file => file.SizeBytes),
                    materialPage,
                    SanitizePendingReason(ReadString(recording, "problem")),
                    materialOffset,
                    allMaterials.Length,
                    materialOffset + materialPage.Length < allMaterials.Length,
                    materialOffset + materialPage.Length < allMaterials.Length
                        ? materialOffset + materialPage.Length : null));
            }
        }

        var fullMarkdown = string.Join("\n\n", markdown);
        if (page.MarkdownOffset > fullMarkdown.Length || page.BlocksOffset > blocks.Count ||
            page.RecordingsOffset > recordings.Count)
            throw new DomainException(40001, "笔记内容分页偏移超过总数");
        var markdownOffset = page.MarkdownOffset;
        if (markdownOffset > 0 && markdownOffset < fullMarkdown.Length &&
            char.IsLowSurrogate(fullMarkdown[markdownOffset]) &&
            char.IsHighSurrogate(fullMarkdown[markdownOffset - 1]))
            markdownOffset--;
        var markdownEnd = (int)Math.Min(fullMarkdown.Length,
            (long)markdownOffset + page.MarkdownLimit);
        if (markdownEnd < fullMarkdown.Length && markdownEnd > markdownOffset &&
            char.IsHighSurrogate(fullMarkdown[markdownEnd - 1]) &&
            char.IsLowSurrogate(fullMarkdown[markdownEnd]))
            markdownEnd++;
        var blockPage = blocks.Skip(page.BlocksOffset).Take(page.BlocksLimit).ToArray();
        var recordingPage = recordings.Skip(page.RecordingsOffset)
            .Take(page.RecordingsLimit).ToArray();
        return new NativeNoteMcpContentDto(
            fullMarkdown[markdownOffset..markdownEnd],
            blockPage,
            recordingPage,
            markdownOffset,
            fullMarkdown.Length,
            markdownEnd < fullMarkdown.Length,
            markdownEnd < fullMarkdown.Length ? markdownEnd : null,
            page.BlocksOffset,
            blocks.Count,
            page.BlocksOffset + blockPage.Length < blocks.Count,
            page.BlocksOffset + blockPage.Length < blocks.Count
                ? page.BlocksOffset + blockPage.Length : null,
            page.RecordingsOffset,
            recordings.Count,
            page.RecordingsOffset + recordingPage.Length < recordings.Count,
            page.RecordingsOffset + recordingPage.Length < recordings.Count
                ? page.RecordingsOffset + recordingPage.Length : null);
    }

    private static (string? Text, int Offset, int Total, bool HasMore, int? NextOffset)
        SliceText(string? text, int offset, int limit)
    {
        if (text is null) return (null, 0, 0, false, null);
        var start = Math.Min(offset, text.Length);
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start]) &&
            char.IsHighSurrogate(text[start - 1]))
            start--;
        var end = (int)Math.Min(text.Length, (long)start + limit);
        if (end < text.Length && end > start && char.IsHighSurrogate(text[end - 1]) &&
            char.IsLowSurrogate(text[end]))
            end++;
        return (text[start..end], start, text.Length, end < text.Length,
            end < text.Length ? end : null);
    }

    private static NativeNoteMcpMaterialDto MaterialReference(
        NoteMaterialUploadDto upload, int fileIndex)
    {
        var file = upload.Files.First(item => item.Index == fileIndex);
        return new NativeNoteMcpMaterialDto(
            upload.VersionId,
            file.Index,
            file.Path,
            file.Kind,
            file.Sha256,
            file.SizeBytes,
            NoteMaterialUploadStore.ContentType(file.Path),
            MaterialReadTool);
    }

    private static IReadOnlyList<ManifestFileReference> ReadManifestFiles(JsonElement manifest)
    {
        if (!manifest.TryGetProperty("files", out var files) ||
            files.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<ManifestFileReference>();
        var fileIndex = 0;
        foreach (var file in files.EnumerateArray())
        {
            var path = ReadString(file, "path");
            if (string.IsNullOrWhiteSpace(path))
            {
                fileIndex++;
                continue;
            }
            result.Add(new ManifestFileReference(
                fileIndex++,
                path,
                ReadString(file, "sha256") ?? string.Empty,
                ReadGuid(file, "blockId"),
                ReadGuid(file, "recordingId")));
        }
        return result;
    }

    private async Task<IReadOnlyList<NativeNoteMcpTranscriptDto>> ReadTranscriptsAsync(
        Guid noteId, Guid versionId, CancellationToken ct)
    {
        var tasks = (await asr.ListAsync(ct))
            .Where(task => task.NoteId == noteId && task.VersionId == versionId)
            .OrderBy(task => task.CreatedAt)
            .ThenBy(task => task.TaskId)
            .ToArray();
        var selected = new Dictionary<TranscriptKey, TranscriptCandidate>();
        foreach (var task in tasks)
        {
            var offset = 0;
            var total = int.MaxValue;
            while (offset < total)
            {
                var page = await asr.SegmentsAsync(task.TaskId, offset, 20, ct);
                total = page.Total;
                if (page.Items.Count == 0) break;
                foreach (var segment in page.Items)
                {
                    var key = new TranscriptKey(segment.RecordingId,
                        segment.RecordingSegment, segment.ChunkIndex,
                        segment.SourceOffsetSamples, segment.Samples);
                    var candidate = new TranscriptCandidate(task.UpdatedAt, task.SampleRate,
                        segment);
                    if (!selected.TryGetValue(key, out var current) ||
                        segment.Status == "Succeeded" && current.Segment.Status != "Succeeded" ||
                        segment.Status == current.Segment.Status &&
                        task.UpdatedAt > current.UpdatedAt)
                        selected[key] = candidate;
                }
                offset += page.Items.Count;
            }
        }

        return selected.Values
            .OrderBy(candidate => candidate.Segment.TimelineOffsetSamples)
            .ThenBy(candidate => candidate.Segment.Index)
            .Select(candidate =>
            {
                var segment = candidate.Segment;
                var sampleRate = Math.Max(1, candidate.SampleRate);
                var error = segment.Attempts.LastOrDefault()?.ErrorMessage;
                return new NativeNoteMcpTranscriptDto(
                    segment.RecordingId,
                    segment.RecordingSegment,
                    segment.ChunkIndex,
                    segment.Index,
                    segment.TimelineOffsetSamples * 1000L / sampleRate,
                    segment.Samples * 1000L / sampleRate,
                    segment.Status,
                    segment.Transcript,
                    SanitizePendingReason(error));
            })
            .ToArray();
    }

    private async Task<IReadOnlyList<NoteAsrSegmentDto>> ReadAllAsrSegmentsAsync(
        Guid taskId, CancellationToken ct)
    {
        var result = new List<NoteAsrSegmentDto>();
        var offset = 0;
        var total = int.MaxValue;
        while (offset < total)
        {
            var page = await asr.SegmentsAsync(taskId, offset, 20, ct);
            total = page.Total;
            if (page.Items.Count == 0) break;
            result.AddRange(page.Items);
            offset += page.Items.Count;
        }
        return result;
    }

    private const int DefaultResultContentPageCharacters = 2_000;
    private const int MaxResultContentPageCharacters = 6_000;
    private const int MaxDefaultResultContentBytes = 12 * 1024;
    private const int MaxToolDetailResponseBytes = 44 * 1024;
    private const int MaxToolVersionsResponseBytes = 44 * 1024;
    private static readonly JsonSerializerOptions DetailJson =
        new(JsonSerializerDefaults.Web);

    public static NativeNoteMcpToolDetailDto FitToolDetailResponse(
        NativeNoteMcpToolDetailDto detail)
    {
        while (JsonSerializer.SerializeToUtf8Bytes(detail, DetailJson).Length >
               MaxToolDetailResponseBytes)
        {
            if (TryShrinkMaterialFiles(detail, out var withSmallerMaterials))
            {
                detail = withSmallerMaterials;
                continue;
            }

            if (TryShrinkResultContents(detail, out var withSmallerResults))
            {
                detail = withSmallerResults;
                continue;
            }

            if (detail.ResultContents is { Count: > 0 })
            {
                detail = detail with
                {
                    ResultContents = [],
                    ResultContentsTruncated = true,
                    ResultContentsReadTool = "get_note_result",
                    ResponseTruncated = true,
                };
                continue;
            }

            if (TryShrinkTranscriptText(detail, out var withSmallerTranscripts))
            {
                detail = withSmallerTranscripts;
                continue;
            }

            if (detail.Transcripts is { Count: > 1 } transcripts)
            {
                var kept = KeepHalf(transcripts);
                detail = detail with
                {
                    Transcripts = kept,
                    TranscriptHasMore = true,
                    TranscriptNextOffset = detail.TranscriptOffset + kept.Count,
                    ResponseTruncated = true,
                };
                continue;
            }

            if (TryShrinkBlockText(detail, out var withSmallerBlocks))
            {
                detail = withSmallerBlocks;
                continue;
            }

            if (detail.Suggestions is { Count: > 1 } suggestions)
            {
                var kept = KeepHalf(suggestions);
                detail = detail with
                {
                    Suggestions = kept,
                    SuggestionHasMore = true,
                    SuggestionNextOffset = detail.SuggestionOffset + kept.Count,
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.SuggestionExtractions is { Count: > 1 } extractions)
            {
                var kept = KeepHalf(extractions);
                detail = detail with
                {
                    SuggestionExtractions = kept,
                    ExtractionHasMore = true,
                    ExtractionNextOffset = detail.ExtractionOffset + kept.Count,
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.Tags is { Count: > 1 } tags)
            {
                var kept = KeepHalf(tags);
                detail = detail with
                {
                    Tags = kept,
                    TagLimit = kept.Count,
                    TagHasMore = true,
                    TagNextOffset = detail.TagOffset + kept.Count,
                    TagReadTool = "get_note",
                    TagReadTagsOnly = true,
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.Content is { } content &&
                content.Recordings.Any(recording => recording.Materials.Count > 1))
            {
                var recordings = content.Recordings.Select(recording =>
                {
                    if (recording.Materials.Count <= 1) return recording;
                    var kept = KeepHalf(recording.Materials);
                    return recording with
                    {
                        Materials = kept,
                        MaterialsHaveMore = true,
                        NextMaterialOffset = recording.MaterialOffset + kept.Count,
                    };
                }).ToArray();
                detail = detail with
                {
                    Content = content with { Recordings = recordings },
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.Suggestions is { Count: > 0 })
            {
                detail = detail with
                {
                    Suggestions = [],
                    SuggestionHasMore = true,
                    SuggestionNextOffset = null,
                    SuggestionReadTool = "list_note_suggestions",
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.SuggestionExtractions is { Count: > 0 })
            {
                detail = detail with
                {
                    SuggestionExtractions = [],
                    ExtractionHasMore = true,
                    ExtractionNextOffset = null,
                    ExtractionReadTool = "get_note",
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.Tags is { Count: > 0 })
            {
                detail = detail with
                {
                    Tags = [],
                    TagLimit = Math.Max(1, detail.TagLimit),
                    TagHasMore = true,
                    TagNextOffset = detail.TagOffset,
                    TagReadTool = "get_note",
                    TagReadTagsOnly = true,
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.Versions is { Count: > 1 } versions)
            {
                var kept = KeepHalf(versions);
                detail = detail with
                {
                    Versions = kept,
                    VersionLimit = kept.Count,
                    VersionHasMore = true,
                    VersionNextOffset = detail.VersionOffset + kept.Count,
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.ConflictCandidates is { Count: > 1 } conflicts)
            {
                var kept = KeepHalf(conflicts);
                detail = detail with
                {
                    ConflictCandidates = kept,
                    ConflictCandidateLimit = kept.Count,
                    ConflictCandidateHasMore = true,
                    ConflictCandidateNextOffset = detail.ConflictCandidateOffset + kept.Count,
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.Content is { Blocks.Count: > 1 } blockContent)
            {
                var kept = KeepHalf(blockContent.Blocks);
                detail = detail with
                {
                    Content = blockContent with
                    {
                        Blocks = kept,
                        BlocksHaveMore = true,
                        NextBlocksOffset = blockContent.BlocksOffset + kept.Count,
                    },
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.Content is { Recordings.Count: > 1 } recordingContent)
            {
                var kept = KeepHalf(recordingContent.Recordings);
                detail = detail with
                {
                    Content = recordingContent with
                    {
                        Recordings = kept,
                        RecordingsHaveMore = true,
                        NextRecordingsOffset = recordingContent.RecordingsOffset + kept.Count,
                    },
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.Content is { } singleContent &&
                singleContent.Blocks.Any(block => block.LogicalMetadata is not null))
            {
                detail = detail with
                {
                    Content = singleContent with
                    {
                        Blocks = singleContent.Blocks.Select(block => block with
                        {
                            LogicalMetadata = null,
                        }).ToArray(),
                        BlockMetadataTruncated = true,
                        BlockMetadataReadTool = "get_native_note_package",
                    },
                    ResponseTruncated = true,
                };
                continue;
            }

            if (detail.Content is { Markdown.Length: > 64 } markdownContent)
            {
                var kept = KeepHalfText(markdownContent.Markdown);
                detail = detail with
                {
                    Content = markdownContent with
                    {
                        Markdown = kept,
                        MarkdownHasMore = true,
                        NextMarkdownOffset = markdownContent.MarkdownOffset + kept.Length,
                    },
                    ResponseTruncated = true,
                };
                continue;
            }

            throw new DomainException(41301,
                "原生笔记聚合结果超过 MCP 响应预算；请使用分页读取工具");
        }

        return detail;
    }

    public static NativeNoteMcpVersionsDto FitVersionsResponse(
        NativeNoteMcpVersionsDto versions)
    {
        while (JsonSerializer.SerializeToUtf8Bytes(versions, DetailJson).Length >
               MaxToolVersionsResponseBytes)
        {
            if (TryShrinkMaterialFiles(versions, out var withSmallerMaterials))
            {
                versions = withSmallerMaterials;
                continue;
            }

            if (versions.Versions.Count > 1)
            {
                var kept = KeepHalf(versions.Versions);
                var nextOffset = versions.VersionOffset + kept.Count;
                versions = versions with
                {
                    Versions = kept,
                    VersionLimit = kept.Count,
                    VersionHasMore = nextOffset < versions.Total,
                    VersionNextOffset = nextOffset < versions.Total ? nextOffset : null,
                };
                continue;
            }

            if (versions.ConflictCandidates.Count > 1)
            {
                var kept = KeepHalf(versions.ConflictCandidates);
                var nextOffset = versions.ConflictOffset + kept.Count;
                versions = versions with
                {
                    ConflictCandidates = kept,
                    ConflictLimit = kept.Count,
                    ConflictHasMore = nextOffset < versions.ConflictTotal,
                    ConflictNextOffset = nextOffset < versions.ConflictTotal
                        ? nextOffset : null,
                };
                continue;
            }

            throw new DomainException(41301,
                "材料版本页超过 MCP 响应预算；请缩小分页范围后重试");
        }

        return versions;
    }

    private static bool TryShrinkMaterialFiles(NativeNoteMcpVersionsDto versions,
        out NativeNoteMcpVersionsDto updated)
    {
        var current = ShrinkMaterialFiles(versions.Current, out var currentChanged);
        var items = versions.Versions.Select(version =>
            ShrinkMaterialFiles(version, out _)).ToArray();
        var conflicts = versions.ConflictCandidates.Select(version =>
            ShrinkMaterialFiles(version, out _)).ToArray();
        var changed = currentChanged || items.Zip(versions.Versions).Any(pair =>
                pair.First.Files.Count != pair.Second.Files.Count) ||
            conflicts.Zip(versions.ConflictCandidates).Any(pair =>
                pair.First.Files.Count != pair.Second.Files.Count);
        updated = changed
            ? versions with
            {
                Current = current,
                Versions = items,
                ConflictCandidates = conflicts,
            }
            : versions;
        return changed;
    }

    private static bool TryShrinkMaterialFiles(NativeNoteMcpToolDetailDto detail,
        out NativeNoteMcpToolDetailDto updated)
    {
        var current = ShrinkMaterialFiles(detail.Current, out var currentChanged);
        var versions = detail.Versions.Select(version =>
            ShrinkMaterialFiles(version, out _)).ToArray();
        var conflicts = detail.ConflictCandidates.Select(version =>
            ShrinkMaterialFiles(version, out _)).ToArray();
        var changed = currentChanged || versions.Zip(detail.Versions).Any(pair =>
                pair.First.Files.Count != pair.Second.Files.Count) ||
            conflicts.Zip(detail.ConflictCandidates).Any(pair =>
                pair.First.Files.Count != pair.Second.Files.Count);
        updated = changed
            ? detail with
            {
                Current = current,
                Versions = versions,
                ConflictCandidates = conflicts,
                ResponseTruncated = true,
            }
            : detail;
        return changed;
    }

    private static NativeNoteMcpMaterialVersionDto? ShrinkMaterialFiles(
        NativeNoteMcpMaterialVersionDto? version, out bool changed)
    {
        if (version is null || version.Files.Count <= 1)
        {
            changed = false;
            return version;
        }

        var totalFiles = Math.Max(version.TotalFiles,
            version.FilesOffset + version.Files.Count);
        var kept = KeepHalf(version.Files);
        var nextOffset = version.FilesOffset + kept.Count;
        changed = true;
        return version with
        {
            Files = kept,
            FilesLimit = kept.Count,
            TotalFiles = totalFiles,
            FilesHaveMore = nextOffset < totalFiles,
            NextFilesOffset = nextOffset < totalFiles ? nextOffset : null,
        };
    }

    private static bool TryShrinkResultContents(NativeNoteMcpToolDetailDto detail,
        out NativeNoteMcpToolDetailDto updated)
    {
        if (detail.ResultContents is not { Count: > 0 } contents ||
            contents.All(item => item.ContentMarkdown.Length <= 64))
        {
            updated = detail;
            return false;
        }

        updated = detail with
        {
            ResultContents = contents.Select(item =>
            {
                if (item.ContentMarkdown.Length <= 64) return item;
                var text = KeepHalfText(item.ContentMarkdown);
                var nextOffset = item.ContentOffset + text.Length;
                return item with
                {
                    ContentMarkdown = text,
                    HasMoreContent = nextOffset < item.TotalContentCharacters,
                    NextContentOffset = nextOffset < item.TotalContentCharacters ? nextOffset : null,
                };
            }).ToArray(),
            ResultContentsTruncated = true,
            ResponseTruncated = true,
        };
        return true;
    }

    private static bool TryShrinkTranscriptText(NativeNoteMcpToolDetailDto detail,
        out NativeNoteMcpToolDetailDto updated)
    {
        if (detail.Transcripts is not { Count: > 0 } transcripts ||
            transcripts.All(item => item.Text is not { Length: > 64 }))
        {
            updated = detail;
            return false;
        }

        updated = detail with
        {
            Transcripts = transcripts.Select(item =>
            {
                if (item.Text is not { Length: > 64 } text) return item;
                var kept = KeepHalfText(text);
                var nextOffset = item.TextOffset + kept.Length;
                return item with
                {
                    Text = kept,
                    TextHasMore = nextOffset < item.TotalTextCharacters,
                    NextTextOffset = nextOffset < item.TotalTextCharacters ? nextOffset : null,
                };
            }).ToArray(),
            ResponseTruncated = true,
        };
        return true;
    }

    private static bool TryShrinkBlockText(NativeNoteMcpToolDetailDto detail,
        out NativeNoteMcpToolDetailDto updated)
    {
        if (detail.Content is not { } content ||
            content.Blocks.All(item => item.Text is not { Length: > 64 }))
        {
            updated = detail;
            return false;
        }

        updated = detail with
        {
            Content = content with
            {
                Blocks = content.Blocks.Select(item =>
                {
                    if (item.Text is not { Length: > 64 } text) return item;
                    var kept = KeepHalfText(text);
                    var nextOffset = item.TextOffset + kept.Length;
                    return item with
                    {
                        Text = kept,
                        TextHasMore = nextOffset < item.TotalTextCharacters,
                        NextTextOffset = nextOffset < item.TotalTextCharacters ? nextOffset : null,
                    };
                }).ToArray(),
            },
            ResponseTruncated = true,
        };
        return true;
    }

    private static string KeepHalfText(string text)
    {
        var length = text.Length / 2;
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length];
    }

    private static IReadOnlyList<T> KeepHalf<T>(IReadOnlyList<T> items) =>
        items.Take(Math.Max(1, items.Count / 2)).ToArray();

    private async Task<(IReadOnlyList<NativeNoteMcpResultContentDto> Contents, bool Truncated)>
        ReadResultContentsAsync(IReadOnlyList<NoteDerivedArtifactDto> artifacts,
            Guid? requestedArtifactId, Guid? requestedVersionId, int? contentOffset,
            int? contentLimit, CancellationToken ct)
    {
        if (requestedArtifactId.HasValue != requestedVersionId.HasValue)
            throw new DomainException(40001,
                "按版本读取结果时必须同时提供 artifactId 和 versionId");
        if (contentOffset is < 0 || contentLimit is < 1 or > MaxResultContentPageCharacters)
            throw new DomainException(40001,
                $"contentOffset 不能小于0，contentLimit 必须为1至{MaxResultContentPageCharacters}");
        if (!requestedVersionId.HasValue && contentOffset is > 0)
            throw new DomainException(40001,
                "读取全部结果摘要时 contentOffset 必须为0；按版本读取时可分页正文");

        var selected = new List<(NoteDerivedArtifactDto Artifact,
            NoteDerivedVersionSummaryDto Version)>();
        if (requestedArtifactId is { } artifactId && requestedVersionId is { } versionId)
        {
            var artifact = artifacts.FirstOrDefault(item => item.ArtifactId == artifactId);
            var version = artifact?.Versions.FirstOrDefault(item => item.VersionId == versionId);
            if (artifact is null || version is null)
                throw new DomainException(40401, "处理结果版本不存在或不属于当前笔记");
            selected.Add((artifact, version));
        }
        else
        {
            foreach (var artifact in artifacts)
            {
                var head = artifact.Versions.FirstOrDefault(item => item.IsHead);
                var candidate = artifact.Versions
                    .Where(item => item.HasConflict && !item.IsHead)
                    .OrderByDescending(item => item.CreatedAt)
                    .FirstOrDefault();
                if (head is not null) selected.Add((artifact, head));
                if (candidate is not null && candidate.VersionId != head?.VersionId)
                    selected.Add((artifact, candidate));
            }
        }

        if (requestedArtifactId.HasValue)
        {
            var (artifact, summary) = selected[0];
            var version = await derived.GetVersionAsync(artifact.ArtifactId,
                summary.VersionId, ct);
            var content = CreateResultContentPage(version, contentOffset ?? 0,
                contentLimit ?? DefaultResultContentPageCharacters);
            return ([content], content.HasMoreContent);
        }

        var versions = new List<NoteDerivedVersionDto>(selected.Count);
        foreach (var (artifact, summary) in selected)
            versions.Add(await derived.GetVersionAsync(
                artifact.ArtifactId, summary.VersionId, ct));
        return CreateDefaultResultContentPages(versions, contentLimit);
    }

    internal static (IReadOnlyList<NativeNoteMcpResultContentDto> Contents, bool Truncated)
        CreateDefaultResultContentPages(IReadOnlyList<NoteDerivedVersionDto> versions,
            int? contentLimit = null)
    {
        if (contentLimit is < 1 or > MaxResultContentPageCharacters)
            throw new DomainException(40001,
                $"contentLimit 必须为1至{MaxResultContentPageCharacters}");
        var requestedPageCharacters = contentLimit ?? DefaultResultContentPageCharacters;
        var results = new List<NativeNoteMcpResultContentDto>(versions.Count);
        var contentBytes = 2;
        var truncated = false;
        foreach (var version in versions)
        {
            if (contentBytes >= MaxDefaultResultContentBytes)
            {
                truncated = true;
                continue;
            }

            var pageLimit = Math.Min(requestedPageCharacters,
                Math.Max(1, (MaxDefaultResultContentBytes - contentBytes) / 8));
            var content = CreateResultContentPage(version, 0, pageLimit);
            var serializedBytes = JsonSerializer.SerializeToUtf8Bytes(content).Length;
            var separatorBytes = results.Count == 0 ? 0 : 1;
            while (contentBytes + separatorBytes + serializedBytes > MaxDefaultResultContentBytes &&
                   pageLimit > 1 &&
                   content.ContentMarkdown.Length > 0)
            {
                pageLimit = Math.Max(1, pageLimit / 2);
                content = CreateResultContentPage(version, 0, pageLimit);
                serializedBytes = JsonSerializer.SerializeToUtf8Bytes(content).Length;
            }
            if (contentBytes + separatorBytes + serializedBytes > MaxDefaultResultContentBytes)
            {
                truncated = true;
                continue;
            }

            results.Add(content);
            contentBytes += separatorBytes + serializedBytes;
            truncated |= content.HasMoreContent;
        }

        return (results, truncated);
    }

    internal static NativeNoteMcpResultContentDto CreateResultContentPage(
        NoteDerivedVersionDto version, int offset, int limit)
    {
        if (offset < 0 || offset > version.ContentMarkdown.Length ||
            limit is < 1 or > MaxResultContentPageCharacters)
            throw new DomainException(40001, "处理结果正文分页参数无效");

        var content = version.ContentMarkdown;
        if (offset > 0 && offset < content.Length &&
            char.IsLowSurrogate(content[offset]) && char.IsHighSurrogate(content[offset - 1]))
            offset--;
        var end = Math.Min(content.Length, offset + limit);
        if (end < content.Length && end > offset &&
            char.IsHighSurrogate(content[end - 1]) && char.IsLowSurrogate(content[end]))
            end++;

        return new NativeNoteMcpResultContentDto(
            version.ArtifactId,
            version.Kind.ToString(),
            version.VersionId,
            version.Author.ToString(),
            content[offset..end],
            version.ContentSha256,
            version.IsHead,
            version.HasConflict,
            version.CreatedAt,
            offset,
            content.Length,
            end < content.Length,
            end < content.Length ? end : null);
    }

    private static Guid ReadGuid(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) &&
           value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id)
            ? id
            : Guid.Empty;

    private static string? ReadString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long ReadInt64(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) &&
           value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : 0;

    private sealed record ManifestFileReference(
        int FileIndex,
        string Path,
        string Sha256,
        Guid BlockId,
        Guid RecordingId);

    private sealed record TranscriptKey(
        Guid RecordingId,
        int RecordingSegment,
        int ChunkIndex,
        long SourceOffsetSamples,
        long Samples);

    private sealed record TranscriptCandidate(
        DateTimeOffset UpdatedAt,
        int SampleRate,
        NoteAsrSegmentDto Segment);
}
