using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteMaterialManifestValidatorTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly NoteMaterialUploadOptions Options = new()
    {
        StorageRoot = Path.GetTempPath(),
        MaxVersionBytes = 32 * 1024 * 1024,
        MaxUserReservedBytes = 64 * 1024 * 1024,
    };

    [Fact]
    public void AcceptsLegacyInkDefaultsAndUnknownExtensionFields()
    {
        var request = BuildRequest(new
        {
            width = 320.0,
            height = 240.0,
            futureRoot = new { keep = true },
            strokes = new[]
            {
                new
                {
                    futureStroke = "keep",
                    points = new[]
                    {
                        new { x = 12.0, y = 18.0, futurePoint = new { keep = true } },
                    },
                },
            },
        });

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Equal(3, files.Count);
    }

    [Fact]
    public void AcceptsInkCanvasDimensionsBeyondTheLegacyWidthAndHeightLimits()
    {
        var request = BuildRequest(new
        {
            width = 4096.0,
            height = 8192.0,
            strokes = new[]
            {
                new { points = new[] { new { x = 4095.0, y = 8191.0 } } },
            },
        });

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Equal(3, files.Count);
    }

    [Fact]
    public void RejectsInkCanvasDimensionsBeyondTheBoundedSourceRange()
    {
        var request = BuildRequest(new
        {
            width = 1_048_577.0,
            height = 240.0,
            strokes = new[]
            {
                new { points = new[] { new { x = 1_048_576.0, y = 239.0 } } },
            },
        });

        var error = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(request, Options));

        Assert.Equal(40001, error.ErrorCode);
        Assert.Equal("手写卡片尺寸无效", error.Message);
    }

    [Fact]
    public void AcceptsValidInkWhenItsPreviewIsExplicitlyUnavailable()
    {
        var request = BuildRequest(new
        {
            width = 320.0,
            height = 240.0,
            strokes = new[] { new { points = new[] { new { x = 12.0, y = 18.0 } } } },
        }, previewUnavailable: true, includePreview: false);

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Equal(2, files.Count);
        Assert.DoesNotContain(files, file => file.Kind == "InkPreview");
    }

    [Fact]
    public void RejectsInkWithoutItsPreviewUnlessRecoveryIsExplicitlyPending()
    {
        var request = BuildRequest(new
        {
            width = 320.0,
            height = 240.0,
            strokes = new[] { new { points = new[] { new { x = 12.0, y = 18.0 } } } },
        }, includePreview: false);

        var error = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(request, Options));

        Assert.Equal(40001, error.ErrorCode);
    }

    [Fact]
    public void AcceptsAudioBlockAndKeepsTheRecordingFilesInTheFixedMaterial()
    {
        var recordingId = Guid.NewGuid();
        var blockId = Guid.NewGuid();
        var request = NoteSegmentSampleLimitFixture.CreateWithBlocks(
            new object[]
            {
                new { id = Guid.NewGuid().ToString("D"), kind = "markdown", text = "前文" },
                new { id = blockId.ToString("D"), kind = "audio", recordingId = recordingId.ToString("D") },
                new { id = Guid.NewGuid().ToString("D"), kind = "markdown", text = "后文" },
            },
            "前文\n\n<!-- audio-block:" + blockId.ToString("D") + ":" + recordingId.ToString("D") + " -->\n\n后文",
            NoteSegmentSampleLimitFixture.NewRecording(
                recordingId, 1, new NoteSegmentSampleLimitFixture.Chunk(1, 1, 16_000)));

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Contains(files, file => file.Path == "document.md" && file.Kind == "Markdown");
        Assert.Contains(files, file => file.RecordingId == recordingId.ToString("D") && file.Kind == "RecordingManifest");
        Assert.Contains(files, file => file.RecordingId == recordingId.ToString("D") && file.Kind == "AudioChunk");
    }

    [Fact]
    public void RejectsAudioBlockThatReferencesAnAbsentRecording()
    {
        var missingRecordingId = Guid.NewGuid();
        var blockId = Guid.NewGuid();
        var request = NoteSegmentSampleLimitFixture.CreateWithBlocks(
            new object[]
            {
                new { id = Guid.NewGuid().ToString("D"), kind = "markdown", text = "正文" },
                new { id = blockId.ToString("D"), kind = "audio", recordingId = missingRecordingId.ToString("D") },
            },
            "正文\n\n<!-- audio-block:" + blockId.ToString("D") + ":" + missingRecordingId.ToString("D") + " -->");

        var error = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(request, Options));

        Assert.Equal(40001, error.ErrorCode);
        Assert.Equal("录音块引用的录音不存在", error.Message);
    }

    [Fact]
    public void AcceptsRecordingMarkersAtTheFinalSampleAndRejectsOutOfRangeOrDuplicateIds()
    {
        var recordingId = Guid.NewGuid();
        var markerId = Guid.NewGuid().ToString("D");
        var recording = new NoteSegmentSampleLimitFixture.Recording(recordingId, 1,
            [new NoteSegmentSampleLimitFixture.Chunk(1, 1, 16_000)],
            [new { id = markerId, offsetSamples = 16_000, text = "结论", createdAtMillis = 10L, updatedAtMillis = 10L }]);
        var request = NoteSegmentSampleLimitFixture.Create(recording);

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Contains(files, file => file.Kind == "RecordingManifest" && file.RecordingId == recordingId.ToString("D"));

        var tooLate = recording with
        {
            Markers = [new { id = markerId, offsetSamples = 16_001, text = "越界", createdAtMillis = 10L, updatedAtMillis = 10L }],
        };
        var offsetError = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(NoteSegmentSampleLimitFixture.Create(tooLate), Options));
        Assert.Equal(40001, offsetError.ErrorCode);

        var duplicate = recording with
        {
            Markers =
            [
                new { id = markerId, offsetSamples = 100, text = "甲", createdAtMillis = 10L, updatedAtMillis = 10L },
                new { id = markerId, offsetSamples = 200, text = "乙", createdAtMillis = 11L, updatedAtMillis = 11L },
            ],
        };
        var duplicateError = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(NoteSegmentSampleLimitFixture.Create(duplicate), Options));
        Assert.Equal(40001, duplicateError.ErrorCode);
    }

    [Fact]
    public void AcceptsCanonicalInkStylesIdsAndDefaults()
    {
        var strokeId = Guid.NewGuid().ToString("D");
        var request = BuildRequest(new
        {
            width = 320,
            height = 240,
            strokeIds = new[] { strokeId },
            strokeStyles = new[]
            {
                new { color = "#263B85", width = 2.5, futureStyle = new { keep = true } },
            },
            strokes = new[]
            {
                new
                {
                    color = "#263b85",
                    width = 2.5,
                    points = new[] { new { x = 12, y = 18, pressure = 0.4, futurePoint = 1 } },
                },
            },
        });

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Equal(3, files.Count);
    }

    [Fact]
    public void AcceptsPhotoOriginalAndDisplayWidthAsPairedMaterialFiles()
    {
        var current = new PhotoDescriptor(Guid.NewGuid(), Guid.NewGuid(),
            new string('a', 64), DisplayWidth: 1280);
        var original = current with
        {
            OriginalAssetId = Guid.NewGuid(),
            OriginalMimeType = "image/jpeg",
            OriginalSha256 = new string('b', 64),
        };
        var request = BuildPhotoRequest(original);

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Contains(files, file => file.Kind == "Photo" && file.BlockId == original.BlockId.ToString("D"));
        Assert.Contains(files, file => file.Kind == "PhotoOriginal" &&
            file.Path == $"originals/{original.OriginalAssetId:D}.jpg" &&
            file.Sha256 == original.OriginalSha256 && file.BlockId == original.BlockId.ToString("D"));
    }

    [Fact]
    public void RejectsPhotoOriginalAboveThePerFileLimitWhenVersionCapacityAllowsIt()
    {
        var photo = new PhotoDescriptor(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64),
            OriginalAssetId: Guid.NewGuid(), OriginalMimeType: "image/jpeg", OriginalSha256: new string('b', 64),
            OriginalSizeBytes: 32L * 1024 * 1024 + 1);
        var request = BuildPhotoRequest(photo);
        var options = new NoteMaterialUploadOptions
        {
            StorageRoot = Path.GetTempPath(),
            MaxVersionBytes = 64L * 1024 * 1024,
            MaxUserReservedBytes = 64L * 1024 * 1024,
        };

        var error = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(request, options));

        Assert.Equal(40001, error.ErrorCode);
        Assert.Equal("照片大小无效或超过 32 MB", error.Message);
    }

    [Theory]
    [InlineData(79)]
    [InlineData(2049)]
    public void RejectsPhotoDisplayWidthOutsideTheSupportedRange(int displayWidth)
    {
        var request = BuildPhotoRequest(new PhotoDescriptor(Guid.NewGuid(), Guid.NewGuid(),
            new string('a', 64), DisplayWidth: displayWidth));

        var error = Assert.Throws<DomainException>(() => NoteMaterialManifestValidator.Validate(request, Options));

        Assert.Equal(40001, error.ErrorCode);
        Assert.Equal("照片显示宽度无效", error.Message);
    }

    [Fact]
    public void AcceptsCopiedPhotoBlocksThatShareOnePhotoAndOriginalFile()
    {
        var first = new PhotoDescriptor(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64),
            OriginalAssetId: Guid.NewGuid(), OriginalMimeType: "image/png", OriginalSha256: new string('b', 64));
        var second = first with { BlockId = Guid.NewGuid() };
        var request = BuildPhotoRequest(first, second);

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Equal(4, files.Count);
        Assert.Contains(files, file => file.Kind == "Photo" && file.BlockId is null);
        Assert.Contains(files, file => file.Kind == "PhotoOriginal" && file.BlockId is null);
    }

    [Fact]
    public void RejectsPhotoBlocksThatReuseAnAssetIdWithDifferentHashes()
    {
        var first = new PhotoDescriptor(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64));
        var second = first with { BlockId = Guid.NewGuid(), Sha256 = new string('b', 64) };
        var request = BuildPhotoRequest(first, second);

        var error = Assert.Throws<DomainException>(() => NoteMaterialManifestValidator.Validate(request, Options));

        Assert.Equal(40001, error.ErrorCode);
        Assert.Equal("原稿包含重复附件路径", error.Message);
    }

    [Fact]
    public void RejectsPhotoOriginalWhenItsManifestFileIsMissing()
    {
        var photo = new PhotoDescriptor(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64),
            OriginalAssetId: Guid.NewGuid(), OriginalMimeType: "image/webp", OriginalSha256: new string('b', 64));
        var request = BuildPhotoRequest(photo, includeOriginalFiles: false);

        var error = Assert.Throws<DomainException>(() => NoteMaterialManifestValidator.Validate(request, Options));

        Assert.Equal(40001, error.ErrorCode);
    }

    [Fact]
    public void RejectsIncompletePhotoOriginalMetadata()
    {
        var photo = new PhotoDescriptor(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64),
            OriginalAssetId: Guid.NewGuid());
        var request = BuildPhotoRequest(photo);

        var error = Assert.Throws<DomainException>(() => NoteMaterialManifestValidator.Validate(request, Options));

        Assert.Equal(40001, error.ErrorCode);
    }

    public static IEnumerable<object[]> InvalidInk()
    {
        var first = Guid.NewGuid().ToString("D");
        var second = Guid.NewGuid().ToString("D");
        yield return new object[]
        {
            "misaligned strokeIds",
            new
            {
                width = 320,
                height = 240,
                strokeIds = new[] { first },
                strokes = new[]
                {
                    new { points = new[] { new { x = 1, y = 1 } } },
                    new { points = new[] { new { x = 2, y = 2 } } },
                },
            },
        };
        yield return new object[]
        {
            "duplicate strokeIds",
            new
            {
                width = 320,
                height = 240,
                strokeIds = new[] { first, first.ToUpperInvariant() },
                strokes = new[]
                {
                    new { points = new[] { new { x = 1, y = 1 } } },
                    new { points = new[] { new { x = 2, y = 2 } } },
                },
            },
        };
        yield return new object[]
        {
            "invalid strokeId",
            new
            {
                width = 320,
                height = 240,
                strokeIds = new[] { "not-a-uuid" },
                strokes = new[] { new { points = new[] { new { x = 1, y = 1 } } } },
            },
        };
        yield return new object[]
        {
            "misaligned strokeStyles",
            new
            {
                width = 320,
                height = 240,
                strokeStyles = new[] { new { color = "#b8373c", width = 2.0 } },
                strokes = new[]
                {
                    new { points = new[] { new { x = 1, y = 1 } } },
                    new { points = new[] { new { x = 2, y = 2 } } },
                },
            },
        };
        yield return new object[]
        {
            "invalid style color",
            new
            {
                width = 320,
                height = 240,
                strokeStyles = new[] { new { color = "#12345G", width = 2.0 } },
                strokes = new[] { new { points = new[] { new { x = 1, y = 1 } } } },
            },
        };
        yield return new object[]
        {
            "inline and style color conflict",
            new
            {
                width = 320,
                height = 240,
                strokeStyles = new[] { new { color = "#b8373c", width = 2.0 } },
                strokes = new[] { new { color = "#245fba", width = 2.0, points = new[] { new { x = 1, y = 1 } } } },
            },
        };
        yield return new object[]
        {
            "inline and style width conflict",
            new
            {
                width = 320,
                height = 240,
                strokeStyles = new[] { new { color = "#b8373c", width = 2.5 } },
                strokes = new[] { new { color = "#b8373c", width = 2.0, points = new[] { new { x = 1, y = 1 } } } },
            },
        };
        yield return new object[]
        {
            "style width out of range",
            new
            {
                width = 320,
                height = 240,
                strokeStyles = new[] { new { color = "#b8373c", width = 25.0 } },
                strokes = new[] { new { points = new[] { new { x = 1, y = 1 } } } },
            },
        };
        yield return new object[]
        {
            "point outside canvas",
            new
            {
                width = 320,
                height = 240,
                strokes = new[] { new { points = new[] { new { x = 321, y = 2 } } } },
            },
        };
        yield return new object[]
        {
            "empty points",
            new
            {
                width = 320,
                height = 240,
                strokes = new[] { new { points = Array.Empty<object>() } },
            },
        };
        yield return new object[]
        {
            "pressure outside range",
            new
            {
                width = 320,
                height = 240,
                strokes = new[] { new { points = new[] { new { x = 1, y = 1, pressure = 1.5 } } } },
            },
        };
        yield return new object[]
        {
            "negative pressure",
            new
            {
                width = 320,
                height = 240,
                strokes = new[] { new { points = new[] { new { x = 1, y = 1, pressure = -0.1 } } } },
            },
        };
        yield return new object[]
        {
            "missing style width",
            new
            {
                width = 320,
                height = 240,
                strokeStyles = new[] { new { color = "#b8373c" } },
                strokes = new[] { new { points = new[] { new { x = 1, y = 1 } } } },
            },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidInk))]
    public void RejectsInvalidD04Ink(string name, object ink)
    {
        var request = BuildRequest(ink);

        var error = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(request, Options));

        Assert.Equal(40001, error.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(name));
    }

    [Fact]
    public void AcceptsSegmentSamplesBelowTheThreeHourLimit()
    {
        var request = SegmentRequest(
            new NoteSegmentSampleLimitFixture.Chunk(1, 1, 86_400_000),
            new NoteSegmentSampleLimitFixture.Chunk(1, 2, 86_399_999));

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Equal(172_799_999, SegmentSamples(files));
    }

    [Fact]
    public void AcceptsSegmentSamplesExactlyAtTheThreeHourLimit()
    {
        var request = SegmentRequest(
            new NoteSegmentSampleLimitFixture.Chunk(1, 1, 86_400_000),
            new NoteSegmentSampleLimitFixture.Chunk(1, 2, 86_400_000));

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Equal(172_800_000, SegmentSamples(files));
    }

    [Fact]
    public void RejectsSegmentSamplesOneOverTheThreeHourLimit()
    {
        var request = SegmentRequest(
            new NoteSegmentSampleLimitFixture.Chunk(1, 1, 86_400_000),
            new NoteSegmentSampleLimitFixture.Chunk(1, 2, 86_400_001));

        var error = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(request, Options));

        Assert.Equal(40001, error.ErrorCode);
        Assert.Equal("单个内部录音段超过三小时上限", error.Message);
    }

    [Fact]
    public void AcceptsTwoSegmentsOfOneRecordingEachAtTheThreeHourLimit()
    {
        var recordingId = Guid.NewGuid();
        var request = NoteSegmentSampleLimitFixture.Create(
            NoteSegmentSampleLimitFixture.NewRecording(recordingId, 2,
                new NoteSegmentSampleLimitFixture.Chunk(1, 1, 86_400_000),
                new NoteSegmentSampleLimitFixture.Chunk(1, 2, 86_400_000),
                new NoteSegmentSampleLimitFixture.Chunk(2, 1, 86_400_000),
                new NoteSegmentSampleLimitFixture.Chunk(2, 2, 86_400_000)));

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Equal(345_600_000, SegmentSamples(files));
    }

    [Fact]
    public void AcceptsRecordingTotalAboveTheLimitAcrossDifferentSegments()
    {
        var recordingId = Guid.NewGuid();
        var request = NoteSegmentSampleLimitFixture.Create(
            NoteSegmentSampleLimitFixture.NewRecording(recordingId, 2,
                new NoteSegmentSampleLimitFixture.Chunk(1, 1, 172_800_000),
                new NoteSegmentSampleLimitFixture.Chunk(2, 1, 1)));

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Equal(172_800_001, SegmentSamples(files));
    }

    [Fact]
    public void AcceptsTheSameSegmentNumberInDifferentRecordingsEachAtTheLimit()
    {
        var request = NoteSegmentSampleLimitFixture.Create(
            NoteSegmentSampleLimitFixture.NewRecording(Guid.NewGuid(), 1,
                new NoteSegmentSampleLimitFixture.Chunk(1, 1, 172_800_000)),
            NoteSegmentSampleLimitFixture.NewRecording(Guid.NewGuid(), 1,
                new NoteSegmentSampleLimitFixture.Chunk(1, 1, 172_800_000)));

        var files = NoteMaterialManifestValidator.Validate(request, Options);

        Assert.Equal(345_600_000, SegmentSamples(files));
    }

    [Fact]
    public void StillRejectsZeroSampleWavRecordingsAndDuplicateChunks()
    {
        var zero = NoteSegmentSampleLimitFixture.Create(
            NoteSegmentSampleLimitFixture.NewRecording(Guid.NewGuid(), 1,
                new NoteSegmentSampleLimitFixture.Chunk(1, 1, 0, "wav")));
        var zeroError = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(zero, Options));
        Assert.Equal(40001, zeroError.ErrorCode);
        Assert.Equal("录音没有有效音频", zeroError.Message);

        var duplicate = NoteSegmentSampleLimitFixture.Create(
            NoteSegmentSampleLimitFixture.NewRecording(Guid.NewGuid(), 1,
                new NoteSegmentSampleLimitFixture.Chunk(1, 1, 16_000),
                new NoteSegmentSampleLimitFixture.Chunk(1, 1, 16_000)));
        var duplicateError = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(duplicate, Options));
        Assert.Equal(40001, duplicateError.ErrorCode);
        Assert.Equal("录音包含重复分片", duplicateError.Message);
    }

    private static BeginNoteMaterialUploadRequest SegmentRequest(params NoteSegmentSampleLimitFixture.Chunk[] chunks) =>
        NoteSegmentSampleLimitFixture.Create(
            NoteSegmentSampleLimitFixture.NewRecording(Guid.NewGuid(), chunks.Max(chunk => chunk.Segment), chunks));

    private static long SegmentSamples(IReadOnlyList<NoteUploadedMaterial> files) =>
        files.Where(file => file.Kind == "AudioChunk").Sum(file => file.Samples!.Value);

    private static BeginNoteMaterialUploadRequest BuildRequest(
        object ink,
        bool previewUnavailable = false,
        bool includePreview = true)
    {
        var versionId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var blockId = Guid.NewGuid();
        var inkJson = JsonSerializer.Serialize(ink, Json);
        var inkBlock = new System.Collections.Generic.Dictionary<string, object>
        {
            ["id"] = blockId.ToString("D"),
            ["kind"] = "ink",
            ["ink"] = ink,
        };
        if (previewUnavailable) inkBlock["previewUnavailable"] = true;
        var noteJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = noteId.ToString("D"),
            title = "validator",
            revision = 1,
            createdAtMillis = 1,
            blocks = new[] { inkBlock },
        }, Json);
        var inputJson = $"{{\"schemaVersion\":1,\"id\":\"{versionId:D}\",\"createdAtMillis\":1,\"note\":{noteJson},\"recordings\":[]}}";
        var inkPath = $"assets/{blockId:D}-{NoteMaterialManifestValidator.Hash(inkJson)}.png";
        var markdown = previewUnavailable
            ? "手写卡片预览暂不可用（可编辑原稿保存在 note.json 中）"
            : string.Join('\n', $"![手写卡片]({inkPath})", "<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->");
        var previewBytes = new byte[] { 0x89, 0x50, 0x4e, 0x47 };
        var files = new System.Collections.Generic.List<object>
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
        if (includePreview)
        {
            files.Add(new
            {
                path = inkPath,
                kind = "InkPreview",
                sha256 = new string('a', 64),
                sizeBytes = previewBytes.Length,
                blockId = blockId.ToString("D"),
            });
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

    private static BeginNoteMaterialUploadRequest BuildPhotoRequest(
        PhotoDescriptor photo, bool includeOriginalFiles = true) => BuildPhotoRequest(new[] { photo }, includeOriginalFiles);

    private static BeginNoteMaterialUploadRequest BuildPhotoRequest(
        params PhotoDescriptor[] photos) => BuildPhotoRequest(photos, includeOriginalFiles: true);

    private static BeginNoteMaterialUploadRequest BuildPhotoRequest(
        IReadOnlyList<PhotoDescriptor> photos, bool includeOriginalFiles)
    {
        var versionId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var noteBlocks = photos.Select(photo =>
        {
            var block = new Dictionary<string, object?>
            {
                ["id"] = photo.BlockId.ToString("D"),
                ["kind"] = "photo",
                ["assetId"] = photo.AssetId.ToString("D"),
                ["mimeType"] = "image/png",
                ["sha256"] = photo.Sha256,
            };
            if (photo.DisplayWidth is { } displayWidth) block["displayWidth"] = displayWidth;
            if (photo.OriginalAssetId is { } originalAssetId)
                block["originalAssetId"] = originalAssetId.ToString("D");
            if (photo.OriginalMimeType is { } originalMimeType) block["originalMimeType"] = originalMimeType;
            if (photo.OriginalSha256 is { } originalSha256) block["originalSha256"] = originalSha256;
            return block;
        }).ToArray();
        var noteJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = noteId.ToString("D"),
            title = "validator",
            revision = 1,
            createdAtMillis = 1,
            blocks = noteBlocks,
        }, Json);
        var inputJson = $"{{\"schemaVersion\":1,\"id\":\"{versionId:D}\",\"createdAtMillis\":1,\"note\":{noteJson},\"recordings\":[]}}";
        var markdown = string.Join("\n\n", photos.Select(photo =>
            $"![照片](assets/{photo.AssetId:D}.png)"));
        var noteBytes = Encoding.UTF8.GetByteCount(noteJson);
        var markdownBytes = Encoding.UTF8.GetByteCount(markdown);
        var photoFiles = new Dictionary<string, (string Kind, string Sha256, string? BlockId, long SizeBytes)>();
        foreach (var photo in photos)
        {
            AddPhotoFile(photoFiles, $"assets/{photo.AssetId:D}.png", "Photo",
                photo.Sha256, photo.BlockId.ToString("D"), photo.PhotoSizeBytes);
            if (includeOriginalFiles && photo.OriginalAssetId is { } originalAssetId &&
                photo.OriginalMimeType is { } originalMimeType && photo.OriginalSha256 is { } originalSha256)
            {
                var extension = originalMimeType switch
                {
                    "image/jpeg" => "jpg", "image/png" => "png", "image/webp" => "webp",
                    _ => "unknown",
                };
                AddPhotoFile(photoFiles, $"originals/{originalAssetId:D}.{extension}", "PhotoOriginal",
                    originalSha256, photo.BlockId.ToString("D"), photo.OriginalSizeBytes);
            }
        }
        var files = new List<object>
        {
            new { path = "note.json", kind = "Document",
                sha256 = NoteMaterialManifestValidator.Hash(noteJson), sizeBytes = noteBytes },
            new { path = "document.md", kind = "Markdown",
                sha256 = NoteMaterialManifestValidator.Hash(markdown), sizeBytes = markdownBytes },
        };
        files.AddRange(photoFiles.Select(file => (object)new
        {
            path = file.Key, kind = file.Value.Kind, sha256 = file.Value.Sha256, sizeBytes = file.Value.SizeBytes,
            blockId = file.Value.BlockId,
        }));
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

    private static void AddPhotoFile(Dictionary<string, (string Kind, string Sha256, string? BlockId, long SizeBytes)> files,
        string path, string kind, string sha256, string blockId, long sizeBytes)
    {
        if (!files.TryGetValue(path, out var previous))
        {
            files.Add(path, (kind, sha256, blockId, sizeBytes));
            return;
        }
        if (previous.Kind == kind && previous.Sha256 == sha256) files[path] = (kind, sha256, null, sizeBytes);
    }

    private sealed record PhotoDescriptor(
        Guid BlockId,
        Guid AssetId,
        string Sha256,
        int? DisplayWidth = null,
        Guid? OriginalAssetId = null,
        string? OriginalMimeType = null,
        string? OriginalSha256 = null,
        long PhotoSizeBytes = 128,
        long OriginalSizeBytes = 128);
}
