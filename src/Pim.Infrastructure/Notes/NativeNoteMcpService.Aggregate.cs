using System.Globalization;
using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NativeNoteMcpService
{
    private const string MaterialReadTool = "get_native_note_package";

    private static NativeNoteMcpContentDto BuildContent(NoteMaterialVersionDto version)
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
                var assetId = ReadGuid(block, "assetId");
                var recordingId = ReadGuid(block, "recordingId");
                var file = manifestFiles.FirstOrDefault(candidate =>
                    candidate.BlockId == blockId ||
                    assetId != Guid.Empty && candidate.Path.StartsWith(
                        $"assets/{assetId:D}.", StringComparison.Ordinal));
                blocks.Add(new NativeNoteMcpBlockDto(
                    blockId,
                    kind,
                    text,
                    assetId == Guid.Empty ? null : assetId,
                    recordingId == Guid.Empty ? null : recordingId,
                    ReadString(block, "mimeType"),
                    ReadString(block, "sha256") ?? file?.Sha256,
                    file is null ? null : MaterialReference(version.Upload, file.FileIndex),
                    block.TryGetProperty("ink", out var ink) ? ink.Clone() : block.Clone()));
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
                var materials = manifestFiles
                    .Where(file => file.RecordingId == recordingId)
                    .Select(file => MaterialReference(version.Upload, file.FileIndex))
                    .ToArray();
                var createdMillis = ReadInt64(recording, "createdAtMillis");
                recordings.Add(new NativeNoteMcpRecordingDto(
                    recordingId,
                    createdMillis >= 0 ? DateTimeOffset.FromUnixTimeMilliseconds(createdMillis) : null,
                    ReadString(recording, "phase"),
                    chunks.Select(chunk => ReadInt64(chunk, "segment")).Distinct().Count(),
                    samples,
                    samples * 1000L / Math.Max(1, metadata.Audio.SampleRate),
                    materials.Sum(file => file.SizeBytes),
                    materials,
                    SanitizePendingReason(ReadString(recording, "problem"))));
            }
        }

        return new NativeNoteMcpContentDto(
            string.Join("\n\n", markdown),
            blocks,
            recordings);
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

    private async Task<IReadOnlyList<NativeNoteMcpResultContentDto>> ReadResultContentsAsync(
        IReadOnlyList<NoteDerivedArtifactDto> artifacts, CancellationToken ct)
    {
        var results = new List<NativeNoteMcpResultContentDto>();
        foreach (var artifact in artifacts)
        {
            foreach (var summary in artifact.Versions.OrderByDescending(item => item.CreatedAt)
                         .Take(100))
            {
                var version = await derived.GetVersionAsync(artifact.ArtifactId,
                    summary.VersionId, ct);
                results.Add(new NativeNoteMcpResultContentDto(
                    version.ArtifactId,
                    version.Kind.ToString(),
                    version.VersionId,
                    version.Author.ToString(),
                    version.ContentMarkdown,
                    version.ContentSha256,
                    version.IsHead,
                    version.HasConflict,
                    version.CreatedAt));
            }
        }
        return results;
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
