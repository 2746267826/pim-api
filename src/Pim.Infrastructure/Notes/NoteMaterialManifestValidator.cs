using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

internal sealed record NoteUploadedMaterial(
    string Path, string Kind, string Sha256, long SizeBytes,
    string? BlockId, string? RecordingId, int? Segment, int? ChunkIndex, long? Samples,
    NoteAudioFormat? AudioFormat = null, NoteRecordingAudioMetadata? AudioMetadata = null);

internal static partial class NoteMaterialManifestValidator
{
    private const double MaxInkSourceDimension = 1_048_576;

    internal static IReadOnlyList<NoteUploadedMaterial> Validate(
        BeginNoteMaterialUploadRequest request, NoteMaterialUploadOptions options)
    {
        try
        {
            Require(request.StorageConsent, "请确认将本次固定材料上传至当前服务器");
            Require(request.VersionId != Guid.Empty && request.NoteId != Guid.Empty && request.BaseVersionId != Guid.Empty,
                "笔记或材料版本标识无效");
            Require(request.InputJson is { Length: > 0 and <= NoteMaterialUploadOptions.MaxMetadataCharacters } &&
                request.ManifestJson is { Length: > 0 and <= NoteMaterialUploadOptions.MaxMetadataCharacters }, "材料清单过大或为空");
            using var inputDocument = JsonDocument.Parse(request.InputJson);
            using var manifestDocument = JsonDocument.Parse(request.ManifestJson);
            var input = inputDocument.RootElement;
            var manifest = manifestDocument.RootElement;
            UniqueProperties(input); UniqueProperties(manifest);
            Require(Int(input, "schemaVersion") == 1 && Int(manifest, "schemaVersion") == 1, "暂不支持该材料版本");
            Require(Long(input, "createdAtMillis") >= 0, "材料时间无效");
            Require(Id(input, "id") == request.VersionId && Id(manifest, "versionId") == request.VersionId &&
                Id(manifest, "noteId") == request.NoteId, "材料清单与提交标识不一致");
            Require(String(manifest, "inputSha256") == Hash(request.InputJson), "固定输入摘要不匹配");
            var note = input.GetProperty("note");
            Require(Int(note, "schemaVersion") == 1 && Id(note, "id") == request.NoteId &&
                Long(note, "revision") >= 0 && Long(note, "revision") == Long(manifest, "revision") &&
                String(note, "title").Length <= 500, "笔记原稿与材料版本不一致");
            Require(Long(note, "createdAtMillis") >= 0, "原稿时间无效");
            var expected = new Dictionary<string, ExpectedMaterial>(StringComparer.Ordinal)
            {
                ["note.json"] = new("Document", Hash(note.GetRawText()), SizeBytes: Encoding.UTF8.GetByteCount(note.GetRawText()))
            };
            var markdown = new List<string>();
            var ids = new HashSet<Guid>();
            var audioBlockRecordings = new List<(Guid BlockId, Guid RecordingId)>();
            var blocks = note.GetProperty("blocks");
            Require(blocks.GetArrayLength() is > 0 && blocks.GetArrayLength() <= options.MaxFiles, "正文块数量超过上限");
            foreach (var block in blocks.EnumerateArray())
            {
                var blockId = Id(block, "id");
                Require(ids.Add(blockId), "原稿包含重复的内容块");
                var kind = String(block, "kind");
                if (kind == "markdown") { markdown.Add(String(block, "text")); continue; }
                if (kind == "photo")
                {
                    var assetId = Id(block, "assetId");
                    var placement = OptionalString(block, "placement") ?? "inline";
                    Require(placement is "inline" or "materialOnly", "照片落点无效");
                    var extension = String(block, "mimeType") switch
                    {
                        "image/jpeg" => "jpg", "image/png" => "png", "image/webp" => "webp",
                        _ => throw Invalid("照片格式不受支持")
                    };
                    if (block.TryGetProperty("displayWidth", out var displayWidth))
                    {
                        Require(displayWidth.ValueKind == JsonValueKind.Number &&
                            displayWidth.TryGetDouble(out var width) && double.IsFinite(width) && width is >= 80 and <= 2048,
                            "照片显示宽度无效");
                    }
                    var path = $"assets/{assetId:D}.{extension}";
                    AddPhotoFile(expected, path, "Photo", String(block, "sha256"), blockId);
                    var hasOriginalAssetId = block.TryGetProperty("originalAssetId", out _);
                    var hasOriginalMimeType = block.TryGetProperty("originalMimeType", out _);
                    var hasOriginalSha256 = block.TryGetProperty("originalSha256", out _);
                    var hasPhotoOriginal = hasOriginalAssetId || hasOriginalMimeType || hasOriginalSha256;
                    Require(!hasPhotoOriginal || hasOriginalAssetId && hasOriginalMimeType && hasOriginalSha256,
                        "照片原图元数据必须完整");
                    if (hasPhotoOriginal)
                    {
                        var originalAssetId = Id(block, "originalAssetId");
                        var originalExtension = String(block, "originalMimeType") switch
                        {
                            "image/jpeg" => "jpg", "image/png" => "png", "image/webp" => "webp",
                            _ => throw Invalid("照片原图格式不受支持")
                        };
                        var originalSha256 = String(block, "originalSha256");
                        Require(IsDigest(originalSha256), "照片原图摘要无效");
                        var originalPath = $"originals/{originalAssetId:D}.{originalExtension}";
                        AddPhotoFile(expected, originalPath, "PhotoOriginal", originalSha256, blockId);
                    }
                    if (placement == "inline") markdown.Add($"![照片]({path})");
                    continue;
                }
                if (kind == "audio")
                {
                    var recordingId = Id(block, "recordingId");
                    audioBlockRecordings.Add((blockId, recordingId));
                    markdown.Add($"<!-- audio-block:{blockId:D}:{recordingId:D} -->");
                    continue;
                }
                Require(kind == "ink", "未知内容块不能被视为完整材料，请更新客户端后重试");
                var ink = block.GetProperty("ink");
                ValidateInk(ink);
                var inkPath = $"assets/{blockId:D}-{Hash(ink.GetRawText())}.png";
                var previewUnavailable = false;
                if (block.TryGetProperty("previewUnavailable", out var previewStatus))
                {
                    Require(previewStatus.ValueKind is JsonValueKind.True or JsonValueKind.False,
                        "手写预览状态无效");
                    previewUnavailable = previewStatus.GetBoolean();
                }
                if (previewUnavailable)
                {
                    markdown.Add("手写卡片预览暂不可用（可编辑原稿保存在 note.json 中）");
                }
                else
                {
                    expected.Add(inkPath, new("InkPreview", BlockId: blockId.ToString("D")));
                    markdown.Add($"![手写卡片]({inkPath})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->");
                }
            }
            var exportedMarkdown = string.Join("\n\n", markdown);
            expected["document.md"] = new("Markdown", Hash(exportedMarkdown), SizeBytes: Encoding.UTF8.GetByteCount(exportedMarkdown));
            var recordings = new HashSet<Guid>();
            var markerIds = new HashSet<Guid>();
            foreach (var recording in input.GetProperty("recordings").EnumerateArray())
            {
                var recordingId = Id(recording, "id");
                var currentSegment = Int(recording, "currentSegment");
                Require(Long(recording, "createdAtMillis") >= 0, "录音时间无效");
                var recordingSchemaVersion = Int(recording, "schemaVersion");
                Require(recordings.Add(recordingId) && Id(recording, "noteId") == request.NoteId &&
                    recordingSchemaVersion is 1 or 2 && currentSegment > 0 &&
                    String(recording, "phase") is "Recording" or "Completed" or "Interrupted", "录音状态或归属无效");
                var problem = OptionalString(recording, "problem");
                Require(problem is not ("Damaged" or "Storage" or "Empty"), "录音缺损，不能提交为完整材料");
                var prefix = $"recordings/{recordingId:D}";
                expected.Add($"{prefix}/manifest.json", new("RecordingManifest", Hash(recording.GetRawText()), RecordingId: recordingId.ToString("D"),
                    SizeBytes: Encoding.UTF8.GetByteCount(recording.GetRawText())));
                long samples = 0;
                var chunks = new HashSet<(int Segment, int Index)>();
                var segmentSamples = new Dictionary<int, long>();
                long recordingSampleOffset = 0;
                (int Segment, int Index)? previousChunk = null;
                foreach (var chunk in recording.GetProperty("chunks").EnumerateArray())
                {
                    var segment = Int(chunk, "segment"); var index = Int(chunk, "index"); var count = Long(chunk, "samples");
                    var format = NoteAudioFormats.Parse(chunk);
                    Require(segment > 0 && segment <= currentSegment && index > 0 &&
                        count is >= 0 and <= NoteAudioFormats.MaxSamplesPerChunk,
                        "录音分片信息无效");
                    Require(chunks.Add((segment, index)), "录音包含重复分片");
                    if (recordingSchemaVersion == 2)
                    {
                        Require(format == NoteAudioFormat.Opus &&
                            count <= NoteAudioFormats.MaxOpusSamplesPerChunk,
                            "新录音仅支持不超过60秒的 Ogg Opus 文件");
                        Require(previousChunk is null || segment > previousChunk.Value.Segment ||
                            segment == previousChunk.Value.Segment && index > previousChunk.Value.Index,
                            "新录音分片必须按内部段号和索引递增");
                    }
                    var segmentTotal = checked(segmentSamples.GetValueOrDefault(segment) + count);
                    Require(segmentTotal <= NoteAudioFormats.MaxSamplesPerSegment, "单个内部录音段超过三小时上限");
                    segmentSamples[segment] = segmentTotal;
                    Require(format == NoteAudioFormat.Wav || count > 0, "Opus 录音分片必须包含有效音频");
                    var audioMetadata = recordingSchemaVersion == 2
                        ? ReadAudioMetadata(chunk, format, recordingSampleOffset, count)
                        : null;
                    previousChunk = (segment, index);
                    var path = NoteAudioFormats.Path(recordingId, segment, index, format);
                    Require(expected.TryAdd(path, new("AudioChunk", RecordingId: recordingId.ToString("D"),
                        Segment: segment, ChunkIndex: index, Samples: count, AudioFormat: format,
                        AudioMetadata: audioMetadata)),
                        "录音包含重复分片");
                    samples = checked(samples + count);
                    recordingSampleOffset = checked(recordingSampleOffset + count);
                }
                Require(samples > 0, "录音没有有效音频");
                ValidateRecordingMarkers(recording, samples, markerIds);
            }
            Require(audioBlockRecordings.All(reference => recordings.Contains(reference.RecordingId)),
                "录音块引用的录音不存在");
            var files = manifest.GetProperty("files");
            Require(files.GetArrayLength() == expected.Count && expected.Count <= options.MaxFiles, "材料清单不完整或超过数量上限");
            var result = new List<NoteUploadedMaterial>();
            long total = 0;
            foreach (var file in files.EnumerateArray())
            {
                var path = String(file, "path");
                Require(expected.Remove(path, out var source), "材料清单包含缺失、重复或多余的文件");
                var hash = String(file, "sha256"); var size = Long(file, "sizeBytes");
                Require(IsDigest(hash) && size >= 0 && size <= options.MaxVersionBytes, "材料文件大小或摘要无效");
                Require(String(file, "kind") == source!.Kind && (source.Hash is null || source.Hash == hash) &&
                    (source.AudioMetadata is null || source.AudioMetadata.Sha256 == hash) &&
                    (source.SizeBytes is null || source.SizeBytes == size) &&
                    OptionalString(file, "blockId") == source.BlockId && OptionalString(file, "recordingId") == source.RecordingId &&
                    OptionalInt(file, "segment") == source.Segment && OptionalInt(file, "chunkIndex") == source.ChunkIndex &&
                    OptionalLong(file, "samples") == source.Samples, "文件描述与固定原稿不一致");
                if (source.Samples is { } audioSamples && source.AudioFormat is { } audioFormat)
                    Require(NoteAudioFormats.HasValidDeclaredSize(audioFormat, size, audioSamples),
                        audioFormat == NoteAudioFormat.Wav
                            ? "录音 WAV 大小与样本数不一致"
                            : "录音 Opus 文件大小无效或超过 64 MiB");
                if (source.Kind is "Photo" or "PhotoOriginal")
                    Require(size is > 0 and <= 32 * 1024 * 1024, "照片大小无效或超过 32 MB");
                if (source.Kind == "InkPreview") Require(size is > 0 and <= 40 * 1024 * 1024, "手写预览图大小无效或超过 40 MB");
                total = checked(total + size);
                Require(total <= options.MaxVersionBytes, "本次材料超过服务器单版本容量上限");
                result.Add(new(path, source.Kind, hash, size, source.BlockId, source.RecordingId,
                    source.Segment, source.ChunkIndex, source.Samples, source.AudioFormat, source.AudioMetadata));
            }
            Require(expected.Count == 0, "缺少固定原稿所需的材料");
            return result;
        }
        catch (DomainException) { throw; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or
            FormatException or OverflowException or ArgumentException)
        { throw Invalid("固定原稿或材料清单格式无效"); }
    }

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    internal static bool IsDigest(string text) => DigestPattern().IsMatch(text);
    private static string String(JsonElement node, string key) => node.GetProperty(key).GetString() ?? throw Invalid("材料属性不能为空");
    private static int Int(JsonElement node, string key) => node.GetProperty(key).GetInt32();
    private static long Long(JsonElement node, string key) => node.GetProperty(key).GetInt64();
    private static Guid Id(JsonElement node, string key)
    {
        var text = String(node, key);
        Require(Guid.TryParseExact(text, "D", out var value) && value != Guid.Empty && value.ToString("D") == text, "材料标识无效");
        return value;
    }
    private static string? OptionalString(JsonElement node, string key) => node.TryGetProperty(key, out var item) && item.ValueKind != JsonValueKind.Null ? item.GetString() : null;
    private static void ValidateRecordingMarkers(JsonElement recording, long totalSamples,
        HashSet<Guid> markerIds)
    {
        if (!recording.TryGetProperty("markers", out var markers) ||
            markers.ValueKind == JsonValueKind.Null) return;
        Require(markers.ValueKind == JsonValueKind.Array && markers.GetArrayLength() <= 10_000,
            "录音标记列表无效或超过上限");
        foreach (var marker in markers.EnumerateArray())
        {
            Require(marker.ValueKind == JsonValueKind.Object, "录音标记结构无效");
            var id = Id(marker, "id");
            var offset = Long(marker, "offsetSamples");
            var text = String(marker, "text");
            Require(markerIds.Add(id) && offset >= 0 && offset <= totalSamples,
                "录音标记位置或标识无效");
            Require(text.Length is > 0 and <= 2_000 &&
                !text.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t'),
                "录音标记文字无效");
            Require(Long(marker, "createdAtMillis") is >= 0 and <= 253_402_300_799_999L &&
                Long(marker, "updatedAtMillis") is >= 0 and <= 253_402_300_799_999L,
                "录音标记时间无效");
        }
    }
    private static NoteRecordingAudioMetadata ReadAudioMetadata(JsonElement chunk, NoteAudioFormat format,
        long expectedSampleOffset, long samples)
    {
        var codec = String(chunk, "codec");
        var container = String(chunk, "container");
        var sampleRate = Int(chunk, "sampleRateHz");
        var channels = Int(chunk, "channels");
        var bitrate = Int(chunk, "bitrateBps");
        var encoderVersion = String(chunk, "encoderVersion");
        var sampleOffset = Long(chunk, "sampleOffsetSamples");
        var preSkip = Int(chunk, "preSkip48kSamples");
        var granule = Long(chunk, "granulePosition48kSamples");
        var tailPadding = Int(chunk, "tailPadding48kSamples");
        var sha256 = String(chunk, "sha256");
        Require(format == NoteAudioFormat.Opus && codec == "opus" && container == "ogg" &&
            sampleRate == NoteAudioFormats.RecordingSampleRateHz &&
            channels == NoteAudioFormats.RecordingChannels && bitrate == NoteAudioFormats.RecordingBitrateBps &&
            encoderVersion.Length is > 0 and <= 64 && !encoderVersion.Any(char.IsControl) &&
            sampleOffset == expectedSampleOffset && preSkip is >= 0 and <= ushort.MaxValue &&
            granule >= preSkip && granule - preSkip == checked(samples * 3) &&
            tailPadding is >= 0 and <= 5_760 && IsDigest(sha256),
            "新录音 Opus 参数、样本范围或 SHA-256 无效");
        return new(codec, container, sampleRate, channels, bitrate, encoderVersion, sampleOffset,
            preSkip, granule, tailPadding, sha256);
    }
    private static int? OptionalInt(JsonElement node, string key) => node.TryGetProperty(key, out var item) && item.ValueKind != JsonValueKind.Null ? item.GetInt32() : null;
    private static long? OptionalLong(JsonElement node, string key) => node.TryGetProperty(key, out var item) && item.ValueKind != JsonValueKind.Null ? item.GetInt64() : null;
    private static void UniqueProperties(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in node.EnumerateObject())
            { Require(names.Add(property.Name), "JSON 包含重复属性"); UniqueProperties(property.Value); }
        }
        else if (node.ValueKind == JsonValueKind.Array) foreach (var item in node.EnumerateArray()) UniqueProperties(item);
    }
    private static void ValidateInk(JsonElement ink)
    {
        Require(ink.ValueKind == JsonValueKind.Object, "手写卡片结构无效");
        var width = RequiredNumber(ink, "width", "手写卡片尺寸无效");
        var height = RequiredNumber(ink, "height", "手写卡片尺寸无效");
        Require(width is >= 80 and <= MaxInkSourceDimension &&
            height is >= 80 and <= MaxInkSourceDimension, "手写卡片尺寸无效");
        var strokes = RequiredArray(ink, "strokes", "手写卡片笔画结构无效");
        Require(strokes.GetArrayLength() <= 10_000, "手写笔画数量超过上限");
        var strokeIds = OptionalArray(ink, "strokeIds", "手写笔迹身份结构无效");
        Require(strokeIds is null || strokeIds.Value.GetArrayLength() == strokes.GetArrayLength(),
            "手写笔迹身份数量必须与笔画一致");
        var strokeStyles = OptionalArray(ink, "strokeStyles", "手写笔迹样式结构无效");
        Require(strokeStyles is null || strokeStyles.Value.GetArrayLength() == strokes.GetArrayLength(),
            "手写笔迹样式数量必须与笔画一致");

        var ids = new HashSet<Guid>();
        if (strokeIds is { } idArray)
        {
            foreach (var item in idArray.EnumerateArray())
            {
                Require(item.ValueKind == JsonValueKind.String, "手写笔迹身份无效");
                var raw = item.GetString();
                Require(raw is not null, "手写笔迹身份无效");
                Require(Guid.TryParseExact(raw!, "D", out var id), "手写笔迹身份无效");
                Require(ids.Add(id), "手写笔迹身份重复");
            }
        }

        var strokeIndex = 0;
        long pointTotal = 0;
        foreach (var stroke in strokes.EnumerateArray())
        {
            Require(stroke.ValueKind == JsonValueKind.Object, "手写笔画结构无效");
            var strokeWidth = OptionalNumber(stroke, "width", "手写笔画宽度无效") ?? 2.5;
            Require(strokeWidth is >= 0.5 and <= 24, "手写笔画宽度无效");
            var strokeColor = OptionalColor(stroke, "color");
            var points = RequiredArray(stroke, "points", "手写笔画缺少坐标点");
            Require(points.GetArrayLength() > 0, "手写笔画缺少坐标点");
            if (strokeStyles is { } styles)
            {
                var style = styles[strokeIndex];
                Require(style.ValueKind == JsonValueKind.Object, "手写笔迹样式结构无效");
                var styleColor = RequiredColor(style, "color");
                var styleWidth = RequiredNumber(style, "width", "手写笔迹样式宽度无效");
                Require(styleWidth is >= 0.5 and <= 24, "手写笔迹样式宽度无效");
                if (strokeColor is not null)
                {
                    Require(string.Equals(strokeColor, styleColor, StringComparison.OrdinalIgnoreCase),
                        "手写笔画颜色与样式不一致");
                }
                if (stroke.TryGetProperty("width", out _))
                {
                    Require(Math.Abs(strokeWidth - styleWidth) <= 1e-9, "手写笔画宽度与样式不一致");
                }
            }
            pointTotal += points.GetArrayLength();
            Require(pointTotal <= 50_000, "手写笔画点数超过上限");
            foreach (var point in points.EnumerateArray())
            {
                Require(point.ValueKind == JsonValueKind.Object, "手写坐标点结构无效");
                var x = RequiredNumber(point, "x", "手写坐标或压力超出 schema-v1 范围");
                var y = RequiredNumber(point, "y", "手写坐标或压力超出 schema-v1 范围");
                var pressure = OptionalNumber(point, "pressure", "手写坐标或压力超出 schema-v1 范围") ?? 1;
                Require(x >= 0 && x <= width && y >= 0 && y <= height && pressure is >= 0 and <= 1,
                    "手写坐标或压力超出 schema-v1 范围");
            }
            strokeIndex++;
        }
    }

    private static JsonElement RequiredArray(JsonElement node, string key, string message)
    {
        Require(node.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Array, message);
        return item;
    }

    private static JsonElement? OptionalArray(JsonElement node, string key, string message)
    {
        if (!node.TryGetProperty(key, out var item)) return null;
        Require(item.ValueKind == JsonValueKind.Array, message);
        return item;
    }

    private static double RequiredNumber(JsonElement node, string key, string message)
    {
        Require(node.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Number, message);
        var value = item.GetDouble();
        Require(double.IsFinite(value), message);
        return value;
    }

    private static double? OptionalNumber(JsonElement node, string key, string message)
    {
        if (!node.TryGetProperty(key, out var item)) return null;
        Require(item.ValueKind == JsonValueKind.Number, message);
        var value = item.GetDouble();
        Require(double.IsFinite(value), message);
        return value;
    }

    private static string? OptionalColor(JsonElement node, string key)
    {
        if (!node.TryGetProperty(key, out var item)) return null;
        Require(item.ValueKind == JsonValueKind.String, "手写颜色无效");
        var value = item.GetString()!;
        Require(InkColorPattern().IsMatch(value), "手写颜色无效");
        return value;
    }

    private static string RequiredColor(JsonElement node, string key) =>
        OptionalColor(node, key) ?? throw Invalid("手写笔迹样式缺少颜色");

    private static void AddPhotoFile(Dictionary<string, ExpectedMaterial> expected, string path,
        string kind, string hash, Guid blockId)
    {
        if (!expected.TryGetValue(path, out var previous))
        {
            expected.Add(path, new(kind, hash, BlockId: blockId.ToString("D")));
            return;
        }

        Require(previous.Kind == kind && previous.Hash == hash && previous.RecordingId is null &&
            previous.Segment is null && previous.ChunkIndex is null && previous.Samples is null &&
            previous.SizeBytes is null && previous.AudioFormat is null && previous.AudioMetadata is null,
            "原稿包含重复附件路径");
        expected[path] = previous with { BlockId = null };
    }

    private static void Require(bool value, string message) { if (!value) throw Invalid(message); }
    private static DomainException Invalid(string message) => new(40001, message);
    private sealed record ExpectedMaterial(string Kind, string? Hash = null, string? BlockId = null,
        string? RecordingId = null, int? Segment = null, int? ChunkIndex = null, long? Samples = null,
        long? SizeBytes = null, NoteAudioFormat? AudioFormat = null,
        NoteRecordingAudioMetadata? AudioMetadata = null);
    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)] private static partial Regex DigestPattern();
    [GeneratedRegex("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant)] private static partial Regex InkColorPattern();
}
