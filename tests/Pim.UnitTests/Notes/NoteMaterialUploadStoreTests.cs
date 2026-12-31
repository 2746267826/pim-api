using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Storage;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteMaterialUploadStoreTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-note-upload-tests", Guid.NewGuid().ToString("N"));
    private readonly Guid _user = Guid.NewGuid();
    private readonly NoteMaterialUploadOptions _options;

    public NoteMaterialUploadStoreTests() => _options = new()
    {
        StorageRoot = _root, MaxVersionBytes = 32 * 1024 * 1024, MaxUserReservedBytes = 64 * 1024 * 1024
    };

    [Fact]
    public async Task NoteWithoutLifecycleLedgerEntry_RemainsActiveForLegacyProcessing()
    {
        var status = await Store().GetMcpNoteStatusAsync(_user, Guid.NewGuid());

        Assert.Equal("Active", status);
    }

    [Fact]
    public async Task UnifiedStorageCountsAndContinuesReadingLegacyPartFiles()
    {
        var fixture = Fixture.Create();
        var binaries = new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions
        {
            Root = Path.Combine(_root, "binary"),
            MaxUserBytes = 64 * 1024 * 1024,
        }), Options.Create(_options));
        var store = new NoteMaterialUploadStore(Options.Create(_options), binaries: binaries);
        await store.BeginAsync(_user, fixture.Request);
        for (var fileIndex = 0; fileIndex < fixture.Content.Count; fileIndex++)
        {
            var path = Path.Combine(_root, _user.ToString("D"), fixture.Request.VersionId.ToString("D"),
                "parts", fileIndex.ToString(CultureInfo.InvariantCulture), "0.part");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, fixture.Content[fileIndex]);
        }

        var usage = await binaries.GetAccountUsageAsync(_user);

        Assert.Equal(fixture.Content.Sum(bytes => (long)bytes.Length), usage.UsedBytes);
        Assert.Equal(usage.UsedBytes, usage.Breakdown.TransferBytes);
        Assert.Equal(0, usage.ReservedBytes);
        Assert.Null(usage.VerificationIssue);
        var completed = await store.CompleteAsync(_user, fixture.Request.VersionId);
        Assert.Equal("Uploaded", completed.Phase);
        usage = await binaries.GetAccountUsageAsync(_user);
        Assert.Equal(usage.UsedBytes, usage.Breakdown.LegacyNoteBytes);
        Assert.Equal(0, usage.Breakdown.TransferBytes);
        using var read = new MemoryStream();
        await store.ReadFileAsync(_user, fixture.Request.VersionId, 0, read);
        Assert.Equal(fixture.Content[0], read.ToArray());
    }

    [Fact]
    public async Task ResumingFailedLegacyUploadDoesNotReserveBytesAlreadyPresentInPartFiles()
    {
        var fixture = Fixture.Create();
        var total = fixture.Content.Sum(bytes => (long)bytes.Length);
        var binaries = new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions
        {
            Root = Path.Combine(_root, "binary"),
            MaxUserBytes = total,
        }), Options.Create(_options));
        var store = new NoteMaterialUploadStore(Options.Create(_options), binaries: binaries);
        await store.BeginAsync(_user, fixture.Request);
        for (var fileIndex = 0; fileIndex < fixture.Content.Count; fileIndex++)
        {
            var path = Path.Combine(_root, _user.ToString("D"), fixture.Request.VersionId.ToString("D"),
                "parts", fileIndex.ToString(CultureInfo.InvariantCulture), "0.part");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, fixture.Content[fileIndex]);
        }
        await store.FailAsync(_user, fixture.Request.VersionId, "离线后暂停");

        var resumed = await store.BeginAsync(_user, fixture.Request);
        var usage = await binaries.GetAccountUsageAsync(_user);

        Assert.Equal("Uploading", resumed.Phase);
        Assert.Equal(total, usage.UsedBytes);
        Assert.Equal(total, usage.Breakdown.TransferBytes);
        Assert.Equal(0, usage.ReservedBytes);
        Assert.Equal(0, usage.AllocatableBytes);
        Assert.Null(usage.VerificationIssue);
    }

    [Fact]
    public async Task FailedUploadKeepsItsValidReservationWhenAccountQuotaIsReduced()
    {
        var fixture = Fixture.Create();
        var total = fixture.Content.Sum(bytes => (long)bytes.Length);
        var binaries = new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions
        {
            Root = Path.Combine(_root, "binary"),
            MaxUserBytes = total,
        }), Options.Create(_options));
        var store = new NoteMaterialUploadStore(Options.Create(_options), binaries: binaries);
        await store.BeginAsync(_user, fixture.Request);
        await store.FailAsync(_user, fixture.Request.VersionId, "暂时无法连接来源");

        var confirmed = await binaries.GetAccountUsageAsync(_user);
        Assert.Equal(total, confirmed.ReservedBytes);
        var change = new StorageQuotaChange(Guid.NewGuid(), confirmed.Revision, confirmed.QuotaBytes,
            confirmed.UsedBytes, confirmed.ReservedBytes, confirmed.ObjectCount, confirmed.ObjectQuota,
            1, false, true);
        await binaries.ManageQuotaAsync(_user, Guid.NewGuid(), change.OperationId, change,
            _ => Task.CompletedTask);

        var resumed = await store.BeginAsync(_user, fixture.Request);
        var usage = await binaries.GetAccountUsageAsync(_user);

        Assert.Equal("Uploading", resumed.Phase);
        Assert.Equal(1, usage.QuotaBytes);
        Assert.Equal(total, usage.ReservedBytes);
        Assert.Equal(0, usage.AllocatableBytes);
        Assert.Null(usage.VerificationIssue);
    }

    [Fact]
    public async Task LegacyPartBytesRemainVisibleWhenTheMaterialLedgerCannotBeRead()
    {
        var fixture = Fixture.Create();
        var binaries = new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions
        {
            Root = Path.Combine(_root, "binary"),
            MaxUserBytes = 64 * 1024 * 1024,
        }), Options.Create(_options));
        var store = new NoteMaterialUploadStore(Options.Create(_options), binaries: binaries);
        await store.BeginAsync(_user, fixture.Request);
        var legacyPath = Path.Combine(_root, _user.ToString("D"), fixture.Request.VersionId.ToString("D"),
            "parts", "0", "0.part");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
        await File.WriteAllBytesAsync(legacyPath, fixture.Content[0]);
        await File.WriteAllTextAsync(Path.Combine(_root, _user.ToString("D"), "ledger.json"), "invalid");

        var usage = await binaries.GetAccountUsageAsync(_user);

        Assert.Equal(fixture.Content[0].LongLength, usage.UsedBytes);
        Assert.Equal(fixture.Content[0].LongLength, usage.Breakdown.OtherBytes);
        Assert.NotNull(usage.VerificationIssue);
        Assert.Null(usage.AllocatableBytes);
    }

    [Fact]
    public async Task UnifiedQuotaMovesReceivedNoteBytesFromReservationIntoUsedBytes()
    {
        var fixture = Fixture.Create();
        var reserved = fixture.Content.Sum(bytes => (long)bytes.Length);
        var binaries = new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions
        {
            Root = Path.Combine(_root, "binary"),
            MaxUserBytes = reserved,
        }), Options.Create(_options));
        var store = new NoteMaterialUploadStore(Options.Create(_options), binaries: binaries);
        await store.BeginAsync(_user, fixture.Request);
        var before = await binaries.GetAccountUsageAsync(_user);
        Assert.Equal(0, before.UsedBytes);
        Assert.Equal(reserved, before.ReservedBytes);

        await UploadPart(store, fixture, 0, 0);
        var after = await binaries.GetAccountUsageAsync(_user);

        Assert.Equal(fixture.Content[0].LongLength, after.UsedBytes);
        Assert.Equal(reserved - fixture.Content[0].LongLength, after.ReservedBytes);
        Assert.Equal(0, after.AllocatableBytes);
    }

    [Fact]
    public async Task RecordingMarkersBindToTheirExactActiveSessionAndRespectEffectiveSamples()
    {
        var time = new MutableTime();
        var fixture = Fixture.Create(new[] { 160, 160 });
        var noteId = fixture.Request.NoteId;
        using var input = JsonDocument.Parse(fixture.Request.InputJson);
        var recordingIds = input.RootElement.GetProperty("recordings").EnumerateArray()
            .Select(recording => Guid.Parse(recording.GetProperty("id").GetString()!)).ToArray();
        var store = Store(time);
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);

        var first = await store.SetRecordingLeaseAsync(_user, noteId,
            new SetNativeNoteRecordingLeaseRequest(recordingIds[0], true, "Windows"));
        var second = await store.SetRecordingLeaseAsync(_user, noteId,
            new SetNativeNoteRecordingLeaseRequest(recordingIds[1], true, "Android"));
        Assert.True(first.Active);
        Assert.True(second.Active);

        var firstMarker = await store.CreateRecordingMarkerAsync(_user, noteId, recordingIds[0],
            new CreateNativeNoteRecordingMarkerRequest(recordingIds[0], 160, "第一段结论"));
        var secondMarker = await store.CreateRecordingMarkerAsync(_user, noteId, recordingIds[1],
            new CreateNativeNoteRecordingMarkerRequest(recordingIds[1], 160, "第二段结论"));
        Assert.Equal(recordingIds[0], firstMarker.RecordingId);
        Assert.Equal(recordingIds[1], secondMarker.RecordingId);
        await Error(40901, () => store.CreateRecordingMarkerAsync(_user, noteId, recordingIds[0],
            new CreateNativeNoteRecordingMarkerRequest(recordingIds[0], 161, "越界位置")));

        time.Now = time.Now.AddDays(20);
        var reopened = Store(time);
        Assert.Equal(recordingIds[0], (await reopened.GetRecordingMarkersAsync(
            _user, noteId, recordingIds[0])).Items.Single().RecordingId);
        Assert.True((await reopened.SetRecordingLeaseAsync(_user, noteId,
            new SetNativeNoteRecordingLeaseRequest(recordingIds[1], true))).Active);
        Assert.Contains((await reopened.GetOrganizationAsync(_user, noteId)).RecordingDevice,
            new[] { "Windows", "Android" });
        await reopened.SetRecordingLeaseAsync(_user, noteId,
            new SetNativeNoteRecordingLeaseRequest(recordingIds[1], false));
        Assert.Equal("Windows", (await reopened.GetOrganizationAsync(_user, noteId)).RecordingDevice);
        var stillActiveMarker = await reopened.CreateRecordingMarkerAsync(_user, noteId, recordingIds[0],
            new CreateNativeNoteRecordingMarkerRequest(recordingIds[0], 80, "仍在录音的旧会话"));
        Assert.Equal(80, stillActiveMarker.OffsetSamples);
        await reopened.SetRecordingLeaseAsync(_user, noteId,
            new SetNativeNoteRecordingLeaseRequest(recordingIds[0], false));
        Assert.Null((await reopened.GetOrganizationAsync(_user, noteId)).RecordingDevice);
        var oldSessionMarker = await Assert.ThrowsAsync<DomainException>(() =>
            reopened.CreateRecordingMarkerAsync(_user, noteId, recordingIds[0],
                new CreateNativeNoteRecordingMarkerRequest(recordingIds[0], 40, "已结束会话")));
        Assert.Equal(40901, oldSessionMarker.ErrorCode);

        var lateStart = await reopened.SetRecordingLeaseAsync(_user, noteId,
            new SetNativeNoteRecordingLeaseRequest(recordingIds[0], true, "迟到的开始"));
        Assert.False(lateStart.Active);
        var replayedStop = await reopened.SetRecordingLeaseAsync(_user, noteId,
            new SetNativeNoteRecordingLeaseRequest(recordingIds[1], false));
        Assert.False(replayedStop.Active);

        var unchanged = await reopened.UpdateRecordingMarkerAsync(_user, noteId, recordingIds[0],
            firstMarker.Id, new UpdateNativeNoteRecordingMarkerRequest("第一段结论"));
        Assert.Equal(firstMarker.UpdatedAtMillis, unchanged.UpdatedAtMillis);
        await reopened.UpdateRecordingMarkerAsync(_user, noteId, recordingIds[0],
            firstMarker.Id, new UpdateNativeNoteRecordingMarkerRequest("课后核对定义"));
        var deleted = await reopened.DeleteRecordingMarkerAsync(
            _user, noteId, recordingIds[0], firstMarker.Id);
        Assert.Equal(firstMarker.Id, deleted.Id);
        await reopened.DeleteRecordingMarkerAsync(_user, noteId, recordingIds[0], stillActiveMarker.Id);
        Assert.Empty((await reopened.GetRecordingMarkersAsync(_user, noteId, recordingIds[0])).Items);
    }

    [Fact]
    public async Task MarkerMaterialWithoutMarkersKeepsOnlineStateAndDeletedMarkersCannotBeReimported()
    {
        var fixture = Fixture.Create();
        using var input = JsonDocument.Parse(fixture.Request.InputJson);
        var recordingId = Guid.Parse(input.RootElement.GetProperty("recordings")[0]
            .GetProperty("id").GetString()!);
        var markerId = Guid.NewGuid();
        var createdAt = DateTimeOffset.Parse("2026-10-26T01:02:03Z");
        var requestWithMarker = WithRecordingMarker(fixture, recordingId, markerId, 80,
            "旧材料重点", createdAt, createdAt);
        var store = Store();
        await store.BeginAsync(_user, requestWithMarker.Request);
        await UploadAll(store, requestWithMarker);
        await store.CompleteAsync(_user, requestWithMarker.Request.VersionId);

        var persisted = Assert.Single((await store.GetRecordingMarkersAsync(
            _user, fixture.Request.NoteId, recordingId)).Items);
        Assert.Equal(markerId, persisted.Id);

        var missingMarkers = WithRecordingMarker(requestWithMarker, recordingId, markerId, 80,
            "旧材料重点", createdAt, createdAt, includeMarkers: false,
            baseVersionId: requestWithMarker.Request.VersionId);
        await store.BeginAsync(_user, missingMarkers.Request);
        await UploadAll(store, missingMarkers);
        await store.CompleteAsync(_user, missingMarkers.Request.VersionId);
        Assert.Equal(markerId, Assert.Single((await store.GetRecordingMarkersAsync(
            _user, fixture.Request.NoteId, recordingId)).Items).Id);

        var nullMarkers = WithRecordingMarker(requestWithMarker, recordingId, markerId, 80,
            "旧材料重点", createdAt, createdAt, nullMarkers: true,
            baseVersionId: missingMarkers.Request.VersionId);
        await store.BeginAsync(_user, nullMarkers.Request);
        await UploadAll(store, nullMarkers);
        await store.CompleteAsync(_user, nullMarkers.Request.VersionId);
        Assert.Equal(markerId, Assert.Single((await store.GetRecordingMarkersAsync(
            _user, fixture.Request.NoteId, recordingId)).Items).Id);

        var emptyMarkers = WithRecordingMarker(requestWithMarker, recordingId, markerId, 80,
            "旧材料重点", createdAt, createdAt, emptyMarkers: true,
            baseVersionId: nullMarkers.Request.VersionId);
        await store.BeginAsync(_user, emptyMarkers.Request);
        await UploadAll(store, emptyMarkers);
        var emptyMarkersError = await Assert.ThrowsAsync<DomainException>(() =>
            store.CompleteAsync(_user, emptyMarkers.Request.VersionId));
        Assert.Equal(40901, emptyMarkersError.ErrorCode);
        Assert.Equal(markerId, Assert.Single((await store.GetRecordingMarkersAsync(
            _user, fixture.Request.NoteId, recordingId)).Items).Id);

        await store.DeleteRecordingMarkerAsync(_user, fixture.Request.NoteId, recordingId, markerId);
        var missingMarkersAfterDelete = WithRecordingMarker(requestWithMarker, recordingId, markerId, 80,
            "旧材料重点", createdAt, createdAt, includeMarkers: false,
            baseVersionId: nullMarkers.Request.VersionId);
        await store.BeginAsync(_user, missingMarkersAfterDelete.Request);
        await UploadAll(store, missingMarkersAfterDelete);
        await store.CompleteAsync(_user, missingMarkersAfterDelete.Request.VersionId);
        Assert.Empty((await store.GetRecordingMarkersAsync(
            _user, fixture.Request.NoteId, recordingId)).Items);

        var staleMarkers = WithRecordingMarker(requestWithMarker, recordingId, markerId, 80,
            "旧材料重点", createdAt, createdAt, baseVersionId: missingMarkersAfterDelete.Request.VersionId);
        await store.BeginAsync(_user, staleMarkers.Request);
        await UploadAll(store, staleMarkers);
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            store.CompleteAsync(_user, staleMarkers.Request.VersionId));
        Assert.Equal(40901, error.ErrorCode);
        Assert.Empty((await store.GetRecordingMarkersAsync(
            _user, fixture.Request.NoteId, recordingId)).Items);
    }

    private static Fixture WithRecordingMarker(Fixture fixture, Guid recordingId, Guid markerId,
        long offsetSamples, string text, DateTimeOffset createdAt, DateTimeOffset updatedAt,
        bool includeMarkers = true, bool emptyMarkers = false, bool nullMarkers = false, Guid? baseVersionId = null)
    {
        var versionId = Guid.NewGuid();
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        input["id"] = versionId.ToString("D");
        var recording = input["recordings"]!.AsArray().Single()!.AsObject();
        recording["id"] = recordingId.ToString("D");
        if (includeMarkers)
        {
            if (nullMarkers)
                recording["markers"] = null;
            else if (emptyMarkers)
                recording["markers"] = new JsonArray();
            else
            {
                recording["markers"] = new JsonArray(new JsonObject
                {
                    ["id"] = markerId.ToString("D"),
                    ["offsetSamples"] = offsetSamples,
                    ["text"] = text,
                    ["createdAtMillis"] = createdAt.ToUnixTimeMilliseconds(),
                    ["updatedAtMillis"] = updatedAt.ToUnixTimeMilliseconds(),
                });
            }
        }
        else
        {
            recording.Remove("markers");
        }

        var inputJson = input.ToJsonString(Json);
        var recordingJson = recording.ToJsonString(Json);
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        manifest["versionId"] = versionId.ToString("D");
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        var recordingManifestPath = $"recordings/{recordingId:D}/manifest.json";
        var files = manifest["files"]!.AsArray();
        var recordingManifestIndex = -1;
        for (var index = 0; index < files.Count; index++)
        {
            if (string.Equals(files[index]?["path"]?.GetValue<string>(), recordingManifestPath,
                StringComparison.Ordinal))
            {
                recordingManifestIndex = index;
                break;
            }
        }
        Assert.True(recordingManifestIndex >= 0);
        files[recordingManifestIndex]!["sha256"] = Hash(Encoding.UTF8.GetBytes(recordingJson));
        files[recordingManifestIndex]!["sizeBytes"] = Encoding.UTF8.GetByteCount(recordingJson);
        var manifestJson = manifest.ToJsonString(Json);
        var request = fixture.Request with
        {
            VersionId = versionId,
            BaseVersionId = baseVersionId,
            InputJson = inputJson,
            ManifestJson = manifestJson,
        };
        var content = fixture.Content.ToList();
        content[recordingManifestIndex] = Encoding.UTF8.GetBytes(recordingJson);
        return fixture with { Request = request, Content = content };
    }

    [Fact]
    public async Task Batch_jsonl_uses_and_validates_the_profile_output_token_limit()
    {
        var fixture = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);
        var version = await store.GetAsync(_user, fixture.Request.VersionId);
        var steps = NoteAsrPlan.Build(version, NoteAsrPlan.SamplesPerCall);
        var ids = new[] { NoteAsrBatchJsonlReader.CustomId(0) };
        const string prompt = "逐字转写，保留时间轴。";
        const int maxBytes = 4 * 1024 * 1024;

        await using (var generated = await NoteAsrBatchJsonlReader.GenerateFromPlanAsync(
            _user, fixture.Request.VersionId, steps, NoteAsrPlan.SamplesPerCall, "zh",
            "mimo-v2.6-flash", prompt, store, maxBytes, ids, [0], 4096,
            CancellationToken.None))
        {
            using var reader = new StreamReader(generated.Content, Encoding.UTF8, leaveOpen: true);
            using var line = JsonDocument.Parse(await reader.ReadLineAsync() ?? "{}");
            Assert.Equal(4096, line.RootElement.GetProperty("body")
                .GetProperty("max_completion_tokens").GetInt32());
        }

        await using (var generated = await NoteAsrBatchJsonlReader.GenerateFromPlanAsync(
            _user, fixture.Request.VersionId, steps, NoteAsrPlan.SamplesPerCall, "zh",
            "mimo-v2.6-flash", prompt, store, maxBytes, ids, [0], 4096,
            CancellationToken.None))
        {
            var wrong = await Assert.ThrowsAsync<DomainException>(() =>
                NoteAsrBatchJsonlReader.ReadAsync(generated.Content, generated.Length,
                    _user, fixture.Request.VersionId, steps, NoteAsrPlan.SamplesPerCall, "zh",
                    "mimo-v2.6-flash", prompt, store, maxBytes, ids, 8192,
                    CancellationToken.None));
            Assert.Equal(40001, wrong.ErrorCode);
        }

        await using (var generated = await NoteAsrBatchJsonlReader.GenerateFromPlanAsync(
            _user, fixture.Request.VersionId, steps, NoteAsrPlan.SamplesPerCall, "zh",
            "mimo-v2.6-flash", prompt, store, maxBytes, ids, [0], 4096,
            CancellationToken.None))
        {
            await using var parsed = await NoteAsrBatchJsonlReader.ReadAsync(
                generated.Content, generated.Length, _user, fixture.Request.VersionId, steps,
                NoteAsrPlan.SamplesPerCall, "zh", "mimo-v2.6-flash", prompt, store,
                maxBytes, ids, 4096, CancellationToken.None);
            Assert.Equal(ids, parsed.CustomIds);
        }
    }

    [Fact]
    public async Task Batch_jsonl_uses_original_ogg_and_rejects_a_wav_replacement()
    {
        var fixture = Fixture.Create(audioSamples: 1_600, audio: TinyOpus(), audioFormat: "opus");
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);
        var version = await store.GetAsync(_user, fixture.Request.VersionId);
        var steps = NoteAsrPlan.Build(version, NoteAsrPlan.SamplesPerCall);
        var ids = new[] { NoteAsrBatchJsonlReader.CustomId(0) };
        const string prompt = "逐字转写，保留时间轴。";

        await using var generated = await NoteAsrBatchJsonlReader.GenerateFromPlanAsync(
            _user, fixture.Request.VersionId, steps, NoteAsrPlan.SamplesPerCall, "zh",
            "mimo-v2.6-flash", prompt, store, 4 * 1024 * 1024, ids, [0], 8192,
            CancellationToken.None);
        Assert.Equal("ogg", generated.ProviderAudio[0].Format);
        Assert.Equal(NoteAsrPlan.OriginalOggProviderAudioDecoderVersion,
            generated.ProviderAudio[0].DecoderVersion);

        using var reader = new StreamReader(generated.Content, Encoding.UTF8, leaveOpen: true);
        var line = await reader.ReadLineAsync() ?? throw new InvalidDataException("缺少 Batch JSONL");
        using (var document = JsonDocument.Parse(line))
        {
            var audio = document.RootElement.GetProperty("body").GetProperty("messages")[0]
                .GetProperty("content")[0].GetProperty("input_audio");
            Assert.Equal("ogg", audio.GetProperty("format").GetString());
            Assert.StartsWith("data:audio/ogg;base64,", audio.GetProperty("data").GetString(),
                StringComparison.Ordinal);
        }

        generated.Content.Position = 0;
        var original = await new StreamReader(generated.Content, Encoding.UTF8, leaveOpen: true)
            .ReadLineAsync() ?? throw new InvalidDataException("缺少 Batch JSONL");
        var relabelled = original
            .Replace("data:audio/ogg;base64,", "data:audio/wav;base64,", StringComparison.Ordinal)
            .Replace("\"format\":\"ogg\"", "\"format\":\"wav\"",
                StringComparison.Ordinal);
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(relabelled + "\n"));
        var error = await Assert.ThrowsAsync<DomainException>(() => NoteAsrBatchJsonlReader.ReadAsync(
            input, input.Length, _user, fixture.Request.VersionId, steps, NoteAsrPlan.SamplesPerCall,
            "zh", "mimo-v2.6-flash", prompt, store, 4 * 1024 * 1024, ids, 8192,
            CancellationToken.None));
        Assert.Equal(40301, error.ErrorCode);
    }

    [Fact]
    public async Task MixedVersionResumesAfterReopeningAndRoundTripsAudioLargerThanFourMb()
    {
        var fixture = Fixture.Create(audioSamples: 16_000 * 180);
        var store = Store();
        var begun = await store.BeginAsync(_user, fixture.Request);
        Assert.Equal("Uploading", begun.Phase);
        Assert.Null(begun.CurrentVersionId);
        Assert.True(fixture.Content.Last().Length > 4 * 1024 * 1024);
        await UploadPart(store, fixture, 0, 0);
        var reopened = Store();
        var resumed = await reopened.BeginAsync(_user, fixture.Request);
        Assert.Equal(new[] { 0 }, resumed.Files[0].UploadedParts);
        await UploadAll(reopened, fixture);
        var accepted = await reopened.CompleteAsync(_user, fixture.Request.VersionId);
        Assert.Equal("Uploaded", accepted.Phase);
        Assert.True(accepted.IsCurrent);
        Assert.False(accepted.HasConflict);
        Assert.Equal(JsonSerializer.Serialize(accepted, Json), JsonSerializer.Serialize(await reopened.CompleteAsync(_user, fixture.Request.VersionId), Json));
        var read = await Store().GetAsync(_user, fixture.Request.VersionId);
        Assert.Equal(fixture.Request.InputJson, read.InputJson);
        Assert.Equal(fixture.Request.ManifestJson, read.ManifestJson);
        for (var i = 0; i < fixture.Content.Count; i++)
        {
            using var output = new MemoryStream();
            await Store().ReadFileAsync(_user, fixture.Request.VersionId, i, output);
            Assert.Equal(fixture.Content[i], output.ToArray());
        }
    }

    [Fact]
    public async Task FailedUploadKeepsPartsAndReasonUntilTheSameFixedVersionResumes()
    {
        var time = new MutableTime();
        var fixture = Fixture.Create();
        var store = Store(time);
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);

        var failed = await store.FailAsync(_user, fixture.Request.VersionId,
            "HTTP 401 bearer eyJheader.payload.signature 登录失效；请求 https://upload-user:url-basic-secret@example.test/upload?access_token=url-token&mode=fast");

        Assert.Equal("Failed", failed.Phase);
        Assert.Contains("登录失效", failed.FailureReason);
        Assert.DoesNotContain("eyJheader", failed.FailureReason);
        Assert.DoesNotContain("url-basic-secret", failed.FailureReason);
        Assert.DoesNotContain("url-token", failed.FailureReason);
        Assert.Contains("https://upload-user:[REDACTED]@example.test", failed.FailureReason);
        Assert.Equal(time.Now, failed.FailedAt);
        Assert.All(failed.Files, file => Assert.Equal(file.PartCount, file.UploadedParts.Count));

        var repeatedFailure = await Store(time).FailAsync(_user, fixture.Request.VersionId,
            "另一条失败原因不能覆盖首次记录");
        Assert.Equal(failed.FailureReason, repeatedFailure.FailureReason);
        Assert.Equal(failed.FailedAt, repeatedFailure.FailedAt);
        await Error(40901, () => Store(time).CompleteAsync(_user, fixture.Request.VersionId));

        var source = Assert.Single((await Store(time).ListAsrSourcesAsync(
            _user, 0, 50, CancellationToken.None)).Items);
        Assert.Equal("Failed", source.Phase);
        Assert.Equal(failed.FailureReason, source.FailureReason);
        Assert.Equal(failed.FailedAt, source.FailedAt);
        await Error(40401, () => Store(time).FailAsync(Guid.NewGuid(), fixture.Request.VersionId,
            "另一个账号不能修改"));

        time.Now = time.Now.AddHours(2);
        var resumed = await Store(time).BeginAsync(_user, fixture.Request);
        Assert.Equal("Uploading", resumed.Phase);
        Assert.Null(resumed.FailureReason);
        Assert.Null(resumed.FailedAt);
        Assert.Equal(time.Now.AddHours(_options.UploadExpiryHours), resumed.ExpiresAt);
        Assert.All(resumed.Files, file => Assert.Equal(file.PartCount, file.UploadedParts.Count));

        var completed = await Store(time).CompleteAsync(_user, fixture.Request.VersionId);
        Assert.Equal("Uploaded", completed.Phase);
        Assert.Null(completed.FailureReason);
        Assert.Null(completed.FailedAt);
        await Error(40901, () => Store(time).FailAsync(_user, fixture.Request.VersionId, "不能覆盖已提交状态"));
    }

    [Fact]
    public async Task MissingOrCorruptedMaterialCannotPublishOrReplaceTheCurrentVersion()
    {
        var fixture = Fixture.Create(); var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await Error(40901, () => store.CompleteAsync(_user, fixture.Request.VersionId));
        Assert.Null((await store.GetAsync(_user, fixture.Request.VersionId)).Upload.CurrentVersionId);
        await UploadAll(store, fixture);
        var path = Path.Combine(_root, "binary", _user.ToString("D"), "note-parts", fixture.Request.VersionId.ToString("D"), Hash(Encoding.UTF8.GetBytes("0/0")) + ".blob");
        var bytes = await File.ReadAllBytesAsync(path); bytes[0] ^= 1; await File.WriteAllBytesAsync(path, bytes);
        await Error(40001, () => store.CompleteAsync(_user, fixture.Request.VersionId));
        Assert.Equal("Uploading", (await store.GetAsync(_user, fixture.Request.VersionId)).Upload.Phase);
        await store.ResetPartAsync(_user, fixture.Request.VersionId, 0, 0);
        await UploadPart(store, fixture, 0, 0);
        Assert.True((await store.CompleteAsync(_user, fixture.Request.VersionId)).IsCurrent);
        await Error(40901, () => store.ResetPartAsync(_user, fixture.Request.VersionId, 0, 0));
    }

    [Fact]
    public async Task DuplicateRequestsAreIdempotentButCannotRewriteInputOrAnAcknowledgedPart()
    {
        var fixture = Fixture.Create(); var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadPart(store, fixture, 0, 0);
        await UploadPart(store, fixture, 0, 0);
        var changed = fixture.Request with { BaseVersionId = Guid.NewGuid() };
        await Error(40901, () => store.BeginAsync(_user, changed));
        var bytes = fixture.Content[0].ToArray(); bytes[0] ^= 1;
        await Error(40901, () => store.UploadPartAsync(_user, fixture.Request.VersionId, 0, 0, Hash(bytes), new MemoryStream(bytes)));
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);
        await UploadPart(store, fixture, 0, 0);
        Assert.Equal(fixture.Request.InputJson, (await store.GetAsync(_user, fixture.Request.VersionId)).InputJson);
    }

    [Fact]
    public async Task ConcurrentBranchesKeepBothCompleteMaterialSetsAndRequireAnExplicitHeadComparison()
    {
        var noteId = Guid.NewGuid();
        var a = Fixture.Create(noteId: noteId); var b = Fixture.Create(noteId: noteId);
        await Store().BeginAsync(_user, a.Request); await Store().BeginAsync(_user, b.Request);
        await UploadAll(Store(), a); await UploadAll(Store(), b);
        var results = await Task.WhenAll(Store().CompleteAsync(_user, a.Request.VersionId), Store().CompleteAsync(_user, b.Request.VersionId));
        Assert.Single(results.Where(value => value.IsCurrent));
        var conflict = Assert.Single(results.Where(value => value.HasConflict));
        var head = Assert.Single(results.Where(value => value.IsCurrent));
        Assert.Equal("Conflict", conflict.Phase);
        await Error(40901, () => Store().PromoteAsync(_user, conflict.VersionId, null));
        var chosen = await Store().PromoteAsync(_user, conflict.VersionId, head.VersionId);
        Assert.True(chosen.IsCurrent);
        Assert.False(chosen.HasConflict);
        var versions = await Store().ListAsync(_user, noteId);
        Assert.Equal(2, versions.Count);
        Assert.Single(versions.Where(value => value.IsCurrent));
        Assert.Equal(head.VersionId, (await Store().GetAsync(_user, head.VersionId)).Upload.VersionId);
    }

    [Fact]
    public async Task MaterialPromotionOperationCanBeReplayedAfterTheHeadMoves()
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = NextVersion(baseVersion, 1, 2, "当前正文");
        var candidate = NextVersion(baseVersion, 2, 2, "候选正文");
        await store.BeginAsync(_user, current.Request);
        await UploadAll(store, current);
        await store.CompleteAsync(_user, current.Request.VersionId);
        await store.BeginAsync(_user, candidate.Request);
        await UploadAll(store, candidate);
        var conflict = await store.CompleteAsync(_user, candidate.Request.VersionId);
        Assert.True(conflict.HasConflict);

        var operationId = Guid.NewGuid();
        var promoted = await store.PromoteAsync(_user, candidate.Request.VersionId,
            current.Request.VersionId, operationId: operationId);
        Assert.True(promoted.IsCurrent);
        Assert.Equal(candidate.Request.VersionId, promoted.CurrentVersionId);

        var replay = await store.PromoteAsync(_user, candidate.Request.VersionId,
            current.Request.VersionId, operationId: operationId);
        Assert.True(replay.IsCurrent);
        Assert.Equal(candidate.Request.VersionId, replay.CurrentVersionId);
        await Error(40901, () => store.PromoteAsync(_user, current.Request.VersionId,
            candidate.Request.VersionId, operationId: operationId));

        var next = NextVersion(candidate, 3, 2, "下一次正文");
        await store.BeginAsync(_user, next.Request);
        await UploadAll(store, next);
        var completionId = Guid.NewGuid();
        var completed = await store.CompleteAsync(_user, next.Request.VersionId,
            makeCurrent: true, operationId: completionId);
        var completionReplay = await store.CompleteAsync(_user, next.Request.VersionId,
            makeCurrent: true, operationId: completionId);
        Assert.True(completed.IsCurrent);
        Assert.Equal(completed.CurrentVersionId, completionReplay.CurrentVersionId);
        Assert.Equal(next.Request.VersionId, completionReplay.CurrentVersionId);
    }

    [Fact]
    public async Task NewVersionBasedOnCurrentCanPublishWithoutChangingTheFrozenOldInput()
    {
        var first = Fixture.Create();
        await Store().BeginAsync(_user, first.Request); await UploadAll(Store(), first);
        await Store().CompleteAsync(_user, first.Request.VersionId);
        var next = Fixture.Create(noteId: first.Request.NoteId, baseId: first.Request.VersionId);
        await Store().BeginAsync(_user, next.Request); await UploadAll(Store(), next);
        Assert.True((await Store().CompleteAsync(_user, next.Request.VersionId)).IsCurrent);
        var old = await Store().GetAsync(_user, first.Request.VersionId);
        Assert.False(old.Upload.IsCurrent);
        Assert.Equal(first.Request.InputJson, old.InputJson);
    }

    [Fact]
    public async Task ListAggregatesEveryRecordingChunkAndOrdersByMaterialTime()
    {
        var older = Fixture.Create(new[] { 16_000, 8_000 }, noteCreatedAtMillis: 100, inputCreatedAtMillis: 300);
        var newer = Fixture.Create(new[] { 8_000 }, noteCreatedAtMillis: 200, inputCreatedAtMillis: 400);
        var store = Store();
        foreach (var fixture in new[] { older, newer })
        {
            await store.BeginAsync(_user, fixture.Request);
            await UploadAll(store, fixture);
            await store.CompleteAsync(_user, fixture.Request.VersionId);
        }

        var page = await store.ListForProcessingAsync(_user, 0, 20);

        Assert.Equal(new[] { newer.Request.NoteId, older.Request.NoteId },
            page.Items.Select(item => item.NoteId));
        var olderItem = page.Items.Single(item => item.NoteId == older.Request.NoteId);
        Assert.Equal(2, olderItem.Audio.RecordingCount);
        Assert.Equal(24_000, olderItem.Audio.TotalSamples);
        Assert.Equal(1_500, olderItem.Audio.TotalDurationMilliseconds);
        Assert.Null(olderItem.LastModifiedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(100), olderItem.CreatedAt);
    }

    [Fact]
    public void MetadataClampsMaterialTimeThatPrecedesNoteCreation()
    {
        var input = """
            {
              "schemaVersion": 1,
              "id": "11111111-1111-4111-8111-111111111111",
              "createdAtMillis": 1000,
              "note": {
                "schemaVersion": 1,
                "id": "22222222-2222-4222-8222-222222222222",
                "revision": 1,
                "title": "聚合录音",
                "createdAtMillis": 3000,
                "blocks": []
              },
              "recordings": [
                { "chunks": [{ "samples": 16000 }, { "samples": 8000 }] },
                { "chunks": [{ "samples": 8000 }] }
              ]
            }
            """;

        var metadata = NoteMaterialUploadStore.ReadMetadata(input);

        Assert.Equal(2, metadata.Audio.RecordingCount);
        Assert.Equal(32_000, metadata.Audio.TotalSamples);
        Assert.Equal(2_000, metadata.Audio.TotalDurationMilliseconds);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(3000), metadata.CreatedAt);
        Assert.Null(metadata.ContentSavedAtMillis);
    }

    [Fact]
    public async Task SameBodyUploadOnlyVersionKeepsTheBodySaveClock()
    {
        // A02 L19–20、L106–108：同内容重包换版本 ID 与更晚包根，不得推进最后编辑。
        // 正文保存时钟（5000）与 v2 包根（6000）刻意分开，避免包根冒充保存时间。
        const long createdAtMillis = 1_000;
        const long bodySaveMillis = 5_000;
        const long bodyRootMillis = 6_000;
        const long repackageRootMillis = 9_000;
        var noteId = Guid.NewGuid();
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var created = BuildVersion(noteId, Guid.NewGuid(), null, createdAtMillis, createdAtMillis, 1,
            "## 研究方法\n\n初稿。", createdAtMillis, markdownBlockId: blockId);
        await UploadVersion(store, created);
        var edited = BuildVersion(noteId, Guid.NewGuid(), created.Request.VersionId, bodyRootMillis,
            createdAtMillis, 2, "## 研究方法\n\n正文在 T2 被真实修改。", bodySaveMillis,
            markdownBlockId: blockId);
        var afterEdit = await UploadVersion(store, edited);
        var repackaged = BuildVersion(noteId, Guid.NewGuid(), edited.Request.VersionId, repackageRootMillis,
            createdAtMillis, 2, "## 研究方法\n\n正文在 T2 被真实修改。", bodySaveMillis,
            markdownBlockId: blockId);
        var afterRepackage = await UploadVersion(store, repackaged);

        Assert.Equal(createdAtMillis, afterEdit.CreatedAt.ToUnixTimeMilliseconds());
        Assert.Equal(bodySaveMillis, afterEdit.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(bodySaveMillis, afterRepackage.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(createdAtMillis, afterRepackage.CreatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task RepackageCarryingTheSameBodySaveClockKeepsTheLastEdit()
    {
        // 同内容重包另带一个过期的候选值（4000），读回必须继承可信的 5000，而不是盲信当前候选。
        const long createdAtMillis = 1_000;
        const long bodySaveMillis = 5_000;
        const long bodyRootMillis = 6_000;
        const long staleCandidate = 4_000;
        const long repackageRootMillis = 9_000;
        var noteId = Guid.NewGuid();
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var created = BuildVersion(noteId, Guid.NewGuid(), null, createdAtMillis, createdAtMillis, 1,
            "## 研究方法\n\n初稿。", createdAtMillis, markdownBlockId: blockId);
        await UploadVersion(store, created);
        var edited = BuildVersion(noteId, Guid.NewGuid(), created.Request.VersionId, bodyRootMillis,
            createdAtMillis, 2, "## 研究方法\n\n正文保存于 T2。", bodySaveMillis, markdownBlockId: blockId);
        var afterEdit = await UploadVersion(store, edited);
        var repackaged = BuildVersion(noteId, Guid.NewGuid(), edited.Request.VersionId, repackageRootMillis,
            createdAtMillis, 2, "## 研究方法\n\n正文保存于 T2。", staleCandidate, markdownBlockId: blockId);
        var afterRepackage = await UploadVersion(store, repackaged);

        Assert.Equal(bodySaveMillis, afterEdit.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(bodySaveMillis, afterRepackage.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(createdAtMillis, afterRepackage.CreatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task RepackageWithoutAClockKeepsTheLastTrustedBodySave()
    {
        // 旧写入端重新组包时省略编辑时钟，块与材料身份不变：继承前版的 5000，不取包根。
        const long createdAtMillis = 1_000;
        const long bodySaveMillis = 5_000;
        const long bodyRootMillis = 6_000;
        const long repackageRootMillis = 9_000;
        var noteId = Guid.NewGuid();
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var created = BuildVersion(noteId, Guid.NewGuid(), null, createdAtMillis, createdAtMillis, 1,
            "## 研究方法\n\n初稿。", createdAtMillis, markdownBlockId: blockId);
        await UploadVersion(store, created);
        var edited = BuildVersion(noteId, Guid.NewGuid(), created.Request.VersionId, bodyRootMillis,
            createdAtMillis, 2, "## 研究方法\n\n正文保存于 T2。", bodySaveMillis, markdownBlockId: blockId);
        await UploadVersion(store, edited);
        var repackaged = BuildVersion(noteId, Guid.NewGuid(), edited.Request.VersionId, repackageRootMillis,
            createdAtMillis, 2, "## 研究方法\n\n正文保存于 T2。", null, stripClock: true,
            markdownBlockId: blockId);
        var afterRepackage = await UploadVersion(store, repackaged);

        Assert.Equal(bodySaveMillis, afterRepackage.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(createdAtMillis, afterRepackage.CreatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task OldClientRealEditWithoutATrustedClockReadsBackUnknown()
    {
        // 旧端真的改了正文却仍带上一版候选：候选不属于这次保存，且内容已变，编辑时间应为未知。
        const long createdAtMillis = 1_000;
        const long bodySaveMillis = 5_000;
        const long bodyRootMillis = 6_000;
        const long staleCandidate = 3_000;
        const long editRootMillis = 9_000;
        var noteId = Guid.NewGuid();
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var created = BuildVersion(noteId, Guid.NewGuid(), null, createdAtMillis, createdAtMillis, 1,
            "## 研究方法\n\n初稿。", createdAtMillis, markdownBlockId: blockId);
        await UploadVersion(store, created);
        var edited = BuildVersion(noteId, Guid.NewGuid(), created.Request.VersionId, bodyRootMillis,
            createdAtMillis, 2, "## 研究方法\n\n正文保存于 T2。", bodySaveMillis, markdownBlockId: blockId);
        await UploadVersion(store, edited);
        var changedAgain = BuildVersion(noteId, Guid.NewGuid(), edited.Request.VersionId, editRootMillis,
            createdAtMillis, 3, "## 研究方法\n\n旧端在别处又改了正文。", staleCandidate,
            markdownBlockId: blockId);
        var row = await UploadVersion(store, changedAgain);

        Assert.Null(row.LastModifiedAt);
        Assert.Equal(createdAtMillis, row.CreatedAt.ToUnixTimeMilliseconds());
        Assert.Equal(editRootMillis, changedAgain.RootMillis);
    }

    [Fact]
    public async Task FirstUploadWithATrustedClockKeepsItAndWithoutOneIsUnknown()
    {
        // 服务端第一次受理该篇时，可能已经离线编辑多次：
        // 带可信内容保存时钟的首传取该值；旧形状缺值则未知，创建时间只参与排序。
        const long createdMillis = 1_000;
        const long offlineEditMillis = 4_000;
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var knownNote = Guid.NewGuid();
        var known = BuildVersion(knownNote, Guid.NewGuid(), null, createdMillis + 500, createdMillis, 2,
            "## 研究方法\n\n离线编辑两次后的正文。", offlineEditMillis, markdownBlockId: blockId);
        var knownRow = await UploadVersion(store, known);
        var legacyNote = Guid.NewGuid();
        var legacy = BuildVersion(legacyNote, Guid.NewGuid(), null, createdMillis + 900, createdMillis, 2,
            "## 研究方法\n\n只有创建时间的旧稿。", null, stripClock: true, markdownBlockId: Guid.NewGuid().ToString("D"));
        var legacyRow = await UploadVersion(store, legacy);

        Assert.Equal(offlineEditMillis, knownRow.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(createdMillis, knownRow.CreatedAt.ToUnixTimeMilliseconds());
        Assert.Null(legacyRow.LastModifiedAt);
        Assert.Equal(createdMillis, legacyRow.CreatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task FirstCreateFromThisServerUsesItsCreationAsTheContentSaveClock()
    {
        // 明确由本服务新建（revision 0、无候选）的笔记，创建时刻就是内容保存时刻。
        const long createdMillis = 1_000;
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var created = BuildVersion(Guid.NewGuid(), Guid.NewGuid(), null, createdMillis + 250,
            createdMillis, 0, "## 研究方法\n\n新建内容。", null, stripClock: true,
            markdownBlockId: blockId);
        var row = await UploadVersion(store, created);

        Assert.Equal(createdMillis, row.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(createdMillis, row.CreatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task FirstPhotoCardInsertedIntoTheBodyAdvancesTheLastEditToItsSaveClock()
    {
        // 正文插入照片卡片属内容保存：正文块与文本保持不变，新增照片块与文件，最后编辑取 8000。
        const long createdMillis = 1_000;
        const long bodySaveMillis = 5_000;
        const long bodyRootMillis = 6_000;
        const long photoSaveMillis = 8_000;
        const long photoRootMillis = 9_000;
        var noteId = Guid.NewGuid();
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var created = BuildVersion(noteId, Guid.NewGuid(), null, createdMillis, createdMillis, 0,
            "## 研究方法\n\n初稿。", createdMillis, stripClock: true, markdownBlockId: blockId);
        await UploadVersion(store, created);
        var edited = BuildVersion(noteId, Guid.NewGuid(), created.Request.VersionId, bodyRootMillis,
            createdMillis, 1, "## 研究方法\n\n正文保存于 T2。", bodySaveMillis, markdownBlockId: blockId);
        await UploadVersion(store, edited);
        var photoBlock = Guid.NewGuid();
        var photoAsset = Guid.NewGuid();
        var withPhoto = BuildVersion(noteId, Guid.NewGuid(), edited.Request.VersionId, photoRootMillis,
            createdMillis, 2, "## 研究方法\n\n正文保存于 T2。", photoSaveMillis,
            photo: (photoBlock, photoAsset, PhotoBytes()), markdownBlockId: blockId);
        var afterPhoto = await UploadVersion(store, withPhoto);

        Assert.Equal(photoSaveMillis, afterPhoto.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(createdMillis, afterPhoto.CreatedAt.ToUnixTimeMilliseconds());
        Assert.Equal(edited.Content.Count + 1, withPhoto.Content.Count);
        Assert.Equal(0, afterPhoto.Audio.RecordingCount);
    }

    [Theory]
    [InlineData("\n\n", 2, 8_000L, 8_000L)]
    [InlineData("\r\n\r\n", 2, 8_000L, 8_000L)]
    [InlineData("\n\n新正文", 2, 8_000L, null)]
    [InlineData("\n\n", 3, 8_000L, null)]
    [InlineData("\n\n", 3, 9_000L, 9_000L)]
    public async Task RepackagingAnExistingPhotoOnlyIgnoresBlankLinesAtTheSameSaveBoundary(
        string suffix, int cardRevision, long cardSaveMillis, long? expectedClock)
    {
        const long createdMillis = 1_000;
        const long bodySaveMillis = 5_000;
        const long photoSaveMillis = 8_000;
        const string body = "梯度下降 学习率";
        var noteId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var image = PhotoBytes();
        var store = Store();
        var original = BuildVersion(noteId, Guid.NewGuid(), null, bodySaveMillis, createdMillis,
            1, body, bodySaveMillis);
        await UploadVersion(store, original);
        var material = BuildVersion(noteId, Guid.NewGuid(), original.Request.VersionId,
            photoSaveMillis, createdMillis, 2, body, photoSaveMillis,
            photo: (Guid.NewGuid(), assetId, image));
        var materialRow = await UploadVersion(store, material);
        Assert.Equal(photoSaveMillis, materialRow.LastModifiedAt?.ToUnixTimeMilliseconds());

        var card = BuildVersion(noteId, Guid.NewGuid(), material.Request.VersionId,
            cardSaveMillis, createdMillis, cardRevision, body + suffix, cardSaveMillis,
            photo: (Guid.NewGuid(), assetId, image));
        var reopened = Store();
        var cardRow = await UploadVersion(reopened, card);
        Assert.Equal(card.Request.VersionId, cardRow.VersionId);
        Assert.Equal(expectedClock, cardRow.LastModifiedAt?.ToUnixTimeMilliseconds());
        Assert.Equal(card.Request.InputJson, (await reopened.GetCurrentAsync(_user, noteId)).InputJson);
        var searchSource = Assert.Single(await reopened.ListSearchSourcesAsync(_user));
        Assert.Equal(card.Request.VersionId, searchSource.VersionId);
        Assert.Equal(expectedClock, searchSource.ContentSavedAtMillis);
    }

    [Fact]
    public async Task FirstRecordingSavedToTheNoteAdvancesTheLastEditToItsSaveClockThenLaterRetriesKeepIt()
    {
        // 首次把一段新录音保存到本篇材料列表（正文与正文块身份不变），推进到 8000；
        // 同一冻结版本随后再补传一次，保持 8000。
        const long createdMillis = 1_000;
        const long bodySaveMillis = 5_000;
        const long bodyRootMillis = 6_000;
        const long recordingSaveMillis = 8_000;
        const long recordingRootMillis = 9_000;
        var noteId = Guid.NewGuid();
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var created = BuildVersion(noteId, Guid.NewGuid(), null, createdMillis, createdMillis, 0,
            "## 研究方法\n\n初稿。", createdMillis, stripClock: true, markdownBlockId: blockId);
        await UploadVersion(store, created);
        var edited = BuildVersion(noteId, Guid.NewGuid(), created.Request.VersionId, bodyRootMillis,
            createdMillis, 1, "## 研究方法\n\n正文保存于 T2。", bodySaveMillis, markdownBlockId: blockId);
        await UploadVersion(store, edited);
        var withRecording = BuildVersion(noteId, Guid.NewGuid(), edited.Request.VersionId,
            recordingRootMillis, createdMillis, 2, "## 研究方法\n\n正文保存于 T2。",
            recordingSaveMillis, recording: (Guid.NewGuid(), 16_000), markdownBlockId: blockId);
        var afterRecording = await UploadVersion(store, withRecording);

        Assert.Equal(recordingSaveMillis, afterRecording.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(createdMillis, afterRecording.CreatedAt.ToUnixTimeMilliseconds());
        Assert.Equal(1, afterRecording.Audio.RecordingCount);
        Assert.Equal(16_000, afterRecording.Audio.TotalSamples);

        // 同一冻结版本再行 Begin → 分片 → Complete（补传），时钟与版本身份都不变。
        await store.BeginAsync(_user, withRecording.Request);
        await UploadAll(store, withRecording);
        var repeated = await store.CompleteAsync(_user, withRecording.Request.VersionId);
        var rows = await ListRows(store);
        var row = Assert.Single(rows.Items);
        Assert.Equal(withRecording.Request.VersionId, repeated.VersionId);
        Assert.True(repeated.IsCurrent);
        Assert.Equal(recordingSaveMillis, row.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(1, row.Audio.RecordingCount);
    }

    [Fact]
    public async Task RedownloadingTheSameFrozenVersionKeepsTheContentSaveClock()
    {
        // 已发布版本的重复完成：同一版本、同一输入摘要，读回仍取 8000。
        const long createdMillis = 1_000;
        const long recordingSaveMillis = 8_000;
        const long recordingRootMillis = 9_000;
        var noteId = Guid.NewGuid();
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var withRecording = BuildVersion(noteId, Guid.NewGuid(), null, recordingRootMillis, createdMillis, 0,
            "## 研究方法\n\n初稿。", recordingSaveMillis, recording: (Guid.NewGuid(), 16_000),
            markdownBlockId: blockId);
        var published = await UploadVersion(store, withRecording);
        var frozenInput = withRecording.Request.InputJson;
        var frozenVersion = withRecording.Request.VersionId;

        await store.BeginAsync(_user, withRecording.Request);
        await UploadAll(store, withRecording);
        var repeated = await store.CompleteAsync(_user, withRecording.Request.VersionId);
        var rows = await ListRows(store);

        Assert.Equal(frozenVersion, repeated.VersionId);
        Assert.Equal(frozenInput, (await store.GetAsync(_user, frozenVersion)).InputJson);
        Assert.True(repeated.IsCurrent);
        Assert.Equal(recordingSaveMillis, published.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(1, rows.Total);
        var row = Assert.Single(rows.Items);
        Assert.Equal(recordingSaveMillis, row.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(createdMillis, row.CreatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task DelayedFirstUploadOfAFrozenDraftKeepsItsContentSaveClock()
    {
        // 冻结稿先在 T1 组装，稍后在 T2 才第一次上传与受理；编辑时间仍是内容保存的 T1，
        // 受理时刻只记录在版本身份上。
        const long createdMillis = 1_000;
        const long contentSaveMillis = 4_000;
        const long rootMillis = 7_000;
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var draft = BuildVersion(Guid.NewGuid(), Guid.NewGuid(), null, rootMillis, createdMillis, 2,
            "## 研究方法\n\n离线保存于 T1 的正文。", contentSaveMillis, markdownBlockId: blockId);
        var row = await UploadVersion(store, draft);
        var upload = (await store.GetAsync(_user, draft.Request.VersionId)).Upload;

        Assert.Equal(contentSaveMillis, row.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(rootMillis, draft.RootMillis);
        Assert.NotEqual(rootMillis, upload.CreatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task ResumingAPartialUploadKeepsTheContentSaveClock()
    {
        // 首次只传部分分片，重开存储后从同一任务续传剩余分片，编辑时间保持内容保存的 T1。
        const long createdMillis = 1_000;
        const long contentSaveMillis = 4_000;
        const long rootMillis = 9_000;
        var blockId = Guid.NewGuid().ToString("D");
        var draft = BuildVersion(Guid.NewGuid(), Guid.NewGuid(), null, rootMillis, createdMillis, 1,
            "## 研究方法\n\n分段续传的正文。", contentSaveMillis, markdownBlockId: blockId);
        var store = Store();
        await store.BeginAsync(_user, draft.Request);
        await UploadPart(store, draft, 0, 0);
        var reopened = Store();
        var resumed = await reopened.BeginAsync(_user, draft.Request);
        Assert.Equal(new[] { 0 }, resumed.Files[0].UploadedParts);
        for (var file = 0; file < draft.Content.Count; file++)
            for (var part = 0; part < (draft.Content[file].Length + NoteMaterialUploadOptions.PartSizeBytes - 1) /
                 NoteMaterialUploadOptions.PartSizeBytes; part++)
                if (file != 0 || part != 0)
                    await UploadPart(reopened, draft, file, part);
        await reopened.CompleteAsync(_user, draft.Request.VersionId);
        var rows = await ListRows(reopened);

        var row = Assert.Single(rows.Items);
        Assert.Equal(contentSaveMillis, row.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(createdMillis, row.CreatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task LegacyLedgerCacheIsMigratedAndRecomputedUnderTheTrustedClockRules()
    {
        // 存量 v1 缓存把包根写成 lastModifiedAt；升级后必须失效并重算，
        // 有可信时钟的记录得到该值，纯旧形状记录读回未知。
        const long createdMillis = 1_000;
        const long contentSaveMillis = 4_000;
        var blockId = Guid.NewGuid().ToString("D");
        var store = Store();
        var known = BuildVersion(Guid.NewGuid(), Guid.NewGuid(), null, 7_000, createdMillis, 1,
            "## 研究方法\n\n有可信保存时钟。", contentSaveMillis, markdownBlockId: blockId);
        await UploadVersion(store, known);
        var legacy = BuildVersion(Guid.NewGuid(), Guid.NewGuid(), null, 9_000, createdMillis, 1,
            "## 研究方法\n\n旧形状没有时钟。", null, stripClock: true,
            markdownBlockId: Guid.NewGuid().ToString("D"));
        await UploadVersion(store, legacy);

        var ledgerPath = Path.Combine(_root, _user.ToString("D"), "ledger.json");
        var ledger = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!.AsObject();
        Assert.Equal(2, ledger["schemaVersion"]!.GetValue<int>());
        foreach (var property in ledger["versions"]!.AsObject())
        {
            var version = property.Value!.AsObject();
            // v1 的旧缓存形状：包根被当成编辑时间，且没有内容时钟相关字段。
            version["lastModifiedAt"] = "2026-12-01T00:00:00+00:00";
            version.AsObject().Remove("contentSavedAtMillis");
            version.AsObject().Remove("contentFingerprint");
            version.AsObject().Remove("contentClockResolved");
            version.AsObject().Remove("noteCreatedAtMillis");
        }
        ledger["schemaVersion"] = 1;
        await File.WriteAllTextAsync(ledgerPath, ledger.ToJsonString());

        var reopened = Store();
        var rows = await ListRows(reopened);
        var knownRow = rows.Items.Single(item => item.NoteId == known.Request.NoteId);
        var legacyRow = rows.Items.Single(item => item.NoteId == legacy.Request.NoteId);
        Assert.Equal(contentSaveMillis, knownRow.LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Null(legacyRow.LastModifiedAt);
        var migrated = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!;
        Assert.Equal(2, migrated["schemaVersion"]!.GetValue<int>());

        // A second store must use the migrated cache from disk for both list and search.
        var afterMigration = Store();
        var search = await afterMigration.ListSearchSourcesAsync(_user);
        Assert.Equal(2, search.Count);
        foreach (var row in rows.Items)
        {
            var source = Assert.Single(search, item => item.NoteId == row.NoteId);
            var stored = migrated["versions"]![row.VersionId.ToString("D")]!;
            Assert.Equal(row.VersionId, source.VersionId);
            Assert.Equal(createdMillis, row.CreatedAt.ToUnixTimeMilliseconds());
            Assert.Equal(row.CreatedAt, NoteMaterialUploadStore.ReadMetadata(source.InputJson).CreatedAt);
            Assert.Equal(row.LastModifiedAt?.ToUnixTimeMilliseconds(), source.ContentSavedAtMillis);
            Assert.Equal(createdMillis, stored["noteCreatedAtMillis"]!.GetValue<long>());
            Assert.True(stored["contentClockResolved"]!.GetValue<bool>());
        }
        var afterMigrationRows = await ListRows(afterMigration);
        Assert.Equal(rows.Items.ToArray(), afterMigrationRows.Items.ToArray());
    }

    [Fact]
    public async Task ListOrdersThreeNotesByTrustedEditTimeAndUsesCreationForUnknown()
    {
        // 同账户三篇：甲一 9-1 建、9-18 改；甲二 9-14 建、编辑未知；甲三 9-5 建、9-12 改、9-20 仅补传同内容。
        // 最近编辑应为甲一、甲二、甲三（甲二以创建时间参与比较）；最近创建为甲二、甲三、甲一。
        var first = Sep(1);
        var second = Sep(5);
        var third = Sep(12);
        var fourth = Sep(14);
        var fifth = Sep(18);
        var sixth = Sep(20);
        var jiaYi = Guid.NewGuid();
        var jiaEr = Guid.NewGuid();
        var jiaSan = Guid.NewGuid();
        var blockYi = Guid.NewGuid().ToString("D");
        var blocksan = Guid.NewGuid().ToString("D");
        var store = Store();
        var one = BuildVersion(jiaYi, Guid.NewGuid(), null, first + 60, first, 0,
            "甲一 初稿。", first, stripClock: true, markdownBlockId: blockYi);
        await UploadVersion(store, one);
        var oneEdited = BuildVersion(jiaYi, Guid.NewGuid(), one.Request.VersionId, first + 600, first, 1,
            "甲一 正文编辑。", fifth, markdownBlockId: blockYi);
        await UploadVersion(store, oneEdited);
        var two = BuildVersion(jiaEr, Guid.NewGuid(), null, fourth + 60, fourth, 2,
            "甲二 只有创建版本。", null, stripClock: true, markdownBlockId: Guid.NewGuid().ToString("D"));
        await UploadVersion(store, two);
        var three = BuildVersion(jiaSan, Guid.NewGuid(), null, second + 60, second, 0,
            "甲三 初稿。", second, stripClock: true, markdownBlockId: blocksan);
        await UploadVersion(store, three);
        var threeEdited = BuildVersion(jiaSan, Guid.NewGuid(), three.Request.VersionId, second + 600, second, 1,
            "甲三 正文编辑。", third, markdownBlockId: blocksan);
        await UploadVersion(store, threeEdited);
        var threeRepackage = BuildVersion(jiaSan, Guid.NewGuid(), threeEdited.Request.VersionId, sixth,
            second, 1, "甲三 正文编辑。", third, markdownBlockId: blocksan);
        await UploadVersion(store, threeRepackage);

        var editedPageOne = await ListRows(store, 0, 2, NativeNoteSort.RecentEdited);
        var editedPageTwo = await ListRows(store, 2, 2, NativeNoteSort.RecentEdited);
        var createdPageOne = await ListRows(store, 0, 2, NativeNoteSort.RecentCreated);
        var createdPageTwo = await ListRows(store, 2, 2, NativeNoteSort.RecentCreated);

        Assert.Equal(3, editedPageOne.Total);
        Assert.Equal(new[] { jiaYi, jiaEr }, editedPageOne.Items.Select(item => item.NoteId));
        Assert.Equal(new[] { jiaSan }, editedPageTwo.Items.Select(item => item.NoteId));
        Assert.Equal(new[] { jiaEr, jiaSan }, createdPageOne.Items.Select(item => item.NoteId));
        Assert.Equal(new[] { jiaYi }, createdPageTwo.Items.Select(item => item.NoteId));
        Assert.Equal(fifth, editedPageOne.Items[0].LastModifiedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Null(editedPageOne.Items[1].LastModifiedAt);
        Assert.Equal(fourth, editedPageOne.Items[1].CreatedAt.ToUnixTimeMilliseconds());
        Assert.Equal(third, editedPageTwo.Items[0].LastModifiedAt!.Value.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task ClonePreservesAudioPhotosOriginalsAndEditableInkWhileRequiringNewDocumentUpload()
    {
        var originalBytes = PhotoBytes().Concat(new byte[] { 0x44 }).ToArray();
        var original = WithPhotoOriginal(Fixture.Create(audioSamples: 160_000), originalBytes);
        var store = Store();
        await store.BeginAsync(_user, original.Request);
        await UploadAll(store, original);
        await store.CompleteAsync(_user, original.Request.VersionId);
        var next = CloneFixture(original);

        var cloned = await store.CloneAsync(_user, original.Request.VersionId,
            new CloneNoteMaterialVersionRequest(original.Request.VersionId, next.Request));
        Assert.Equal(next.Request.VersionId, cloned.VersionId);
        Assert.Equal(original.Request.VersionId, cloned.BaseVersionId);
        Assert.Equal(original.Request.VersionId, cloned.CurrentVersionId);
        Assert.False(cloned.IsCurrent);
        Assert.Equal("Uploading", cloned.Phase);
        Assert.Empty(cloned.Files[0].UploadedParts);
        Assert.Empty(cloned.Files[1].UploadedParts);
        Assert.All(cloned.Files.Skip(2), file => Assert.Equal(file.PartCount, file.UploadedParts.Count));
        Assert.Contains(cloned.Files, file => file.Kind == "PhotoOriginal");
        await UploadPart(store, next, 0, 0);
        await UploadPart(store, next, 1, 0);
        var complete = await store.CompleteAsync(_user, next.Request.VersionId);
        Assert.True(complete.IsCurrent);

        var saved = await store.GetAsync(_user, next.Request.VersionId);
        Assert.Contains("续写标题", saved.InputJson);
        for (var index = 1; index < next.Content.Count; index++)
        {
            using var output = new MemoryStream();
            await store.ReadFileAsync(_user, next.Request.VersionId, index, output);
            Assert.Equal(next.Content[index], output.ToArray());
        }
        Assert.Contains("\"kind\":\"ink\"", saved.InputJson);
        Assert.Contains("\"recordings\":[", saved.InputJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloneAllowsEditedPhotoDisplayWhenOriginalSourceIsPreserved(bool sourceHasOriginal)
    {
        var existingOriginal = PhotoBytes().Concat(new byte[] { 0x44 }).ToArray();
        var source = sourceHasOriginal
            ? WithPhotoOriginal(Fixture.Create(), existingOriginal)
            : Fixture.Create();
        var expectedOriginalBytes = sourceHasOriginal ? existingOriginal : source.Content[2];
        var next = ReplacePhotoDisplay(CloneFixture(source), PhotoBytes().Concat(new byte[] { 0x55 }).ToArray());
        var store = Store();
        await UploadVersion(store, source);

        var cloned = await store.CloneAsync(_user, source.Request.VersionId,
            new CloneNoteMaterialVersionRequest(source.Request.VersionId, next.Request));
        Assert.Equal(next.Request.VersionId, cloned.VersionId);
        await UploadAll(store, next);
        var completed = await store.CompleteAsync(_user, next.Request.VersionId);
        Assert.True(completed.IsCurrent);

        var originalFile = Assert.Single(completed.Files.Where(file => file.Kind == "PhotoOriginal"));
        using var originalBytes = new MemoryStream();
        await store.ReadFileAsync(_user, next.Request.VersionId, originalFile.Index, originalBytes);
        Assert.Equal(expectedOriginalBytes, originalBytes.ToArray());
        var displayFile = Assert.Single(completed.Files.Where(file => file.Kind == "Photo"));
        using var displayBytes = new MemoryStream();
        await store.ReadFileAsync(_user, next.Request.VersionId, displayFile.Index, displayBytes);
        Assert.Equal(PhotoBytes().Concat(new byte[] { 0x55 }), displayBytes.ToArray());
    }

    [Fact]
    public async Task CloneAllowsDeletingPhotoAndKeepsPriorOriginalRecoverable()
    {
        var originalPhotoBytes = PhotoBytes().Concat(new byte[] { 0x44 }).ToArray();
        var source = WithPhotoOriginal(Fixture.Create(), originalPhotoBytes);
        var next = RemovePhotoBlock(CloneFixture(source));
        var store = Store();
        await UploadVersion(store, source);

        await store.CloneAsync(_user, source.Request.VersionId,
            new CloneNoteMaterialVersionRequest(source.Request.VersionId, next.Request));
        await UploadAll(store, next);
        var completed = await store.CompleteAsync(_user, next.Request.VersionId);

        Assert.True(completed.IsCurrent);
        Assert.DoesNotContain(completed.Files, file => file.Kind is "Photo" or "PhotoOriginal");
        var sourceVersion = await store.GetAsync(_user, source.Request.VersionId);
        var retainedOriginal = Assert.Single(sourceVersion.Upload.Files.Where(file => file.Kind == "PhotoOriginal"));
        using var output = new MemoryStream();
        await store.ReadFileAsync(_user, source.Request.VersionId, retainedOriginal.Index, output);
        Assert.Equal(originalPhotoBytes, output.ToArray());
    }

    [Fact]
    public async Task CloneAllowsEditingHandwritingAndKeepsPriorVersionRecoverable()
    {
        var source = Fixture.Create();
        var next = EditInkBlock(CloneFixture(source));
        var store = Store();
        await UploadVersion(store, source);

        await store.CloneAsync(_user, source.Request.VersionId,
            new CloneNoteMaterialVersionRequest(source.Request.VersionId, next.Request));
        await UploadAll(store, next);
        var completed = await store.CompleteAsync(_user, next.Request.VersionId);

        Assert.True(completed.IsCurrent);
        using var savedInput = JsonDocument.Parse((await store.GetAsync(_user, next.Request.VersionId)).InputJson);
        var savedInk = savedInput.RootElement.GetProperty("note").GetProperty("blocks")
            .EnumerateArray().Single(block => block.GetProperty("kind").GetString() == "ink")
            .GetProperty("ink");
        Assert.Equal(0.45, savedInk.GetProperty("strokes")[0].GetProperty("points")[0]
            .GetProperty("pressure").GetDouble());
        var sourceVersion = await store.GetAsync(_user, source.Request.VersionId);
        var sourcePreview = Assert.Single(sourceVersion.Upload.Files.Where(file => file.Kind == "InkPreview"));
        using var sourcePreviewBytes = new MemoryStream();
        await store.ReadFileAsync(_user, source.Request.VersionId, sourcePreview.Index, sourcePreviewBytes);
        Assert.Equal(source.Content[sourcePreview.Index], sourcePreviewBytes.ToArray());
        var savedPreview = Assert.Single(completed.Files.Where(file => file.Kind == "InkPreview"));
        using var savedPreviewBytes = new MemoryStream();
        await store.ReadFileAsync(_user, next.Request.VersionId, savedPreview.Index, savedPreviewBytes);
        Assert.Equal(next.Content[savedPreview.Index], savedPreviewBytes.ToArray());
    }

    [Fact]
    public async Task CloneReusesSharedPhotoAndOriginalFilesWhenCopiedBodyBlockHasNoBlockId()
    {
        var source = WithPhotoOriginal(Fixture.Create(), PhotoBytes());
        var store = Store();
        await UploadVersion(store, source);

        var next = CopyPhotoBlock(CloneFixture(source));
        var cloned = await store.CloneAsync(_user, source.Request.VersionId,
            new CloneNoteMaterialVersionRequest(source.Request.VersionId, next.Request));

        Assert.All(cloned.Files.Where(file => file.Kind is "Photo" or "PhotoOriginal"),
            file => Assert.Equal(file.PartCount, file.UploadedParts.Count));
        await UploadPart(store, next, 0, 0);
        await UploadPart(store, next, 1, 0);
        var completed = await store.CompleteAsync(_user, next.Request.VersionId);
        Assert.True(completed.IsCurrent);

        var saved = await store.GetAsync(_user, next.Request.VersionId);
        using var input = JsonDocument.Parse(saved.InputJson);
        Assert.Equal(2, input.RootElement.GetProperty("note").GetProperty("blocks")
            .EnumerateArray().Count(block => block.GetProperty("kind").GetString() == "photo"));
        Assert.Equal(1, saved.Upload.Files.Count(file => file.Kind == "Photo"));
        Assert.Equal(1, saved.Upload.Files.Count(file => file.Kind == "PhotoOriginal"));
    }

    [Fact]
    public async Task PhotoOriginalUploadMustMatchItsDeclaredImageSignature()
    {
        var original = WithPhotoOriginal(Fixture.Create(), new byte[] { 0x01, 0x02, 0x03 });
        var store = Store();
        await store.BeginAsync(_user, original.Request);
        await UploadAll(store, original);

        await Error(40001, () => store.CompleteAsync(_user, original.Request.VersionId));

        var failed = await store.GetAsync(_user, original.Request.VersionId);
        Assert.Equal("Uploading", failed.Upload.Phase);
        Assert.Null(failed.Upload.CurrentVersionId);
    }

    [Fact]
    public async Task OnlineMemberSyncReusesUnchangedMembersAndReturnsCurrentMemberSnapshot()
    {
        var original = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, original.Request);
        await UploadAll(store, original);
        await store.CompleteAsync(_user, original.Request.VersionId);

        var next = CloneFixture(original);
        var request = new BeginNoteMemberSyncRequest(next.Request.VersionId,
            next.Request.BaseVersionId, next.Request.InputJson, next.Request.ManifestJson);
        var begun = await store.BeginMemberSyncAsync(_user, next.Request.NoteId, request);
        var resumed = await store.BeginMemberSyncAsync(_user, next.Request.NoteId, request);

        Assert.Equal(next.Request.VersionId, resumed.VersionId);
        Assert.Empty(resumed.Files[0].UploadedParts);
        Assert.Empty(resumed.Files[1].UploadedParts);
        Assert.All(resumed.Files.Skip(2), file => Assert.Equal(file.PartCount, file.UploadedParts.Count));
        Assert.Equal("Uploading", begun.Phase);

        await UploadPart(store, next, 0, 0);
        await UploadPart(store, next, 1, 0);
        var completed = await store.CompleteAsync(_user, next.Request.VersionId);
        Assert.True(completed.IsCurrent);

        var snapshot = await store.GetMembersAsync(_user, next.Request.NoteId);
        Assert.Equal(next.Request.VersionId, snapshot.VersionId);
        Assert.Equal(2, snapshot.Revision);
        Assert.Equal(next.Content.Count, snapshot.Members.Count);
        Assert.All(snapshot.Members, member => Assert.False(string.IsNullOrWhiteSpace(member.MemberId)));
        Assert.All(snapshot.Members, member =>
            Assert.Contains($"/versions/{snapshot.VersionId:D}/files/{member.FileIndex}", member.ContentPath));
    }

    [Fact]
    public async Task SealedRecordingSegmentUploadPersistsOggMemberAndBlocksProcessingUntilRecordingEnds()
    {
        var fixture = RewriteInput(OpusV2Fixture(), input =>
            input["recordings"]!.AsArray()[0]!["phase"] = "Recording");
        var recordingId = Guid.Parse(JsonDocument.Parse(fixture.Request.InputJson)
            .RootElement.GetProperty("recordings")[0].GetProperty("id").GetString()!);
        var store = Store();
        var request = new BeginNoteMemberSyncRequest(fixture.Request.VersionId, null,
            fixture.Request.InputJson, fixture.Request.ManifestJson);

        var upload = await store.BeginRecordingSegmentAsync(_user, fixture.Request.NoteId,
            recordingId, 1, 1, request);
        Assert.Equal(fixture.Request.VersionId, upload.VersionId);
        await UploadAll(store, fixture);
        var completed = await store.CompleteAsync(_user, fixture.Request.VersionId);

        Assert.True(completed.IsCurrent);
        Assert.True(await store.HasRecordingInProgressAsync(_user, fixture.Request.VersionId));
        var members = await store.GetMembersAsync(_user, fixture.Request.NoteId);
        Assert.Contains(members.Members, member => member.Path ==
            $"recordings/{recordingId:D}/s0001-c000001.opus");
    }

    [Fact]
    public async Task MemberSyncMergesIndependentSealedOggChunksFromTheSameRecording()
    {
        var recordingBase = RewriteInput(OpusV2Fixture(), input =>
            input["recordings"]!.AsArray()[0]!["phase"] = "Recording");
        var store = Store();
        await store.BeginAsync(_user, recordingBase.Request);
        await UploadAll(store, recordingBase);
        await store.CompleteAsync(_user, recordingBase.Request.VersionId);

        var currentChunk = AppendOpusChunk(recordingBase, 2);
        var currentRequest = new BeginNoteMemberSyncRequest(currentChunk.Request.VersionId,
            recordingBase.Request.VersionId, currentChunk.Request.InputJson, currentChunk.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, recordingBase.Request.NoteId, currentRequest);
        await UploadAll(store, currentChunk);
        await store.CompleteMemberSyncAsync(_user, currentChunk.Request.VersionId);

        var offlineChunk = AppendOpusChunk(recordingBase, 3);
        var offlineRequest = new BeginNoteMemberSyncRequest(offlineChunk.Request.VersionId,
            recordingBase.Request.VersionId, offlineChunk.Request.InputJson, offlineChunk.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, recordingBase.Request.NoteId, offlineRequest);
        await UploadAll(store, offlineChunk);
        var merged = await store.CompleteMemberSyncAsync(_user, offlineChunk.Request.VersionId);

        Assert.Equal("Uploaded", merged.Phase);
        Assert.False(merged.IsCurrent);
        var mergedVersionId = merged.MergedVersionId
            ?? throw new InvalidOperationException("Independent recording chunks did not produce a merged current version");
        Assert.NotEqual(offlineChunk.Request.VersionId, mergedVersionId);
        var current = await store.GetCurrentAsync(_user, recordingBase.Request.NoteId);
        Assert.Equal(mergedVersionId, current.Upload.VersionId);
        using var input = JsonDocument.Parse(current.InputJson);
        var recording = Assert.Single(input.RootElement.GetProperty("recordings").EnumerateArray());
        Assert.Equal(3, recording.GetProperty("chunks").GetArrayLength());
        Assert.Equal(new long[] { 0, 1_600, 3_200 }, recording.GetProperty("chunks")
            .EnumerateArray().Select(chunk => chunk.GetProperty("sampleOffsetSamples").GetInt64()));
        Assert.Equal("Recording", recording.GetProperty("phase").GetString());
        Assert.Contains(current.Upload.Files, file => file.Path.EndsWith("c000002.opus", StringComparison.Ordinal));
        Assert.Contains(current.Upload.Files, file => file.Path.EndsWith("c000003.opus", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SameFingerprintFailedCloneResumesAndPreservesItsAcknowledgedParts()
    {
        var original = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, original.Request);
        await UploadAll(store, original);
        await store.CompleteAsync(_user, original.Request.VersionId);

        var next = CloneFixture(original);
        var clone = new CloneNoteMaterialVersionRequest(original.Request.VersionId, next.Request);
        await store.CloneAsync(_user, original.Request.VersionId, clone);
        await UploadPart(store, next, 0, 0);
        var failed = await store.FailAsync(_user, next.Request.VersionId, "服务器容量不足");
        Assert.Equal("Failed", failed.Phase);
        Assert.Contains(0, failed.Files[0].UploadedParts);

        var resumed = await store.CloneAsync(_user, original.Request.VersionId, clone);

        Assert.Equal("Uploading", resumed.Phase);
        Assert.Null(resumed.FailureReason);
        Assert.Null(resumed.FailedAt);
        Assert.Contains(0, resumed.Files[0].UploadedParts);

        await UploadAll(store, next);
        Assert.Equal("Uploaded", (await store.CompleteAsync(_user, next.Request.VersionId)).Phase);
    }

    [Fact]
    public async Task RawMaterialJsonPreservesUnknownFieldsAcrossCurrentReadAndClone()
    {
        var fixture = Fixture.Create();
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        input["futureInputField"] = new JsonObject { ["preserved"] = true };
        var inputJson = input.ToJsonString(Json);
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        manifest["futureManifestField"] = new JsonObject { ["preserved"] = "yes" };
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        var manifestJson = manifest.ToJsonString(Json);
        fixture = fixture with { Request = fixture.Request with { InputJson = inputJson, ManifestJson = manifestJson } };

        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);

        var current = await store.GetCurrentAsync(_user, fixture.Request.NoteId);
        Assert.Equal(inputJson, current.InputJson);
        Assert.Equal(manifestJson, current.ManifestJson);

        var next = CloneFixture(fixture);
        var cloned = await store.CloneAsync(_user, fixture.Request.VersionId,
            new CloneNoteMaterialVersionRequest(fixture.Request.VersionId, next.Request));

        Assert.Equal(fixture.Request.VersionId, cloned.BaseVersionId);
        Assert.Equal(fixture.Request.VersionId, cloned.CurrentVersionId);
        var clonedVersion = await store.GetAsync(_user, next.Request.VersionId);
        Assert.Equal(next.Request.InputJson, clonedVersion.InputJson);
        Assert.Equal(next.Request.ManifestJson, clonedVersion.ManifestJson);
        Assert.Equal(true, JsonNode.Parse(clonedVersion.InputJson)! ["futureInputField"]!["preserved"]!.GetValue<bool>());
        Assert.Equal("yes", JsonNode.Parse(clonedVersion.ManifestJson)! ["futureManifestField"]!["preserved"]!.GetValue<string>());
    }

    [Fact]
    public async Task CloneRejectsCrossOwnerMissingSourceAndStaleCurrentVersion()
    {
        var original = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, original.Request);
        await UploadAll(store, original);
        await store.CompleteAsync(_user, original.Request.VersionId);
        var next = CloneFixture(original);
        var clone = new CloneNoteMaterialVersionRequest(original.Request.VersionId, next.Request);

        await Error(40401, () => store.CloneAsync(Guid.NewGuid(), original.Request.VersionId, clone));
        await Error(40401, () => store.CloneAsync(_user, Guid.NewGuid(), clone));
        await Error(40901, () => store.CloneAsync(_user, original.Request.VersionId,
            clone with { ExpectedCurrentVersionId = Guid.NewGuid() }));
        await store.DeleteNoteAsync(_user, original.Request.NoteId);
        await Error(40401, () => store.CloneAsync(_user, original.Request.VersionId, clone));
    }

    [Fact]
    public async Task CloneDoesNotAcceptMissingOrCorruptedSourceMaterial()
    {
        var original = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, original.Request);
        await UploadAll(store, original);
        await store.CompleteAsync(_user, original.Request.VersionId);
        var sourcePart = Path.Combine(_root, "binary", _user.ToString("D"), "note-parts",
            original.Request.VersionId.ToString("D"), Hash(Encoding.UTF8.GetBytes("2/0")) + ".blob");
        File.Delete(sourcePart);
        var next = CloneFixture(original);

        await Error(40901, () => store.CloneAsync(_user, original.Request.VersionId,
            new CloneNoteMaterialVersionRequest(original.Request.VersionId, next.Request)));
        Assert.Equal(original.Request.VersionId,
            (await store.GetAsync(_user, original.Request.VersionId)).Upload.CurrentVersionId);
    }

    [Fact]
    public async Task ClonePublishedAfterAnotherVersionBecomesCurrentIsRetainedAsConflict()
    {
        var original = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, original.Request);
        await UploadAll(store, original);
        await store.CompleteAsync(_user, original.Request.VersionId);
        var clone = CloneFixture(original);
        await store.CloneAsync(_user, original.Request.VersionId,
            new CloneNoteMaterialVersionRequest(original.Request.VersionId, clone.Request));
        await UploadPart(store, clone, 0, 0);
        await UploadPart(store, clone, 1, 0);

        var parallel = Fixture.Create(noteId: original.Request.NoteId, baseId: original.Request.VersionId);
        await store.BeginAsync(_user, parallel.Request);
        await UploadAll(store, parallel);
        Assert.True((await store.CompleteAsync(_user, parallel.Request.VersionId)).IsCurrent);

        var result = await store.CompleteAsync(_user, clone.Request.VersionId);
        Assert.Equal("Conflict", result.Phase);
        Assert.True(result.HasConflict);
        Assert.Equal(parallel.Request.VersionId, result.CurrentVersionId);
        Assert.Equal(clone.Request.InputJson, (await store.GetAsync(_user, clone.Request.VersionId)).InputJson);
    }

    [Fact]
    public async Task ConfirmingCompatibleCandidateRelabelsManifestToMergedBlockAndReadsBackCurrentVersion()
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = NextVersion(baseVersion, 1, 2, "当前正文");
        await store.BeginAsync(_user, current.Request);
        await UploadAll(store, current);
        await store.CompleteAsync(_user, current.Request.VersionId);

        var candidate = RelabelPhotoBlockAndAppendMarkdown(
            NextVersion(baseVersion, 2, 2, "基础正文"), "候选新增内容");
        await store.BeginAsync(_user, candidate.Request);
        await UploadAll(store, candidate);
        var conflict = await store.CompleteAsync(_user, candidate.Request.VersionId);
        Assert.Equal("Conflict", conflict.Phase);
        Assert.Equal(current.Request.VersionId, conflict.CurrentVersionId);
        var candidateBefore = await store.GetForMcpAsync(_user, candidate.Request.VersionId);
        var currentBefore = await store.GetForMcpAsync(_user, current.Request.VersionId);

        await store.ResolveConflictAsync(_user, candidate.Request.VersionId,
            current.Request.VersionId);

        var merged = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        var candidateAfter = await store.GetForMcpAsync(_user, candidate.Request.VersionId);
        var currentAfter = await store.GetForMcpAsync(_user, current.Request.VersionId);
        Assert.Equal(candidateBefore.InputJson, candidateAfter.InputJson);
        Assert.Equal(currentBefore.InputJson, currentAfter.InputJson);
        Assert.NotEqual(candidateBefore.InputJson, merged.InputJson);

        using var input = JsonDocument.Parse(merged.InputJson);
        var note = input.RootElement.GetProperty("note");
        var blocks = note.GetProperty("blocks").EnumerateArray().ToArray();
        var photo = Assert.Single(blocks.Where(block =>
            block.GetProperty("kind").GetString() == "photo"));
        var mergedPhotoBlockId = photo.GetProperty("id").GetString();
        Assert.NotEqual(PhotoBlockId(baseVersion), mergedPhotoBlockId);

        using var manifest = JsonDocument.Parse(merged.ManifestJson);
        var photoEntry = Assert.Single(manifest.RootElement.GetProperty("files").EnumerateArray()
            .Where(file => file.GetProperty("kind").GetString() == "Photo"));
        Assert.Equal(mergedPhotoBlockId, photoEntry.GetProperty("blockId").GetString());
        Assert.Equal(PhotoPath(baseVersion), photoEntry.GetProperty("path").GetString());

        var mergedTexts = blocks
            .Where(block => block.GetProperty("kind").GetString() == "markdown")
            .Select(block => block.GetProperty("text").GetString())
            .ToArray();
        Assert.Contains("当前正文", mergedTexts);
        Assert.Contains("候选新增内容", mergedTexts);
        for (var index = 0; index < merged.Upload.Files.Count; index++)
        {
            using var output = new MemoryStream();
            await store.ReadFileAsync(_user, merged.Upload.VersionId, index, output);
            Assert.True(output.Length > 0, $"合并后的材料文件 {index} 为空");
        }

        var noteFile = merged.Upload.Files.Single(file => file.Path == "note.json");
        using var noteOutput = new MemoryStream();
        await store.ReadFileAsync(_user, merged.Upload.VersionId, noteFile.Index, noteOutput);
        using var persisted = JsonDocument.Parse(noteOutput.ToArray());
        Assert.Equal(mergedPhotoBlockId, persisted.RootElement.GetProperty("blocks")
            .EnumerateArray()
            .Single(block => block.GetProperty("kind").GetString() == "photo")
            .GetProperty("id").GetString());
        var persistedTexts = persisted.RootElement.GetProperty("blocks").EnumerateArray()
            .Where(block => block.GetProperty("kind").GetString() == "markdown")
            .Select(block => block.GetProperty("text").GetString())
            .ToArray();
        Assert.Contains("当前正文", persistedTexts);
        Assert.Contains("候选新增内容", persistedTexts);
    }

    [Fact]
    public async Task MemberSyncAutomaticallyMergesIndependentEditsAndKeepsTheSubmittedCandidate()
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = NextVersion(baseVersion, 1, 2, "当前端新增正文");
        var currentRequest = new BeginNoteMemberSyncRequest(current.Request.VersionId,
            baseVersion.Request.VersionId, current.Request.InputJson, current.Request.ManifestJson);
        var currentUpload = await store.BeginMemberSyncAsync(_user, current.Request.NoteId, currentRequest);
        await UploadPart(store, current, 0, 0);
        await UploadPart(store, current, 1, 0);
        Assert.True((await store.CompleteMemberSyncAsync(_user, currentUpload.VersionId)).IsCurrent);
        var currentVersionBeforeMerge = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        Assert.Contains("当前端新增正文", ReadMarkdownTexts(currentVersionBeforeMerge.InputJson));

        var candidate = RelabelPhotoBlockAndAppendMarkdown(
            NextVersion(baseVersion, 2, 2, ReadMarkdownText(baseVersion)), "离线端独立新增");
        var candidateRequest = new BeginNoteMemberSyncRequest(candidate.Request.VersionId,
            baseVersion.Request.VersionId, candidate.Request.InputJson, candidate.Request.ManifestJson);
        var candidateUpload = await store.BeginMemberSyncAsync(_user, candidate.Request.NoteId, candidateRequest);
        var photo = Assert.Single(candidateUpload.Files.Where(file => file.Kind == "Photo"));
        Assert.Equal(photo.PartCount, photo.UploadedParts.Count);
        Assert.All(candidateUpload.Files.Skip(2), file =>
            Assert.Equal(file.PartCount, file.UploadedParts.Count));
        await UploadAll(store, candidate);
        var merged = await store.CompleteMemberSyncAsync(_user, candidateUpload.VersionId);
        var replayed = await Store().CompleteMemberSyncAsync(_user, candidateUpload.VersionId);

        Assert.Equal("Uploaded", merged.Phase);
        Assert.False(merged.HasConflict);
        Assert.Empty(merged.Conflicts);
        Assert.False(merged.IsCurrent);
        Assert.Equal(candidate.Request.VersionId, merged.VersionId);
        Assert.NotEqual(candidate.Request.VersionId, merged.MergedVersionId);
        Assert.Equal(merged.MergedVersionId, replayed.MergedVersionId);
        var currentVersion = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        Assert.Equal(merged.MergedVersionId, currentVersion.Upload.VersionId);
        var mergedTexts = ReadMarkdownTexts(currentVersion.InputJson);
        Assert.Contains("当前端新增正文", mergedTexts);
        Assert.Contains("离线端独立新增", mergedTexts);
        Assert.Equal("Uploaded", (await store.GetForMcpAsync(_user, candidate.Request.VersionId)).Upload.Phase);
    }

    [Fact]
    public async Task MemberSyncThreeWayMergesUnknownRootAndNoteProperties()
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = WithUnknownProperties(baseVersion,
            "serverRootExtension", "服务器扩展", "serverNoteExtension", "服务器笔记扩展");
        var currentRequest = new BeginNoteMemberSyncRequest(current.Request.VersionId,
            baseVersion.Request.VersionId, current.Request.InputJson, current.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, current.Request.NoteId, currentRequest);
        await UploadAll(store, current);
        await store.CompleteMemberSyncAsync(_user, current.Request.VersionId);

        var candidate = WithUnknownProperties(baseVersion,
            "offlineRootExtension", "离线扩展", "offlineNoteExtension", "离线笔记扩展");
        var candidateRequest = new BeginNoteMemberSyncRequest(candidate.Request.VersionId,
            baseVersion.Request.VersionId, candidate.Request.InputJson, candidate.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, candidate.Request.NoteId, candidateRequest);
        await UploadAll(store, candidate);
        var submitted = await store.CompleteMemberSyncAsync(_user, candidate.Request.VersionId);

        Assert.Equal("Uploaded", submitted.Phase);
        Assert.False(submitted.HasConflict);
        var merged = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        using var input = JsonDocument.Parse(merged.InputJson);
        Assert.Equal("服务器扩展", input.RootElement.GetProperty("serverRootExtension").GetString());
        Assert.Equal("离线扩展", input.RootElement.GetProperty("offlineRootExtension").GetString());
        Assert.Equal("服务器笔记扩展",
            input.RootElement.GetProperty("note").GetProperty("serverNoteExtension").GetString());
        Assert.Equal("离线笔记扩展",
            input.RootElement.GetProperty("note").GetProperty("offlineNoteExtension").GetString());
    }

    [Fact]
    public async Task MemberSyncReportsUnknownRootAndNotePropertyConflictsWithoutDroppingCandidate()
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = WithUnknownProperties(baseVersion,
            "sharedRootExtension", "服务器扩展", "sharedNoteExtension", "服务器笔记扩展");
        var currentRequest = new BeginNoteMemberSyncRequest(current.Request.VersionId,
            baseVersion.Request.VersionId, current.Request.InputJson, current.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, current.Request.NoteId, currentRequest);
        await UploadAll(store, current);
        await store.CompleteMemberSyncAsync(_user, current.Request.VersionId);

        var candidate = WithUnknownProperties(baseVersion,
            "sharedRootExtension", "离线扩展", "sharedNoteExtension", "离线笔记扩展");
        var candidateRequest = new BeginNoteMemberSyncRequest(candidate.Request.VersionId,
            baseVersion.Request.VersionId, candidate.Request.InputJson, candidate.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, candidate.Request.NoteId, candidateRequest);
        await UploadAll(store, candidate);
        var submitted = await store.CompleteMemberSyncAsync(_user, candidate.Request.VersionId);

        Assert.Equal("Conflict", submitted.Phase);
        Assert.True(submitted.HasConflict);
        Assert.Contains(submitted.Conflicts, conflict => conflict.MemberId == "$root:sharedRootExtension");
        Assert.Contains(submitted.Conflicts, conflict => conflict.MemberId == "sharedNoteExtension");
        var mergedHeadVersionId = submitted.MergedVersionId
            ?? throw new InvalidOperationException("Compatible current members were not retained in a merged head");
        Assert.Equal(mergedHeadVersionId,
            (await store.GetCurrentAsync(_user, baseVersion.Request.NoteId)).Upload.VersionId);
        using var candidateInput = JsonDocument.Parse(
            (await store.GetForReadOnlyAsync(_user, candidate.Request.VersionId)).InputJson);
        Assert.Equal("离线扩展",
            candidateInput.RootElement.GetProperty("sharedRootExtension").GetString());
        Assert.Equal("离线笔记扩展",
            candidateInput.RootElement.GetProperty("note").GetProperty("sharedNoteExtension").GetString());
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task ConflictResolutionSelectsEitherSideOfPhotoDeleteVersusEdit(bool useCandidate,
        int expectedPhotoCount)
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var photoBlockId = ReadBlockId(baseVersion, "photo");
        var current = ReplacePhotoDisplay(
            NextVersion(baseVersion, 1, 2, "服务器正文"), PhotoBytes().Concat(new byte[] { 0x31 }).ToArray());
        await store.BeginAsync(_user, current.Request);
        await UploadAll(store, current);
        await store.CompleteAsync(_user, current.Request.VersionId);

        var candidate = RemovePhotoBlock(NextVersion(baseVersion, 2, 2, "设备正文"));
        var candidateRequest = new BeginNoteMemberSyncRequest(candidate.Request.VersionId,
            baseVersion.Request.VersionId, candidate.Request.InputJson, candidate.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, candidate.Request.NoteId, candidateRequest);
        await UploadAll(store, candidate);
        var conflict = await store.CompleteMemberSyncAsync(_user, candidate.Request.VersionId);
        Assert.Contains(conflict.Conflicts, item => item.MemberId == photoBlockId && item.Kind == "photo");
        var currentHeadVersionId =
            (await store.GetCurrentAsync(_user, baseVersion.Request.NoteId)).Upload.VersionId;

        var operationId = Guid.NewGuid();
        var resolutions = new[] { new NativeNoteMemberResolutionRequest(photoBlockId, useCandidate) };
        var resolved = await store.ResolveConflictAsync(_user, candidate.Request.VersionId,
            currentHeadVersionId, operationId: operationId, memberResolutions: resolutions);
        var merged = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        using var input = JsonDocument.Parse(merged.InputJson);
        var photos = input.RootElement.GetProperty("note").GetProperty("blocks").EnumerateArray()
            .Where(block => block.GetProperty("kind").GetString() == "photo").ToArray();
        Assert.Equal(expectedPhotoCount, photos.Length);
        if (expectedPhotoCount == 1)
        {
            using var currentInput = JsonDocument.Parse(current.Request.InputJson);
            var currentPhotoAssetId = currentInput.RootElement.GetProperty("note").GetProperty("blocks")
                .EnumerateArray().Single(block => block.GetProperty("kind").GetString() == "photo")
                .GetProperty("assetId").GetString();
            Assert.Equal(currentPhotoAssetId, photos[0].GetProperty("assetId").GetString());
        }

        var replay = await Store().ResolveConflictAsync(_user, candidate.Request.VersionId,
            currentHeadVersionId, operationId: operationId, memberResolutions: resolutions);
        Assert.Equal(JsonSerializer.Serialize(resolved, Json), JsonSerializer.Serialize(replay, Json));
        await Error(40901, () => store.ResolveConflictAsync(_user, candidate.Request.VersionId,
            current.Request.VersionId, operationId: operationId,
            memberResolutions: [new(photoBlockId, !useCandidate)]));
        Assert.Equal(merged.Upload.VersionId,
            (await store.GetCurrentAsync(_user, baseVersion.Request.NoteId)).Upload.VersionId);
    }

    [Fact]
    public async Task MemberSyncCombinesServerDeletionWithOfflineReorderOfRemainingBlocks()
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var inkBlockId = ReadBlockId(baseVersion, "ink");
        var serverVersion = RewriteBlocks(baseVersion, blocks =>
        {
            var ink = blocks.Single(block => BlockKind(block) == "ink");
            blocks.Remove(ink);
        }, inkBlockId);
        var serverRequest = new BeginNoteMemberSyncRequest(serverVersion.Request.VersionId,
            baseVersion.Request.VersionId, serverVersion.Request.InputJson, serverVersion.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, baseVersion.Request.NoteId, serverRequest);
        await UploadAll(store, serverVersion);
        Assert.True((await store.CompleteMemberSyncAsync(_user, serverVersion.Request.VersionId)).IsCurrent);

        var offlineVersion = RewriteBlocks(baseVersion, blocks =>
        {
            var photo = blocks.Single(block => BlockKind(block) == "photo");
            blocks.Remove(photo);
            blocks.Insert(0, photo);
        });
        var offlineRequest = new BeginNoteMemberSyncRequest(offlineVersion.Request.VersionId,
            baseVersion.Request.VersionId, offlineVersion.Request.InputJson, offlineVersion.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, baseVersion.Request.NoteId, offlineRequest);
        await UploadAll(store, offlineVersion);
        var submitted = await store.CompleteMemberSyncAsync(_user, offlineVersion.Request.VersionId);

        Assert.Equal("Uploaded", submitted.Phase);
        Assert.False(submitted.HasConflict);
        Assert.Empty(submitted.Conflicts);
        Assert.NotEqual(offlineVersion.Request.VersionId, submitted.MergedVersionId);
        var current = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        using var document = JsonDocument.Parse(current.InputJson);
        var blocksInOrder = document.RootElement.GetProperty("note").GetProperty("blocks")
            .EnumerateArray().ToArray();
        Assert.Equal(new[] { "photo", "markdown" },
            blocksInOrder.Select(block => block.GetProperty("kind").GetString()).Take(2));
        Assert.DoesNotContain(blocksInOrder, block => block.GetProperty("id").GetString() == inkBlockId);
        Assert.Equal(offlineVersion.Request.InputJson,
            (await store.GetForReadOnlyAsync(_user, offlineVersion.Request.VersionId)).InputJson);
    }

    [Fact]
    public async Task MemberSyncReportsSameBlockConflictWhileMergingIndependentEditsAndPreservesBothSides()
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var cloud = NextVersion(baseVersion, 1, 2, "服务器修改了同一段");
        var cloudRequest = new BeginNoteMemberSyncRequest(cloud.Request.VersionId,
            baseVersion.Request.VersionId, cloud.Request.InputJson, cloud.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, baseVersion.Request.NoteId, cloudRequest);
        await UploadAll(store, cloud);
        await store.CompleteMemberSyncAsync(_user, cloud.Request.VersionId);

        var offline = RelabelPhotoBlockAndAppendMarkdown(
            NextVersion(baseVersion, 2, 2, "离线修改了同一段"), "离线新增的兼容内容");
        var offlineRequest = new BeginNoteMemberSyncRequest(offline.Request.VersionId,
            baseVersion.Request.VersionId, offline.Request.InputJson, offline.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, baseVersion.Request.NoteId, offlineRequest);
        await UploadAll(store, offline);
        var submitted = await store.CompleteMemberSyncAsync(_user, offline.Request.VersionId);

        Assert.Equal("Conflict", submitted.Phase);
        Assert.True(submitted.HasConflict);
        Assert.NotNull(submitted.MergedVersionId);
        var conflict = Assert.Single(submitted.Conflicts);
        Assert.Equal(ReadBlockId(baseVersion, "markdown"), conflict.MemberId);
        Assert.Equal("markdown", conflict.Kind);
        var autoMerged = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        Assert.Equal(submitted.MergedVersionId, autoMerged.Upload.VersionId);
        var autoMergedTexts = ReadMarkdownTexts(autoMerged.InputJson);
        Assert.Contains("服务器修改了同一段", autoMergedTexts);
        Assert.Contains("离线新增的兼容内容", autoMergedTexts);
        var candidateBeforeResolve = await store.GetForReadOnlyAsync(_user, offline.Request.VersionId);
        Assert.Contains("离线修改了同一段", ReadMarkdownTexts(candidateBeforeResolve.InputJson));
        await Error(40901, () => store.PromoteAsync(_user, offline.Request.VersionId,
            submitted.MergedVersionId));
        Assert.Equal(submitted.MergedVersionId,
            (await store.GetCurrentAsync(_user, baseVersion.Request.NoteId)).Upload.VersionId);

        var operationId = Guid.NewGuid();
        var resolved = await store.ResolveConflictAsync(_user, offline.Request.VersionId,
            submitted.MergedVersionId!.Value, operationId: operationId);
        Assert.False(resolved.HasConflict);
        Assert.Empty(resolved.Conflicts);
        Assert.Equal(submitted.MergedVersionId, resolved.MergedVersionId);
        var finalCurrent = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        var finalTexts = ReadMarkdownTexts(finalCurrent.InputJson);
        Assert.Contains("服务器修改了同一段", finalTexts);
        Assert.Contains("离线新增的兼容内容", finalTexts);
        Assert.DoesNotContain("离线修改了同一段", finalTexts);
        Assert.Equal(candidateBeforeResolve.InputJson,
            (await store.GetForReadOnlyAsync(_user, offline.Request.VersionId)).InputJson);
        var replay = await Store().ResolveConflictAsync(_user, offline.Request.VersionId,
            submitted.MergedVersionId.Value, operationId: operationId);
        Assert.Equal(JsonSerializer.Serialize(resolved, Json), JsonSerializer.Serialize(replay, Json));
        await Error(40901, () => store.ResolveConflictAsync(_user, offline.Request.VersionId,
            baseVersion.Request.VersionId, operationId: operationId));
        await Error(40901, () => store.PromoteAsync(_user, offline.Request.VersionId,
            submitted.MergedVersionId, operationId: Guid.NewGuid()));
        Assert.Equal(submitted.MergedVersionId,
            (await store.GetCurrentAsync(_user, baseVersion.Request.NoteId)).Upload.VersionId);
    }

    [Fact]
    public async Task OfflineNewNoteWithAnExistingSameIdentityIsReportedAsConflictAndBothDraftsRemainReadable()
    {
        var noteId = Guid.NewGuid();
        var cloud = Fixture.Create(noteId: noteId);
        var offline = Fixture.Create(noteId: noteId);
        var store = Store();
        await store.BeginAsync(_user, cloud.Request);
        await UploadAll(store, cloud);
        await store.CompleteAsync(_user, cloud.Request.VersionId);

        var request = new BeginNoteMemberSyncRequest(offline.Request.VersionId, null,
            offline.Request.InputJson, offline.Request.ManifestJson);
        await store.BeginMemberSyncAsync(_user, noteId, request);
        await UploadAll(store, offline);
        var submitted = await store.CompleteMemberSyncAsync(_user, offline.Request.VersionId);

        Assert.Equal("Conflict", submitted.Phase);
        Assert.True(submitted.HasConflict);
        Assert.Contains(submitted.Conflicts, conflict => conflict.MemberId == "$note");
        Assert.Equal(cloud.Request.VersionId, (await store.GetCurrentAsync(_user, noteId)).Upload.VersionId);
        var cloudBundleBeforeResolve = await BundleAsync(store, cloud.Request.VersionId);
        var offlineBundleBeforeResolve = await BundleAsync(store, offline.Request.VersionId);
        Assert.NotEmpty(cloudBundleBeforeResolve);
        Assert.NotEmpty(offlineBundleBeforeResolve);
        await AssertMaterialsReadable(cloud);
        await AssertMaterialsReadable(offline);

        var confirmed = await store.ResolveConflictAsync(_user, offline.Request.VersionId,
            cloud.Request.VersionId);
        Assert.Equal(cloud.Request.VersionId, confirmed.MergedVersionId);
        Assert.Equal("Uploaded",
            (await store.GetForReadOnlyAsync(_user, offline.Request.VersionId)).Upload.Phase);
        Assert.Equal(cloud.Request.VersionId, (await store.GetCurrentAsync(_user, noteId)).Upload.VersionId);
        Assert.Equal(cloudBundleBeforeResolve, await BundleAsync(store, cloud.Request.VersionId));
        Assert.Equal(offlineBundleBeforeResolve, await BundleAsync(store, offline.Request.VersionId));
        await AssertMaterialsReadable(cloud);
        await AssertMaterialsReadable(offline);

        async Task AssertMaterialsReadable(Fixture fixture)
        {
            var read = await store.GetForReadOnlyAsync(_user, fixture.Request.VersionId);
            Assert.Equal(fixture.Request.InputJson, read.InputJson);
            Assert.Equal(fixture.Request.ManifestJson, read.ManifestJson);
            Assert.Equal(fixture.Content.Count, read.Upload.Files.Count);
            for (var index = 0; index < fixture.Content.Count; index++)
            {
                using var output = new MemoryStream();
                await store.ReadFileAsync(_user, fixture.Request.VersionId, index, output);
                Assert.Equal(fixture.Content[index], output.ToArray());
            }
        }
    }


    [Fact]
    public async Task ConfirmingCompatibleCandidateReusesPhotoOriginalsFromCurrentAndCandidateVersions()
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var currentOriginal = PhotoBytes().Concat(new byte[] { 0x11 }).ToArray();
        var current = WithPhotoOriginal(
            NextVersion(baseVersion, 1, 2, "当前正文"), currentOriginal);
        await store.BeginAsync(_user, current.Request);
        await UploadAll(store, current);
        await store.CompleteAsync(_user, current.Request.VersionId);

        var candidateDisplay = PhotoBytes().Concat(new byte[] { 0x22 }).ToArray();
        var candidateOriginal = PhotoBytes().Concat(new byte[] { 0x33 }).ToArray();
        var candidate = AddMaterialOnlyPhotoWithOriginal(
            NextVersion(baseVersion, 2, 2, "基础正文"), candidateDisplay, candidateOriginal);
        await store.BeginAsync(_user, candidate.Request);
        await UploadAll(store, candidate);
        var conflict = await store.CompleteAsync(_user, candidate.Request.VersionId);
        Assert.Equal("Conflict", conflict.Phase);
        Assert.Equal(current.Request.VersionId, conflict.CurrentVersionId);

        await store.ResolveConflictAsync(_user, candidate.Request.VersionId,
            current.Request.VersionId);

        var merged = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        using var mergedInput = JsonDocument.Parse(merged.InputJson);
        var photos = mergedInput.RootElement.GetProperty("note").GetProperty("blocks")
            .EnumerateArray().Where(block => block.GetProperty("kind").GetString() == "photo")
            .ToArray();
        Assert.Equal(2, photos.Length);

        using var currentInput = JsonDocument.Parse(current.Request.InputJson);
        var currentPhoto = currentInput.RootElement.GetProperty("note").GetProperty("blocks")
            .EnumerateArray().Single(block => block.GetProperty("kind").GetString() == "photo");
        using var candidateInput = JsonDocument.Parse(candidate.Request.InputJson);
        var candidatePhoto = candidateInput.RootElement.GetProperty("note").GetProperty("blocks")
            .EnumerateArray().Single(block => block.GetProperty("kind").GetString() == "photo" &&
                block.TryGetProperty("placement", out var placement) &&
                placement.GetString() == "materialOnly");

        var currentOriginalPath = OriginalPhotoPath(currentPhoto);
        var candidateOriginalPath = OriginalPhotoPath(candidatePhoto);
        var candidatePhotoPath = $"assets/{candidatePhoto.GetProperty("assetId").GetString()}.png";
        using var mergedManifest = JsonDocument.Parse(merged.ManifestJson);
        var originalFiles = mergedManifest.RootElement.GetProperty("files").EnumerateArray()
            .Where(file => file.GetProperty("kind").GetString() == "PhotoOriginal")
            .ToArray();
        Assert.Equal(2, originalFiles.Length);
        Assert.Contains(originalFiles, file => file.GetProperty("path").GetString() == currentOriginalPath &&
            file.GetProperty("blockId").GetString() == currentPhoto.GetProperty("id").GetString());
        Assert.Contains(originalFiles, file => file.GetProperty("path").GetString() == candidateOriginalPath &&
            file.GetProperty("blockId").GetString() == candidatePhoto.GetProperty("id").GetString());

        await AssertMaterialBytesAsync(currentOriginalPath, currentOriginal);
        await AssertMaterialBytesAsync(candidateOriginalPath, candidateOriginal);
        await AssertMaterialBytesAsync(candidatePhotoPath, candidateDisplay);

        async Task AssertMaterialBytesAsync(string path, byte[] expected)
        {
            var file = merged.Upload.Files.Single(item => item.Path == path);
            using var output = new MemoryStream();
            await store.ReadFileAsync(_user, merged.Upload.VersionId, file.Index, output);
            Assert.Equal(expected, output.ToArray());
        }
    }

    [Fact]
    public async Task ConfirmingCompatibleCandidateSharesCopiedPhotoAndOriginalFilesAcrossBodyBlocks()
    {
        var baseVersion = WithPhotoOriginal(Fixture.Create(), PhotoBytes());
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = NextVersion(baseVersion, 1, 2, "当前正文");
        await store.BeginAsync(_user, current.Request);
        await UploadAll(store, current);
        await store.CompleteAsync(_user, current.Request.VersionId);

        var candidate = CopyPhotoBlock(NextVersion(baseVersion, 2, 2, "基础正文"));
        await store.BeginAsync(_user, candidate.Request);
        await UploadAll(store, candidate);
        var conflict = await store.CompleteAsync(_user, candidate.Request.VersionId);
        Assert.Equal("Conflict", conflict.Phase);

        await store.ResolveConflictAsync(_user, candidate.Request.VersionId, current.Request.VersionId);

        var merged = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        using var input = JsonDocument.Parse(merged.InputJson);
        var photos = input.RootElement.GetProperty("note").GetProperty("blocks").EnumerateArray()
            .Where(block => block.GetProperty("kind").GetString() == "photo").ToArray();
        Assert.Equal(2, photos.Length);
        Assert.Equal(photos[0].GetProperty("assetId").GetString(), photos[1].GetProperty("assetId").GetString());
        Assert.Equal(photos[0].GetProperty("originalAssetId").GetString(),
            photos[1].GetProperty("originalAssetId").GetString());

        using var manifest = JsonDocument.Parse(merged.ManifestJson);
        var files = manifest.RootElement.GetProperty("files").EnumerateArray().ToArray();
        var display = Assert.Single(files.Where(file => file.GetProperty("kind").GetString() == "Photo"));
        var original = Assert.Single(files.Where(file => file.GetProperty("kind").GetString() == "PhotoOriginal"));
        Assert.Null(display.GetProperty("blockId").GetString());
        Assert.Null(original.GetProperty("blockId").GetString());

        var displayFile = merged.Upload.Files.Single(file => file.Path == PhotoPath(baseVersion));
        using var displayBytes = new MemoryStream();
        await store.ReadFileAsync(_user, merged.Upload.VersionId, displayFile.Index, displayBytes);
        Assert.Equal(baseVersion.Content[2], displayBytes.ToArray());

        var originalPath = OriginalPhotoPath(photos[0]);
        var originalFile = merged.Upload.Files.Single(file => file.Path == originalPath);
        using var originalBytes = new MemoryStream();
        await store.ReadFileAsync(_user, merged.Upload.VersionId, originalFile.Index, originalBytes);
        using var baseManifest = JsonDocument.Parse(baseVersion.Request.ManifestJson);
        var originalSourceIndex = baseManifest.RootElement.GetProperty("files")
            .EnumerateArray()
            .Select((file, index) => (file, index))
            .Single(item => item.file.GetProperty("path").GetString() == originalPath)
            .index;
        Assert.Equal(baseVersion.Content[originalSourceIndex], originalBytes.ToArray());
    }

    [Fact]
    public async Task ConfirmingCompatibleCandidatePreservesUnavailableInkPreviewWithoutCreatingPreviewFile()
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = NextVersion(baseVersion, 1, 2, "当前正文");
        await store.BeginAsync(_user, current.Request);
        await UploadAll(store, current);
        await store.CompleteAsync(_user, current.Request.VersionId);

        var candidate = MarkInkPreviewUnavailable(
            RelabelPhotoBlockAndAppendMarkdown(NextVersion(baseVersion, 2, 2, "基础正文"), "候选新增内容"));
        await store.BeginAsync(_user, candidate.Request);
        await UploadAll(store, candidate);
        var conflict = await store.CompleteAsync(_user, candidate.Request.VersionId);
        Assert.Equal("Conflict", conflict.Phase);

        await store.ResolveConflictAsync(_user, candidate.Request.VersionId, current.Request.VersionId);

        var merged = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        using var input = JsonDocument.Parse(merged.InputJson);
        var ink = input.RootElement.GetProperty("note").GetProperty("blocks")
            .EnumerateArray().Single(block => block.GetProperty("kind").GetString() == "ink");
        Assert.True(ink.GetProperty("previewUnavailable").GetBoolean());

        using var manifest = JsonDocument.Parse(merged.ManifestJson);
        Assert.DoesNotContain(manifest.RootElement.GetProperty("files").EnumerateArray(),
            file => file.GetProperty("kind").GetString() == "InkPreview");
        var markdownFile = merged.Upload.Files.Single(file => file.Kind == "Markdown");
        using var markdownBytes = new MemoryStream();
        await store.ReadFileAsync(_user, merged.Upload.VersionId, markdownFile.Index, markdownBytes);
        Assert.Contains("手写卡片预览暂不可用（可编辑原稿保存在 note.json 中）",
            Encoding.UTF8.GetString(markdownBytes.ToArray()));
    }

    [Fact]
    public async Task ConfirmingCompatibleCandidateKeepsCurrentAudioBlockAndRecordingFiles()
    {
        var baseVersion = Fixture.Create();
        var recordingId = RecordingId(baseVersion);
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = AddAudioBlock(NextVersion(baseVersion, 1, 2, "## 研究方法\n\n保留全部课堂材料。"), recordingId);
        await store.BeginAsync(_user, current.Request);
        await UploadAll(store, current);
        await store.CompleteAsync(_user, current.Request.VersionId);

        var candidate = NextVersion(baseVersion, 2, 2, "候选正文");
        await store.BeginAsync(_user, candidate.Request);
        await UploadAll(store, candidate);
        var conflict = await store.CompleteAsync(_user, candidate.Request.VersionId);
        Assert.Equal("Conflict", conflict.Phase);

        await store.ResolveConflictAsync(_user, candidate.Request.VersionId, current.Request.VersionId);

        var merged = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        using var input = JsonDocument.Parse(merged.InputJson);
        var audio = Assert.Single(input.RootElement.GetProperty("note").GetProperty("blocks")
            .EnumerateArray().Where(block => block.GetProperty("kind").GetString() == "audio"));
        Assert.Equal(recordingId, Guid.Parse(audio.GetProperty("recordingId").GetString()!));
        Assert.Contains("候选正文", input.RootElement.GetProperty("note").GetProperty("blocks")
            .EnumerateArray().Where(block => block.GetProperty("kind").GetString() == "markdown")
            .Select(block => block.GetProperty("text").GetString()));
        Assert.Single(input.RootElement.GetProperty("recordings").EnumerateArray());

        using var manifest = JsonDocument.Parse(merged.ManifestJson);
        var recordingFiles = manifest.RootElement.GetProperty("files").EnumerateArray()
            .Where(file => file.TryGetProperty("recordingId", out var id) &&
                id.GetString() == recordingId.ToString("D"))
            .ToArray();
        Assert.Equal(2, recordingFiles.Length);
        var markdownFile = merged.Upload.Files.Single(file => file.Kind == "Markdown");
        using var markdown = new MemoryStream();
        await store.ReadFileAsync(_user, merged.Upload.VersionId, markdownFile.Index, markdown);
        Assert.Contains($"<!-- audio-block:{audio.GetProperty("id").GetString()}:{recordingId:D} -->",
            Encoding.UTF8.GetString(markdown.ToArray()));

        var currentVersion = await store.GetAsync(_user, current.Request.VersionId);
        foreach (var source in currentVersion.Upload.Files.Where(file =>
                     file.Kind == "AudioChunk"))
        {
            var target = merged.Upload.Files.Single(file => file.Path == source.Path);
            using var sourceBytes = new MemoryStream();
            using var targetBytes = new MemoryStream();
            await store.ReadFileAsync(_user, current.Request.VersionId, source.Index, sourceBytes);
            await store.ReadFileAsync(_user, merged.Upload.VersionId, target.Index, targetBytes);
            Assert.Equal(sourceBytes.ToArray(), targetBytes.ToArray());
        }
        var recordingManifest = Assert.Single(merged.Upload.Files.Where(file =>
            file.Kind == "RecordingManifest"));
        using var recordingManifestBytes = new MemoryStream();
        await store.ReadFileAsync(_user, merged.Upload.VersionId, recordingManifest.Index,
            recordingManifestBytes);
        var mergedRecordingJson = Assert.Single(input.RootElement.GetProperty("recordings")
            .EnumerateArray()).GetRawText();
        Assert.Equal(mergedRecordingJson, Encoding.UTF8.GetString(recordingManifestBytes.ToArray()));
    }

    [Fact]
    public async Task ConfirmingCompatibleCandidatePreservesLegacyRecordingsWithoutAudioBlock()
    {
        var baseVersion = Fixture.Create();
        var recordingId = RecordingId(baseVersion);
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = NextVersion(baseVersion, 1, 2, "当前正文");
        await store.BeginAsync(_user, current.Request);
        await UploadAll(store, current);
        await store.CompleteAsync(_user, current.Request.VersionId);

        var candidate = NextVersion(baseVersion, 2, 2, "候选正文");
        await store.BeginAsync(_user, candidate.Request);
        await UploadAll(store, candidate);
        var conflict = await store.CompleteAsync(_user, candidate.Request.VersionId);
        Assert.Equal("Conflict", conflict.Phase);

        await store.ResolveConflictAsync(_user, candidate.Request.VersionId, current.Request.VersionId);

        var merged = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        using var input = JsonDocument.Parse(merged.InputJson);
        Assert.Contains(input.RootElement.GetProperty("recordings").EnumerateArray(), recording =>
            recording.GetProperty("id").GetString() == recordingId.ToString("D"));

        using var manifest = JsonDocument.Parse(merged.ManifestJson);
        var recordingFiles = manifest.RootElement.GetProperty("files").EnumerateArray()
            .Where(file => file.TryGetProperty("recordingId", out var id) &&
                id.GetString() == recordingId.ToString("D"))
            .ToArray();
        Assert.Equal(2, recordingFiles.Length);
        Assert.Equal(2, merged.Upload.Files.Count(file =>
            file.Kind is "RecordingManifest" or "AudioChunk"));
    }

    [Fact]
    public async Task ConfirmingCompatibleCandidateAddsNewAudioBlockRecordingManifestAndChunks()
    {
        var baseVersion = Fixture.Create(recordingSamples: Array.Empty<int>());
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = NextVersion(baseVersion, 1, 2, "当前正文");
        await store.BeginAsync(_user, current.Request);
        await UploadAll(store, current);
        await store.CompleteAsync(_user, current.Request.VersionId);

        var recordingId = Guid.NewGuid();
        var candidate = AddRecordingAndAudioBlock(
            NextVersion(baseVersion, 2, 2, "候选正文"), recordingId, 160);
        await store.BeginAsync(_user, candidate.Request);
        await UploadAll(store, candidate);
        var conflict = await store.CompleteAsync(_user, candidate.Request.VersionId);
        Assert.Equal("Conflict", conflict.Phase);

        await store.ResolveConflictAsync(_user, candidate.Request.VersionId, current.Request.VersionId);

        var merged = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        using var input = JsonDocument.Parse(merged.InputJson);
        var audio = Assert.Single(input.RootElement.GetProperty("note").GetProperty("blocks")
            .EnumerateArray().Where(block => block.GetProperty("kind").GetString() == "audio"));
        Assert.Equal(recordingId, Guid.Parse(audio.GetProperty("recordingId").GetString()!));
        var recordings = input.RootElement.GetProperty("recordings").EnumerateArray().ToArray();
        Assert.Single(recordings);
        Assert.Equal(recordingId.ToString("D"), recordings[0].GetProperty("id").GetString());

        using var manifest = JsonDocument.Parse(merged.ManifestJson);
        var recordingFiles = manifest.RootElement.GetProperty("files").EnumerateArray()
            .Where(file => file.TryGetProperty("recordingId", out var id) &&
                id.GetString() == recordingId.ToString("D"))
            .ToArray();
        Assert.Equal(2, recordingFiles.Length);
        Assert.Equal(2, merged.Upload.Files.Count(file =>
            file.Kind is "RecordingManifest" or "AudioChunk"));
        var markdownFile = merged.Upload.Files.Single(file => file.Kind == "Markdown");
        using var markdown = new MemoryStream();
        await store.ReadFileAsync(_user, merged.Upload.VersionId, markdownFile.Index, markdown);
        Assert.Contains($"<!-- audio-block:{audio.GetProperty("id").GetString()}:{recordingId:D} -->",
            Encoding.UTF8.GetString(markdown.ToArray()));

        var candidateVersion = await store.GetAsync(_user, candidate.Request.VersionId);
        foreach (var source in candidateVersion.Upload.Files.Where(file =>
                     file.Kind is "RecordingManifest" or "AudioChunk"))
        {
            var target = merged.Upload.Files.Single(file => file.Path == source.Path);
            using var sourceBytes = new MemoryStream();
            using var targetBytes = new MemoryStream();
            await store.ReadFileAsync(_user, candidate.Request.VersionId, source.Index, sourceBytes);
            await store.ReadFileAsync(_user, merged.Upload.VersionId, target.Index, targetBytes);
            Assert.Equal(sourceBytes.ToArray(), targetBytes.ToArray());
        }
    }

    [Fact]
    public async Task RecycledNoteRejectsConflictConfirmationWithoutChangingCandidateCurrentVersionOrFiles()
    {
        var baseVersion = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, baseVersion.Request);
        await UploadAll(store, baseVersion);
        await store.CompleteAsync(_user, baseVersion.Request.VersionId);

        var current = NextVersion(baseVersion, 1, 2, "当前正文");
        await store.BeginAsync(_user, current.Request);
        await UploadAll(store, current);
        await store.CompleteAsync(_user, current.Request.VersionId);

        var candidate = NextVersion(baseVersion, 2, 2, "候选正文");
        await store.BeginAsync(_user, candidate.Request);
        await UploadAll(store, candidate);
        var conflict = await store.CompleteAsync(_user, candidate.Request.VersionId);
        Assert.Equal("Conflict", conflict.Phase);

        var recycled = await store.RecycleAsync(_user, baseVersion.Request.NoteId, null);
        Assert.Equal("Recycled", recycled.Status);
        var candidateBefore = await store.GetForMcpAsync(_user, candidate.Request.VersionId);
        var currentBefore = await store.GetForMcpAsync(_user, current.Request.VersionId);
        var versionsBefore = await store.ListNoteVersionIdsAsync(_user, baseVersion.Request.NoteId);
        Assert.Equal("Conflict", candidateBefore.Upload.Phase);
        Assert.False(candidateBefore.Upload.IsCurrent);
        Assert.Equal(current.Request.VersionId, candidateBefore.Upload.CurrentVersionId);

        await Error(40901, () => store.ResolveConflictAsync(_user, candidate.Request.VersionId,
            current.Request.VersionId));

        var candidateAfter = await store.GetForMcpAsync(_user, candidate.Request.VersionId);
        var currentAfter = await store.GetForMcpAsync(_user, current.Request.VersionId);
        Assert.Equal("Recycled",
            await store.GetMcpNoteStatusAsync(_user, baseVersion.Request.NoteId));
        Assert.Equal(versionsBefore.ToArray(), (await store.ListNoteVersionIdsAsync(_user,
            baseVersion.Request.NoteId)).ToArray());
        Assert.Equal("Conflict", candidateAfter.Upload.Phase);
        Assert.True(candidateAfter.Upload.HasConflict);
        Assert.Equal(current.Request.VersionId, candidateAfter.Upload.CurrentVersionId);
        Assert.Equal(JsonSerializer.Serialize(candidateBefore, Json),
            JsonSerializer.Serialize(candidateAfter, Json));
        Assert.Equal(JsonSerializer.Serialize(currentBefore, Json),
            JsonSerializer.Serialize(currentAfter, Json));

        await store.RestoreAsync(_user, baseVersion.Request.NoteId, null);
        var currentRead = await store.GetCurrentAsync(_user, baseVersion.Request.NoteId);
        Assert.Equal(currentBefore.InputJson, currentRead.InputJson);
        var resolved = await store.ResolveConflictAsync(_user, candidate.Request.VersionId,
            current.Request.VersionId);
        Assert.Equal("Uploaded", resolved.Phase);
        Assert.False(resolved.HasConflict);
        for (var index = 0; index < candidateBefore.Upload.Files.Count; index++)
        {
            using var output = new MemoryStream();
            await store.ReadFileAsync(_user, candidate.Request.VersionId, index, output);
            Assert.Equal(candidate.Content[index], output.ToArray());
        }
    }

    [Fact]
    public async Task RecycledNoteListExposesRecycleGenerationAndRestoreRejectsStaleRevision()
    {
        var fixture = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);
        var active = await store.GetMcpSnapshotAsync(_user, fixture.Request.NoteId, 1);

        var recycled = await store.RecycleAsync(_user, fixture.Request.NoteId, active.Revision);
        var listed = await store.ListMcpNotesAsync(_user, "Recycled", 0, 50);
        var item = Assert.Single(listed.Items);

        Assert.Equal("Recycled", item.Status);
        Assert.Equal(recycled.UpdatedAt, item.RecycledAt);
        Assert.NotEqual(active.Revision, item.Revision);
        await Error(40901, () => store.RestoreAsync(
            _user, fixture.Request.NoteId, active.Revision));

        var restored = await store.RestoreAsync(_user, fixture.Request.NoteId, item.Revision);
        Assert.Equal("Active", restored.Status);
        Assert.Equal("Active", await store.GetMcpNoteStatusAsync(_user, fixture.Request.NoteId));
        var current = await store.GetCurrentAsync(_user, fixture.Request.NoteId);
        Assert.Equal(fixture.Request.VersionId, current.Upload.VersionId);
    }

    [Fact]
    public async Task AccountIsolationAppliesToReadsPartsCompletionPromotionCancellationAndDeletion()
    {
        var fixture = Fixture.Create(); var other = Guid.NewGuid();
        await Store().BeginAsync(_user, fixture.Request); await UploadAll(Store(), fixture);
        await Store().CompleteAsync(_user, fixture.Request.VersionId);
        await Error(40401, () => Store().GetAsync(other, fixture.Request.VersionId));
        await Error(40401, () => Store().CompleteAsync(other, fixture.Request.VersionId));
        await Error(40401, () => Store().PromoteAsync(other, fixture.Request.VersionId, null));
        await Error(40401, () => Store().UploadPartAsync(other, fixture.Request.VersionId, 0, 0, Hash(fixture.Content[0]), new MemoryStream(fixture.Content[0])));
        using var output = new MemoryStream();
        await Error(40401, () => Store().ReadFileAsync(other, fixture.Request.VersionId, 0, output));
        await Store().CancelAsync(other, fixture.Request.VersionId);
        await Store().DeleteNoteAsync(other, fixture.Request.NoteId);
        Assert.True((await Store().GetAsync(_user, fixture.Request.VersionId)).Upload.IsCurrent);
        Assert.Empty(await Store().ListAsync(other, fixture.Request.NoteId));
    }

    [Fact]
    public async Task ExpiredIncompleteUploadsReleaseQuotaButPublishedVersionsRemain()
    {
        var time = new MutableTime(); var store = Store(time);
        var saved = Fixture.Create(); await store.BeginAsync(_user, saved.Request); await UploadAll(store, saved);
        await store.CompleteAsync(_user, saved.Request.VersionId);
        var pending = Fixture.Create(); await store.BeginAsync(_user, pending.Request); await UploadPart(store, pending, 0, 0);
        time.Now = time.Now.AddHours(_options.UploadExpiryHours + 1);
        await Error(40401, () => store.SoftDeleteAsync(_user, pending.Request.NoteId));
        await Error(40401, () => store.GetAsync(_user, pending.Request.VersionId));
        Assert.True((await store.GetAsync(_user, saved.Request.VersionId)).Upload.IsCurrent);
        Assert.False(Directory.Exists(Path.Combine(_root, _user.ToString("D"), pending.Request.VersionId.ToString("D"))));
    }

    [Fact]
    public async Task ResultWritesAreAllowedDuringRecycleAndFencedAcrossPurgeAndRestart()
    {
        var fixture = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);
        var noteId = fixture.Request.NoteId;
        var deleted = await store.SoftDeleteAsync(_user, noteId);
        await using (await store.LockResultWriteAsync(_user, noteId, default)) { }
        await Error(40901, () => store.EnsureNoteActiveAsync(_user, noteId));

        await store.MarkPurgeStartedAsync(_user, noteId, deleted.DeletedAt);
        await Error(40901, () => Store().LockResultWriteAsync(_user, noteId, default));
        await store.PurgeDeletedAsync(_user, noteId, deleted.DeletedAt);
        Assert.True(await store.CompletePurgeAsync(_user, noteId, deleted.DeletedAt));
        var reopened = Store();
        await Error(40901, () => reopened.LockResultWriteAsync(_user, noteId, default));
        await Error(40901, () => reopened.EnsureNoteActiveAsync(_user, noteId));
        await Error(40901, () => reopened.BeginAsync(_user, fixture.Request));
        await Error(40401, () => reopened.GetCurrentAsync(_user, noteId));
        Assert.Empty((await reopened.ListMcpNotesAsync(_user, "All", 0, 50)).Items);
        await using var otherOwner = await reopened.LockActiveNoteAsync(Guid.NewGuid(), noteId, default);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RecyclePausesExpirationOfPartiallyUploadedAudioUntilManualResume(
        bool viaMcp, bool hasPublishedHead)
    {
        var time = new MutableTime();
        var store = Store(time);
        var first = Fixture.Create(audioSamples: 16_000 * 40);
        var noteId = first.Request.NoteId;
        Guid? head = null;
        if (hasPublishedHead)
        {
            await store.BeginAsync(_user, first.Request);
            await UploadAll(store, first);
            head = (await store.CompleteAsync(_user, first.Request.VersionId)).CurrentVersionId;
            Assert.Equal(first.Request.VersionId, head);
        }
        var pending = hasPublishedHead ? CloneFixture(first) : first;
        var initial = await store.BeginAsync(_user, pending.Request);
        await UploadPart(store, pending, 5, 0);
        time.Now = time.Now.AddHours(1);
        var pause = TimeSpan.FromHours(_options.UploadExpiryHours + 24);
        if (viaMcp)
            await store.RecycleAsync(_user, noteId, null);
        else
            await store.SoftDeleteAsync(_user, noteId);

        time.Now += pause;
        var reopened = Store(time);
        var item = Assert.Single((await reopened.ListMcpNotesAsync(_user, "Recycled", 0, 50)).Items);
        var deleted = Assert.Single(await reopened.ListDeletedAsync(_user));
        Assert.Equal(head, item.CurrentVersionId);
        Assert.Equal(head ?? pending.Request.VersionId, deleted.CurrentVersionId);
        Assert.Equal("研究方法", deleted.Title);
        Assert.Equal(deleted.Title, item.Title);
        Assert.Equal(deleted.DeletedAt, item.RecycledAt);
        var readOnly = await reopened.GetForReadOnlyAsync(_user, pending.Request.VersionId);
        Assert.Equal("Uploading", readOnly.Upload.Phase);
        Assert.False(readOnly.Upload.IsCurrent);
        Assert.Equal(new[] { 0 }, readOnly.Upload.Files[5].UploadedParts);
        await Error(40901, () => UploadPart(reopened, pending, 5, 1));
        if (viaMcp)
            await reopened.RestoreAsync(_user, noteId, item.Revision);
        else
            Assert.True(await reopened.RestoreSoftDeletedAsync(_user, noteId, item.RecycledAt));

        var resumed = await Store(time).BeginAsync(_user, pending.Request);
        Assert.Equal(initial.ExpiresAt + pause, resumed.ExpiresAt);
        Assert.Equal(head, resumed.CurrentVersionId);
        Assert.Equal("Uploading", resumed.Phase);
        Assert.Equal(new[] { 0 }, resumed.Files[5].UploadedParts);
        foreach (var file in resumed.Files)
        {
            foreach (var part in Enumerable.Range(0, file.PartCount).Except(file.UploadedParts))
                await UploadPart(reopened, pending, file.Index, part);
        }
        var completed = await reopened.CompleteAsync(_user, pending.Request.VersionId);
        Assert.True(completed.IsCurrent);
        using var audio = new MemoryStream();
        await reopened.ReadFileAsync(_user, pending.Request.VersionId, 5, audio);
        Assert.Equal(pending.Content[5], audio.ToArray());
        Assert.Equal(first.Request.InputJson,
            (await reopened.GetAsync(_user, first.Request.VersionId)).InputJson);
    }

    [Fact]
    public async Task FirstUploadRejectsStaleRecycleAndRestoreAndFencesPurgeAcrossRestart()
    {
        var time = new MutableTime();
        var store = Store(time);
        var fixture = Fixture.Create();
        var noteId = fixture.Request.NoteId;
        var versionId = fixture.Request.VersionId;
        await store.BeginAsync(_user, fixture.Request);
        await UploadPart(store, fixture, 0, 0);
        var parts = Path.Combine(_root, "binary", _user.ToString("D"), "note-parts", versionId.ToString("D"));
        Assert.True(Directory.Exists(parts));
        var other = Guid.NewGuid();
        await Error(40401, () => store.SoftDeleteAsync(other, noteId));
        await store.BeginAsync(other, fixture.Request);
        var original = await store.GetMcpSnapshotAsync(_user, noteId, 1);
        var first = await store.SoftDeleteAsync(_user, noteId, original.Revision, default);
        Assert.Equal(first, await store.SoftDeleteAsync(_user, noteId));
        var recycled = await store.GetMcpSnapshotAsync(_user, noteId, 1);
        Assert.Null(recycled.CurrentVersionId);
        Assert.True(await store.RestoreSoftDeletedAsync(_user, noteId, first.DeletedAt, recycled.Revision, default));
        await Error(40401, () => store.GetCurrentAsync(_user, noteId));
        await Error(40901, () => store.SoftDeleteAsync(_user, noteId, original.Revision, default));

        // The older MCP path stored just the lifecycle state. A purge must be able to
        // recover a marker for that generation, even when no version was published.
        var active = await store.GetMcpSnapshotAsync(_user, noteId, 1);
        var second = await store.RecycleAsync(_user, noteId, active.Revision);
        var deleted = Assert.Single(await Store(time).ListDeletedAsync(_user));
        Assert.True(deleted.DeletedAt > first.DeletedAt);
        Assert.Equal(versionId, deleted.CurrentVersionId);
        await Error(40901, () => store.RestoreSoftDeletedAsync(_user, noteId, first.DeletedAt));
        await Error(40901, () => store.RestoreSoftDeletedAsync(
            _user, noteId, deleted.DeletedAt, recycled.Revision, default));
        await Error(40901, () => store.MarkPurgeStartedAsync(_user, noteId, first.DeletedAt));
        await store.MarkPurgeStartedAsync(_user, noteId, deleted.DeletedAt);
        var reopened = Store(time);
        await Error(40901, () => reopened.RestoreSoftDeletedAsync(_user, noteId, deleted.DeletedAt));
        await Error(40901, () => reopened.RestoreAsync(_user, noteId, second.Revision));
        var purged = await reopened.PurgeDeletedAsync(_user, noteId, deleted.DeletedAt);
        Assert.Equal(1, purged.MaterialVersions);
        Assert.False(Directory.Exists(parts));
        Assert.Equal(deleted, await Store(time).GetDeletedAsync(_user, noteId));
        Assert.Equal(purged, await Store(time).PurgeDeletedAsync(_user, noteId, deleted.DeletedAt));
        Assert.True(await reopened.CompletePurgeAsync(_user, noteId, deleted.DeletedAt));
        Assert.Empty(await reopened.ListDeletedAsync(_user));
        await Error(40401, () => reopened.GetForReadOnlyAsync(_user, versionId));
        await Error(40901, () => reopened.BeginAsync(_user, fixture.Request));
        Assert.Equal("Uploading", (await reopened.GetAsync(other, versionId)).Upload.Phase);
    }

    [Fact]
    public async Task FirstUploadRejectsADeletionMarkerPointingToAnotherNote()
    {
        var store = Store();
        var first = Fixture.Create();
        var other = Fixture.Create();
        await store.BeginAsync(_user, first.Request);
        await store.BeginAsync(_user, other.Request);
        var noteId = first.Request.NoteId;
        var deleted = await store.SoftDeleteAsync(_user, noteId);
        Assert.Equal(first.Request.VersionId, deleted.CurrentVersionId);
        var recycled = await store.GetMcpSnapshotAsync(_user, noteId, 1);

        var path = Path.Combine(_root, _user.ToString("D"), "ledger.json");
        var ledger = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        ledger["deletedNotes"]![noteId.ToString("D")]!["currentVersionId"] = other.Request.VersionId.ToString("D");
        await File.WriteAllTextAsync(path, ledger.ToJsonString(Json));

        var reopened = Store();
        await Error(40901, () => reopened.GetDeletedAsync(_user, noteId));
        await Error(40901, () => reopened.RestoreSoftDeletedAsync(_user, noteId, deleted.DeletedAt));
        await Error(40901, () => reopened.RestoreAsync(_user, noteId, recycled.Revision));
        await Error(40901, () => reopened.MarkPurgeStartedAsync(_user, noteId, deleted.DeletedAt));
        Assert.Equal("Recycled", await reopened.GetMcpNoteStatusAsync(_user, noteId));
        Assert.Equal("Uploading", (await reopened.GetAsync(_user, other.Request.VersionId)).Upload.Phase);
    }

    [Fact]
    public async Task ConcurrentReservationsCannotExceedTheAccountQuota()
    {
        // Leave room for one recording and its legacy accounting overhead, never two recordings.
        var a = Fixture.Create(audioSamples: 16_000); var b = Fixture.Create(audioSamples: 16_000);
        var capacity = a.Content.Sum(bytes => (long)bytes.Length);
        _options.MaxVersionBytes = capacity;
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(a.Request, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length;
        var metadataBytes = Encoding.UTF8.GetByteCount(a.Request.InputJson) + Encoding.UTF8.GetByteCount(a.Request.ManifestJson);
        var bundleReservation = capacity * 2 + metadataBytes * 2 + 1_048_576 + capacity / 100 + a.Content.Count * 512;
        _options.MaxUserReservedBytes = capacity + requestBytes + 1024 + bundleReservation;
        async Task<int> Begin(Fixture value)
        {
            try { await Store().BeginAsync(_user, value.Request); return 0; }
            catch (DomainException error) { return error.ErrorCode; }
        }
        var results = await Task.WhenAll(Begin(a), Begin(b));
        Assert.Equal(new[] { 0, 41301 }, results.Order().ToArray());
    }

    [Fact]
    public async Task CancellationAndWholeNoteDeletionRemoveServerMaterialsWithoutAffectingOtherNotes()
    {
        var pending = Fixture.Create(); await Store().BeginAsync(_user, pending.Request); await UploadPart(Store(), pending, 0, 0);
        await Store().CancelAsync(_user, pending.Request.VersionId);
        await Error(40401, () => Store().GetAsync(_user, pending.Request.VersionId));
        var saved = Fixture.Create(); await Store().BeginAsync(_user, saved.Request); await UploadAll(Store(), saved);
        await Store().CompleteAsync(_user, saved.Request.VersionId);
        await Error(40901, () => Store().CancelAsync(_user, saved.Request.VersionId));
        var separate = Fixture.Create(); await Store().BeginAsync(_user, separate.Request);
        await Store().DeleteNoteAsync(_user, saved.Request.NoteId);
        await Error(40401, () => Store().GetAsync(_user, saved.Request.VersionId));
        Assert.Equal(separate.Request.VersionId, (await Store().GetAsync(_user, separate.Request.VersionId)).Upload.VersionId);
    }

    [Fact]
    public async Task OversizedWrongHashWrongLengthAndWrongIndexPartsCannotBeAcknowledged()
    {
        var fixture = Fixture.Create(); await Store().BeginAsync(_user, fixture.Request);
        var bytes = fixture.Content[0];
        await Error(40001, () => Store().UploadPartAsync(_user, fixture.Request.VersionId, 0, 0, new string('0', 64), new MemoryStream(bytes)));
        await Error(40001, () => Store().UploadPartAsync(_user, fixture.Request.VersionId, 0, 0, Hash([]), new MemoryStream()));
        await Error(40401, () => Store().UploadPartAsync(_user, fixture.Request.VersionId, -1, 0, Hash(bytes), new MemoryStream(bytes)));
        var huge = new byte[NoteMaterialUploadOptions.PartSizeBytes + 1];
        await Error(41301, () => Store().UploadPartAsync(_user, fixture.Request.VersionId, 0, 0, Hash(huge), new MemoryStream(huge)));
        Assert.Empty((await Store().GetAsync(_user, fixture.Request.VersionId)).Upload.Files[0].UploadedParts);
    }

    [Fact]
    public async Task MissingConsentIncompleteManifestChangedInputAndPathInjectionAreRejected()
    {
        var fixture = Fixture.Create();
        await Error(40001, () => Store().BeginAsync(_user, fixture.Request with { StorageConsent = false }));
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        manifest["files"]!.AsArray().RemoveAt(2);
        await Error(40001, () => Store().BeginAsync(_user, fixture.Request with { ManifestJson = manifest.ToJsonString(Json) }));
        manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        manifest["files"]![0]!["path"] = "../../outside";
        await Error(40001, () => Store().BeginAsync(_user, fixture.Request with { ManifestJson = manifest.ToJsonString(Json) }));
        await Error(40001, () => Store().BeginAsync(_user, fixture.Request with { InputJson = fixture.Request.InputJson + " " }));
        await Error(40001, () => Store().BeginAsync(_user, fixture.Request with { ManifestJson = "{\"schemaVersion\":1,\"schemaVersion\":1}" }));
    }

    [Fact]
    public async Task HashCorrectButInvalidWavCannotPublish()
    {
        var fixture = Fixture.Create();
        fixture.Content[^1][0] ^= 1;
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        manifest["files"]!.AsArray()[^1]!["sha256"] = Hash(fixture.Content[^1]);
        fixture = fixture with { Request = fixture.Request with { ManifestJson = manifest.ToJsonString(Json) } };
        await Store().BeginAsync(_user, fixture.Request); await UploadAll(Store(), fixture);
        await Error(40001, () => Store().CompleteAsync(_user, fixture.Request.VersionId));
    }

    [Fact]
    public async Task LoweringNewUploadLimitsDoesNotMakeExistingVersionsUnreadableOrUnresumable()
    {
        var fixture = Fixture.Create(); await Store().BeginAsync(_user, fixture.Request); await UploadAll(Store(), fixture);
        _options.MaxVersionBytes = 1; _options.MaxFiles = 2;
        Assert.Equal(fixture.Request.VersionId, (await Store().BeginAsync(_user, fixture.Request)).VersionId);
        Assert.True((await Store().CompleteAsync(_user, fixture.Request.VersionId)).IsCurrent);
        Assert.Equal(fixture.Request.InputJson, (await Store().GetAsync(_user, fixture.Request.VersionId)).InputJson);
        await Error(41301, () => Store().BeginAsync(_user, Fixture.Create().Request));
    }

    [Fact]
    public async Task CompletedBundleBytesAreStableAcrossWrites()
    {
        var fixture = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);

        var first = await BundleAsync(store, fixture.Request.VersionId);
        // DOS zip timestamps have two-second resolution; cross that window to prove the bytes
        // no longer depend on when the package is generated.
        await Task.Delay(TimeSpan.FromSeconds(2.2));
        var second = await BundleAsync(store, fixture.Request.VersionId);

        Assert.Equal(Hash(first), Hash(second));
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task PersistedBundleReadsBackAfterMaterialPartCollectionIsRemoved()
    {
        var fixture = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);

        var bundlePath = Path.Combine(_root, _user.ToString("D"),
            fixture.Request.VersionId.ToString("D"), "note.pimnote.zip");
        Assert.True(File.Exists(bundlePath));
        var committedBytes = await File.ReadAllBytesAsync(bundlePath);

        var binaries = new ManagedBinaryStore(Options.Create(new ManagedBinaryOptions
        { Root = Path.Combine(_root, "binary") }));
        await binaries.DeleteCollectionAsync(_user, ManagedBinaryStore.NoteParts,
            fixture.Request.VersionId);

        using var output = new MemoryStream();
        await Store().WriteBundleAsync(_user, fixture.Request.VersionId, output);
        Assert.Equal(committedBytes, output.ToArray());
    }


    [Fact]
    public async Task CompleteBundleAddsCurrentTranscriptResultsToTheFixedMaterials()
    {
        var fixture = Fixture.Create();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);

        var transcript = new NoteAsrTranscriptExportResult(
            new NoteAsrTranscriptExportDto(1, fixture.Request.NoteId, fixture.Request.VersionId,
                null, NoteAsrPlan.SampleRate, "recording-relative PCM samples", [], []),
            "# 转写\n");
        using var output = new MemoryStream();
        await store.WriteCompleteBundleAsync(_user, fixture.Request.VersionId, transcript, output);
        using var archive = new ZipArchive(new MemoryStream(output.ToArray()), ZipArchiveMode.Read);

        Assert.NotNull(archive.GetEntry("materials.json"));
        Assert.NotNull(archive.GetEntry("results/transcript.json"));
        Assert.Equal("# 转写\n", await ReadEntryAsync(archive.GetEntry("results/transcript.md")!));
        var json = await ReadEntryAsync(archive.GetEntry("results/transcript.json")!);
        Assert.Contains(fixture.Request.VersionId.ToString("D"), json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DurableDeletionIntentIsFinishedWhenTheStoreReopens()
    {
        var fixture = Fixture.Create(); await Store().BeginAsync(_user, fixture.Request); await UploadPart(Store(), fixture, 0, 0);
        var account = Path.Combine(_root, _user.ToString("D")); var ledgerPath = Path.Combine(account, "ledger.json");
        var ledger = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!.AsObject();
        ledger["versions"]!.AsObject().Remove(fixture.Request.VersionId.ToString("D"));
        ledger["deletions"]!.AsArray().Add(fixture.Request.VersionId.ToString("D"));
        await File.WriteAllTextAsync(ledgerPath, ledger.ToJsonString(Json));
        // This fixture targets the persisted intent/before-removal window; it is not a real power-loss test.
        await Error(40401, () => Store().GetAsync(_user, fixture.Request.VersionId));
        Assert.False(Directory.Exists(Path.Combine(account, fixture.Request.VersionId.ToString("D"))));
        ledger = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!.AsObject();
        Assert.Empty(ledger["deletions"]!.AsArray());
    }

    [Fact]
    public async Task HeaderPersistedBeforeLedgerPublicationRecoversTheSameParts()
    {
        var fixture = Fixture.Create(); await Store().BeginAsync(_user, fixture.Request); await UploadPart(Store(), fixture, 0, 0);
        var ledgerPath = Path.Combine(_root, _user.ToString("D"), "ledger.json");
        var ledger = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!.AsObject();
        ledger["versions"]!.AsObject().Remove(fixture.Request.VersionId.ToString("D"));
        await File.WriteAllTextAsync(ledgerPath, ledger.ToJsonString(Json));
        var resumed = await Store().BeginAsync(_user, fixture.Request);
        Assert.Equal(new[] { 0 }, resumed.Files[0].UploadedParts);
        await UploadAll(Store(), fixture);
        Assert.True((await Store().CompleteAsync(_user, fixture.Request.VersionId)).IsCurrent);
    }

    [Fact]
    public async Task Legacy_wav_material_without_a_format_field_still_slices_to_the_same_bytes()
    {
        var fixture = Fixture.Create(audioSamples: 160);
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);

        var slice = await store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5, 0, 160,
            CancellationToken.None);

        Assert.Equal(fixture.Content[5], slice);
        Assert.Equal(".wav", Path.GetExtension((await store.GetAsync(_user, fixture.Request.VersionId))
            .Upload.Files[5].Path));
    }

    [Fact]
    public async Task Wav_slicing_ignores_invalid_opus_decoder_configuration()
    {
        var fixture = Fixture.Create(audioSamples: 160);
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);
        var options = new NoteMaterialUploadOptions
        {
            StorageRoot = _root, MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024, FfmpegPath = " ",
            AudioDecodeTimeoutSeconds = 0
        };

        var slice = await Store(options: options).ReadAudioSliceAsync(_user,
            fixture.Request.VersionId, 5, 0, 160, CancellationToken.None);

        Assert.Equal(fixture.Content[5], slice);
    }

    [Fact]
    public async Task PermanentPurge_RemovesOnlyThisNotesAudioCacheAndKeepsInterruptedCleanupVisible()
    {
        var fixture = OpusFixture();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);
        var noteId = fixture.Request.NoteId;
        var cacheRoot = Directory.CreateDirectory(Path.Combine(_root, "audio-cache")).FullName;
        var pcm = Path.Combine(cacheRoot, Hash(fixture.Content[5]) + "-1600.pcm");
        var otherPcm = Path.Combine(cacheRoot, Hash("other audio"u8.ToArray()) + "-1600.pcm");
        await File.WriteAllBytesAsync(pcm, new byte[3200]);
        await File.WriteAllBytesAsync(otherPcm, new byte[3200]);

        var deleted = await store.SoftDeleteAsync(_user, noteId);
        Assert.True(File.Exists(pcm));
        await Error(40901, () => store.CompletePurgeAsync(_user, noteId, deleted.DeletedAt));
        await store.PurgeDeletedAsync(_user, noteId, deleted.DeletedAt);
        Assert.False(File.Exists(pcm));
        Assert.True(File.Exists(otherPcm));

        var reopened = Store();
        var pending = Assert.Single((await reopened.ListMcpNotesAsync(_user, "Recycled", 0, 50)).Items);
        Assert.Equal(noteId, pending.NoteId);
        Assert.Equal(deleted.DeletedAt, pending.RecycledAt);
        Assert.Null(pending.CurrentVersionId);
        await Error(40901, () => reopened.RestoreAsync(_user, noteId, pending.Revision));
        Assert.True(await reopened.CompletePurgeAsync(_user, noteId, deleted.DeletedAt));
        Assert.Empty((await reopened.ListMcpNotesAsync(_user, "All", 0, 50)).Items);
        await Error(40401, () => reopened.GetCurrentAsync(_user, noteId));
    }

    [Fact]
    public async Task Opus_upload_and_download_keep_the_original_ogg_container()
    {
        var fixture = OpusFixture();
        var store = Store();
        var begun = await store.BeginAsync(_user, fixture.Request);
        Assert.EndsWith(".opus", begun.Files[5].Path);
        await UploadAll(store, fixture);

        var completed = await store.CompleteAsync(_user, fixture.Request.VersionId);
        Assert.Equal("Uploaded", completed.Phase);
        Assert.True(completed.IsCurrent);

        using var output = new MemoryStream();
        await store.ReadFileAsync(_user, fixture.Request.VersionId, 5, output);
        Assert.Equal(fixture.Content[5], output.ToArray());
    }

    [Fact]
    public async Task Opus_clone_preserves_the_original_container_and_rejects_a_wav_relabel()
    {
        var original = OpusFixture();
        var store = Store();
        await store.BeginAsync(_user, original.Request);
        await UploadAll(store, original);
        await store.CompleteAsync(_user, original.Request.VersionId);
        var next = CloneFixture(original);

        var cloned = await store.CloneAsync(_user, original.Request.VersionId,
            new CloneNoteMaterialVersionRequest(original.Request.VersionId, next.Request));
        Assert.EndsWith(".opus", cloned.Files[5].Path);
        Assert.Equal(cloned.Files[5].PartCount, cloned.Files[5].UploadedParts.Count);
        await UploadPart(store, next, 0, 0);
        await UploadPart(store, next, 1, 0);
        Assert.True((await store.CompleteAsync(_user, next.Request.VersionId)).IsCurrent);
        using (var output = new MemoryStream())
        {
            await store.ReadFileAsync(_user, next.Request.VersionId, 5, output);
            Assert.Equal(original.Content[5], output.ToArray());
        }

        var relabelled = RewriteInput(next, input =>
        {
            AudioChunk(input)["format"] = "wav";
            AudioChunk(input)["mimeType"] = "audio/wav";
        });
        await Error(40001, () => store.CloneAsync(_user, original.Request.VersionId,
            new CloneNoteMaterialVersionRequest(original.Request.VersionId, relabelled.Request)));
    }

    [Fact]
    public async Task Opus_mime_without_format_still_uses_the_canonical_opus_path()
    {
        var fixture = Fixture.Create(audioSamples: 1600, audio: TinyOpus(),
            audioFormat: "opus", includeFormat: false);
        var store = Store();
        var begun = await store.BeginAsync(_user, fixture.Request);
        Assert.EndsWith(".opus", begun.Files[5].Path);
        await UploadAll(store, fixture);
        Assert.Equal("Uploaded",
            (await store.CompleteAsync(_user, fixture.Request.VersionId)).Phase);
    }

    [Fact]
    public async Task Opus_with_truncated_container_or_wrong_sample_count_never_publishes()
    {
        await AssertOpusRejected(Fixture.Create(audioSamples: 1600, audio: TinyOpus()[..^1],
            audioFormat: "opus"));
        await AssertOpusRejected(Fixture.Create(audioSamples: 1599, audio: TinyOpus(),
            audioFormat: "opus"));
        await AssertOpusRejected(Fixture.Create(audioSamples: 1600,
            audio: Encoding.UTF8.GetBytes("this is not an ogg opus recording"), audioFormat: "opus"));
    }

    [Fact]
    public async Task Opus_with_corrupt_crc_or_inconsistent_pages_never_publishes()
    {
        var corruptCrc = TinyOpus();
        corruptCrc[^1] ^= 1;
        await AssertOpusRejected(Fixture.Create(audioSamples: 1600, audio: corruptCrc,
            audioFormat: "opus"));

        const uint serial = 0x12345678;
        var gapped = OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 2, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.Page(0x04, serial, 3, 5112, OggOpusTestData.AudioPacket())
        ]);
        await AssertOpusRejected(Fixture.Create(audioSamples: 1600, audio: gapped,
            audioFormat: "opus"));
    }

    [Fact]
    public async Task Opus_manifest_rejects_unknown_conflicting_zero_sample_and_duplicate_chunks_at_begin()
    {
        var unknown = RewriteInput(OpusFixture(), input => AudioChunk(input)["format"] = "mp3");
        await Error(40001, () => Store().BeginAsync(_user, unknown.Request));

        var conflict = RewriteInput(OpusFixture(), input => AudioChunk(input)["format"] = "wav");
        await Error(40001, () => Store().BeginAsync(_user, conflict.Request));

        var zero = RewriteInput(OpusFixture(), input => AudioChunk(input)["samples"] = 0);
        await Error(40001, () => Store().BeginAsync(_user, zero.Request));

        var duplicate = RewriteInput(OpusFixture(), input =>
        {
            var chunks = input["recordings"]!.AsArray()[0]!["chunks"]!.AsArray();
            var clone = AudioChunk(input).DeepClone().AsObject();
            clone["format"] = "wav";
            clone["mimeType"] = "audio/wav";
            chunks.Add(clone);
        });
        await Error(40001, () => Store().BeginAsync(_user, duplicate.Request));
    }

    [Fact]
    public void New_recording_manifest_requires_the_fixed_opus_parameters_and_contiguous_sample_offset()
    {
        var fixture = OpusFixture();
        fixture = RewriteInput(fixture, input =>
        {
            var recording = input["recordings"]!.AsArray()[0]!.AsObject();
            recording["schemaVersion"] = 2;
            var chunk = AudioChunk(input);
            chunk["codec"] = "opus";
            chunk["container"] = "ogg";
            chunk["sampleRateHz"] = 16_000;
            chunk["channels"] = 1;
            chunk["bitrateBps"] = 24_000;
            chunk["encoderVersion"] = "test-libopus-v1";
            chunk["sampleOffsetSamples"] = 0;
            chunk["preSkip48kSamples"] = 312;
            chunk["granulePosition48kSamples"] = 5_112;
            chunk["tailPadding48kSamples"] = 648;
            chunk["sha256"] = Hash(fixture.Content[^1]);
        });

        var materials = NoteMaterialManifestValidator.Validate(fixture.Request, _options);
        var audio = Assert.Single(materials.Where(x => x.Kind == "AudioChunk"));
        Assert.Equal(NoteAudioFormat.Opus, audio.AudioFormat);
        Assert.Equal(16_000, audio.AudioMetadata?.SampleRateHz);
        Assert.Equal(312, audio.AudioMetadata?.PreSkip48kSamples);
        Assert.Equal(5_112, audio.AudioMetadata?.GranulePosition48kSamples);
        Assert.Equal(648, audio.AudioMetadata?.TailPadding48kSamples);

        var skippedSamples = RewriteInput(fixture, input =>
            AudioChunk(input)["sampleOffsetSamples"] = 1);
        var error = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(skippedSamples.Request, _options));
        Assert.Equal(40001, error.ErrorCode);

        var oversizedChunk = RewriteInput(fixture, input =>
            AudioChunk(input)["samples"] = NoteAudioFormats.MaxOpusSamplesPerChunk + 1);
        var oversizedError = Assert.Throws<DomainException>(() =>
            NoteMaterialManifestValidator.Validate(oversizedChunk.Request, _options));
        Assert.Equal(40001, oversizedError.ErrorCode);
    }

    [Fact]
    public async Task New_recording_completion_matches_ogg_timing_fields_to_the_container()
    {
        var fixture = OpusV2Fixture();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);

        await store.CompleteAsync(_user, fixture.Request.VersionId);

        Assert.Equal("Uploaded", (await store.GetAsync(_user, fixture.Request.VersionId)).Upload.Phase);

        var wrongPadding = RewriteInput(fixture, input =>
            AudioChunk(input)["tailPadding48kSamples"] = 647, Guid.NewGuid());
        var rejectedStore = Store();
        await rejectedStore.BeginAsync(_user, wrongPadding.Request);
        await UploadAll(rejectedStore, wrongPadding);
        await Error(40001, () => rejectedStore.CompleteAsync(_user, wrongPadding.Request.VersionId));
        Assert.Equal("Uploading", (await rejectedStore.GetAsync(_user,
            wrongPadding.Request.VersionId)).Upload.Phase);
    }

    [Fact]
    public async Task Opus_manifest_rejects_files_over_the_64_mib_declared_boundary_at_begin()
    {
        var fixture = OpusFixture();
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        manifest["files"]!.AsArray()[5]!["sizeBytes"] = NoteAudioFormats.MaxOpusFileBytes + 1;
        var request = fixture.Request with { ManifestJson = manifest.ToJsonString(Json) };
        var options = new NoteMaterialUploadOptions
        {
            StorageRoot = _root, MaxVersionBytes = 128 * 1024 * 1024,
            MaxUserReservedBytes = 128 * 1024 * 1024
        };

        await Error(40001, () => Store(options: options).BeginAsync(_user, request));
    }

    [Fact]
    public async Task Missing_opus_decoder_fails_with_safe_50303_and_keeps_the_original_downloadable()
    {
        var fixture = OpusFixture();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);

        var broken = new NoteMaterialUploadOptions
        {
            StorageRoot = _root, MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024,
            FfmpegPath = Path.Combine(_root, "missing-ffmpeg")
        };
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            Store(options: broken).ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5, 0, 1600,
                CancellationToken.None));
        Assert.Equal(50303, error.ErrorCode);
        Assert.DoesNotContain(_root, error.Message);
        Assert.DoesNotContain("missing-ffmpeg", error.Message);

        using var output = new MemoryStream();
        await Store().ReadFileAsync(_user, fixture.Request.VersionId, 5, output);
        Assert.Equal(fixture.Content[5], output.ToArray());
    }

    [Fact]
    public async Task Batch_generation_uses_original_ogg_without_an_opus_decoder()
    {
        var fixture = OpusFixture();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);
        var version = await store.GetAsync(_user, fixture.Request.VersionId);
        var steps = NoteAsrPlan.Build(version, NoteAsrPlan.SamplesPerCall);
        var broken = new NoteMaterialUploadOptions
        {
            StorageRoot = _root, MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024,
            FfmpegPath = Path.Combine(_root, "missing-ffmpeg")
        };

        await using var generated = await NoteAsrBatchJsonlReader.GenerateFromPlanAsync(
            _user, fixture.Request.VersionId, steps, NoteAsrPlan.SamplesPerCall, "zh",
            "mimo-v2.6-flash", "逐字转写", Store(options: broken), 4 * 1024 * 1024,
            ["seg-0"], [0], 4096, CancellationToken.None);

        Assert.Equal("ogg", generated.ProviderAudio[0].Format);
        Assert.Equal(NoteAsrPlan.OriginalOggProviderAudioDecoderVersion,
            generated.ProviderAudio[0].DecoderVersion);
        generated.Content.Position = 0;
        using var document = JsonDocument.Parse(await new StreamReader(generated.Content, Encoding.UTF8,
            leaveOpen: true).ReadLineAsync() ?? throw new InvalidDataException("缺少 Batch JSONL"));
        var audio = document.RootElement.GetProperty("body").GetProperty("messages")[0]
            .GetProperty("content")[0].GetProperty("input_audio");
        Assert.Equal("ogg", audio.GetProperty("format").GetString());
        Assert.StartsWith("data:audio/ogg;base64,", audio.GetProperty("data").GetString(),
            StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task Opus_slice_is_decoded_to_exact_16k_wav_and_recovers_after_the_decoder_is_fixed()
    {
        Skip.IfNot(FfmpegAvailable(),
            "A real Ogg Opus decode requires FFmpeg on the test runner");
        var fixture = OpusFixture();
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);

        var broken = new NoteMaterialUploadOptions
        {
            StorageRoot = _root, MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024,
            FfmpegPath = Path.Combine(_root, "missing-ffmpeg")
        };
        await Error(50303, () => Store(options: broken).ReadAudioSliceAsync(_user,
            fixture.Request.VersionId, 5, 0, 1600, CancellationToken.None));

        var decoded = Store();
        var full = await decoded.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5, 0, 1600,
            CancellationToken.None);
        AssertWav(full, 1600);
        Assert.Contains(full.AsSpan(44).ToArray(), value => value != 0);

        var offset = await decoded.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5, 800, 800,
            CancellationToken.None);
        AssertWav(offset, 800);
        Assert.Equal(full.AsSpan(44 + 800 * 2, 800 * 2).ToArray(), offset.AsSpan(44).ToArray());

        using var output = new MemoryStream();
        await decoded.ReadFileAsync(_user, fixture.Request.VersionId, 5, output);
        Assert.Equal(fixture.Content[5], output.ToArray());
    }

    [SkippableFact]
    public async Task Long_opus_file_is_verified_copied_and_decoded_once_for_all_slices()
    {
        Skip.If(OperatingSystem.IsWindows(),
            "The deterministic decoder fixture is a POSIX shell script");
        const int samples = 1_920_000;
        const uint serial = 0x12345678;
        var ogg = OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 1, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.Page(0x04, serial, 2, 312UL + (ulong)samples * 3,
                OggOpusTestData.AudioPacket())
        ]);
        var fixture = Fixture.Create(audioSamples: samples, audio: ogg, audioFormat: "opus");
        var upload = Store();
        await upload.BeginAsync(_user, fixture.Request);
        await UploadAll(upload, fixture);
        await upload.CompleteAsync(_user, fixture.Request.VersionId);
        var pcm = new byte[checked(samples * 2)];
        for (var index = 0; index < samples; index++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(index * 2), (short)(index % 30_000));
        var decoder = Store(options: DecoderOptions(FakeDecoder("decode-once", pcm)));

        var first = await decoder.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5, 0,
            NoteAsrPlan.SamplesPerCall, CancellationToken.None, samples);
        var second = await decoder.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5,
            NoteAsrPlan.SamplesPerCall, NoteAsrPlan.SamplesPerCall, CancellationToken.None, samples);

        AssertWav(first, NoteAsrPlan.SamplesPerCall);
        AssertWav(second, NoteAsrPlan.SamplesPerCall);
        Assert.Equal(pcm.AsSpan(0, NoteAsrPlan.SamplesPerCall * 2).ToArray(),
            first.AsSpan(44).ToArray());
        Assert.Equal(pcm.AsSpan(NoteAsrPlan.SamplesPerCall * 2).ToArray(),
            second.AsSpan(44).ToArray());
        Assert.Equal(1, Invocations("decode-once"));
        var cache = Path.Combine(_root, "audio-cache",
            Hash(ogg) + "-" + samples.ToString(CultureInfo.InvariantCulture) + ".pcm");
        Assert.True(File.Exists(cache));
        Assert.Equal(pcm.Length, new FileInfo(cache).Length);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "audio-work")));
    }

    [SkippableFact]
    public async Task Opus_slice_accepts_an_explicit_two_minute_task_budget_and_reads_offsets()
    {
        Skip.If(OperatingSystem.IsWindows(),
            "The deterministic decoder fixture is a POSIX shell script");
        const int samples = 1_920_000;
        const uint serial = 0x12345678;
        var ogg = OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 1, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.Page(0x04, serial, 2, 312UL + (ulong)samples * 3,
                OggOpusTestData.AudioPacket())
        ]);
        var fixture = Fixture.Create(audioSamples: samples, audio: ogg, audioFormat: "opus");
        var upload = Store();
        await upload.BeginAsync(_user, fixture.Request);
        await UploadAll(upload, fixture);
        await upload.CompleteAsync(_user, fixture.Request.VersionId);
        var pcm = new byte[checked(samples * 2)];
        for (var index = 0; index < samples; index++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(index * 2), (short)(index % 31_000));
        var decoder = Store(options: DecoderOptions(FakeDecoder("two-minute", pcm)));

        var whole = await decoder.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5, 0,
            samples, CancellationToken.None, samples);
        var offset = await decoder.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5,
            600_000, 300_000, CancellationToken.None, samples);

        AssertWav(whole, samples);
        Assert.Equal(pcm, whole.AsSpan(44).ToArray());
        AssertWav(offset, 300_000);
        Assert.Equal(pcm.AsSpan(600_000 * 2, 300_000 * 2).ToArray(), offset.AsSpan(44).ToArray());
        Assert.Equal(1, Invocations("two-minute"));
    }

    [Fact]
    public async Task Audio_slice_budget_is_bounded_by_the_task_budget_and_a_hard_ceiling()
    {
        var ceiling = NoteAsrPlan.MaxSamplesPerSlice;
        var fixture = Fixture.Create(audioSamples: 1600);
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);

        AssertWav(await store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5, 0, 1_600,
            CancellationToken.None, ceiling), 1_600);
        AssertWav(await store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5, 0, 1_600,
            CancellationToken.None), 1_600);

        // A caller may not widen the budget past the hard ceiling, nor read more than it declared.
        await Error(40001, () => store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5,
            0, 1_600, CancellationToken.None, ceiling + 1));
        await Error(40001, () => store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5,
            0, 1_601, CancellationToken.None, 1_600));
        await Error(40001, () => store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5,
            0, 1, CancellationToken.None, 0));
        await Error(40001, () => store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5,
            0, -1, CancellationToken.None, ceiling));
        await Error(40001, () => store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5,
            1_600, 1, CancellationToken.None, ceiling));
        await Error(40001, () => store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5,
            -1, 1, CancellationToken.None, ceiling));
    }

    [Fact]
    public async Task Legacy_callers_without_a_budget_stay_at_one_minute_while_explicit_budgets_widen()
    {
        var samples = NoteAsrPlan.SamplesPerCall + 1;
        var fixture = Fixture.Create(audioSamples: samples);
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);

        await Error(40001, () => store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5,
            0, samples, CancellationToken.None));
        await Error(40001, () => store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5,
            0, samples, CancellationToken.None, NoteAsrPlan.SamplesPerCall));
        var widened = await store.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5, 0,
            samples, CancellationToken.None, NoteAsrPlan.MaxSamplesPerSlice);
        AssertWav(widened, samples);
    }

    [SkippableFact]
    public async Task Deleting_a_note_removes_its_derived_opus_pcm_cache_but_not_other_notes()
    {
        Skip.If(OperatingSystem.IsWindows(),
            "The deterministic decoder fixture is a POSIX shell script");
        var target = Fixture.Create(audioSamples: 1600,
            audio: OggOpusTestData.Valid(1600, serial: 0x12345678), audioFormat: "opus");
        var keeper = Fixture.Create(audioSamples: 1600,
            audio: OggOpusTestData.Valid(1600, serial: 0x87654321), audioFormat: "opus");
        var store = Store();
        var pcm = new byte[1600 * 2];
        var decoder = Store(options: DecoderOptions(FakeDecoder("note-delete", pcm)));
        foreach (var fixture in new[] { target, keeper })
        {
            await store.BeginAsync(_user, fixture.Request);
            await UploadAll(store, fixture);
            await store.CompleteAsync(_user, fixture.Request.VersionId);
            await decoder.ReadAudioSliceAsync(_user, fixture.Request.VersionId, 5, 0, 1600,
                CancellationToken.None, 1600);
        }
        var cache = Path.Combine(_root, "audio-cache");
        var targetCache = Directory.GetFiles(cache, Hash(target.Content[5]) + "-*.pcm");
        var keeperCache = Directory.GetFiles(cache, Hash(keeper.Content[5]) + "-*.pcm");
        var targetCachePath = Assert.Single(targetCache);
        var keeperCachePath = Assert.Single(keeperCache);

        await store.DeleteNoteAsync(_user, target.Request.NoteId);

        Assert.False(File.Exists(targetCachePath));
        Assert.True(File.Exists(keeperCachePath));
    }

    [SkippableFact]
    public async Task Audio_decode_concurrency_is_capped_and_crash_residue_is_pruned()
    {
        Skip.If(OperatingSystem.IsWindows(),
            "The deterministic decoder fixture is a POSIX shell script");
        var firstFixture = Fixture.Create(audioSamples: 1600,
            audio: OggOpusTestData.Valid(1600, serial: 0x12345678), audioFormat: "opus");
        var secondFixture = Fixture.Create(audioSamples: 1600,
            audio: OggOpusTestData.Valid(1600, serial: 0x87654321), audioFormat: "opus");
        var upload = Store();
        await upload.BeginAsync(_user, firstFixture.Request);
        await UploadAll(upload, firstFixture);
        await upload.CompleteAsync(_user, firstFixture.Request.VersionId);
        await upload.BeginAsync(_user, secondFixture.Request);
        await UploadAll(upload, secondFixture);
        await upload.CompleteAsync(_user, secondFixture.Request.VersionId);
        var options = DecoderOptions(FakeDecoder("capped", new byte[1600 * 2], sleepSeconds: 0.4));
        options.MaxConcurrentAudioDecodes = 1;
        var store = Store(options: options);

        await Task.WhenAll(
            store.ReadAudioSliceAsync(_user, firstFixture.Request.VersionId, 5, 0, 1600,
                CancellationToken.None),
            store.ReadAudioSliceAsync(_user, secondFixture.Request.VersionId, 5, 0, 1600,
                CancellationToken.None));

        Assert.Equal(2, Invocations("capped"));
        Assert.Equal(1, MaxConcurrentDecodes("capped"));

        var work = Path.Combine(_root, "audio-work");
        Directory.CreateDirectory(work);
        var stale = Path.Combine(work, "stale.opus");
        var fresh = Path.Combine(work, "fresh.opus");
        await File.WriteAllTextAsync(stale, "stale");
        await File.WriteAllTextAsync(fresh, "fresh");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
        var cache = Path.Combine(_root, "audio-cache");
        var expired = Path.Combine(cache, "expired.pcm");
        await File.WriteAllTextAsync(expired, "expired");
        File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddHours(-25));

        store.PruneAudioStorage(force: true);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
        Assert.False(File.Exists(expired));
        Assert.True(Directory.GetFiles(cache, "*.pcm").Sum(path => new FileInfo(path).Length) > 0);

        var budget = DecoderOptions(Path.Combine(_root, "unused-ffmpeg"));
        budget.AudioCacheMaxBytes = 100;
        Store(options: budget).PruneAudioStorage(force: true);
        Assert.True(Directory.GetFiles(cache, "*.pcm").Sum(path => new FileInfo(path).Length) <= 100);
    }

    [Fact]
    public void Verification_cache_evicts_the_least_recently_used_entry()
    {
        var cache = new BoundedLruCache<string, int>(2);
        cache.Set("a", 1);
        cache.Set("b", 2);
        Assert.True(cache.TryGet("a", out var a));
        Assert.Equal(1, a);

        cache.Set("c", 3);

        Assert.False(cache.TryGet("b", out _));
        Assert.True(cache.TryGet("a", out a));
        Assert.Equal(1, a);
        Assert.True(cache.TryGet("c", out var c));
        Assert.Equal(3, c);
        Assert.Equal(2, cache.Count);
        Assert.Equal(1, cache.RemoveWhere(key => key == "a"));
        Assert.False(cache.TryGet("a", out _));
    }

    [Fact]
    public async Task Process_caches_are_bounded_across_material_versions_and_audio_keys()
    {
        var options = new NoteMaterialUploadOptions
        {
            StorageRoot = _root, MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024, VerifiedFileCacheMaxEntries = 2
        };
        var store = Store(options: options);
        var fixtures = Enumerable.Range(0, 3).Select(_ => Fixture.Create()).ToArray();
        foreach (var fixture in fixtures)
        {
            await store.BeginAsync(_user, fixture.Request);
            await UploadAll(store, fixture);
            await store.CompleteAsync(_user, fixture.Request.VersionId);
        }
        foreach (var fixture in fixtures)
            await store.VerifyAudioFileAsync(_user, fixture.Request.VersionId, 5, CancellationToken.None);

        Assert.Equal(2, store.VerifiedFileCacheCount);
        Assert.Equal(64, store.AudioDecodeGateSlotCount);
    }

    private NoteMaterialUploadStore Store(TimeProvider? time = null, NoteMaterialUploadOptions? options = null) =>
        new(Options.Create(options ?? _options), time);

    private NoteMaterialUploadOptions DecoderOptions(string ffmpeg) => new()
    {
        StorageRoot = _root, MaxVersionBytes = 32 * 1024 * 1024,
        MaxUserReservedBytes = 64 * 1024 * 1024, FfmpegPath = ffmpeg
    };

    private string FakeDecoder(string tag, byte[] pcm, double sleepSeconds = 0)
    {
        var folder = Path.Combine(_root, "fake-ffmpeg-" + tag);
        Directory.CreateDirectory(folder);
        var pcmPath = Path.Combine(folder, "pcm.bin");
        File.WriteAllBytes(pcmPath, pcm);
        var countPath = Path.Combine(folder, "count");
        var eventsPath = Path.Combine(folder, "events");
        var script = Path.Combine(folder, "ffmpeg");
        var sleep = sleepSeconds > 0
            ? "sleep " + sleepSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "\n"
            : "";
        File.WriteAllText(script,
            "#!/bin/sh\n" +
            "printf 'S %s %s\\n' \"$$\" \"$(date +%s%N)\" >> " + ShellQuote(eventsPath) + "\n" +
            sleep +
            "printf x >> " + ShellQuote(countPath) + "\n" +
            "cat " + ShellQuote(pcmPath) + "\n" +
            "printf 'E %s %s\\n' \"$$\" \"$(date +%s%N)\" >> " + ShellQuote(eventsPath) + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private int Invocations(string tag)
    {
        var path = Path.Combine(_root, "fake-ffmpeg-" + tag, "count");
        return File.Exists(path) ? File.ReadAllText(path).Length : 0;
    }

    private int MaxConcurrentDecodes(string tag)
    {
        var path = Path.Combine(_root, "fake-ffmpeg-" + tag, "events");
        if (!File.Exists(path)) return 0;
        var events = File.ReadAllLines(path)
            .Select(line => line.Split(' '))
            .Where(parts => parts.Length == 3 && (parts[0] is "S" or "E"))
            .Select(parts => (At: long.Parse(parts[2], CultureInfo.InvariantCulture),
                Delta: parts[0] == "S" ? 1 : -1))
            .OrderBy(item => item.At)
            .ToArray();
        var current = 0;
        var maximum = 0;
        foreach (var item in events)
        {
            current += item.Delta;
            maximum = Math.Max(maximum, current);
        }
        return maximum;
    }

    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private async Task AssertOpusRejected(Fixture fixture)
    {
        var store = Store();
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            store.CompleteAsync(_user, fixture.Request.VersionId));
        Assert.Equal(40001, error.ErrorCode);
        Assert.DoesNotContain(_root, error.Message);
        Assert.Equal("Uploading", (await store.GetAsync(_user, fixture.Request.VersionId)).Upload.Phase);
    }

    private static Fixture OpusFixture() => Fixture.Create(audioSamples: 1600, audio: TinyOpus(),
        audioFormat: "opus");

    private static Fixture OpusV2Fixture()
    {
        var fixture = Fixture.Create(audioSamples: 1_600, audio: OggOpusTestData.Timed(),
            audioFormat: "opus");
        return RewriteInput(fixture, input =>
        {
            var recording = input["recordings"]!.AsArray()[0]!.AsObject();
            recording["schemaVersion"] = 2;
            var chunk = AudioChunk(input);
            chunk["codec"] = "opus";
            chunk["container"] = "ogg";
            chunk["sampleRateHz"] = 16_000;
            chunk["channels"] = 1;
            chunk["bitrateBps"] = 24_000;
            chunk["encoderVersion"] = "test-libopus-v1";
            chunk["sampleOffsetSamples"] = 0;
            chunk["preSkip48kSamples"] = 312;
            chunk["granulePosition48kSamples"] = 5_112;
            chunk["tailPadding48kSamples"] = 648;
            chunk["sha256"] = Hash(fixture.Content[^1]);
        });
    }

    private static byte[] TinyOpus() => OggOpusTestData.TinyOpus();

    private static Fixture RewriteInput(Fixture fixture, Action<JsonObject> edit,
        Guid? newVersionId = null)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        if (newVersionId.HasValue)
            input["id"] = newVersionId.Value.ToString("D");
        edit(input);
        var inputJson = input.ToJsonString(Json);
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        if (newVersionId.HasValue)
            manifest["versionId"] = newVersionId.Value.ToString("D");
        var files = manifest["files"]!.AsArray();
        var content = fixture.Content.ToList();
        foreach (var recording in input["recordings"]!.AsArray())
        {
            var recordingId = recording!["id"]!.GetValue<string>();
            var path = $"recordings/{recordingId}/manifest.json";
            var fileIndex = -1;
            for (var index = 0; index < files.Count; index++)
            {
                if (files[index]?["path"]?.GetValue<string>() != path) continue;
                fileIndex = index;
                break;
            }
            Assert.True(fileIndex >= 0, $"Recording manifest not found for {recordingId}");
            var recordingBytes = Encoding.UTF8.GetBytes(recording.ToJsonString(Json));
            content[fileIndex] = recordingBytes;
            files[fileIndex]!["sha256"] = Hash(recordingBytes);
            files[fileIndex]!["sizeBytes"] = recordingBytes.Length;
        }
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        return fixture with
        {
            Request = fixture.Request with
            {
                VersionId = newVersionId ?? fixture.Request.VersionId,
                InputJson = inputJson, ManifestJson = manifest.ToJsonString(Json)
            },
            Content = content
        };
    }

    private static Fixture WithUnknownProperties(Fixture source, string rootProperty, string rootValue,
        string noteProperty, string noteValue)
    {
        var versionId = Guid.NewGuid();
        var input = JsonNode.Parse(source.Request.InputJson)!.AsObject();
        input["id"] = versionId.ToString("D");
        input["createdAtMillis"] = 2L;
        input[rootProperty] = rootValue;
        var note = input["note"]!.AsObject();
        var revision = note["revision"]!.GetValue<int>() + 1;
        note["revision"] = revision;
        note[noteProperty] = noteValue;

        var inputJson = input.ToJsonString(Json);
        var noteBytes = Encoding.UTF8.GetBytes(note.ToJsonString(Json));
        var manifest = JsonNode.Parse(source.Request.ManifestJson)!.AsObject();
        manifest["versionId"] = versionId.ToString("D");
        manifest["revision"] = revision;
        var files = manifest["files"]!.AsArray();
        var noteIndex = files.Select((file, index) => (file, index))
            .Single(item => item.file?["path"]?.GetValue<string>() == "note.json").index;
        var content = source.Content.Select(bytes => bytes.ToArray()).ToList();
        content[noteIndex] = noteBytes;
        files[noteIndex]!["sha256"] = Hash(noteBytes);
        files[noteIndex]!["sizeBytes"] = noteBytes.LongLength;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        return source with
        {
            Request = source.Request with
            {
                VersionId = versionId,
                BaseVersionId = source.Request.VersionId,
                InputJson = inputJson,
                ManifestJson = manifest.ToJsonString(Json),
            },
            Content = content
        };
    }

    private static Fixture AppendOpusChunk(Fixture source, int chunkIndex)
    {
        var versionId = Guid.NewGuid();
        var input = JsonNode.Parse(source.Request.InputJson)!.AsObject();
        input["id"] = versionId.ToString("D");
        var recording = input["recordings"]!.AsArray()[0]!.AsObject();
        var recordingId = recording["id"]!.GetValue<string>();
        var audio = OggOpusTestData.Timed();
        var audioHash = Hash(audio);
        recording["chunks"]!.AsArray().Add(new JsonObject
        {
            ["segment"] = 1,
            ["index"] = chunkIndex,
            ["samples"] = 1_600,
            ["format"] = "opus",
            ["mimeType"] = "audio/ogg",
            ["codec"] = "opus",
            ["container"] = "ogg",
            ["sampleRateHz"] = 16_000,
            ["channels"] = 1,
            ["bitrateBps"] = 24_000,
            ["encoderVersion"] = "test-libopus-v1",
            ["sampleOffsetSamples"] = 1_600L,
            ["preSkip48kSamples"] = 312,
            ["granulePosition48kSamples"] = 5_112L,
            ["tailPadding48kSamples"] = 648,
            ["sha256"] = audioHash
        });
        var inputJson = input.ToJsonString(Json);
        var manifest = JsonNode.Parse(source.Request.ManifestJson)!.AsObject();
        manifest["versionId"] = versionId.ToString("D");
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        var content = source.Content.Select(bytes => bytes.ToArray()).ToList();
        var manifestFiles = manifest["files"]!.AsArray();
        var recordingPath = $"recordings/{recordingId}/manifest.json";
        var recordingFileIndex = Enumerable.Range(0, manifestFiles.Count)
            .Single(index => manifestFiles[index]!["path"]!.GetValue<string>() == recordingPath);
        content[recordingFileIndex] = Encoding.UTF8.GetBytes(recording.ToJsonString(Json));
        manifestFiles[recordingFileIndex]!["sha256"] = Hash(content[recordingFileIndex]);
        manifestFiles[recordingFileIndex]!["sizeBytes"] = content[recordingFileIndex].LongLength;
        var chunkPath = $"recordings/{recordingId}/s0001-c{chunkIndex:D6}.opus";
        content.Add(audio);
        manifestFiles.Add(new JsonObject
        {
            ["path"] = chunkPath,
            ["kind"] = "AudioChunk",
            ["sha256"] = audioHash,
            ["sizeBytes"] = audio.LongLength,
            ["recordingId"] = recordingId,
            ["segment"] = 1,
            ["chunkIndex"] = chunkIndex,
            ["samples"] = 1_600L
        });
        var request = new BeginNoteMaterialUploadRequest(versionId, source.Request.NoteId,
            source.Request.VersionId, inputJson, manifest.ToJsonString(Json), true);
        return new(request, content, source.RootMillis, source.MarkdownBlockId);
    }

    private static JsonObject AudioChunk(JsonObject input) =>
        input["recordings"]!.AsArray()[0]!["chunks"]!.AsArray()[0]!.AsObject();

    /// <summary>
    /// 按真实材料协议派生下一个版本：新的版本标识、指向前一版本、可改正文块与包根时间，
    /// 并同步重算 note.json、document.md 与清单散列，使其能通过校验、上传与持久化。
    /// </summary>
    private static Fixture NextVersion(Fixture fixture, long rootMillis, int revision, string text)
    {
        var versionId = Guid.NewGuid();
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        input["id"] = versionId.ToString("D");
        input["createdAtMillis"] = rootMillis;
        var note = input["note"]!.AsObject();
        note["revision"] = revision;
        note["blocks"]!.AsArray()[0]!["text"] = text;
        var inputJson = input.ToJsonString(Json);
        var noteBytes = Encoding.UTF8.GetBytes(note.ToJsonString(Json));
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        manifest["versionId"] = versionId.ToString("D");
        manifest["revision"] = revision;
        var files = manifest["files"]!.AsArray();
        var photoPath = (string)files[2]!["path"]!;
        var inkPath = (string)files[3]!["path"]!;
        var markdown = $"{text}\n\n![照片]({photoPath})\n\n![手写卡片]({inkPath})\n"
            + "<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->";
        var markdownBytes = Encoding.UTF8.GetBytes(markdown);
        files[0]!["sha256"] = Hash(noteBytes);
        files[0]!["sizeBytes"] = noteBytes.Length;
        files[1]!["sha256"] = Hash(markdownBytes);
        files[1]!["sizeBytes"] = markdownBytes.Length;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        var content = new List<byte[]>(fixture.Content) { [0] = noteBytes, [1] = markdownBytes };
        return new(fixture.Request with
        {
            VersionId = versionId,
            BaseVersionId = fixture.Request.VersionId,
            InputJson = inputJson,
            ManifestJson = manifest.ToJsonString(Json),
        }, content);
    }

    private static Fixture RewriteBlocks(Fixture source, Action<JsonArray> edit, string? removedBlockId = null)
    {
        var versionId = Guid.NewGuid();
        var input = JsonNode.Parse(source.Request.InputJson)!.AsObject();
        input["id"] = versionId.ToString("D");
        var note = input["note"]!.AsObject();
        var revision = note["revision"]!.GetValue<int>() + 1;
        note["revision"] = revision;
        var blocks = note["blocks"]!.AsArray();
        edit(blocks);

        var inputJson = input.ToJsonString(Json);
        var manifest = JsonNode.Parse(source.Request.ManifestJson)!.AsObject();
        manifest["versionId"] = versionId.ToString("D");
        manifest["revision"] = revision;
        var files = manifest["files"]!.AsArray();
        var content = source.Content.Select(bytes => bytes.ToArray()).ToList();
        if (removedBlockId is not null)
        {
            var removedIndexes = files.Select((file, index) => (file, index))
                .Where(item => item.file?["blockId"]?.GetValue<string>() == removedBlockId)
                .Select(item => item.index).ToArray();
            Assert.Single(removedIndexes);
            var removedIndex = removedIndexes[0];
            files.RemoveAt(removedIndex);
            content.RemoveAt(removedIndex);
        }

        var markdown = new List<string>();
        foreach (var blockNode in blocks)
        {
            var block = blockNode!.AsObject();
            var kind = block["kind"]!.GetValue<string>();
            if (kind == "markdown")
            {
                markdown.Add(block["text"]!.GetValue<string>());
                continue;
            }

            var blockId = block["id"]!.GetValue<string>();
            var memberPath = files.Single(file => file?["blockId"]?.GetValue<string>() == blockId)!["path"]!
                .GetValue<string>();
            markdown.Add(kind == "photo"
                ? $"![照片]({memberPath})"
                : $"![手写卡片]({memberPath})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->");
        }
        var markdownBytes = Encoding.UTF8.GetBytes(string.Join("\n\n", markdown));
        var noteBytes = Encoding.UTF8.GetBytes(note.ToJsonString(Json));
        var noteIndex = files.Select((file, index) => (file, index))
            .Single(item => item.file?["path"]?.GetValue<string>() == "note.json").index;
        var documentIndex = files.Select((file, index) => (file, index))
            .Single(item => item.file?["path"]?.GetValue<string>() == "document.md").index;
        content[noteIndex] = noteBytes;
        content[documentIndex] = markdownBytes;
        files[noteIndex]!["sha256"] = Hash(noteBytes);
        files[noteIndex]!["sizeBytes"] = noteBytes.Length;
        files[documentIndex]!["sha256"] = Hash(markdownBytes);
        files[documentIndex]!["sizeBytes"] = markdownBytes.Length;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        return new(source.Request with
        {
            VersionId = versionId,
            BaseVersionId = source.Request.VersionId,
            InputJson = inputJson,
            ManifestJson = manifest.ToJsonString(Json),
        }, content, source.RootMillis, source.MarkdownBlockId);
    }

    private static string ReadBlockId(Fixture fixture, string kind)
    {
        using var input = JsonDocument.Parse(fixture.Request.InputJson);
        return input.RootElement.GetProperty("note").GetProperty("blocks").EnumerateArray()
            .Single(block => block.GetProperty("kind").GetString() == kind)
            .GetProperty("id").GetString()!;
    }

    private static string ReadMarkdownText(Fixture fixture)
    {
        using var input = JsonDocument.Parse(fixture.Request.InputJson);
        return input.RootElement.GetProperty("note").GetProperty("blocks").EnumerateArray()
            .Single(block => block.GetProperty("kind").GetString() == "markdown")
            .GetProperty("text").GetString()!;
    }

    private static string[] ReadMarkdownTexts(string inputJson)
    {
        using var input = JsonDocument.Parse(inputJson);
        return input.RootElement.GetProperty("note").GetProperty("blocks").EnumerateArray()
            .Where(block => block.GetProperty("kind").GetString() == "markdown")
            .Select(block => block.GetProperty("text").GetString()!)
            .ToArray();
    }

    private static string BlockKind(JsonNode? block) => block!["kind"]!.GetValue<string>();

    private static Fixture RelabelPhotoBlockAndAppendMarkdown(Fixture fixture, string text)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        var note = input["note"]!.AsObject();
        var blocks = note["blocks"]!.AsArray();
        var photo = blocks.Single(block => block!["kind"]!.GetValue<string>() == "photo")!.AsObject();
        var oldBlockId = photo["id"]!.GetValue<string>();
        var newBlockId = Guid.NewGuid().ToString("D");
        photo["id"] = newBlockId;
        blocks.Add(new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString("D"),
            ["kind"] = "markdown",
            ["text"] = text,
        });
        var inputJson = input.ToJsonString(Json);
        var noteBytes = Encoding.UTF8.GetBytes(note.ToJsonString(Json));
        var markdownBytes = Encoding.UTF8.GetBytes($"{Encoding.UTF8.GetString(fixture.Content[1])}\n\n{text}");
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        var files = manifest["files"]!.AsArray();
        files[0]!["sha256"] = Hash(noteBytes);
        files[0]!["sizeBytes"] = noteBytes.Length;
        files[1]!["sha256"] = Hash(markdownBytes);
        files[1]!["sizeBytes"] = markdownBytes.Length;
        var photoFile = files.Single(file => file!["kind"]!.GetValue<string>() == "Photo")!;
        Assert.Equal(oldBlockId, photoFile["blockId"]!.GetValue<string>());
        photoFile["blockId"] = newBlockId;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        var content = new List<byte[]>(fixture.Content) { [0] = noteBytes, [1] = markdownBytes };
        return new(fixture.Request with
        {
            InputJson = inputJson, ManifestJson = manifest.ToJsonString(Json)
        }, content);
    }

    private static Fixture CopyPhotoBlock(Fixture fixture)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        var blocks = input["note"]!["blocks"]!.AsArray();
        var photo = blocks.Single(block => block!["kind"]!.GetValue<string>() == "photo")!
            .AsObject().DeepClone().AsObject();
        photo["id"] = Guid.NewGuid().ToString("D");
        blocks.Add(photo);

        var inputJson = input.ToJsonString(Json);
        var noteBytes = Encoding.UTF8.GetBytes(input["note"]!.ToJsonString(Json));
        var photoPath = PhotoPath(fixture);
        var markdownBytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(fixture.Content[1]) +
            $"\n\n![照片]({photoPath})");
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        var files = manifest["files"]!.AsArray();
        files[0]!["sha256"] = Hash(noteBytes);
        files[0]!["sizeBytes"] = noteBytes.LongLength;
        files[1]!["sha256"] = Hash(markdownBytes);
        files[1]!["sizeBytes"] = markdownBytes.LongLength;
        foreach (var file in files.Where(file =>
                     file!["kind"]!.GetValue<string>() is "Photo" or "PhotoOriginal"))
            file!["blockId"] = null;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        var content = fixture.Content.Select(bytes => bytes.ToArray()).ToList();
        content[0] = noteBytes;
        content[1] = markdownBytes;
        return fixture with
        {
            Request = fixture.Request with
            {
                InputJson = inputJson,
                ManifestJson = manifest.ToJsonString(Json),
            },
            Content = content,
        };
    }

    private static Fixture ReplacePhotoDisplay(Fixture fixture, byte[] displayBytes)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        var photo = input["note"]!["blocks"]!.AsArray()
            .Single(block => block!["kind"]!.GetValue<string>() == "photo")!.AsObject();
        var blockId = photo["id"]!.GetValue<string>();
        var previousAssetId = photo["assetId"]!.GetValue<string>();
        var previousMimeType = photo["mimeType"]!.GetValue<string>();
        var previousExtension = previousMimeType switch
        {
            "image/jpeg" => "jpg",
            "image/png" => "png",
            "image/webp" => "webp",
            _ => throw new InvalidOperationException("Unsupported photo MIME type in fixture"),
        };
        var previousSha256 = photo["sha256"]!.GetValue<string>();
        var previousPhotoPath = PhotoPath(fixture);
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        var files = manifest["files"]!.AsArray();
        var photoIndex = files.Select((file, index) => (file, index))
            .Single(item => item.file!["kind"]!.GetValue<string>() == "Photo").index;
        var originalPhotoBytes = fixture.Content[photoIndex].ToArray();
        var hasOriginal = photo.ContainsKey("originalAssetId");
        if (!hasOriginal)
        {
            photo["originalAssetId"] = previousAssetId;
            photo["originalMimeType"] = previousMimeType;
            photo["originalSha256"] = previousSha256;
            files.Add(new JsonObject
            {
                ["path"] = $"originals/{previousAssetId}.{previousExtension}",
                ["kind"] = "PhotoOriginal",
                ["sha256"] = previousSha256,
                ["sizeBytes"] = originalPhotoBytes.LongLength,
                ["blockId"] = blockId,
            });
        }

        var nextAssetId = Guid.NewGuid().ToString("D");
        var nextPhotoPath = $"assets/{nextAssetId}.png";
        photo["assetId"] = nextAssetId;
        photo["mimeType"] = "image/png";
        photo["sha256"] = Hash(displayBytes);
        var inputJson = input.ToJsonString(Json);
        var noteBytes = Encoding.UTF8.GetBytes(input["note"]!.ToJsonString(Json));
        files[photoIndex]!["path"] = nextPhotoPath;
        files[photoIndex]!["sha256"] = Hash(displayBytes);
        files[photoIndex]!["sizeBytes"] = displayBytes.LongLength;
        var markdownIndex = files.Select((file, index) => (file, index))
            .Single(item => item.file!["kind"]!.GetValue<string>() == "Markdown").index;
        var markdownBytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(fixture.Content[markdownIndex])
            .Replace(previousPhotoPath, nextPhotoPath, StringComparison.Ordinal));
        files[0]!["sha256"] = Hash(noteBytes);
        files[0]!["sizeBytes"] = noteBytes.LongLength;
        files[markdownIndex]!["sha256"] = Hash(markdownBytes);
        files[markdownIndex]!["sizeBytes"] = markdownBytes.LongLength;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        var content = fixture.Content.Select(bytes => bytes.ToArray()).ToList();
        content[0] = noteBytes;
        content[markdownIndex] = markdownBytes;
        content[photoIndex] = displayBytes.ToArray();
        if (!hasOriginal) content.Add(originalPhotoBytes);
        return fixture with
        {
            Request = fixture.Request with
            {
                InputJson = inputJson,
                ManifestJson = manifest.ToJsonString(Json),
            },
            Content = content,
        };
    }

    private static Fixture RemovePhotoBlock(Fixture fixture)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        var blocks = input["note"]!["blocks"]!.AsArray();
        var photo = blocks.Single(block => block!["kind"]!.GetValue<string>() == "photo")!.AsObject();
        var photoIndex = blocks.IndexOf(photo);
        blocks.RemoveAt(photoIndex);
        var photoBlockId = photo["id"]!.GetValue<string>();
        var photoAssetId = photo["assetId"]!.GetValue<string>();
        var photoPath = $"assets/{photoAssetId}.png";
        var inputJson = input.ToJsonString(Json);
        var content = fixture.Content.Select(bytes => bytes.ToArray()).ToList();
        var noteBytes = Encoding.UTF8.GetBytes(input["note"]!.ToJsonString(Json));
        content[0] = noteBytes;
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        var manifestFiles = manifest["files"]!.AsArray();
        manifestFiles[0]!["sha256"] = Hash(noteBytes);
        manifestFiles[0]!["sizeBytes"] = noteBytes.LongLength;
        var markdownIndex = manifestFiles.Select((file, index) => (file, index))
            .Single(item => item.file!["kind"]!.GetValue<string>() == "Markdown").index;
        content[markdownIndex] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(content[markdownIndex])
            .Replace($"\n\n![照片]({photoPath})", string.Empty, StringComparison.Ordinal));
        manifestFiles[markdownIndex]!["sha256"] = Hash(content[markdownIndex]);
        manifestFiles[markdownIndex]!["sizeBytes"] = content[markdownIndex].LongLength;
        var removedIndices = manifestFiles.Select((file, index) => (file, index))
            .Where(item => item.file!["blockId"]?.GetValue<string>() == photoBlockId &&
                (item.file!["kind"]!.GetValue<string>() is "Photo" or "PhotoOriginal"))
            .Select(item => item.index).OrderByDescending(index => index).ToArray();
        foreach (var index in removedIndices)
        {
            manifestFiles.RemoveAt(index);
            content.RemoveAt(index);
        }
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        return fixture with
        {
            Request = fixture.Request with
            {
                InputJson = inputJson,
                ManifestJson = manifest.ToJsonString(Json),
            },
            Content = content,
        };
    }

    private static Fixture EditInkBlock(Fixture fixture)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        var blocks = input["note"]!["blocks"]!.AsArray();
        var inkBlock = blocks.Single(block => block!["kind"]!.GetValue<string>() == "ink")!.AsObject();
        var inkBlockId = inkBlock["id"]!.GetValue<string>();
        var ink = new JsonObject
        {
            ["width"] = 320.0,
            ["height"] = 180.0,
            ["strokes"] = new JsonArray(new JsonObject
            {
                ["color"] = "#b8373c",
                ["width"] = 2.5,
                ["points"] = new JsonArray(new JsonObject
                { ["x"] = 20.0, ["y"] = 30.0, ["pressure"] = 0.45 },
                new JsonObject { ["x"] = 25.0, ["y"] = 35.0, ["pressure"] = 0.8 }),
            }),
            ["strokeIds"] = new JsonArray(Guid.NewGuid().ToString("D")),
            ["strokeStyles"] = new JsonArray(new JsonObject
            { ["color"] = "#b8373c", ["width"] = 2.5 }),
        };
        inkBlock["ink"] = ink;
        var inkJson = ink.ToJsonString(Json);
        var inkHash = Hash(Encoding.UTF8.GetBytes(inkJson));
        var nextInkPath = $"assets/{inkBlockId}-{inkHash}.png";
        var inputJson = input.ToJsonString(Json);
        var content = fixture.Content.Select(bytes => bytes.ToArray()).ToList();
        content[0] = Encoding.UTF8.GetBytes(input["note"]!.ToJsonString(Json));
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        var files = manifest["files"]!.AsArray();
        files[0]!["sha256"] = Hash(content[0]);
        files[0]!["sizeBytes"] = content[0].LongLength;
        var inkFileIndex = files.Select((file, index) => (file, index))
            .Single(item => item.file!["kind"]!.GetValue<string>() == "InkPreview").index;
        var oldInkPath = files[inkFileIndex]!["path"]!.GetValue<string>();
        content[inkFileIndex] = PhotoBytes().Concat(new byte[] { 0x66 }).ToArray();
        files[inkFileIndex]!["path"] = nextInkPath;
        files[inkFileIndex]!["sha256"] = Hash(content[inkFileIndex]);
        files[inkFileIndex]!["sizeBytes"] = content[inkFileIndex].LongLength;
        var markdownIndex = files.Select((file, index) => (file, index))
            .Single(item => item.file!["kind"]!.GetValue<string>() == "Markdown").index;
        content[markdownIndex] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(content[markdownIndex])
            .Replace(oldInkPath, nextInkPath, StringComparison.Ordinal));
        files[markdownIndex]!["sha256"] = Hash(content[markdownIndex]);
        files[markdownIndex]!["sizeBytes"] = content[markdownIndex].LongLength;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        return fixture with
        {
            Request = fixture.Request with
            {
                InputJson = inputJson,
                ManifestJson = manifest.ToJsonString(Json),
            },
            Content = content,
        };
    }

    private static Fixture MarkInkPreviewUnavailable(Fixture fixture)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        var inkBlock = input["note"]!["blocks"]!.AsArray()
            .Single(block => block!["kind"]!.GetValue<string>() == "ink")!.AsObject();
        inkBlock["previewUnavailable"] = true;
        var inputJson = input.ToJsonString(Json);
        var noteBytes = Encoding.UTF8.GetBytes(input["note"]!.ToJsonString(Json));
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        var files = manifest["files"]!.AsArray();
        var inkFileIndex = files.Select((file, index) => (file, index))
            .Single(item => item.file!["kind"]!.GetValue<string>() == "InkPreview").index;
        var oldInkPath = files[inkFileIndex]!["path"]!.GetValue<string>();
        var markdownIndex = files.Select((file, index) => (file, index))
            .Single(item => item.file!["kind"]!.GetValue<string>() == "Markdown").index;
        var markdownText = Encoding.UTF8.GetString(fixture.Content[markdownIndex])
            .Replace("![手写卡片](" + oldInkPath + ")\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->",
                "手写卡片预览暂不可用（可编辑原稿保存在 note.json 中）", StringComparison.Ordinal);
        var markdownBytes = Encoding.UTF8.GetBytes(markdownText);
        files[0]!["sha256"] = Hash(noteBytes);
        files[0]!["sizeBytes"] = noteBytes.LongLength;
        files[markdownIndex]!["sha256"] = Hash(markdownBytes);
        files[markdownIndex]!["sizeBytes"] = markdownBytes.LongLength;
        files.RemoveAt(inkFileIndex);
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        var content = fixture.Content.Select(bytes => bytes.ToArray()).ToList();
        content[0] = noteBytes;
        content[markdownIndex] = markdownBytes;
        content.RemoveAt(inkFileIndex);
        return fixture with
        {
            Request = fixture.Request with
            {
                InputJson = inputJson,
                ManifestJson = manifest.ToJsonString(Json),
            },
            Content = content,
        };
    }

    private static Fixture WithPhotoOriginal(Fixture fixture, byte[] originalBytes)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        var photo = input["note"]!["blocks"]!.AsArray()
            .Single(block => block!["kind"]!.GetValue<string>() == "photo")!.AsObject();
        var originalAssetId = Guid.NewGuid();
        photo["originalAssetId"] = originalAssetId.ToString("D");
        photo["originalMimeType"] = "image/png";
        photo["originalSha256"] = Hash(originalBytes);

        var inputJson = input.ToJsonString(Json);
        var noteBytes = Encoding.UTF8.GetBytes(input["note"]!.ToJsonString(Json));
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        var files = manifest["files"]!.AsArray();
        files[0]!["sha256"] = Hash(noteBytes);
        files[0]!["sizeBytes"] = noteBytes.LongLength;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        files.Add(new JsonObject
        {
            ["path"] = $"originals/{originalAssetId:D}.png",
            ["kind"] = "PhotoOriginal",
            ["sha256"] = Hash(originalBytes),
            ["sizeBytes"] = originalBytes.LongLength,
            ["blockId"] = photo["id"]!.GetValue<string>(),
        });
        var content = fixture.Content.Select(bytes => bytes.ToArray()).ToList();
        content[0] = noteBytes;
        content.Add(originalBytes.ToArray());
        return new(fixture.Request with
        {
            InputJson = inputJson,
            ManifestJson = manifest.ToJsonString(Json),
        }, content);
    }

    private static Fixture AddMaterialOnlyPhotoWithOriginal(
        Fixture fixture, byte[] displayBytes, byte[] originalBytes)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        var blocks = input["note"]!["blocks"]!.AsArray();
        var blockId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var originalAssetId = Guid.NewGuid();
        blocks.Add(new JsonObject
        {
            ["id"] = blockId.ToString("D"),
            ["kind"] = "photo",
            ["assetId"] = assetId.ToString("D"),
            ["mimeType"] = "image/png",
            ["sha256"] = Hash(displayBytes),
            ["placement"] = "materialOnly",
            ["originalAssetId"] = originalAssetId.ToString("D"),
            ["originalMimeType"] = "image/png",
            ["originalSha256"] = Hash(originalBytes),
        });

        var inputJson = input.ToJsonString(Json);
        var noteBytes = Encoding.UTF8.GetBytes(input["note"]!.ToJsonString(Json));
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        var files = manifest["files"]!.AsArray();
        files[0]!["sha256"] = Hash(noteBytes);
        files[0]!["sizeBytes"] = noteBytes.LongLength;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        files.Add(new JsonObject
        {
            ["path"] = $"assets/{assetId:D}.png",
            ["kind"] = "Photo",
            ["sha256"] = Hash(displayBytes),
            ["sizeBytes"] = displayBytes.LongLength,
            ["blockId"] = blockId.ToString("D"),
        });
        files.Add(new JsonObject
        {
            ["path"] = $"originals/{originalAssetId:D}.png",
            ["kind"] = "PhotoOriginal",
            ["sha256"] = Hash(originalBytes),
            ["sizeBytes"] = originalBytes.LongLength,
            ["blockId"] = blockId.ToString("D"),
        });
        var content = fixture.Content.Select(bytes => bytes.ToArray()).ToList();
        content[0] = noteBytes;
        content.Add(displayBytes.ToArray());
        content.Add(originalBytes.ToArray());
        return new(fixture.Request with
        {
            InputJson = inputJson,
            ManifestJson = manifest.ToJsonString(Json),
        }, content);
    }

    private static Guid RecordingId(Fixture fixture)
    {
        using var input = JsonDocument.Parse(fixture.Request.InputJson);
        return Guid.Parse(input.RootElement.GetProperty("recordings")[0]
            .GetProperty("id").GetString()!);
    }

    private static Fixture AddAudioBlock(Fixture fixture, Guid recordingId)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        var blocks = input["note"]!["blocks"]!.AsArray();
        var blockId = Guid.NewGuid();
        blocks.Add(new JsonObject
        {
            ["id"] = blockId.ToString("D"),
            ["kind"] = "audio",
            ["recordingId"] = recordingId.ToString("D"),
        });

        var inputJson = input.ToJsonString(Json);
        var noteBytes = Encoding.UTF8.GetBytes(input["note"]!.ToJsonString(Json));
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        var files = manifest["files"]!.AsArray();
        files[0]!["sha256"] = Hash(noteBytes);
        files[0]!["sizeBytes"] = noteBytes.LongLength;
        var markdownIndex = files.Select((file, index) => (file, index))
            .Single(item => item.file!["kind"]!.GetValue<string>() == "Markdown").index;
        var markdownBytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(fixture.Content[markdownIndex]) +
            $"\n\n<!-- audio-block:{blockId:D}:{recordingId:D} -->");
        files[markdownIndex]!["sha256"] = Hash(markdownBytes);
        files[markdownIndex]!["sizeBytes"] = markdownBytes.LongLength;
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputJson));
        var content = fixture.Content.Select(bytes => bytes.ToArray()).ToList();
        content[0] = noteBytes;
        content[markdownIndex] = markdownBytes;
        return fixture with
        {
            Request = fixture.Request with
            {
                InputJson = inputJson,
                ManifestJson = manifest.ToJsonString(Json),
            },
            Content = content,
        };
    }

    private static Fixture AddRecordingAndAudioBlock(Fixture fixture, Guid recordingId, int samples)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        var recordingJson = JsonSerializer.Serialize(new
        {
            id = recordingId.ToString("D"), schemaVersion = 1, createdAtMillis = 1L,
            noteId = fixture.Request.NoteId.ToString("D"), phase = "Completed", currentSegment = 1,
            problem = (string?)null, chunks = new[] { new { segment = 1, index = 1, samples } },
        }, Json);
        input["recordings"]!.AsArray().Add(JsonNode.Parse(recordingJson));
        var inputWithRecordingJson = input.ToJsonString(Json);
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        var files = manifest["files"]!.AsArray();
        var recordingManifestBytes = Encoding.UTF8.GetBytes(recordingJson);
        var audioBytes = WavBytes(samples);
        var prefix = $"recordings/{recordingId:D}";
        files.Add(new JsonObject
        {
            ["path"] = $"{prefix}/manifest.json",
            ["kind"] = "RecordingManifest",
            ["sha256"] = Hash(recordingManifestBytes),
            ["sizeBytes"] = recordingManifestBytes.LongLength,
            ["recordingId"] = recordingId.ToString("D"),
        });
        files.Add(new JsonObject
        {
            ["path"] = $"{prefix}/s0001-c000001.wav",
            ["kind"] = "AudioChunk",
            ["sha256"] = Hash(audioBytes),
            ["sizeBytes"] = audioBytes.LongLength,
            ["recordingId"] = recordingId.ToString("D"),
            ["segment"] = 1,
            ["chunkIndex"] = 1,
            ["samples"] = samples,
        });
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(inputWithRecordingJson));
        var content = fixture.Content.Select(bytes => bytes.ToArray()).ToList();
        content.Add(recordingManifestBytes);
        content.Add(audioBytes);
        var withRecording = fixture with
        {
            Request = fixture.Request with
            {
                InputJson = inputWithRecordingJson,
                ManifestJson = manifest.ToJsonString(Json),
            },
            Content = content,
        };
        return AddAudioBlock(withRecording, recordingId);
    }

    private static string OriginalPhotoPath(JsonElement photo)
    {
        var originalAssetId = photo.GetProperty("originalAssetId").GetString();
        var extension = photo.GetProperty("originalMimeType").GetString() switch
        {
            "image/jpeg" => "jpg",
            "image/png" => "png",
            "image/webp" => "webp",
            _ => throw new InvalidOperationException("Unsupported photo original MIME type"),
        };
        return $"originals/{originalAssetId}.{extension}";
    }

    private static string PhotoBlockId(Fixture fixture)
    {
        var input = JsonNode.Parse(fixture.Request.InputJson)!.AsObject();
        return input["note"]!["blocks"]!.AsArray()
            .Single(block => block!["kind"]!.GetValue<string>() == "photo")!["id"]!
            .GetValue<string>();
    }

    private static string PhotoPath(Fixture fixture)
    {
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!.AsObject();
        return manifest["files"]!.AsArray()
            .Single(file => file!["kind"]!.GetValue<string>() == "Photo")!["path"]!
            .GetValue<string>();
    }

    private static long Sep(int day) =>
        new DateTimeOffset(2026, 9, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static byte[] PhotoBytes() =>
        Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGP8oKHBwMDAxMDAwMDAAAAP8gFEwVJxKAAAAABJRU5ErkJggg==");

    /// <summary>
    /// 按真实材料协议构造版本，可带内容保存时钟、照片或录音，并能按旧写入端形状省略时钟。
    /// 该夹具生成的 note.json、document.md 与清单均参与服务端校验、分片上传与持久化。
    /// </summary>
    private static Fixture BuildVersion(Guid noteId, Guid versionId, Guid? baseVersionId,
        long rootMillis, long noteCreatedMillis, int revision, string text,
        long? contentSaveMillis, (Guid BlockId, Guid AssetId, byte[] Bytes)? photo = null,
        (Guid RecordingId, int Samples)? recording = null, bool stripClock = false,
        string? markdownBlockId = null)
    {
        var blocks = new List<object>
        {
            new { id = markdownBlockId ?? Guid.NewGuid().ToString("D"), kind = "markdown", text }
        };
        var materials = new List<(string Path, string Kind, byte[] Bytes, string? BlockId)>();
        if (photo is { } picture)
        {
            blocks.Add(new
            {
                id = picture.BlockId.ToString("D"), kind = "photo",
                assetId = picture.AssetId.ToString("D"), mimeType = "image/png",
                sha256 = Hash(picture.Bytes)
            });
            materials.Add(($"assets/{picture.AssetId:D}.png", "Photo", picture.Bytes,
                picture.BlockId.ToString("D")));
        }
        var note = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["id"] = noteId.ToString("D"), ["title"] = "研究方法",
            ["revision"] = revision, ["createdAtMillis"] = noteCreatedMillis, ["blocks"] = blocks
        };
        if (!stripClock) note["updatedAtMillis"] = contentSaveMillis;
        var noteJson = JsonSerializer.Serialize(note, Json);
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var markdownParts = new List<string> { text };
        foreach (var material in materials) markdownParts.Add($"![照片]({material.Path})");
        var markdownText = string.Join("\n\n", markdownParts);
        var markdownBytes = Encoding.UTF8.GetBytes(markdownText);
        var input = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["id"] = versionId.ToString("D"), ["createdAtMillis"] = rootMillis,
            ["note"] = JsonSerializer.Deserialize<JsonElement>(noteJson),
            ["recordings"] = new List<object>()
        };
        var files = new List<object>
        {
            new { path = "note.json", kind = "Document", sha256 = Hash(noteBytes),
                sizeBytes = noteBytes.Length },
            new { path = "document.md", kind = "Markdown", sha256 = Hash(markdownBytes),
                sizeBytes = markdownBytes.Length }
        };
        var content = new List<byte[]> { noteBytes, markdownBytes };
        foreach (var (path, kind, bytes, blockId) in materials)
        {
            files.Add(new { path, kind, sha256 = Hash(bytes), sizeBytes = bytes.Length, blockId });
            content.Add(bytes);
        }
        if (recording is { } track)
        {
            var manifest = JsonSerializer.Serialize(new
            {
                id = track.RecordingId.ToString("D"), schemaVersion = 1, createdAtMillis = 1L,
                noteId = noteId.ToString("D"), phase = "Completed", currentSegment = 1,
                problem = (string?)null,
                chunks = new[] { new { segment = 1, index = 1, samples = track.Samples } }
            }, Json);
            var manifestBytes = Encoding.UTF8.GetBytes(manifest);
            input["recordings"] = new List<object>
            {
                JsonSerializer.Deserialize<JsonElement>(manifest)
            };
            var wav = WavBytes(track.Samples);
            var prefix = $"recordings/{track.RecordingId:D}";
            files.Add(new
            {
                path = $"{prefix}/manifest.json", kind = "RecordingManifest",
                sha256 = Hash(manifestBytes), sizeBytes = manifestBytes.Length,
                recordingId = track.RecordingId.ToString("D")
            });
            files.Add(new
            {
                path = $"{prefix}/s0001-c000001.wav", kind = "AudioChunk", sha256 = Hash(wav),
                sizeBytes = wav.Length, recordingId = track.RecordingId.ToString("D"),
                segment = 1, chunkIndex = 1, samples = track.Samples
            });
            content.Add(manifestBytes);
            content.Add(wav);
        }
        var contentJson = JsonSerializer.Serialize(input, Json);
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, versionId = versionId.ToString("D"), noteId = noteId.ToString("D"),
            revision, inputSha256 = Hash(Encoding.UTF8.GetBytes(contentJson)), files
        }, Json);
        return new(new(versionId, noteId, baseVersionId, contentJson, manifestJson, true), content,
            rootMillis, markdownBlockId);
    }

    private static byte[] WavBytes(int samples)
    {
        var wav = new byte[44 + samples * 2];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), (uint)(wav.Length - 8));
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24), 16_000);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28), 32_000);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40), (uint)(samples * 2));
        return wav;
    }

    /// <summary>真实上传并发布一个版本，读回该笔记在列表中的行。</summary>
    private async Task<NoteMaterialUploadStore.NativeNoteListEntry> UploadVersion(
        NoteMaterialUploadStore store, Fixture fixture)
    {
        await store.BeginAsync(_user, fixture.Request);
        await UploadAll(store, fixture);
        await store.CompleteAsync(_user, fixture.Request.VersionId);
        return (await store.ListForProcessingAsync(_user, 0, 20)).Items
            .Single(item => item.NoteId == fixture.Request.NoteId);
    }

    private async Task<NoteMaterialUploadStore.NativeNoteListPage> ListRows(
        NoteMaterialUploadStore store, int offset = 0, int limit = 20) =>
        await store.ListForProcessingAsync(_user, offset, limit);

    private async Task<NoteMaterialUploadStore.NativeNoteListPage> ListRows(
        NoteMaterialUploadStore store, int offset, int limit, NativeNoteSort sort) =>
        await store.ListForProcessingAsync(_user, offset, limit, sort);

    private static void AssertWav(byte[] bytes, int samples)
    {
        Assert.Equal(44 + samples * 2, bytes.Length);
        Assert.Equal("RIFF"u8.ToArray(), bytes[..4]);
        Assert.Equal("WAVEfmt "u8.ToArray(), bytes.AsSpan(8, 8).ToArray());
        Assert.Equal(16_000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24)));
        Assert.Equal(32_000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28)));
        Assert.Equal((uint)(samples * 2), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)));
    }

    private static bool FfmpegAvailable()
    {
        try
        {
            var start = new ProcessStartInfo("ffmpeg")
            {
                UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true
            };
            start.ArgumentList.Add("-version");
            using var process = Process.Start(start);
            if (process is null) return false;
            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task Error(int code, Func<Task> action) => Assert.Equal(code, (await Assert.ThrowsAsync<DomainException>(action)).ErrorCode);
    private async Task<byte[]> BundleAsync(NoteMaterialUploadStore store, Guid versionId)
    {
        using var output = new MemoryStream();
        await store.WriteBundleAsync(_user, versionId, output, CancellationToken.None);
        return output.ToArray();
    }
    private static async Task<string> ReadEntryAsync(ZipArchiveEntry entry)
    {
        await using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }
    private async Task UploadAll(NoteMaterialUploadStore store, Fixture fixture)
    {
        for (var file = 0; file < fixture.Content.Count; file++)
            for (var part = 0; part < (fixture.Content[file].Length + NoteMaterialUploadOptions.PartSizeBytes - 1) / NoteMaterialUploadOptions.PartSizeBytes; part++)
                await UploadPart(store, fixture, file, part);
    }
    private async Task UploadPart(NoteMaterialUploadStore store, Fixture fixture, int file, int part)
    {
        var bytes = fixture.Content[file]; var start = part * NoteMaterialUploadOptions.PartSizeBytes;
        var chunk = bytes.AsSpan(start, Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - start)).ToArray();
        await store.UploadPartAsync(_user, fixture.Request.VersionId, file, part, Hash(chunk), new MemoryStream(chunk));
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static Fixture CloneFixture(Fixture original)
    {
        var nextVersionId = Guid.NewGuid();
        var input = JsonNode.Parse(original.Request.InputJson)!.AsObject();
        input["id"] = nextVersionId.ToString("D");
        var note = input["note"]!.AsObject();
        note["title"] = "续写标题";
        note["revision"] = note["revision"]!.GetValue<int>() + 1;
        note["blocks"]![0]!["text"] = "## 研究方法\n\n续写正文。";
        var noteJson = note.ToJsonString(Json);
        var content = original.Content.Select(bytes => bytes.ToArray()).ToList();
        content[0] = Encoding.UTF8.GetBytes(noteJson);
        var manifest = JsonNode.Parse(original.Request.ManifestJson)!.AsObject();
        manifest["versionId"] = nextVersionId.ToString("D");
        manifest["revision"] = note["revision"]!.GetValue<int>();
        manifest["inputSha256"] = Hash(Encoding.UTF8.GetBytes(input.ToJsonString(Json)));
        manifest["files"]![0]!["sha256"] = Hash(content[0]);
        manifest["files"]![0]!["sizeBytes"] = content[0].LongLength;
        using (var parsedManifest = JsonDocument.Parse(original.Request.ManifestJson))
        {
            var photoPath = parsedManifest.RootElement.GetProperty("files")[2].GetProperty("path").GetString();
            var inkPath = parsedManifest.RootElement.GetProperty("files")[3].GetProperty("path").GetString();
            content[1] = Encoding.UTF8.GetBytes($"## 研究方法\n\n续写正文。\n\n![照片]({photoPath})\n\n![手写卡片]({inkPath})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->");
        }
        manifest["files"]![1]!["sha256"] = Hash(content[1]);
        manifest["files"]![1]!["sizeBytes"] = content[1].LongLength;
        var request = original.Request with
        {
            VersionId = nextVersionId,
            BaseVersionId = original.Request.VersionId,
            InputJson = input.ToJsonString(Json),
            ManifestJson = manifest.ToJsonString(Json),
        };
        return new(request, content);
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
    private sealed class MutableTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed record Fixture(BeginNoteMaterialUploadRequest Request, List<byte[]> Content,
        long RootMillis = 0, string? MarkdownBlockId = null)
    {
        internal static Fixture Create(int audioSamples = 160, Guid? noteId = null, Guid? baseId = null,
            byte[]? audio = null, string? audioFormat = null, bool includeFormat = true,
            long noteCreatedAtMillis = 1, long inputCreatedAtMillis = 1, byte[]? photoBytes = null)
            => Create(new[] { audioSamples }, noteId, baseId, audio == null ? null : new[] { audio }, audioFormat,
                includeFormat, noteCreatedAtMillis, inputCreatedAtMillis, photoBytes);

        internal static Fixture Create(IReadOnlyList<int> recordingSamples, Guid? noteId = null, Guid? baseId = null,
            IReadOnlyList<byte[]>? audio = null, string? audioFormat = null, bool includeFormat = true,
            long noteCreatedAtMillis = 1, long inputCreatedAtMillis = 1, byte[]? photoBytes = null)
        {
            var version = Guid.NewGuid(); var note = noteId ?? Guid.NewGuid();
            var recordings = recordingSamples.Select(_ => Guid.NewGuid()).ToArray();
            var photoBlock = Guid.NewGuid(); var photo = Guid.NewGuid(); var inkBlock = Guid.NewGuid();
            var opus = string.Equals(audioFormat, "opus", StringComparison.Ordinal);
            var png = photoBytes ?? Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGP8oKHBwMDAxMDAwMDAAAAP8gFEwVJxKAAAAABJRU5ErkJggg==");
            var ink = new { width = 320.0, height = 180.0, strokes = Array.Empty<object>() };
            var inkJson = JsonSerializer.Serialize(ink, Json); var inkPath = $"assets/{inkBlock:D}-{Hash(Encoding.UTF8.GetBytes(inkJson))}.png";
            var text = "## 研究方法\n\n保留全部课堂材料。";
            var noteJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1, id = note.ToString("D"), title = "研究方法", revision = 1,
                createdAtMillis = noteCreatedAtMillis,
                blocks = new object[]
                {
                    new { id = Guid.NewGuid().ToString("D"), kind = "markdown", text },
                    new { id = photoBlock.ToString("D"), kind = "photo", assetId = photo.ToString("D"), mimeType = "image/png", sha256 = Hash(png) },
                    new { id = inkBlock.ToString("D"), kind = "ink", ink }
                }
            }, Json);
            var sessionJson = recordings.Select((recording, index) =>
            {
                var chunk = new Dictionary<string, object?>
                {
                    ["segment"] = 1, ["index"] = 1, ["samples"] = recordingSamples[index]
                };
                if (opus)
                {
                    if (includeFormat) chunk["format"] = "opus";
                    chunk["mimeType"] = "audio/ogg";
                }
                return JsonSerializer.Serialize(new
                {
                    id = recording.ToString("D"), schemaVersion = 1, createdAtMillis = 1, noteId = note.ToString("D"),
                    phase = "Completed", currentSegment = 1, problem = (string?)null,
                    chunks = new[] { chunk }
                }, Json);
            }).ToArray();
            var input = JsonSerializer.Serialize(new
            {
                schemaVersion = 1, id = version.ToString("D"), createdAtMillis = inputCreatedAtMillis,
                note = JsonSerializer.Deserialize<JsonElement>(noteJson),
                recordings = sessionJson.Select(json => JsonSerializer.Deserialize<JsonElement>(json)).ToArray()
            }, Json);
            var markdown = $"{text}\n\n![照片](assets/{photo:D}.png)\n\n![手写卡片]({inkPath})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->";
            var audioBytes = audio ?? recordingSamples.Select(Wav).ToArray();
            var content = new List<byte[]> { Encoding.UTF8.GetBytes(noteJson), Encoding.UTF8.GetBytes(markdown), png, png };
            content.AddRange(sessionJson.Select(json => Encoding.UTF8.GetBytes(json)));
            content.AddRange(audioBytes);
            var extension = opus ? ".opus" : ".wav";
            var paths = new List<string> { "note.json", "document.md", $"assets/{photo:D}.png", inkPath };
            paths.AddRange(recordings.Select(recording => $"recordings/{recording:D}/manifest.json"));
            paths.AddRange(recordings.Select(recording => $"recordings/{recording:D}/s0001-c000001{extension}"));
            var kinds = new List<string> { "Document", "Markdown", "Photo", "InkPreview" };
            kinds.AddRange(recordings.Select(_ => "RecordingManifest"));
            kinds.AddRange(recordings.Select(_ => "AudioChunk"));
            var files = paths.Select((path, i) => new
            {
                path, kind = kinds[i], sha256 = Hash(content[i]), sizeBytes = content[i].Length,
                blockId = i == 2 ? photoBlock.ToString("D") : i == 3 ? inkBlock.ToString("D") : null,
                recordingId = i >= 4 ? recordings[(i - 4) % recordings.Length].ToString("D") : null,
                segment = kinds[i] == "AudioChunk" ? (int?)1 : null, chunkIndex = kinds[i] == "AudioChunk" ? (int?)1 : null,
                samples = kinds[i] == "AudioChunk" ? (long?)recordingSamples[(i - 4) % recordings.Length] : null
            }).ToArray();
            var manifest = JsonSerializer.Serialize(new { schemaVersion = 1, versionId = version.ToString("D"), noteId = note.ToString("D"),
                revision = 1, inputSha256 = Hash(Encoding.UTF8.GetBytes(input)), files }, Json);
            return new(new(version, note, baseId, input, manifest, true), content);
        }

        private static byte[] Wav(int audioSamples)
        {
            var wav = new byte[44 + audioSamples * 2];
            "RIFF"u8.CopyTo(wav); BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), (uint)(wav.Length - 8));
            "WAVEfmt "u8.CopyTo(wav.AsSpan(8)); BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16), 16);
            BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20), 1); BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24), 16_000); BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28), 32_000);
            BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32), 2); BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34), 16);
            "data"u8.CopyTo(wav.AsSpan(36)); BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40), (uint)(audioSamples * 2));
            return wav;
        }
    }
}
