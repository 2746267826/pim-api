using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;

namespace Pim.UnitTests.Notes;

internal static class NoteSegmentSampleLimitFixture
{
    internal const long ThreeHoursSamples = 172_800_000;
    internal const string SegmentLimitMessage = "单个内部录音段超过三小时上限";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal sealed record Chunk(
        int Segment, int Index, long Samples, string Format = "opus", long? DeclaredSizeBytes = null);

    internal sealed record Recording(Guid Id, int CurrentSegment, IReadOnlyList<Chunk> Chunks,
        IReadOnlyList<object>? Markers = null);

    internal static Recording NewRecording(Guid id, int currentSegment, params Chunk[] chunks) =>
        new(id, currentSegment, chunks);

    internal static BeginNoteMaterialUploadRequest Create(params Recording[] recordings)
    {
        const string text = "## 三小时内部段";
        var blockId = Guid.NewGuid();
        return CreateWithBlocks(
            new object[] { new { id = blockId.ToString("D"), kind = "markdown", text } },
            text,
            recordings);
    }

    internal static BeginNoteMaterialUploadRequest CreateWithBlocks(
        IReadOnlyList<object> blocks, string markdown, params Recording[] recordings)
    {
        var versionId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var noteJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = noteId.ToString("D"),
            title = "三小时内部段",
            revision = 1,
            createdAtMillis = 1,
            blocks,
        }, Json);
        var recordingJsons = recordings.Select(recording =>
        {
            var value = new Dictionary<string, object?>
            {
                ["id"] = recording.Id.ToString("D"),
                ["schemaVersion"] = 1,
                ["createdAtMillis"] = 1,
                ["noteId"] = noteId.ToString("D"),
                ["phase"] = "Completed",
                ["currentSegment"] = recording.CurrentSegment,
                ["problem"] = null,
                ["chunks"] = recording.Chunks.Select(chunk => new Dictionary<string, object?>
                {
                    ["segment"] = chunk.Segment,
                    ["index"] = chunk.Index,
                    ["samples"] = chunk.Samples,
                    ["format"] = chunk.Format,
                    ["mimeType"] = chunk.Format == "wav" ? "audio/wav" : "audio/ogg",
                }).ToArray(),
            };
            if (recording.Markers is not null) value["markers"] = recording.Markers;
            return JsonSerializer.Serialize(value, Json);
        }).ToArray();
        var inputJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = versionId.ToString("D"),
            createdAtMillis = 1,
            note = JsonSerializer.Deserialize<JsonElement>(noteJson),
            recordings = recordingJsons.Select(json => JsonSerializer.Deserialize<JsonElement>(json)).ToArray(),
        }, Json);
        var files = new List<object>
        {
            new
            {
                path = "note.json",
                kind = "Document",
                sha256 = NoteMaterialManifestValidator.Hash(noteJson),
                sizeBytes = Encoding.UTF8.GetByteCount(noteJson),
            },
            new
            {
                path = "document.md",
                kind = "Markdown",
                sha256 = NoteMaterialManifestValidator.Hash(markdown),
                sizeBytes = Encoding.UTF8.GetByteCount(markdown),
            },
        };
        for (var index = 0; index < recordings.Length; index++)
        {
            var recording = recordings[index];
            var recordingJson = recordingJsons[index];
            files.Add(new
            {
                path = $"recordings/{recording.Id:D}/manifest.json",
                kind = "RecordingManifest",
                sha256 = NoteMaterialManifestValidator.Hash(recordingJson),
                sizeBytes = Encoding.UTF8.GetByteCount(recordingJson),
                recordingId = recording.Id.ToString("D"),
            });
            foreach (var chunk in recording.Chunks)
            {
                var extension = chunk.Format == "wav" ? ".wav" : ".opus";
                files.Add(new
                {
                    path = $"recordings/{recording.Id:D}/s{chunk.Segment:D4}-c{chunk.Index:D6}{extension}",
                    kind = "AudioChunk",
                    sha256 = new string('a', 64),
                    sizeBytes = chunk.DeclaredSizeBytes ?? (chunk.Format == "wav"
                        ? 44 + chunk.Samples * 2
                        : 64L + chunk.Index),
                    recordingId = recording.Id.ToString("D"),
                    segment = chunk.Segment,
                    chunkIndex = chunk.Index,
                    samples = chunk.Samples,
                });
            }
        }
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            versionId = versionId.ToString("D"),
            noteId = noteId.ToString("D"),
            revision = 1,
            inputSha256 = NoteMaterialManifestValidator.Hash(inputJson),
            files,
        }, Json);
        return new(versionId, noteId, null, inputJson, manifestJson, true);
    }
}
