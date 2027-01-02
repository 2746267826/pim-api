using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Secrets;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteAsrTests : IAsyncLifetime
{
    private const string Route = "/api/v1/native-notes/asr-tasks";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-note-asr", Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<Program> _factory = null!;
    private WebApplication _provider = null!;
    private HttpClient _client = null!;
    private Guid _owner;
    private AiModelDto _model = null!;
    private AiAsrDestinationConsent _consent = null!;
    private int _calls;
    private int _failCall;
    private bool _block;
    private bool _truncateFirst;
    private int? _truncateCall;
    private int? _emptyCall;
    private string? _responseOverride;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<byte[]> _received = [];

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
        _provider = builder.Build();
        _provider.MapPost("/v1/chat/completions", async (HttpRequest request) =>
        {
            var call = Interlocked.Increment(ref _calls);
            using var doc = await JsonDocument.ParseAsync(request.Body);
            var audio = doc.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("input_audio");
            var raw = audio.GetProperty("data").GetString()!;
            var comma = raw.Contains(',') ? raw[(raw.IndexOf(',') + 1)..] : raw;
            var bytes = Convert.FromBase64String(comma);
            lock (_received) _received.Add(bytes);
            Assert.InRange(bytes.Length, 46, 1_920_044);
            if (audio.GetProperty("format").GetString() == "ogg")
            {
                Assert.True(bytes.Length >= 4 && bytes[0] == (byte)'O' && bytes[1] == (byte)'g' &&
                    bytes[2] == (byte)'g' && bytes[3] == (byte)'S');
            }
            else
            {
                Assert.Equal(bytes.Length - 44, (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)));
            }
            _started.TrySetResult(); if (_block) await _release.Task;
            if (call == _failCall) return Results.StatusCode(503);
            var truncated = (_truncateFirst && call == 1) || call == _truncateCall;
            return Results.Json(new { id = "synthetic-note-asr-" + call, @object = "chat.completion", created = 1780000000, model = "mimo-v2.5-asr",
                choices = new[] { new { index = 0, finish_reason = truncated ? "length" : "stop",
                    message = new { role = "assistant", content = truncated
                        ? "0-1 | A: 丢弃的截断尾段"
                        : call == _emptyCall ? "   "
                        : _responseOverride ?? (_truncateFirst ? $"0-1 | A: 合成分片转写 {call}" : "合成分片转写 " + call) } } },
                usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15,
                    prompt_tokens_details = new { audio_tokens = 10 } } });
        });
        await _provider.StartAsync();
        _factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("durable-asr"))
            .WithSyntheticAiInputCapabilities()
            .WithWebHostBuilder(b => b.UseEnvironment("Test").UseSetting("NativeNotes:StorageRoot", Path.Combine(_root, "materials"))
                .UseSetting("ManagedStorage:Root", Path.Combine(_root, "binary")).UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys"))
                .UseSetting("NativeNotes:FfmpegPath", Path.Combine(_root, "missing-ffmpeg")));
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "note-asr-owner", "admin");
        _owner = session.UserId; _client = AuthRegistrationTestHost.Authed(_factory, session.AccessToken);
        _model = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models", new SaveAiModelRequest("分片ASR",
            _provider.Urls.Single() + "/v1/", "mimo-v2.5-asr", true, [AiModelCapability.Transcription], 30, 123, "synthetic-key", AsrPresetId: "mimo-asr")));
        var runtime = await Data<AiModelSettingsDto>(await _client.GetAsync("/api/v1/ai/model-settings"));
        _ = await Data<AiModelSettingsDto>(await _client.PutAsJsonAsync("/api/v1/ai/model-settings", new SaveAiModelSettingsRequest(runtime.Revision, true, null, null, _model.Id)));
        _consent = new(_model.Id, _model.Revision, _model.BaseUrl + "chat/completions", "mimo-asr", "1", true);
    }

    [Fact]
    public async Task AllAudioBeyondSingleCallLimitHasExactCoverageOffsetsAndOwnerOnlyTranscripts()
    {
        var fixture = Patterned(NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 181)); await Upload(fixture);
        var request = Start(fixture);
        var sources = await Data<NoteAsrSourcesDto>(await _client.GetAsync(Route + "/sources"));
        Assert.Equal(fixture.Request.VersionId, Assert.Single(sources.Items).VersionId);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, request));
        Assert.Equal(4, task.TotalSegments); Assert.Equal(16_000L * 181, task.TotalSamples);
        await Run(task.TaskId); task = await Get(task.TaskId);
        Assert.Equal("Succeeded", task.Phase); Assert.Equal(task.TotalSamples, task.CompletedSamples);
        var parts = await Segments(task.TaskId);
        Assert.Equal(new long[] { 0, 960_000, 1_920_000, 2_880_000 }, parts.Items.Select(x => x.SourceOffsetSamples));
        Assert.Equal(new long[] { 960_000, 960_000, 960_000, 16_000 }, parts.Items.Select(x => x.Samples));
        Assert.All(parts.Items, x => { Assert.Equal("Succeeded", x.Status); Assert.NotNull(x.Transcript); Assert.Single(x.Attempts); });
        Assert.Equal(fixture.Content[^1].AsSpan(44).ToArray(), _received.SelectMany(x => x.Skip(44)).ToArray());
        var replay = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, request));
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(Route, request with { Language = "en" })).StatusCode);
        await Run(task.TaskId); Assert.Equal(4, _calls); Assert.Equal(task.InputSha256, replay.InputSha256);
        using var scope = _factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        Assert.Equal(4, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner && x.SourceObjectId == task.TaskId.ToString()));
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "other-admin", "admin");
        using var stranger = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{Route}/{task.TaskId}/segments")).StatusCode);
        Assert.Empty(await Data<NoteAsrTaskDto[]>(await stranger.GetAsync(Route)));
        Assert.Empty((await Data<NoteAsrSourcesDto>(await stranger.GetAsync(Route + "/sources"))).Items);
    }

    [Fact]
    public async Task SegmentRetranscriptionSendsOnlyTheSelectedAudioAndPreservesAnEditUntilAdopted()
    {
        var fixture = Patterned(NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 121));
        await Upload(fixture);
        var source = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        await Run(source.TaskId);
        source = await Get(source.TaskId);
        var before = (await Segments(source.TaskId)).Items;
        var endpoint = $"{Route}/{source.TaskId}/segments/1";
        var retry = new RetryNoteAsrRequest(Guid.NewGuid(), _owner, source.Revision, [1], _consent, true);
        var child = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(endpoint + "/retranscribe", retry));
        Assert.Equal(1, child.TotalSegments);
        Assert.Equal(1, child.SourceSegmentIndex);
        Assert.Equal(child.TaskId, (await Data<NoteAsrTaskDto>(
            await _client.PostAsJsonAsync(endpoint + "/retranscribe", retry))).TaskId);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(
            $"{Route}/{source.TaskId}/segments/0/retranscribe", retry with { SegmentIndexes = [0] })).StatusCode);
        source = await Get(source.TaskId);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(endpoint + "/retranscribe",
            retry with { RetryId = Guid.NewGuid(), ExpectedRevision = source.Revision })).StatusCode);
        Assert.Equal(before[1].Transcript, (await Segments(source.TaskId)).Items[1].Transcript);
        await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(endpoint + "/transcript",
            new NoteAsrSegmentTranscriptRequest(Guid.NewGuid(), _owner, source.Revision, "人工修订")));

        await Run(child.TaskId);
        await Run(child.TaskId);
        Assert.Equal(4, _calls);
        Assert.Equal(_received[1], _received[3]);
        var after = (await Segments(source.TaskId)).Items;
        Assert.Equal(before[0].Transcript, after[0].Transcript);
        Assert.Equal(before[2].Transcript, after[2].Transcript);
        Assert.Equal("人工修订", after[1].Transcript);
        Assert.Equal("合成分片转写 4", after[1].PendingTranscript);
        Assert.Equal(before[1].RecordingOffsetSamples, after[1].RecordingOffsetSamples);
        source = await Get(source.TaskId);
        await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(endpoint + "/transcript-result",
            new NoteAsrSegmentResultRequest(Guid.NewGuid(), _owner, source.Revision, "new")));
        var adopted = (await Segments(source.TaskId)).Items[1];
        Assert.Equal("合成分片转写 4", adopted.Transcript);
        Assert.Null(adopted.PendingTranscript);
        Assert.False(adopted.TranscriptManuallyModified);
    }

    [Fact]
    public async Task EmptySegmentRetranscriptionClosesChildWithoutPendingTextAndAllowsAnotherRetry()
    {
        var fixture = Patterned(NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 121));
        await Upload(fixture);
        var source = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        await Run(source.TaskId);
        source = await Get(source.TaskId);
        var original = (await Segments(source.TaskId)).Items[1].Transcript;
        Assert.False(string.IsNullOrWhiteSpace(original));
        var endpoint = $"{Route}/{source.TaskId}/segments/1";
        var retry = new RetryNoteAsrRequest(Guid.NewGuid(), _owner, source.Revision, [1], _consent, true);
        var child = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(endpoint + "/retranscribe", retry));

        source = await Get(source.TaskId);
        _ = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(endpoint + "/transcript",
            new NoteAsrSegmentTranscriptRequest(Guid.NewGuid(), _owner, source.Revision, "人工修订")));
        _emptyCall = _calls + 1;
        await Run(child.TaskId);

        var segment = (await Segments(source.TaskId)).Items[1];
        Assert.Equal("Succeeded", segment.RetranscriptionStatus);
        Assert.Equal("人工修订", segment.Transcript);
        Assert.Null(segment.PendingTranscript);
        Assert.True(segment.TranscriptManuallyModified);

        source = await Get(source.TaskId);
        var next = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(endpoint + "/retranscribe",
            retry with { RetryId = Guid.NewGuid(), ExpectedRevision = source.Revision }));
        Assert.NotEqual(child.TaskId, next.TaskId);
        Assert.Equal(1, next.SourceSegmentIndex);
    }

    [Fact]
    public async Task RestoringANeverSentNoContentSegmentRequiresAnExplicitRetranscription()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 61);
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        var endpoint = $"{Route}/{task.TaskId}/segments/0";
        var mark = new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), _owner, task.Revision);
        var marked = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(endpoint + "/no-content", mark));
        var replay = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(endpoint + "/no-content", mark));
        Assert.Equal(marked.Revision, replay.Revision);
        Assert.Equal(1, marked.NoContentSegments);
        Assert.Equal(960_000, marked.CompletedSamples);
        await Run(task.TaskId);
        Assert.Single(_received);
        Assert.Equal(32_044, _received[0].Length);
        task = await Get(task.TaskId);
        Assert.Equal("Succeeded", task.Phase);
        await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(endpoint + "/restore-no-content",
            new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), _owner, task.Revision)));
        var restored = (await Segments(task.TaskId)).Items[0];
        Assert.Equal("Incomplete", restored.Status);
        Assert.True(restored.AwaitingExplicitRetranscription);
        Assert.Null(restored.Transcript);
        await Run(task.TaskId);
        Assert.Single(_received);
    }

    [Fact]
    public async Task LocalNoContentDispositionDoesNotWaitForProviderReceipt()
    {
        var current = await Data<NoteAsrRouteConfigDto>(await _client.GetAsync(
            "/api/v1/native-notes/asr-routing/config"));
        _ = await Data<NoteAsrRouteConfigDto>(await _client.PutAsJsonAsync(
            "/api/v1/native-notes/asr-routing/config", new UpdateNoteAsrRouteConfigRequest(
                current.Revision, NoteAsrRoute.Local, "local-whisper", "test-v1", null, "local-v1")));
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000);
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        Assert.Equal(NoteAsrRoute.Local, task.Route);

        task = await Get(task.TaskId);
        _ = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/no-content",
            new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), _owner, task.Revision)));

        var state = await _factory.Services.GetRequiredService<NoteAsrTaskStore>()
            .ReadAsync(_owner, task.TaskId, CancellationToken.None);
        Assert.Empty(state.Steps[0].NoContentPendingRequestIds);
    }

    [Fact]
    public async Task SourcePagesDistinguishAnInterleavedHistoryFromAStableSetWithTheSameTotal()
    {
        for (var i = 0; i < 5; i++)
            await Upload(NoteMaterialUploadStoreTests.Fixture.Create(Array.Empty<int>()));
        var sources = await Data<NoteAsrSourcesDto>(await _client.GetAsync(
            Route + "/sources?offset=0&limit=5&includeUploading=true"));
        Assert.Equal(5, sources.Total);
        var a = sources.Items[0];
        var b = sources.Items[1];
        var middle = sources.Items[2];
        var c = sources.Items[3];
        var d = sources.Items[4];
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();

        async Task Swap(NoteAsrSourceDto[] remove, NoteAsrSourceDto[] restore)
        {
            foreach (var source in remove)
                await store.RecycleAsync(_owner, source.NoteId, expectedRevision: null);
            foreach (var source in restore)
                await store.RestoreAsync(_owner, source.NoteId, expectedRevision: null);
        }

        async Task<JsonObject> Read(int offset, params Guid[] expectedIds)
        {
            using var response = await _client.GetAsync(
                $"{Route}/sources?offset={offset}&limit=2&includeUploading=true");
            var page = await Data<JsonObject>(response);
            Assert.Equal(3, page["total"]!.GetValue<int>());
            Assert.Equal(offset, page["offset"]!.GetValue<int>());
            Assert.Equal(expectedIds, page["items"]!.AsArray()
                .Select(row => row!["versionId"]!.GetValue<Guid>()).ToArray());
            return page;
        }

        // Serve A,middle,C for the prefix and B,middle,D for the tail. A and D
        // never coexist, even during the transitions. Rechecking both pages
        // observes the same disjoint keys with the same phases and current flags.
        await Swap([b, d], []);
        var first = await Read(0, a.VersionId, middle.VersionId);
        await Swap([a, c], [b, d]);
        var last = await Read(2, d.VersionId);
        await Swap([d, b], [c, a]);
        var firstAgain = await Read(0, a.VersionId, middle.VersionId);
        await Swap([a, c], [b, d]);
        var lastAgain = await Read(2, d.VersionId);

        // Only now create the stable A,middle,D set as a positive control.
        await Swap([b], [a]);
        var stableFirst = await Read(0, a.VersionId, middle.VersionId);
        var stableLast = await Read(2, d.VersionId);
        Assert.True(JsonNode.DeepEquals(stableFirst, await Read(0, a.VersionId, middle.VersionId)));
        Assert.True(JsonNode.DeepEquals(stableLast, await Read(2, d.VersionId)));
        Assert.False(JsonNode.DeepEquals(first, stableFirst) && JsonNode.DeepEquals(last, stableLast) &&
            JsonNode.DeepEquals(firstAgain, stableFirst) && JsonNode.DeepEquals(lastAgain, stableLast),
            "The source responses for two alternating histories are indistinguishable from a stable " +
            "history. A client can publish A,middle,D although A and D never coexisted while paging.");
        static string Snapshot(JsonObject page) => page["snapshotId"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(Snapshot(first)));
        Assert.Equal(Snapshot(first), Snapshot(firstAgain));
        Assert.Equal(Snapshot(last), Snapshot(lastAgain));
        Assert.Equal(Snapshot(stableFirst), Snapshot(stableLast));
        Assert.NotEqual(Snapshot(first), Snapshot(last));
        Assert.NotEqual(Snapshot(first), Snapshot(stableFirst));
        Assert.NotEqual(Snapshot(last), Snapshot(stableLast));
    }

    [Fact]
    public async Task SourcesSnapshotChangesForPhaseAndCurrentWithoutAddingOrReorderingVersions()
    {
        var original = NoteMaterialUploadStoreTests.Fixture.Create(Array.Empty<int>());
        await Upload(original);
        var candidate = NoteMaterialUploadStoreTests.Fixture.Create(Array.Empty<int>(), noteId: original.Request.NoteId);
        await Begin(candidate);
        async Task<NoteAsrSourcesSnapshotDto> Read() => await Data<NoteAsrSourcesSnapshotDto>(
            await _client.GetAsync(Route + "/sources?includeUploading=true"));

        var pending = await Read();
        // Completing against the stale base changes only the candidate's phase and derived conflict flag.
        await Upload(candidate);
        var conflict = await Read();
        Assert.Equal("Uploading", pending.Items.Single(i => i.VersionId == candidate.Request.VersionId).Phase);
        Assert.Equal("Conflict", conflict.Items.Single(i => i.VersionId == candidate.Request.VersionId).Phase);
        Assert.Equal(pending.Items.Select(i => (i.VersionId, i.IsCurrent)),
            conflict.Items.Select(i => (i.VersionId, i.IsCurrent)));
        Assert.NotEqual(pending.SnapshotId, conflict.SnapshotId);

        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await store.PromoteAsync(_owner, candidate.Request.VersionId, original.Request.VersionId);
        var candidateCurrent = await Read();
        await store.PromoteAsync(_owner, original.Request.VersionId, candidate.Request.VersionId);
        var originalCurrent = await Read();
        Assert.Equal(candidateCurrent.Items.Select(i => (i.VersionId, i.Phase)),
            originalCurrent.Items.Select(i => (i.VersionId, i.Phase)));
        Assert.Equal(candidate.Request.VersionId, Assert.Single(candidateCurrent.Items, i => i.IsCurrent).VersionId);
        Assert.Equal(original.Request.VersionId, Assert.Single(originalCurrent.Items, i => i.IsCurrent).VersionId);
        Assert.NotEqual(candidateCurrent.SnapshotId, originalCurrent.SnapshotId);
    }

    [Fact]
    public async Task SourcesIncludeUploadingOnlyOnRequestWithStoredPhaseAndStablePaging()
    {
        var submitted = new List<NoteMaterialUploadStoreTests.Fixture>();
        for (var index = 0; index < 4; index++)
        {
            var fixture = NoteMaterialUploadStoreTests.Fixture.Create(160 + index);
            await Upload(fixture);
            submitted.Add(fixture);
        }

        var conflictNote = Guid.NewGuid();
        var conflictBase = NoteMaterialUploadStoreTests.Fixture.Create(noteId: conflictNote);
        await Upload(conflictBase);
        var conflictCandidate = NoteMaterialUploadStoreTests.Fixture.Create(noteId: conflictNote);
        await Upload(conflictCandidate);

        var uploading = NoteMaterialUploadStoreTests.Fixture.Create(160);
        await Begin(uploading);
        var emptyUploading = NoteMaterialUploadStoreTests.Fixture.Create(Array.Empty<int>());
        await Begin(emptyUploading);
        var expiredUploading = NoteMaterialUploadStoreTests.Fixture.Create(160);
        await Begin(expiredUploading);

        var recycledNote = Guid.NewGuid();
        var recycledSubmitted = NoteMaterialUploadStoreTests.Fixture.Create(noteId: recycledNote);
        await Upload(recycledSubmitted);
        var recycledUploading = NoteMaterialUploadStoreTests.Fixture.Create(noteId: recycledNote);
        await Begin(recycledUploading);
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<NoteMaterialUploadStore>()
                .RecycleAsync(_owner, recycledNote, expectedRevision: null);

        var submittedExpected = new[]
        {
            submitted[0].Request.VersionId, submitted[1].Request.VersionId,
            submitted[2].Request.VersionId, submitted[3].Request.VersionId,
            conflictBase.Request.VersionId, conflictCandidate.Request.VersionId
        };
        var expected = submittedExpected.Concat(new[]
        {
            uploading.Request.VersionId, emptyUploading.Request.VersionId
        }).ToArray();
        var phases = new Dictionary<Guid, string>
        {
            [submitted[0].Request.VersionId] = "Uploaded",
            [submitted[1].Request.VersionId] = "Uploaded",
            [submitted[2].Request.VersionId] = "Uploaded",
            [submitted[3].Request.VersionId] = "Uploaded",
            [conflictBase.Request.VersionId] = "Uploaded",
            [conflictCandidate.Request.VersionId] = "Conflict",
            [uploading.Request.VersionId] = "Uploading",
            [emptyUploading.Request.VersionId] = "Uploading",
            [recycledSubmitted.Request.VersionId] = "Uploaded",
            [recycledUploading.Request.VersionId] = "Uploading"
        };

        var ledgerPath = Path.Combine(_root, "materials", _owner.ToString("D"), "ledger.json");
        var ledger = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!.AsObject();
        var createdAt = DateTimeOffset.Parse("2026-12-01T00:00:20Z");
        foreach (var versionId in expected
                     .Concat(new[] { recycledSubmitted.Request.VersionId, recycledUploading.Request.VersionId,
                         expiredUploading.Request.VersionId }))
        {
            ledger["versions"]![versionId.ToString("D")]!["createdAt"] = createdAt.ToString("O");
            createdAt = createdAt.AddSeconds(-1);
        }
        ledger["versions"]![expiredUploading.Request.VersionId.ToString("D")]!["expiresAt"] =
            DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O");
        await File.WriteAllTextAsync(ledgerPath, ledger.ToJsonString(Json));
        var ledgerBytes = await File.ReadAllBytesAsync(ledgerPath);

        async Task<List<NoteAsrSourcesDto>> ReadPagesAsync(string query, int total)
        {
            var pages = new List<NoteAsrSourcesDto>();
            for (var offset = 0; offset < total; offset += 2)
            {
                var page = await Data<NoteAsrSourcesDto>(
                    await _client.GetAsync($"{Route}/sources?offset={offset}&limit=2{query}"));
                Assert.Equal(total, page.Total);
                pages.Add(page);
            }
            return pages;
        }

        var defaultPages = await ReadPagesAsync("", submittedExpected.Length);
        var defaultItems = defaultPages.SelectMany(page => page.Items).ToArray();
        Assert.Equal(submittedExpected, defaultItems.Select(item => item.VersionId));
        Assert.Equal(new[] { "Uploaded", "Uploaded", "Uploaded", "Uploaded", "Uploaded", "Conflict" },
            defaultItems.Select(item => item.Phase));
        Assert.DoesNotContain(defaultItems, item => item.Phase == "Uploading");
        Assert.DoesNotContain(defaultItems, item =>
            item.VersionId == recycledSubmitted.Request.VersionId ||
            item.VersionId == recycledUploading.Request.VersionId ||
            item.VersionId == expiredUploading.Request.VersionId);

        var explicitFalse = await Data<NoteAsrSourcesDto>(await _client.GetAsync(
            Route + "/sources?offset=0&limit=50&includeUploading=false"));
        Assert.Equal(submittedExpected.Length, explicitFalse.Total);
        Assert.Equal(submittedExpected, explicitFalse.Items.Select(item => item.VersionId));

        var includedPages = await ReadPagesAsync("&includeUploading=true", expected.Length);
        var included = includedPages.SelectMany(page => page.Items).ToArray();
        Assert.Equal(expected, included.Select(item => item.VersionId));
        Assert.Equal(expected.Length, included.Select(item => item.VersionId).Distinct().Count());
        Assert.All(included, item => Assert.Equal(phases[item.VersionId], item.Phase));
        var storedLedger = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!.AsObject();
        Assert.All(included, item => Assert.Equal(
            storedLedger["versions"]![item.VersionId.ToString("D")]!["phase"]!.GetValue<string>(),
            item.Phase));
        Assert.DoesNotContain(included, item =>
            item.VersionId == recycledSubmitted.Request.VersionId ||
            item.VersionId == recycledUploading.Request.VersionId ||
            item.VersionId == expiredUploading.Request.VersionId);
        // Source reads no longer mutate the ledger: the expired row stays until a write or
        // maintenance path prunes it, and no deletion intent is added on this path.
        Assert.True(storedLedger["versions"]!.AsObject()
            .ContainsKey(expiredUploading.Request.VersionId.ToString("D")));
        Assert.Empty(storedLedger["deletions"]!.AsArray());
        Assert.Equal(ledgerBytes, await File.ReadAllBytesAsync(ledgerPath));

        var uploadingItem = Assert.Single(included, item => item.VersionId == uploading.Request.VersionId);
        Assert.Equal(1, uploadingItem.Recordings);
        Assert.Equal(160L, uploadingItem.TotalSamples);
        Assert.Equal(NoteAsrPlan.SampleRate, uploadingItem.SampleRate);
        var emptyItem = Assert.Single(included, item => item.VersionId == emptyUploading.Request.VersionId);
        Assert.Equal(0, emptyItem.Recordings);
        Assert.Equal(0L, emptyItem.TotalSamples);
        Assert.Equal(NoteAsrPlan.SampleRate, emptyItem.SampleRate);

        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "uploading-source-other");
        using var otherClient = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        var otherSubmitted = NoteMaterialUploadStoreTests.Fixture.Create();
        await UploadAs(other.UserId, otherSubmitted);
        var otherUploading = NoteMaterialUploadStoreTests.Fixture.Create();
        await BeginAs(other.UserId, otherUploading);
        var otherSources = await Data<NoteAsrSourcesDto>(await otherClient.GetAsync(
            Route + "/sources?offset=0&limit=50&includeUploading=true"));
        Assert.Equal(2, otherSources.Total);
        Assert.Contains(otherSources.Items, item => item.VersionId == otherSubmitted.Request.VersionId);
        Assert.Contains(otherSources.Items, item => item.VersionId == otherUploading.Request.VersionId);
        Assert.DoesNotContain(otherSources.Items, item => item.VersionId == uploading.Request.VersionId ||
            item.VersionId == submitted[0].Request.VersionId);
        Assert.DoesNotContain(included, item => item.VersionId == otherSubmitted.Request.VersionId ||
            item.VersionId == otherUploading.Request.VersionId);

        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync(Route + "/sources?includeUploading=true")).StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var owner = await db.Users.SingleAsync(x => x.Id == _owner);
            owner.IsActive = false;
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _client.GetAsync(Route + "/sources?includeUploading=true")).StatusCode);
    }

    [SkippableFact]
    public async Task DefaultSourcesSucceedWithoutPruneWritesWhenExpiredUploadingIsUnwritable()
    {
        Skip.If(OperatingSystem.IsWindows(),
            "POSIX directory permissions are required to block new ledger files");
        var submitted = NoteMaterialUploadStoreTests.Fixture.Create(160);
        await Upload(submitted);
        var expired = NoteMaterialUploadStoreTests.Fixture.Create(160);
        await Begin(expired);
        var ledgerPath = LedgerPath();
        await ExpireUploadingAsync(ledgerPath, expired.Request.VersionId);
        var ledgerBefore = await File.ReadAllBytesAsync(ledgerPath);

        NoteAsrSourcesDto defaultSources = null!;
        NoteAsrSourcesDto explicitFalse = null!;
        await WithReadOnlyFolderAsync(Path.GetDirectoryName(ledgerPath)!, async () =>
        {
            defaultSources = await Data<NoteAsrSourcesDto>(await _client.GetAsync(Route + "/sources"));
            explicitFalse = await Data<NoteAsrSourcesDto>(await _client.GetAsync(
                Route + "/sources?offset=0&limit=50&includeUploading=false"));
        });

        Assert.Equal(1, defaultSources.Total);
        var defaultItem = Assert.Single(defaultSources.Items);
        Assert.Equal(submitted.Request.VersionId, defaultItem.VersionId);
        Assert.Equal("Uploaded", defaultItem.Phase);
        Assert.Equal(1, explicitFalse.Total);
        Assert.Equal(submitted.Request.VersionId, Assert.Single(explicitFalse.Items).VersionId);
        Assert.DoesNotContain(defaultSources.Items.Concat(explicitFalse.Items),
            item => item.Phase == "Uploading" || item.VersionId == expired.Request.VersionId);
        Assert.Equal(ledgerBefore, await File.ReadAllBytesAsync(ledgerPath));
    }

    [SkippableFact]
    public async Task IncludeUploadingExcludesExpiredRowsOnUnprunedLedgerWhenCleanupCannotWrite()
    {
        Skip.If(OperatingSystem.IsWindows(),
            "POSIX directory permissions are required to block new ledger files");
        var submitted = NoteMaterialUploadStoreTests.Fixture.Create(160);
        await Upload(submitted);
        var uploading = NoteMaterialUploadStoreTests.Fixture.Create(160);
        await Begin(uploading);
        var expired = NoteMaterialUploadStoreTests.Fixture.Create(160);
        await Begin(expired);
        var ledgerPath = LedgerPath();
        await ExpireUploadingAsync(ledgerPath, expired.Request.VersionId);

        NoteAsrSourcesDto sources = null!;
        await WithReadOnlyFolderAsync(Path.GetDirectoryName(ledgerPath)!, async () =>
        {
            sources = await Data<NoteAsrSourcesDto>(await _client.GetAsync(
                Route + "/sources?offset=0&limit=50&includeUploading=true"));
        });

        Assert.Equal(2, sources.Total);
        Assert.Contains(sources.Items, item =>
            item.VersionId == submitted.Request.VersionId && item.Phase == "Uploaded");
        Assert.Contains(sources.Items, item =>
            item.VersionId == uploading.Request.VersionId && item.Phase == "Uploading");
        Assert.DoesNotContain(sources.Items, item => item.VersionId == expired.Request.VersionId);
    }

    [SkippableFact]
    public async Task ConsecutiveSourceQueriesSucceedWhenPendingDeletionCannotBePurged()
    {
        Skip.If(OperatingSystem.IsWindows(),
            "POSIX directory permissions are required to block physical deletion");
        var submitted = NoteMaterialUploadStoreTests.Fixture.Create(160);
        await Upload(submitted);
        var uploading = NoteMaterialUploadStoreTests.Fixture.Create(160);
        await Begin(uploading);
        var expired = NoteMaterialUploadStoreTests.Fixture.Create(160);
        await Begin(expired);
        var ledgerPath = LedgerPath();
        await ExpireUploadingAsync(ledgerPath, expired.Request.VersionId);
        await MoveVersionToDeletionsAsync(ledgerPath, expired.Request.VersionId);
        var ledgerBefore = await File.ReadAllBytesAsync(ledgerPath);
        var expiredFolder = Path.Combine(_root, "materials", _owner.ToString("D"),
            expired.Request.VersionId.ToString("D"));

        NoteAsrSourcesDto defaultSources = null!;
        NoteAsrSourcesDto explicitFalse = null!;
        NoteAsrSourcesDto included = null!;
        await WithReadOnlyFolderAsync(expiredFolder, async () =>
        {
            defaultSources = await Data<NoteAsrSourcesDto>(await _client.GetAsync(Route + "/sources"));
            explicitFalse = await Data<NoteAsrSourcesDto>(await _client.GetAsync(
                Route + "/sources?offset=0&limit=50&includeUploading=false"));
            included = await Data<NoteAsrSourcesDto>(await _client.GetAsync(
                Route + "/sources?offset=0&limit=50&includeUploading=true"));
        });

        Assert.Equal(1, defaultSources.Total);
        var defaultItem = Assert.Single(defaultSources.Items);
        Assert.Equal(submitted.Request.VersionId, defaultItem.VersionId);
        Assert.Equal("Uploaded", defaultItem.Phase);
        Assert.Equal(1, explicitFalse.Total);
        Assert.Equal(submitted.Request.VersionId, Assert.Single(explicitFalse.Items).VersionId);
        Assert.DoesNotContain(defaultSources.Items.Concat(explicitFalse.Items),
            item => item.Phase == "Uploading" || item.VersionId == expired.Request.VersionId);

        Assert.Equal(2, included.Total);
        Assert.Contains(included.Items, item =>
            item.VersionId == submitted.Request.VersionId && item.Phase == "Uploaded");
        Assert.Contains(included.Items, item =>
            item.VersionId == uploading.Request.VersionId && item.Phase == "Uploading");
        Assert.DoesNotContain(included.Items, item => item.VersionId == expired.Request.VersionId);

        Assert.Equal(ledgerBefore, await File.ReadAllBytesAsync(ledgerPath));
        var ledgerAfter = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!.AsObject();
        var expiredKey = expired.Request.VersionId.ToString("D");
        Assert.False(ledgerAfter["versions"]!.AsObject().ContainsKey(expiredKey));
        Assert.Equal(new[] { expiredKey },
            ledgerAfter["deletions"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.True(File.Exists(Path.Combine(expiredFolder, "request.json")));
    }

    [Fact]
    public async Task FailureRetryOnlyAddsOneAttemptForSelectedFailedSegmentAndKeepsSuccessfulReceipts()
    {
        _failCall = 2; var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 121); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture))); await Run(task.TaskId);
        task = await Get(task.TaskId); Assert.Equal("NeedsAttention", task.Phase); Assert.Equal(2, task.CompletedSegments);
        var before = await Segments(task.TaskId); Assert.Equal("Failed", before.Items[1].Status);
        await Run(task.TaskId); Assert.Equal(3, _calls);
        var retry = new RetryNoteAsrRequest(Guid.NewGuid(), _owner, task.Revision, [1], _consent, true);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync($"{Route}/{task.TaskId}/retry", retry with { AcknowledgePossibleDuplicateCharge = false })).StatusCode);
        _ = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync($"{Route}/{task.TaskId}/retry", retry));
        _ = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync($"{Route}/{task.TaskId}/retry", retry));
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync($"{Route}/{task.TaskId}/retry", retry with { SegmentIndexes = [0] })).StatusCode);
        await Run(task.TaskId); var after = await Segments(task.TaskId);
        Assert.Equal(4, _calls); Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);
        Assert.Equal(before.Items[0].Attempts[0].LogId, after.Items[0].Attempts[0].LogId);
        Assert.Equal(before.Items[2].Attempts[0].LogId, after.Items[2].Attempts[0].LogId);
        Assert.Equal(2, after.Items[1].Attempts.Count); Assert.Equal("Failed", after.Items[1].Attempts[0].Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync($"{Route}/{task.TaskId}/retry", retry with { RetryId = Guid.NewGuid(), ExpectedRevision = (await Get(task.TaskId)).Revision, SegmentIndexes = [0] })).StatusCode);
    }

    [Fact]
    public async Task ReopenedCheckpointReconcilesReceiptAfterResultSavedWithoutResendingAudio()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture))); await Run(task.TaskId);
        var path = TaskPath(task.TaskId); var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var attempt = checkpoint["steps"]![0]!["attempts"]![0]!;
        attempt["status"] = "Running"; attempt["logId"] = null;
        await File.WriteAllTextAsync(path, checkpoint.ToJsonString());
        await Run(task.TaskId); Assert.Equal(1, _calls); Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);
        Assert.NotNull((await Segments(task.TaskId)).Items[0].Attempts[0].LogId);
    }

    [Fact]
    public async Task ExclusiveRunnerAndStopDuringProviderCallKeepCurrentResultAndDoNotSendRemainingAudio()
    {
        _block = true; var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 61); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        var running = Run(task.TaskId); await _started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Run(task.TaskId);
        var stopped = await Data<NoteAsrTaskDto>(await _client.PostAsync($"{Route}/{task.TaskId}/stop", null));
        Assert.True(stopped.StopRequested); _release.TrySetResult(); await running;
        task = await Get(task.TaskId); Assert.Equal("Stopped", task.Phase); Assert.Equal(1, task.CompletedSegments); Assert.Equal(1, _calls);
        _block = false;
        _ = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync($"{Route}/{task.TaskId}/retry", new RetryNoteAsrRequest(Guid.NewGuid(), _owner, task.Revision, [1], _consent, true)));
        await Run(task.TaskId); Assert.Equal(2, _calls); Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);
    }

    [Fact]
    public async Task LateProviderReceiptIsSavedToHistoryWithoutReplacingNoContentDisposition()
    {
        _block = true;
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 61);
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        var running = Run(task.TaskId);
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        task = await Get(task.TaskId);
        var marked = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/no-content",
            new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), _owner, task.Revision)));
        Assert.Equal(1, marked.NoContentSegments);
        _release.TrySetResult();
        await running;

        var segment = (await Segments(task.TaskId)).Items[0];
        Assert.True(segment.NoContentMarked);
        Assert.Null(segment.Transcript);
        Assert.Equal(2, segment.Attempts.Count);
        Assert.Equal("Succeeded", segment.Attempts[0].Status);
        Assert.NotNull(segment.Attempts[0].LogId);
        Assert.Equal("NoContent", segment.Attempts[1].Status);
        Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);
    }

    [Fact]
    public async Task LateProviderReceiptAfterNoContentRestoreStaysInHistoryAndDoesNotReplaceRestoredState()
    {
        _block = true;
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000);
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        var running = Run(task.TaskId);
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        task = await Get(task.TaskId);
        var marked = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/no-content",
            new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), _owner, task.Revision)));
        var restored = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/restore-no-content",
            new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), _owner, marked.Revision)));
        Assert.Equal(0, restored.NoContentSegments);
        _release.TrySetResult();
        await running;

        var segment = (await Segments(task.TaskId)).Items[0];
        Assert.False(segment.NoContentMarked);
        Assert.True(segment.AwaitingExplicitRetranscription);
        Assert.Null(segment.Transcript);
        Assert.Equal(3, segment.Attempts.Count);
        Assert.Equal("Succeeded", segment.Attempts[0].Status);
        Assert.NotNull(segment.Attempts[0].LogId);
        Assert.Equal("NoContent", segment.Attempts[1].Status);
        Assert.Equal("Incomplete", segment.Attempts[2].Status);
        var refreshed = await Get(task.TaskId);
        Assert.Null(refreshed.AttemptId);
        var retry = new RetryNoteAsrRequest(Guid.NewGuid(), _owner, refreshed.Revision, [0], _consent, true);
        var retriedSegment = await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/retranscribe", retry);
        Assert.Equal(HttpStatusCode.OK, retriedSegment.StatusCode);
    }

    [Fact]
    public async Task RetrySupersedesAnInFlightAdaptiveCallAndTheOldResultCannotOverwriteTheNewStep()
    {
        _block = true;
        var multimodal = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("多模态恢复竞态", _provider.Urls.Single() + "/v1/",
                "mimo-v2.6-flash", true, [AiModelCapability.Transcription], 30, 1024,
                "synthetic-multimodal-key", AsrPresetId: "mimo-multimodal")));
        var current = await Data<NoteAsrRouteConfigDto>(await _client.GetAsync(
            "/api/v1/native-notes/asr-routing/config"));
        var routeConfig = await Data<NoteAsrRouteConfigDto>(await _client.PutAsJsonAsync(
            "/api/v1/native-notes/asr-routing/config", new UpdateNoteAsrRouteConfigRequest(
                current.Revision, NoteAsrRoute.CloudMultimodal, null, null, multimodal.Id, "batch-v1")));
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 60);
        await Upload(fixture);
        var consent = new AiAsrDestinationConsent(multimodal.Id, multimodal.Revision,
            multimodal.BaseUrl + "chat/completions", "mimo-multimodal", "1", true);
        var start = new StartNoteAsrRequest(Guid.NewGuid(), _owner, fixture.Request.VersionId,
            consent, "zh", new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal,
                routeConfig.Revision, routeConfig.ConsentVersion, true,
                NoteAsrExecutionMode.Realtime));
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, start));

        var running = Run(task.TaskId);
        Assert.True(await WaitForRunningChild(task.TaskId, TimeSpan.FromSeconds(10)));
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var stopped = await Data<NoteAsrTaskDto>(await _client.PostAsync(
            $"{Route}/{task.TaskId}/stop", null));
        Assert.True(stopped.StopRequested);
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        var stepBefore = checkpoint["steps"]![0]!;
        var epochBefore = stepBefore["executionEpoch"]!.GetValue<string>();
        // Simulate the checkpoint already recording the provider failure while the old call is
        // still blocked in flight. Retry must supersede this execution, not wait for its result.
        stepBefore["attempts"]![0]!["status"] = "Failed";
        stepBefore["attempts"]![0]!["errorMessage"] = "模拟供应商返回前已记录失败";
        await File.WriteAllTextAsync(TaskPath(task.TaskId), checkpoint.ToJsonString());
        var retried = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/retry", new RetryNoteAsrRequest(Guid.NewGuid(), _owner,
                stopped.Revision, [0], consent, true)));
        Assert.Equal("Queued", retried.Phase);
        var afterRetry = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        var step = afterRetry["steps"]![0]!;
        Assert.NotEqual(epochBefore, step["executionEpoch"]!.GetValue<string>());
        Assert.Equal(2, step["attempts"]!.AsArray().Count);
        Assert.Equal("Failed", step["attempts"]![0]!["status"]!.GetValue<string>());
        Assert.Equal("Queued", step["attempts"]![1]!["status"]!.GetValue<string>());

        _release.TrySetResult();
        await running;

        var settledByOldExecution = await Get(task.TaskId);
        Assert.Equal("Queued", settledByOldExecution.Phase);
        var afterOld = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        Assert.Equal("Failed",
            afterOld["steps"]![0]!["attempts"]![0]!["status"]!.GetValue<string>());
        Assert.Equal("Queued",
            afterOld["steps"]![0]!["attempts"]![1]!["status"]!.GetValue<string>());

        _block = false;
        await Run(task.TaskId);
        var completed = await Get(task.TaskId);
        Assert.Equal("Succeeded", completed.Phase);
        Assert.Equal(2, _calls);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.Equal("Succeeded", segment.Status);
        Assert.Contains("合成分片转写 2", segment.Transcript);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        Assert.Single(await db.NoteAsrSegmentEvidence.Where(x => x.OwnerId == _owner &&
            x.TaskId == task.TaskId).ToListAsync());
    }

    [Theory]
    [InlineData(100)]
    [InlineData(180)]
    public async Task SyntheticClassLengthAcrossRecordingsAndSegmentsRetainsExactCoverage(int minutes)
    {
        var fixture = LongFixture(minutes); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        Assert.Equal(minutes, task.TotalSegments); Assert.Equal(960_000L * minutes, task.TotalSamples);
        // Each new scope reopens the worker. Executions are capped at64 slices for fairness.
        for (var run = 0; run < (minutes + 63) / 64; run++) await Run(task.TaskId);
        task = await Get(task.TaskId); Assert.Equal("Succeeded", task.Phase); Assert.Equal(minutes, _calls);
        var all = new List<NoteAsrSegmentDto>();
        for (var offset = 0; offset < minutes; offset += 20)
            all.AddRange((await Data<NoteAsrSegmentsDto>(await _client.GetAsync($"{Route}/{task.TaskId}/segments?offset={offset}&limit=20"))).Items);
        Assert.Equal(Enumerable.Range(0, minutes).Select(x => 960_000L * x), all.Select(x => x.TimelineOffsetSamples));
        Assert.Equal(2, all.Select(x => x.RecordingId).Distinct().Count());
        Assert.Equal(0, all[minutes / 2].RecordingOffsetSamples);
        Assert.All(all, x => Assert.Equal(0, x.SourceOffsetSamples)); Assert.Equal(task.TotalSamples, task.CompletedSamples);
    }

    [Fact]
    public async Task RecordingScopedSegmentsReturnOnlySelectedRecordingInPlanOrderWithBoundaries()
    {
        var fixture = LongFixture(4);
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        await Run(task.TaskId);
        Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);

        var recordings = RecordingIds(fixture);
        Assert.Equal(2, recordings.Length);
        var full = await Segments(task.TaskId);
        Assert.Equal(4, full.Total);
        Assert.Equal(new[] { recordings[0], recordings[0], recordings[1], recordings[1] },
            full.Items.Select(x => x.RecordingId));

        var first = await RecordingSegments(_owner, task.TaskId, recordings[0]);
        Assert.Equal(2, first.Total);
        Assert.Equal(0, first.Offset);
        Assert.Equal(new[] { recordings[0], recordings[0] }, first.Items.Select(x => x.RecordingId));
        Assert.Equal(new[] { 0, 1 }, first.Items.Select(x => x.Index));
        Assert.Equal(new[] { 0L, 960_000L }, first.Items.Select(x => x.RecordingOffsetSamples));
        Assert.Equal(new[] { 0L, 960_000L }, first.Items.Select(x => x.TimelineOffsetSamples));
        Assert.Equal(new[] { 960_000L, 960_000L }, first.Items.Select(x => x.Samples));
        Assert.Equal("合成分片转写 1\n合成分片转写 2",
            string.Join("\n", first.Items.Select(x => x.Transcript)));
        Assert.DoesNotContain(first.Items, x => x.RecordingId == recordings[1]);

        var second = await RecordingSegments(_owner, task.TaskId, recordings[1]);
        Assert.Equal(2, second.Total);
        Assert.Equal(new[] { recordings[1], recordings[1] }, second.Items.Select(x => x.RecordingId));
        Assert.Equal(new[] { 2, 3 }, second.Items.Select(x => x.Index));
        Assert.Equal(new[] { 0L, 960_000L }, second.Items.Select(x => x.RecordingOffsetSamples));
        Assert.Equal(new[] { 1_920_000L, 2_880_000L }, second.Items.Select(x => x.TimelineOffsetSamples));
        Assert.Equal("合成分片转写 3\n合成分片转写 4",
            string.Join("\n", second.Items.Select(x => x.Transcript)));
        Assert.DoesNotContain(second.Items, x => x.RecordingId == recordings[0]);

        var secondPage = await RecordingSegments(_owner, task.TaskId, recordings[0], offset: 1, limit: 1);
        Assert.Equal(2, secondPage.Total);
        Assert.Equal(1, secondPage.Offset);
        var paged = Assert.Single(secondPage.Items);
        Assert.Equal(1, paged.Index);
        Assert.Equal(960_000L, paged.RecordingOffsetSamples);
        Assert.Equal("合成分片转写 2", paged.Transcript);

        var unchanged = await Segments(task.TaskId);
        Assert.Equal(full.Total, unchanged.Total);
        Assert.Equal(full.Items.Select(x => x.Index), unchanged.Items.Select(x => x.Index));
    }

    [Fact]
    public async Task RecordingScopedSegmentsKeepEmptyAndNullTranscriptsForTheSelectedRecording()
    {
        var fixture = LongFixture(2);
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        await Run(task.TaskId);
        var recordings = RecordingIds(fixture);
        Assert.Equal(2, recordings.Length);

        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        var firstAttempt = checkpoint["steps"]![0]!["attempts"]![0]!;
        var secondAttempt = checkpoint["steps"]![1]!["attempts"]![0]!;
        var secondLogId = Guid.Parse(secondAttempt["logId"]!.GetValue<string>());
        checkpoint["steps"]![0]!["displayedTranscript"] = null;
        checkpoint["steps"]![1]!["displayedTranscript"] = null;
        firstAttempt["logId"] = null;
        await File.WriteAllTextAsync(TaskPath(task.TaskId), checkpoint.ToJsonString());
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var log = await db.AiRequestLogs.SingleAsync(x => x.Id == secondLogId);
            log.ResponseText = "";
            await db.SaveChangesAsync();
        }

        var first = await RecordingSegments(_owner, task.TaskId, recordings[0]);
        var empty = Assert.Single(first.Items);
        Assert.Equal(recordings[0], empty.RecordingId);
        Assert.Equal("Succeeded", empty.Status);
        Assert.Null(empty.Transcript);

        var second = await RecordingSegments(_owner, task.TaskId, recordings[1]);
        var blank = Assert.Single(second.Items);
        Assert.Equal(recordings[1], blank.RecordingId);
        Assert.Equal("Succeeded", blank.Status);
        Assert.Equal("", blank.Transcript);
    }

    [Fact]
    public async Task RecordingScopedSegmentsKeepExistingOwnerStatusAndUnknownRecordingBoundaries()
    {
        var fixture = LongFixture(2);
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        await Run(task.TaskId);
        var recordings = RecordingIds(fixture);

        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "other-recording-viewer", "admin");
        var foreign = await Assert.ThrowsAsync<DomainException>(() =>
            RecordingSegments(other.UserId, task.TaskId, recordings[0]));
        Assert.Equal(40401, foreign.ErrorCode);
        using (var stranger = AuthRegistrationTestHost.Authed(_factory, other.AccessToken))
        {
            Assert.Equal(HttpStatusCode.NotFound,
                (await stranger.GetAsync($"{Route}/{task.TaskId}/segments")).StatusCode);
        }
        using (var anonymous = _factory.CreateClient())
        {
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await anonymous.GetAsync($"{Route}/{task.TaskId}/segments")).StatusCode);
        }

        var unknown = await Assert.ThrowsAsync<DomainException>(() =>
            RecordingSegments(_owner, task.TaskId, Guid.NewGuid()));
        Assert.Equal(40401, unknown.ErrorCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var owner = await db.Users.SingleAsync(x => x.Id == _owner);
            owner.IsActive = false;
            await db.SaveChangesAsync();
        }
        var disabled = await Assert.ThrowsAsync<DomainException>(() =>
            RecordingSegments(_owner, task.TaskId, recordings[0]));
        Assert.Equal(40301, disabled.ErrorCode);
    }

    [Fact]
    public async Task ExpiredUnknownOutcomeRequiresExplicitRetryAndNeverResendsOnRefresh()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture))); await Run(task.TaskId);
        var path = TaskPath(task.TaskId); var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        checkpoint["steps"]![0]!["attempts"]![0]!["status"] = "Running";
        await File.WriteAllTextAsync(path, checkpoint.ToJsonString());
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>(); var log = await db.AiRequestLogs.SingleAsync();
            log.Status = "running"; log.ResponseText = null; log.ExecutionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        task = await Get(task.TaskId); Assert.Equal("NeedsAttention", task.Phase);
        Assert.Equal("Incomplete", (await Segments(task.TaskId)).Items[0].Status);
        await Run(task.TaskId); await Run(task.TaskId);
        Assert.Equal(1, _calls);
        Assert.Equal("Incomplete", (await Segments(task.TaskId)).Items[0].Status);
    }

    [Fact]
    public async Task ChangedConfigurationBlocksBeforeSendWhileLostStartResponseCanStillReplay()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var request = Start(fixture); var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, request));
        _ = await Data<AiModelDto>(await _client.PutAsJsonAsync("/api/v1/ai/models/" + _model.Id, new SaveAiModelRequest(_model.Name, _model.BaseUrl,
            _model.Model, true, _model.Capabilities, 30, 123, ExpectedRevision: _model.Revision, AsrPresetId: "mimo-asr")));
        await Run(task.TaskId); Assert.Equal(0, _calls); Assert.True((await Get(task.TaskId)).StopRequested);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync(Route, request)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(Route,
            request with { TaskId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(0, _calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletedMaterialOrDisabledOwnerStopsQueuedWork(bool deleteMaterial)
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        using (var scope = _factory.Services.CreateScope())
        {
            if (deleteMaterial) await scope.ServiceProvider.GetRequiredService<NoteMaterialUploadStore>().DeleteNoteAsync(_owner, fixture.Request.NoteId);
            else
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>(); var owner = await db.Users.SingleAsync(x => x.Id == _owner);
                owner.IsActive = false; await db.SaveChangesAsync();
            }
        }
        await Run(task.TaskId); Assert.Equal(0, _calls);
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        Assert.True(checkpoint["stopRequested"]!.GetValue<bool>());
        Assert.Equal("Blocked", checkpoint["steps"]![0]!["attempts"]![0]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task SoftDeletedNoteKeepsCheckpointReadableButStopsQueuedAsrWork()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));

        var deleted = await _client.DeleteAsync($"/api/v1/native-notes/{fixture.Request.NoteId}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        await Run(task.TaskId);
        Assert.Equal(0, _calls);
        var after = await Get(task.TaskId);
        Assert.Equal("Stopped", after.Phase);
        Assert.True(after.StopRequested);

        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        Assert.True(checkpoint["stopRequested"]!.GetValue<bool>());
        Assert.Equal("Queued", checkpoint["steps"]![0]!["attempts"]![0]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task LegacyAsrRechecksRecycleAfterReadingAudioBeforeCallingProvider()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        Assert.Null(task.Route);
        using var scope = _factory.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<NoteAsrJob>();
        var materials = scope.ServiceProvider.GetRequiredService<NoteMaterialUploadStore>();
        job.BeforeProviderCallForTests = ct => materials.SoftDeleteAsync(_owner, fixture.Request.NoteId, ct);

        await job.RunAsync(_owner, task.TaskId, default);

        Assert.NotNull(await materials.GetDeletedAsync(_owner, fixture.Request.NoteId));
        Assert.Equal(0, _calls);
        Assert.True((await Get(task.TaskId)).StopRequested);
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        Assert.False(await db.AiRequestLogs.AnyAsync(log => log.UserId == _owner &&
            log.SourceObjectType == "native-note-asr-task" && log.SourceObjectId == task.TaskId.ToString()));
    }

    [Fact]
    public async Task RecycleDuringLegacyAsrKeepsReceiptWithoutOverwritingStoppedCheckpoint()
    {
        _block = true;
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 61);
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        var running = Run(task.TaskId);
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var deleted = await _client.DeleteAsync($"/api/v1/native-notes/{fixture.Request.NoteId}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        var stopped = await File.ReadAllTextAsync(TaskPath(task.TaskId));
        _release.TrySetResult();
        await running;

        Assert.Equal(1, _calls);
        Assert.Equal(stopped, await File.ReadAllTextAsync(TaskPath(task.TaskId)));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var log = await db.AiRequestLogs.AsNoTracking().SingleAsync(row => row.UserId == _owner &&
            row.SourceObjectType == "native-note-asr-task" && row.SourceObjectId == task.TaskId.ToString());
        Assert.Equal("succeeded", log.Status);
        Assert.Empty(await db.NoteAsrSegmentEvidence.Where(row => row.TaskId == task.TaskId).ToListAsync());
    }

    [Fact]
    public async Task NormalAccountOwnsTaskLifecycleAndOnlyReceivesSafeDestinationsWhileAdminSettingsStayProtected()
    {
        var adminFixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(adminFixture);
        var adminRequest = Start(adminFixture);
        var adminTask = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, adminRequest));
        var normal = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "ordinary-note-asr");
        using var client = AuthRegistrationTestHost.Authed(_factory, normal.AccessToken);
        using var anonymous = _factory.CreateClient();
        foreach (var path in new[] { Route, Route + "/sources", Route + "/destinations" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);

        var destinationResponse = await client.GetAsync(Route + "/destinations");
        var destinationRaw = await destinationResponse.Content.ReadAsStringAsync();
        var destinations = await Data<NoteAsrDestinationsDto>(destinationResponse);
        var destination = Assert.Single(destinations.Items);
        Assert.Equal(1, destinations.Total); Assert.Equal(_model.Id, destination.ModelId);
        Assert.Equal(_model.Revision, destination.ModelRevision); Assert.Equal(_model.Name, destination.DisplayName);
        Assert.Equal(_model.Model, destination.Model); Assert.Equal(_consent.Endpoint, destination.Endpoint);
        Assert.Equal("mimo-asr", destination.PresetId); Assert.Equal("1", destination.PresetVersion);
        Assert.Contains("zh", destination.Languages);
        Assert.DoesNotContain("synthetic-key", destinationRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("apiKey", destinationRaw, StringComparison.OrdinalIgnoreCase);
        using (var document = JsonDocument.Parse(destinationRaw))
        {
            var item = document.RootElement.GetProperty("data").GetProperty("items")[0];
            Assert.Equal(new[] { "modelId", "modelRevision", "displayName", "model", "endpoint", "presetId",
                "presetVersion", "languages", "backgroundProcessingAvailable" }, item.EnumerateObject().Select(x => x.Name));
        }

        foreach (var path in new[] { "/api/v1/ai/models", "/api/v1/ai/model-settings", "/api/v1/ai/asr-presets" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/ai/models", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/v1/ai/model-settings", new { })).StatusCode);

        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await UploadAs(normal.UserId, fixture);
        Assert.Equal(0, _calls);
        var consent = new AiAsrDestinationConsent(destination.ModelId, destination.ModelRevision, destination.Endpoint,
            destination.PresetId, destination.PresetVersion, true);
        var request = StartFor(normal.UserId, fixture, consent);
        var task = await Data<NoteAsrTaskDto>(await client.PostAsJsonAsync(Route, request));
        await RunAs(normal.UserId, task.TaskId);
        task = await Data<NoteAsrTaskDto>(await client.GetAsync($"{Route}/{task.TaskId}"));
        Assert.Equal("Succeeded", task.Phase); Assert.Equal(1, _calls);
        Assert.Equal(fixture.Request.VersionId, Assert.Single(
            (await Data<NoteAsrSourcesDto>(await client.GetAsync(Route + "/sources"))).Items).VersionId);
        Assert.Equal(task.TaskId, Assert.Single(await Data<NoteAsrTaskDto[]>(await client.GetAsync(Route))).TaskId);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Route}/{adminTask.TaskId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{Route}/{adminTask.TaskId}/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"{Route}/{task.TaskId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"{Route}/{adminTask.TaskId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Route, StartFor(normal.UserId,
            adminFixture, consent))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Route,
            StartFor(normal.UserId, fixture, consent with { Confirmed = false }))).StatusCode);
    }

    [Fact]
    public async Task DisabledNormalAccountCannotStartReplayRetryQueryOrResumeQueuedWork()
    {
        var normal = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "disabled-note-asr");
        using var client = AuthRegistrationTestHost.Authed(_factory, normal.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await UploadAs(normal.UserId, fixture);
        var request = StartFor(normal.UserId, fixture, _consent);
        var task = await Data<NoteAsrTaskDto>(await client.PostAsJsonAsync(Route, request));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var owner = await db.Users.SingleAsync(x => x.Id == normal.UserId); owner.IsActive = false; await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Route, request)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Route + "/destinations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{Route}/{task.TaskId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"{Route}/{task.TaskId}/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{Route}/{task.TaskId}/retry",
            new RetryNoteAsrRequest(Guid.NewGuid(), normal.UserId, task.Revision, [0], _consent, true))).StatusCode);

        await RunAs(normal.UserId, task.TaskId);
        Assert.Equal(0, _calls);
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(normal.UserId, task.TaskId)))!;
        Assert.True(checkpoint["stopRequested"]!.GetValue<bool>());
        Assert.Equal("Blocked", checkpoint["steps"]![0]!["attempts"]![0]!["status"]!.GetValue<string>());
        Assert.Contains("停用", checkpoint["steps"]![0]!["attempts"]![0]!["errorMessage"]!.GetValue<string>());
    }

    [Fact]
    public async Task DestinationCatalogueFiltersUnavailableTargetsAndGlobalRuntimeDisableStopsAfterCurrentSegment()
    {
        var disabled = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models", new SaveAiModelRequest(
            "停用ASR", _provider.Urls.Single() + "/v1/", "mimo-v2.5-asr", false, [AiModelCapability.Transcription],
            30, 123, "disabled-synthetic-key", AsrPresetId: "mimo-asr")));
        var text = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models", new SaveAiModelRequest(
            "文字模型", _provider.Urls.Single() + "/v1/", "text-model", true, [AiModelCapability.Text],
            30, 123, "text-synthetic-key")));
        var normal = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "filtered-destination-asr");
        using var client = AuthRegistrationTestHost.Authed(_factory, normal.AccessToken);
        var destinations = await Data<NoteAsrDestinationsDto>(await client.GetAsync(Route + "/destinations"));
        var destination = Assert.Single(destinations.Items);
        Assert.Equal(_model.Id, destination.ModelId);
        Assert.DoesNotContain(destinations.Items, x => x.ModelId == disabled.Id || x.ModelId == text.Id);

        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 181); await UploadAs(normal.UserId, fixture);
        var consent = new AiAsrDestinationConsent(destination.ModelId, destination.ModelRevision, destination.Endpoint,
            destination.PresetId, destination.PresetVersion, true);
        var task = await Data<NoteAsrTaskDto>(await client.PostAsJsonAsync(Route, StartFor(normal.UserId, fixture, consent)));
        var runtime = await Data<AiModelSettingsDto>(await _client.GetAsync("/api/v1/ai/model-settings"));
        _ = await Data<AiModelSettingsDto>(await _client.PutAsJsonAsync("/api/v1/ai/model-settings",
            new SaveAiModelSettingsRequest(runtime.Revision, false, runtime.TextModelId, runtime.VisionModelId, runtime.TranscriptionModelId)));
        Assert.Empty((await Data<NoteAsrDestinationsDto>(await client.GetAsync(Route + "/destinations"))).Items);

        await RunAs(normal.UserId, task.TaskId);
        Assert.Equal(0, _calls);
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(normal.UserId, task.TaskId)))!;
        Assert.True(checkpoint["stopRequested"]!.GetValue<bool>());
        Assert.Equal("Blocked", checkpoint["steps"]![0]!["attempts"]![0]!["status"]!.GetValue<string>());
        Assert.All(checkpoint["steps"]!.AsArray().Skip(1), step =>
            Assert.Equal("Queued", step!["attempts"]![0]!["status"]!.GetValue<string>()));
        var segments = await Data<NoteAsrSegmentsDto>(await client.GetAsync($"{Route}/{task.TaskId}/segments"));
        Assert.Equal(4, segments.Total);
        Assert.Equal("Blocked", segments.Items[0].Status);
        Assert.All(segments.Items.Skip(1), segment => Assert.Equal("Queued", segment.Status));
        task = await Data<NoteAsrTaskDto>(await client.GetAsync($"{Route}/{task.TaskId}"));
        Assert.True(task.StopRequested); Assert.Equal("Stopped", task.Phase);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == normal.UserId &&
            x.SourceObjectId == task.TaskId.ToString()));
    }

    [Fact]
    public async Task ProviderSchedulerRunsStepsWhenLegacyAsrGateIsAtCapacity()
    {
        var normal = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "busy-note-asr");
        using var client = AuthRegistrationTestHost.Authed(_factory, normal.AccessToken);
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 181); await UploadAs(normal.UserId, fixture);
        var task = await Data<NoteAsrTaskDto>(await client.PostAsJsonAsync(Route, StartFor(normal.UserId, fixture, _consent)));
        var gate = _factory.Services.GetRequiredService<AiTextCallGate>();
        Assert.True(gate.TryEnter(asr: true)); Assert.True(gate.TryEnter(asr: true));
        try { await RunAs(normal.UserId, task.TaskId); }
        finally { gate.Exit(asr: true); gate.Exit(asr: true); }

        task = await Data<NoteAsrTaskDto>(await client.GetAsync($"{Route}/{task.TaskId}"));
        Assert.Equal("Succeeded", task.Phase); Assert.Equal(4, _calls);
        Assert.Equal(4, task.CompletedSegments);
        var completed = await Data<NoteAsrSegmentsDto>(await client.GetAsync($"{Route}/{task.TaskId}/segments"));
        Assert.Equal(4, completed.Total); Assert.All(completed.Items, segment => Assert.Equal("Succeeded", segment.Status));
    }

    [Fact]
    public async Task DemotedAdminOldTokenLosesAiAdminButKeepsOwnNativeAsrAndDisabledAccountIsRejected()
    {
        var target = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "downgraded-ai-admin", "admin");
        using var targetClient = AuthRegistrationTestHost.Authed(_factory, target.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await targetClient.GetAsync("/api/v1/ai/models")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync($"/api/v1/admin/users/{target.UserId}/role",
            new { role = "user" })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await targetClient.GetAsync("/api/v1/ai/models")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await targetClient.PutAsJsonAsync($"/api/v1/ai/models/{_model.Id}",
            new SaveAiModelRequest(_model.Name, _model.BaseUrl, _model.Model, true, _model.Capabilities,
                ExpectedRevision: _model.Revision, AsrPresetId: "mimo-asr"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await targetClient.PostAsJsonAsync("/api/v1/ai/asr-calls",
            new AiAsrCallRequest(Guid.NewGuid(), target.UserId, new("probe.wav", "wav", ""), _consent, "zh"))).StatusCode);

        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await UploadAs(target.UserId, fixture);
        var task = await Data<NoteAsrTaskDto>(await targetClient.PostAsJsonAsync(Route, StartFor(target.UserId, fixture, _consent)));
        await RunAs(target.UserId, task.TaskId);
        Assert.Equal("Succeeded", (await Data<NoteAsrTaskDto>(
            await targetClient.GetAsync($"{Route}/{task.TaskId}"))).Phase);

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync($"/api/v1/admin/users/{target.UserId}/status",
            new { isActive = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await targetClient.GetAsync("/api/v1/ai/models")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await targetClient.GetAsync(Route + "/destinations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await targetClient.GetAsync($"{Route}/{task.TaskId}")).StatusCode);
    }

    [Fact]
    public async Task CorruptedSourceAudioDoesNotSendAReplacementOrClaimCoverage()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        var binary = Directory.GetFiles(Path.Combine(_root, "binary", _owner.ToString("D"), "note-parts", fixture.Request.VersionId.ToString("D")), "*.blob")
            .Single(x => new FileInfo(x).Length == fixture.Content[^1].Length);
        var bytes = await File.ReadAllBytesAsync(binary); bytes[^1] ^= 7; await File.WriteAllBytesAsync(binary, bytes);
        await Run(task.TaskId); Assert.Equal(0, _calls); Assert.Equal(0, (await Get(task.TaskId)).CompletedSamples);
    }

    [Fact]
    public async Task DispatcherResumesPersistedIntentsButSkipsCompletedTasks()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 61); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        var jobs = new RecordedJobs();
        using var scope = _factory.Services.CreateScope();
        var dispatch = new NoteAsrDispatchJob(
            scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>(),
            scope.ServiceProvider.GetRequiredService<NoteAsrService>(),
            scope.ServiceProvider.GetRequiredService<NoteMaterialUploadStore>(), jobs,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<NoteAsrDispatchJob>.Instance);
        await dispatch.RunAsync(default);
        Assert.Equal(2, jobs.Items.Count);
        Assert.All(jobs.Items, job => Assert.Equal(typeof(NoteAsrJob), job.Type));
        Assert.All(jobs.Items, job =>
        {
            Assert.Equal(_owner, job.Args[0]);
            Assert.Equal(task.TaskId, job.Args[1]);
        });
        Assert.Equal(new[] { 0, 1 }, jobs.Items.Select(job => (int)job.Args[2]));
        await Run(task.TaskId); jobs.Items.Clear(); await dispatch.RunAsync(default); Assert.Empty(jobs.Items);
    }

    [Fact]
    public async Task DuplicateStepDeliveriesShareOneStableDurableClaim()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 61); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        using var scope = _factory.Services.CreateScope();
        var scheduler = new NoteAsrStepScheduler(
            scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>(),
            scope.ServiceProvider.GetRequiredService<PimDbContext>());
        var claims = await Task.WhenAll(
            scheduler.TryClaimAsync(_owner, task.TaskId, 0, CancellationToken.None),
            scheduler.TryClaimAsync(_owner, task.TaskId, 0, CancellationToken.None));

        var claim = Assert.Single(claims.Where(value => value is not null));
        Assert.Contains("step:" + 0.ToString("D6"), claim!.Snapshot.ClaimKey);
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        Assert.Equal(claim.Snapshot.ClaimKey,
            checkpoint["steps"]![0]!["dispatchClaimKey"]!.GetValue<string>());

        await scheduler.ReleaseAsync(claim!, CancellationToken.None);
        checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        Assert.Null(checkpoint["steps"]![0]!["dispatchClaimKey"]);
    }

    [Fact]
    public async Task RoutedAttemptChangeInvalidatesThePriorStepClaimIdentity()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var (task, _) = await StartMultimodalAsync(fixture, "claim identity");
        Assert.NotNull(task.AttemptId);
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>();
        var scheduler = new NoteAsrStepScheduler(
            scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>(),
            scope.ServiceProvider.GetRequiredService<PimDbContext>());
        var first = await scheduler.TryClaimAsync(_owner, task.TaskId, 0, CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal(task.AttemptId, first!.Snapshot.AttemptId);
        Assert.NotNull(first.Snapshot.FencingToken);
        Assert.Contains("route-attempt:" + task.AttemptId!.Value.ToString("N"), first.Snapshot.ClaimKey);
        Assert.Contains("fence:" + first.Snapshot.FencingToken, first.Snapshot.ClaimKey);

        var changedAttempt = Guid.NewGuid();
        await store.UpdateAsync(_owner, task.TaskId, state => state.AttemptId = changedAttempt,
            CancellationToken.None);
        await scheduler.ReleaseAsync(first, CancellationToken.None);
        var second = await scheduler.TryClaimAsync(_owner, task.TaskId, 0, CancellationToken.None);
        Assert.NotNull(second);
        Assert.Equal(changedAttempt, second!.Snapshot.AttemptId);
        Assert.NotEqual(first.Snapshot.ClaimKey, second.Snapshot.ClaimKey);
        await scheduler.ReleaseAsync(second, CancellationToken.None);
    }

    [Fact]
    public async Task LegacyCheckpointWithoutParallelClaimFieldsStillRunsOnce()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        var path = TaskPath(task.TaskId);
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var step = checkpoint["steps"]!.AsArray()[0]!.AsObject();
        step.Remove("executionEpoch");
        step.Remove("dispatchClaimKey");
        step.Remove("dispatchClaimedAt");
        await File.WriteAllTextAsync(path, checkpoint.ToJsonString());

        await Run(task.TaskId);

        Assert.Equal(1, _calls);
        Assert.Equal("Succeeded", (await Segments(task.TaskId)).Items[0].Status);
    }

    [Fact]
    public async Task DifferentStepsRunConcurrentlyAndPersistInFlightResultsAfterStop()
    {
        _block = true;
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 61); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));

        var first = RunStepAs(_owner, task.TaskId, 0);
        var second = RunStepAs(_owner, task.TaskId, 1);
        await WaitForProviderCalls(2, TimeSpan.FromSeconds(10));

        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        Assert.Equal("Running", checkpoint["steps"]![0]!["attempts"]![0]!["status"]!.GetValue<string>());
        Assert.Equal("Running", checkpoint["steps"]![1]!["attempts"]![0]!["status"]!.GetValue<string>());

        var stopped = await Data<NoteAsrTaskDto>(await _client.PostAsync(Route + "/" + task.TaskId + "/stop", null));
        Assert.True(stopped.StopRequested);
        _release.TrySetResult();
        await Task.WhenAll(first, second);

        var settled = await Get(task.TaskId);
        Assert.Equal("Stopped", settled.Phase);
        Assert.Equal(2, settled.CompletedSegments);
        var segments = await Segments(task.TaskId);
        Assert.Equal(2, segments.Total);
        Assert.All(segments.Items, segment => Assert.Equal("Succeeded", segment.Status));
        Assert.Equal(2, _calls);
    }

    [Fact]
    public async Task ProviderCapacityWaitKeepsStepQueuedUntilAdmissionIsAvailable()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        Assert.NotNull(_model.ProviderConnectionId);
        var connectionId = _model.ProviderConnectionId!.Value;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var limit = await db.AiProviderConnections.AsNoTracking()
            .Where(connection => connection.Id == connectionId)
            .Select(connection => connection.StandardConcurrencyLimit)
            .SingleAsync();
        var scheduler = scope.ServiceProvider.GetRequiredService<AiProviderDispatchScheduler>();
        var holders = new List<AiProviderDispatchLease>();
        Task? worker = null;
        try
        {
            for (var index = 0; index < limit; index++)
                holders.Add(await scheduler.AcquireAsync(connectionId, null,
                    "g06-capacity-holder:" + Guid.NewGuid().ToString("N"), "g06-note-test",
                    AiProviderDispatchKinds.Standard, TimeSpan.FromMinutes(5)));

            worker = RunStepAs(_owner, task.TaskId, 0);
            await WaitForQueuedProviderLease(task.TaskId, TimeSpan.FromSeconds(10));
            Assert.Equal(0, _calls);
            var queued = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
            Assert.Equal("Queued", queued["steps"]![0]!["attempts"]![0]!["status"]!.GetValue<string>());

            await scheduler.ReleaseAsync(holders[0]);
            holders.RemoveAt(0);
            await worker;
            Assert.Equal(1, _calls);
            Assert.Equal("Succeeded", (await Segments(task.TaskId)).Items[0].Status);
        }
        finally
        {
            _release.TrySetResult();
            if (worker is not null) await worker;
            foreach (var holder in holders) await scheduler.ReleaseAsync(holder);
        }
    }

    [Fact]
    public async Task QueuedProviderAuditResumesAdmissionAfterWorkerRestart()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        Assert.NotNull(_model.ProviderConnectionId);
        var connectionId = _model.ProviderConnectionId!.Value;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var tasks = scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>();
        var limit = await db.AiProviderConnections.AsNoTracking()
            .Where(connection => connection.Id == connectionId)
            .Select(connection => connection.StandardConcurrencyLimit)
            .SingleAsync();
        var scheduler = scope.ServiceProvider.GetRequiredService<AiProviderDispatchScheduler>();
        var holders = new List<AiProviderDispatchLease>();
        Task? interruptedWorker = null;
        Task? restarted = null;
        using var interrupted = new CancellationTokenSource();
        try
        {
            for (var index = 0; index < limit; index++)
                holders.Add(await scheduler.AcquireAsync(connectionId, null,
                    "g06-restart-capacity-holder:" + Guid.NewGuid().ToString("N"), "g06-note-test",
                    AiProviderDispatchKinds.Standard, TimeSpan.FromMinutes(5)));

            var firstWorker = RunStepAs(_owner, task.TaskId, 0, interrupted.Token);
            interruptedWorker = firstWorker;
            await WaitForQueuedProviderLease(task.TaskId, TimeSpan.FromSeconds(10));
            interrupted.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstWorker);

            var state = await tasks.ReadAsync(_owner, task.TaskId, CancellationToken.None);
            var requestId = state.Steps[0].Current.RequestId;
            var receipt = await db.AiRequestLogs.SingleAsync(x => x.UserId == _owner &&
                x.ClientRequestId == requestId && x.Purpose == "ai.asr-call");
            var lease = await db.AiProviderDispatchLeases.SingleAsync(x => x.RequestLogId == receipt.Id);
            Assert.Equal("queued", receipt.Status);
            Assert.Equal("ai.asr-call", receipt.Purpose);
            Assert.Equal("native-note-asr-task", receipt.SourceObjectType);
            Assert.Equal(task.TaskId.ToString(), receipt.SourceObjectId);
            Assert.Equal(connectionId, receipt.ProviderConnectionId);
            Assert.False(string.IsNullOrWhiteSpace(receipt.InputHash));
            Assert.Equal(receipt.Id, lease.RequestLogId);
            Assert.Equal(receipt.Id.ToString("N"), lease.RequestKey);
            Assert.NotEqual(requestId.ToString("N"), lease.RequestKey);
            Assert.Equal("queued", lease.Status);
            var storedAudio = await db.AiCallAudio.SingleAsync(x => x.LogId == receipt.Id);
            Assert.Equal(state.Steps[0].Current.ProviderAudioFormat, storedAudio.Format);
            Assert.Equal(state.Steps[0].Current.ProviderAudioSha256, storedAudio.Sha256);
            Assert.True(storedAudio.SizeBytes > 0);
            Assert.Equal("Queued", state.Steps[0].Current.Status);
            Assert.Equal("Queued", Assert.Single(state.Steps[0].Attempts).Status);

            restarted = RunStepAs(_owner, task.TaskId, 0);
            await WaitForQueuedProviderLease(task.TaskId, TimeSpan.FromSeconds(10));
            Assert.Equal(0, _calls);

            await scheduler.ReleaseAsync(holders[0]);
            holders.RemoveAt(0);
            await restarted;
            Assert.Equal(1, _calls);
            Assert.Equal("Succeeded", (await Segments(task.TaskId)).Items[0].Status);
            var replayedLeases = await db.AiProviderDispatchLeases.AsNoTracking()
                .Where(x => x.RequestLogId == receipt.Id).ToListAsync();
            Assert.Equal(receipt.Id.ToString("N"), Assert.Single(replayedLeases).RequestKey);
        }
        finally
        {
            interrupted.Cancel();
            if (interruptedWorker is { IsCompleted: false })
            {
                try { await interruptedWorker; }
                catch (OperationCanceledException) { }
            }
            _release.TrySetResult();
            foreach (var holder in holders) await scheduler.ReleaseAsync(holder);
            if (restarted is not null) await restarted;
        }
    }

    [Fact]
    public async Task StopWhileWaitingForProviderCapacityCancelsQueuedStepWithoutSending()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        Assert.NotNull(_model.ProviderConnectionId);
        var connectionId = _model.ProviderConnectionId!.Value;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var limit = await db.AiProviderConnections.AsNoTracking()
            .Where(connection => connection.Id == connectionId)
            .Select(connection => connection.StandardConcurrencyLimit)
            .SingleAsync();
        var scheduler = scope.ServiceProvider.GetRequiredService<AiProviderDispatchScheduler>();
        var holders = new List<AiProviderDispatchLease>();
        Task? worker = null;
        try
        {
            for (var index = 0; index < limit; index++)
                holders.Add(await scheduler.AcquireAsync(connectionId, null,
                    "g06-stop-capacity-holder:" + Guid.NewGuid().ToString("N"), "g06-note-test",
                    AiProviderDispatchKinds.Standard, TimeSpan.FromMinutes(5)));

            worker = RunStepAs(_owner, task.TaskId, 0);
            await WaitForQueuedProviderLease(task.TaskId, TimeSpan.FromSeconds(10));
            var stopped = await Data<NoteAsrTaskDto>(await _client.PostAsync(
                Route + "/" + task.TaskId + "/stop", null));
            Assert.True(stopped.StopRequested);

            await worker;
            Assert.Equal(0, _calls);
            var segment = Assert.Single((await Segments(task.TaskId)).Items);
            Assert.Equal("Cancelled", segment.Status);
            Assert.DoesNotContain(segment.Attempts, attempt => attempt.Status == "Running");
            using var verify = _factory.Services.CreateScope();
            var verifyDb = verify.ServiceProvider.GetRequiredService<PimDbContext>();
            var requestId = segment.Attempts[0].RequestId;
            var requestLogId = await verifyDb.AiRequestLogs.AsNoTracking()
                .Where(log => log.UserId == _owner && log.ClientRequestId == requestId)
                .Select(log => log.Id).SingleAsync();
            Assert.Equal("cancelled", await verifyDb.AiProviderDispatchLeases.AsNoTracking()
                .Where(lease => lease.RequestLogId == requestLogId)
                .Select(lease => lease.Status).SingleAsync());
        }
        finally
        {
            _release.TrySetResult();
            if (worker is not null) await worker;
            foreach (var holder in holders) await scheduler.ReleaseAsync(holder);
        }
    }

    [Fact]
    public async Task ARequestIdentifierOccupiedByAnotherCallBlocksWithoutStallingTheQueue()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        var requestId = checkpoint["steps"]![0]!["attempts"]![0]!["requestId"]!.GetValue<Guid>();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AiRequestLogs.Add(new Pim.Infrastructure.Data.Entities.AiRequestLogEntity
            { UserId = _owner, ClientRequestId = requestId, Status = "succeeded", Purpose = "ai.text-call", SourceObjectId = "another-call" });
            await db.SaveChangesAsync();
        }
        await Run(task.TaskId); Assert.Equal(0, _calls); Assert.True((await Get(task.TaskId)).StopRequested);
        Assert.Equal("Blocked", (await Segments(task.TaskId)).Items[0].Status);
    }

    [Fact]
    public async Task LegacyQueuedTaskKeepsCloudAsrSemanticsAfterLocalBecomesDefault()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        Assert.Null(task.Route);
        await ConfigureLocalRoute();

        await Run(task.TaskId);

        Assert.Equal(1, _calls);
        Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);
    }

    [Fact]
    public async Task TruncatedRoutedCloudSegmentAutomaticallySplitsAndPublishesOrderedEvidence()
    {
        _truncateFirst = true;
        var multimodal = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("多模态截断恢复", _provider.Urls.Single() + "/v1/",
                "mimo-v2.6-flash", true, [AiModelCapability.Transcription], 30, 1024,
                "synthetic-multimodal-key", AsrPresetId: "mimo-multimodal")));
        var current = await Data<NoteAsrRouteConfigDto>(await _client.GetAsync(
            "/api/v1/native-notes/asr-routing/config"));
        var routeConfig = await Data<NoteAsrRouteConfigDto>(await _client.PutAsJsonAsync(
            "/api/v1/native-notes/asr-routing/config", new UpdateNoteAsrRouteConfigRequest(
                current.Revision, NoteAsrRoute.CloudMultimodal, null, null, multimodal.Id, "batch-v1")));
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 60);
        await Upload(fixture);
        var consent = new AiAsrDestinationConsent(multimodal.Id, multimodal.Revision,
            multimodal.BaseUrl + "chat/completions", "mimo-multimodal", "1", true);
        var start = new StartNoteAsrRequest(Guid.NewGuid(), _owner, fixture.Request.VersionId, consent, "zh",
            new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                routeConfig.ConsentVersion, true, NoteAsrExecutionMode.Realtime));

        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, start));
        Assert.Equal(NoteAsrExecutionMode.Realtime, task.ExecutionMode);
        await Run(task.TaskId);

        Assert.Equal(3, _calls);
        Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.Equal("Succeeded", segment.Status);
        Assert.Equal("adaptive", segment.ReceiptKind);
        Assert.Equal("合成分片转写 2\n合成分片转写 3", segment.Transcript);
        Assert.DoesNotContain("丢弃的截断尾段", segment.Transcript);
        Assert.Collection(segment.Sentences ?? [],
            sentence =>
            {
                Assert.Equal(0, sentence.StartSeconds);
                Assert.Equal(1, sentence.EndSeconds);
                Assert.Equal("合成分片转写 2", sentence.Text);
                Assert.True(sentence.TimestampEstimated);
                Assert.NotNull(sentence.SourceRequestId);
            },
            sentence =>
            {
                Assert.Equal(30, sentence.StartSeconds);
                Assert.Equal(31, sentence.EndSeconds);
                Assert.Equal("合成分片转写 3", sentence.Text);
                Assert.True(sentence.TimestampEstimated);
                Assert.NotNull(sentence.SourceRequestId);
            });
        Assert.Null(segment.SentenceTimelineIssue);
        Assert.Equal(3, segment.Attempts.Count);
        Assert.Equal(3, segment.Attempts.Select(x => x.LogId).Distinct().Count(x => x.HasValue));
        await Run(task.TaskId);
        Assert.Equal(3, _calls);
        using var scope = _factory.Services.CreateScope();
        var attempt = await scope.ServiceProvider.GetRequiredService<PimDbContext>()
            .NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == task.AttemptId);
        Assert.Equal(1, attempt.CompletedSegments);
        Assert.Equal("Succeeded", attempt.State);
    }

    [Fact]
    public async Task AdaptiveCheckpointFailureCompensatesEvidenceAndRetryBindsFreshRequestAndEpoch()
    {
        _truncateFirst = true;
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 60);
        await Upload(fixture);
        var (task, consent) = await StartMultimodalAsync(fixture, "多模态检查点失败");
        var tasks = _factory.Services.GetRequiredService<NoteAsrTaskStore>();
        var injected = 0;
        tasks.CheckpointWriteFailureForTests = state =>
            state.Steps.Any(x => x.Current.Status == "Succeeded" && x.Current.EvidenceId is not null) &&
            Interlocked.Exchange(ref injected, 1) == 0
                ? new IOException("synthetic checkpoint write failure")
                : null;

        await Run(task.TaskId);
        tasks.CheckpointWriteFailureForTests = null;

        Assert.Equal(1, injected);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            Assert.Empty(await db.NoteAsrSegmentEvidence.Where(x => x.OwnerId == _owner &&
                x.TaskId == task.TaskId).ToListAsync());
        }
        var failed = await Get(task.TaskId);
        Assert.True(failed.StopRequested);
        var failedSegment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.NotEqual("Succeeded", failedSegment.Status);
        Assert.Null(failedSegment.EvidenceId);

        var beforeRetry = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        var oldRequestId = beforeRetry["steps"]![0]!["attempts"]![0]!["requestId"]!.GetValue<Guid>();
        var oldEpoch = beforeRetry["steps"]![0]!["executionEpoch"]!.GetValue<Guid>();
        var retried = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/retry", new RetryNoteAsrRequest(Guid.NewGuid(), _owner,
                failed.Revision, [0], consent, true)));
        Assert.Equal("Queued", retried.Phase);

        var afterRetry = JsonNode.Parse(await File.ReadAllTextAsync(TaskPath(task.TaskId)))!;
        var step = afterRetry["steps"]![0]!;
        var newAttempt = step["attempts"]!.AsArray().Last()!;
        var newRequestId = newAttempt["requestId"]!.GetValue<Guid>();
        var newEpoch = step["executionEpoch"]!.GetValue<Guid>();
        Assert.NotEqual(oldRequestId, newRequestId);
        Assert.NotEqual(oldEpoch, newEpoch);

        _truncateFirst = false;
        _truncateCall = _calls + 1;
        await Run(task.TaskId);
        Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.Equal("Succeeded", segment.Status);
        Assert.Equal("adaptive", segment.ReceiptKind);
        Assert.DoesNotContain("丢弃的截断尾段", segment.Transcript);
        using (var scope = _factory.Services.CreateScope())
        {
            var evidence = await scope.ServiceProvider.GetRequiredService<PimDbContext>()
                .NoteAsrSegmentEvidence.AsNoTracking().SingleAsync(x => x.OwnerId == _owner &&
                    x.TaskId == task.TaskId);
            Assert.Equal("adaptive:" + newRequestId.ToString("N"), evidence.ProviderHandle);
            Assert.Contains(newEpoch.ToString("D"), evidence.CoverageJson);
            Assert.DoesNotContain(oldRequestId.ToString("N"), evidence.CoverageJson);
        }
    }

    [Theory]
    [InlineData("succeeded", false, "Succeeded")]
    [InlineData("succeeded", true, "Succeeded")]
    [InlineData("blocked", true, "Cancelled")]
    [InlineData("running", true, "Unknown")]
    public async Task RoutedPersistedReceiptRecoversBeforeStopGuardWithoutProviderCall(
        string receiptStatus, bool stopRequested, string expectedAttemptState)
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 60);
        await Upload(fixture);
        var (task, _) = await StartMultimodalAsync(fixture, "多模态证据提交窗口");
        await Run(task.TaskId);
        Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);
        Assert.Equal(1, _calls);

        var store = _factory.Services.GetRequiredService<NoteAsrTaskStore>();
        var committed = await store.ReadAsync(_owner, task.TaskId, CancellationToken.None);
        Assert.NotNull(committed.Steps[0].Current.LogId);
        var committedSegment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.NotNull(committedSegment.Transcript);
        Assert.NotNull(committedSegment.EvidenceId);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var attempt = await db.NoteAsrAttempts.SingleAsync(x => x.Id == task.AttemptId);
            attempt.State = stopRequested ? "Unknown" : "Running";
            attempt.StopRequested = stopRequested;
            attempt.CompletedSegments = 0;
            var receipt = await db.AiRequestLogs.SingleAsync(x =>
                x.Id == committed.Steps[0].Current.LogId && x.UserId == _owner);
            receipt.Status = receiptStatus;
            receipt.FinishedAt = receiptStatus == "running" ? null : DateTimeOffset.UtcNow;
            receipt.ExecutionExpiresAt = receiptStatus == "running"
                ? DateTimeOffset.UtcNow.AddMinutes(1) : null;
            if (receiptStatus == "blocked")
            {
                receipt.ErrorCode = "configuration_unavailable";
                receipt.ErrorMessage = "ASR target is unavailable";
            }
            if (receiptStatus == "succeeded")
                db.NoteAsrSegmentEvidence.RemoveRange(await db.NoteAsrSegmentEvidence
                    .Where(x => x.OwnerId == _owner && x.TaskId == task.TaskId).ToListAsync());
            await db.SaveChangesAsync();
        }
        static void ClearReceiptCheckpoint(NoteAsrAttempt attempt)
        {
            attempt.Status = "Running";
            attempt.LogId = null;
            attempt.EvidenceId = null;
            foreach (var child in attempt.Children) ClearReceiptCheckpoint(child);
        }
        _ = await store.UpdateAsync(_owner, task.TaskId, state =>
        {
            state.CompletionAcknowledged = false;
            state.StopRequested = stopRequested;
            foreach (var step in state.Steps)
            {
                ClearReceiptCheckpoint(step.Current);
                step.Current.ErrorMessage = null;
                step.Current.EvidenceId = null;
            }
        }, CancellationToken.None);

        var window = await store.ReadAsync(_owner, task.TaskId, CancellationToken.None);
        if (stopRequested)
            Assert.True(window.StopRequested);
        else
        {
            Assert.Equal("Running", NoteAsrTaskStore.Describe(window).Phase);
            Assert.True(NoteAsrTaskStore.Active(window));
        }

        await RunStepAs(_owner, task.TaskId, 0);

        Assert.Equal(1, _calls);
        Assert.Equal(stopRequested ? "Stopped" : "Succeeded", (await Get(task.TaskId)).Phase);
        var recovered = await store.ReadAsync(_owner, task.TaskId, CancellationToken.None);
        Assert.Equal(stopRequested, recovered.StopRequested);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        if (receiptStatus == "running")
        {
            Assert.Equal("Retranscribing", segment.Status);
            Assert.Equal("Running", Assert.Single(segment.Attempts).Status);
        }
        else if (receiptStatus == "blocked")
        {
            Assert.Equal("Cancelled", segment.Status);
            Assert.Equal("Cancelled", Assert.Single(segment.Attempts).Status);
        }
        else
        {
            Assert.Equal("Succeeded", segment.Status);
            Assert.Equal("Succeeded", Assert.Single(segment.Attempts).Status);
        }
        Assert.Equal(committedSegment.Transcript, segment.Transcript);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var attempt = await db.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == task.AttemptId);
            Assert.Equal(expectedAttemptState, attempt.State);
            Assert.Equal(stopRequested, attempt.StopRequested);
            var receipt = await db.AiRequestLogs.AsNoTracking().SingleAsync(x =>
                x.UserId == _owner && x.ClientRequestId == recovered.Steps[0].Current.RequestId);
            Assert.Equal(receiptStatus, receipt.Status);
            var evidenceRows = await db.NoteAsrSegmentEvidence.AsNoTracking()
                .Where(x => x.OwnerId == _owner && x.TaskId == task.TaskId).ToListAsync();
            if (receiptStatus == "succeeded")
            {
                var evidenceId = Assert.IsType<Guid>(segment.EvidenceId);
                Assert.Equal(evidenceId, recovered.Steps[0].Current.EvidenceId);
                var evidence = Assert.Single(evidenceRows);
                Assert.Equal(evidenceId, evidence.Id);
                Assert.Equal(task.AttemptId, evidence.AttemptId);
                Assert.Equal("adaptive", evidence.ReceiptKind);
                Assert.Equal(segment.Transcript, evidence.ResultText);
            }
            else
            {
                Assert.Equal(committedSegment.EvidenceId, segment.EvidenceId);
                Assert.Null(recovered.Steps[0].Current.EvidenceId);
                var retainedEvidence = Assert.Single(evidenceRows);
                Assert.Equal(committedSegment.EvidenceId, retainedEvidence.Id);
                Assert.Equal(task.AttemptId, retainedEvidence.AttemptId);
                Assert.Equal("adaptive", retainedEvidence.ReceiptKind);
            }
        }
    }

    [Theory]
    [InlineData(NoteAsrRoute.Local, "Succeeded", false)]
    [InlineData(NoteAsrRoute.CloudAsr, "Failed", false)]
    [InlineData(NoteAsrRoute.CloudMultimodal, "Failed", false)]
    [InlineData(NoteAsrRoute.CloudAsr, "Succeeded", true)]
    [InlineData(NoteAsrRoute.CloudAsr, "Incomplete", true)]
    public void RecoverableRoutedCommitIsLimitedToCloudRealtimeReceiptWindows(
        string route, string status, bool recoverable)
    {
        var state = new NoteAsrState
        {
            Owner = _owner,
            Request = new StartNoteAsrRequest(Guid.NewGuid(), _owner, Guid.NewGuid(), null, "zh"),
            Fingerprint = "routed-commit-window",
            InputSha256 = "input",
            ManifestSha256 = "manifest",
            Route = route,
            AttemptId = Guid.NewGuid(),
            ExecutionMode = NoteAsrExecutionMode.Realtime,
            Steps =
            [
                new NoteAsrStep
                {
                    Path = "segment.wav",
                    Sha256 = "segment",
                    Attempts = [new NoteAsrAttempt { Status = status }]
                }
            ]
        };

        Assert.Equal(recoverable, NoteAsrTaskStore.Active(state));
        Assert.Equal(recoverable ? "Running" : "NeedsAttention",
            NoteAsrTaskStore.Describe(state).Phase);
    }

    [Fact]
    public async Task AdaptiveEvidenceLeftByAFailedCheckpointIsIgnoredAndReplacedAfterRetry()
    {
        _truncateFirst = true;
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 60);
        await Upload(fixture);
        var (task, consent) = await StartMultimodalAsync(fixture, "多模态旧证据隔离");
        await Run(task.TaskId);
        Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);
        Guid staleEvidenceId;
        using (var scope = _factory.Services.CreateScope())
        {
            staleEvidenceId = (await scope.ServiceProvider.GetRequiredService<PimDbContext>()
                .NoteAsrSegmentEvidence.AsNoTracking().SingleAsync(x => x.OwnerId == _owner &&
                    x.TaskId == task.TaskId)).Id;
        }

        // Simulate a process crash after evidence commit but before the checkpoint write.
        var path = TaskPath(task.TaskId);
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var step = checkpoint["steps"]![0]!;
        step["attempts"]![0]!["evidenceId"] = null;
        step["attempts"]![0]!["status"] = "Unknown";
        step["attempts"]![0]!["errorMessage"] = "模拟 checkpoint 写入失败";
        step["displayedTranscript"] = null;
        step["machineTranscript"] = null;
        step["displayedEvidenceId"] = null;
        step["displayedLogId"] = null;
        step["displayedReceiptKind"] = null;
        step["displayedProviderHandle"] = null;
        step["displayedCoverageJson"] = null;
        checkpoint["stopRequested"] = true;
        checkpoint["completionAcknowledged"] = false;
        await File.WriteAllTextAsync(path, checkpoint.ToJsonString());
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var attempt = await db.NoteAsrAttempts.SingleAsync(x => x.Id == task.AttemptId);
            attempt.State = "Unknown";
            attempt.StopRequested = true;
            attempt.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var stale = await Get(task.TaskId);
        Assert.True(stale.StopRequested);
        var staleSegment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.NotEqual("Succeeded", staleSegment.Status);
        Assert.Null(staleSegment.EvidenceId);

        var beforeRetry = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var oldRequestId = beforeRetry["steps"]![0]!["attempts"]![0]!["requestId"]!.GetValue<Guid>();
        var oldEpoch = beforeRetry["steps"]![0]!["executionEpoch"]!.GetValue<Guid>();
        _truncateFirst = false;
        _truncateCall = _calls + 1;
        var retried = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/retry", new RetryNoteAsrRequest(Guid.NewGuid(), _owner,
                stale.Revision, [0], consent, true)));
        Assert.Equal("Queued", retried.Phase);
        await Run(task.TaskId);

        Assert.Equal("Succeeded", (await Get(task.TaskId)).Phase);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.Equal("Succeeded", segment.Status);
        Assert.DoesNotContain("丢弃的截断尾段", segment.Transcript);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var evidence = await db.NoteAsrSegmentEvidence.AsNoTracking()
                .SingleAsync(x => x.OwnerId == _owner && x.TaskId == task.TaskId);
            Assert.NotEqual(staleEvidenceId, evidence.Id);
            var stepAfter = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            var newRequestId = stepAfter["steps"]![0]!["attempts"]!.AsArray().Last()!["requestId"]!
                .GetValue<Guid>();
            var newEpoch = stepAfter["steps"]![0]!["executionEpoch"]!.GetValue<Guid>();
            Assert.Equal("adaptive:" + newRequestId.ToString("N"), evidence.ProviderHandle);
            Assert.Contains(newEpoch.ToString("D"), evidence.CoverageJson);
            Assert.DoesNotContain(oldRequestId.ToString("N"), evidence.CoverageJson);
            Assert.NotEqual(oldEpoch, newEpoch);
        }
    }

    [Fact]
    public async Task AdaptiveConfigurationRejectionAfterPreparationPersistsTerminalAttemptWithoutProviderCall()
    {
        var multimodal = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("多模态提示词缺失", _provider.Urls.Single() + "/v1/",
                "mimo-v2.6-flash", true, [AiModelCapability.Transcription], 30, 1024,
                "synthetic-multimodal-key", AsrPresetId: "mimo-multimodal")));
        var current = await Data<NoteAsrRouteConfigDto>(await _client.GetAsync(
            "/api/v1/native-notes/asr-routing/config"));
        var routeConfig = await Data<NoteAsrRouteConfigDto>(await _client.PutAsJsonAsync(
            "/api/v1/native-notes/asr-routing/config", new UpdateNoteAsrRouteConfigRequest(
                current.Revision, NoteAsrRoute.CloudMultimodal, null, null, multimodal.Id, "batch-v1")));
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 60);
        await Upload(fixture);
        var consent = new AiAsrDestinationConsent(multimodal.Id, multimodal.Revision,
            multimodal.BaseUrl + "chat/completions", "mimo-multimodal", "1", true);
        var start = new StartNoteAsrRequest(Guid.NewGuid(), _owner, fixture.Request.VersionId, consent, "zh",
            new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                routeConfig.ConsentVersion, true, NoteAsrExecutionMode.Realtime));
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, start));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var attempt = await db.NoteAsrAttempts.SingleAsync(x => x.Id == task.AttemptId);
            attempt.PromptRendered = null;
            attempt.PromptSha256 = null;
            attempt.PromptRevision = null;
            attempt.PromptTemplateSha256 = null;
            attempt.PromptTemplateRevision = null;
            await db.SaveChangesAsync();
        }

        await Run(task.TaskId);

        Assert.Equal(0, _calls);
        Assert.True((await Get(task.TaskId)).StopRequested);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.Equal("Blocked", segment.Status);
        Assert.DoesNotContain(segment.Attempts, x => x.Status == "Running");
        Assert.DoesNotContain(segment.Attempts, x => x.Status == "Unknown");
        Assert.All(segment.Attempts, x => Assert.DoesNotContain("http",
            (x.ErrorMessage ?? "").ToLowerInvariant()));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            Assert.Equal(0, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.SourceObjectId == task.TaskId.ToString()));
            Assert.Equal("Failed", await db.NoteAsrAttempts.Where(x => x.Id == task.AttemptId)
                .Select(x => x.State).SingleAsync());
        }
    }

    [Fact]
    public async Task AdaptiveStopAfterChildPreparationTerminalizesRunningAttemptAndKeepsTaskStopped()
    {
        _block = true;
        var multimodal = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("多模态停止竞态", _provider.Urls.Single() + "/v1/",
                "mimo-v2.6-flash", true, [AiModelCapability.Transcription], 30, 1024,
                "synthetic-multimodal-key", AsrPresetId: "mimo-multimodal")));
        var current = await Data<NoteAsrRouteConfigDto>(await _client.GetAsync(
            "/api/v1/native-notes/asr-routing/config"));
        var routeConfig = await Data<NoteAsrRouteConfigDto>(await _client.PutAsJsonAsync(
            "/api/v1/native-notes/asr-routing/config", new UpdateNoteAsrRouteConfigRequest(
                current.Revision, NoteAsrRoute.CloudMultimodal, null, null, multimodal.Id, "batch-v1")));
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 60);
        await Upload(fixture);
        var consent = new AiAsrDestinationConsent(multimodal.Id, multimodal.Revision,
            multimodal.BaseUrl + "chat/completions", "mimo-multimodal", "1", true);
        var start = new StartNoteAsrRequest(Guid.NewGuid(), _owner, fixture.Request.VersionId, consent, "zh",
            new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                routeConfig.ConsentVersion, true, NoteAsrExecutionMode.Realtime));
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, start));

        var running = Run(task.TaskId);
        Assert.True(await WaitForRunningChild(task.TaskId, TimeSpan.FromSeconds(10)));
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var stopped = await Data<NoteAsrTaskDto>(await _client.PostAsync(
            $"{Route}/{task.TaskId}/stop", null));
        Assert.True(stopped.StopRequested);
        _release.TrySetResult();
        await running;

        var completed = await Get(task.TaskId);
        Assert.True(completed.StopRequested);
        Assert.Equal("Stopped", completed.Phase);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.DoesNotContain(segment.Attempts, x => x.Status is "Running" or "Unknown");
        using var scope = _factory.Services.CreateScope();
        var attempt = await scope.ServiceProvider.GetRequiredService<PimDbContext>()
            .NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == task.AttemptId);
        Assert.True(attempt.StopRequested);
        Assert.Contains(attempt.State, new[] { "Succeeded", "Failed", "Cancelled" });
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task RoutedCloudCompleteOpusUsesOriginalOggWithoutDecoder()
    {
        var multimodal = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("多模态解码失败", _provider.Urls.Single() + "/v1/",
                "mimo-v2.6-flash", true, [AiModelCapability.Transcription], 30, 1024,
                "synthetic-multimodal-key", AsrPresetId: "mimo-multimodal")));
        var current = await Data<NoteAsrRouteConfigDto>(await _client.GetAsync(
            "/api/v1/native-notes/asr-routing/config"));
        var routeConfig = await Data<NoteAsrRouteConfigDto>(await _client.PutAsJsonAsync(
            "/api/v1/native-notes/asr-routing/config", new UpdateNoteAsrRouteConfigRequest(
                current.Revision, NoteAsrRoute.CloudMultimodal, null, null, multimodal.Id, "batch-v1")));
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 1600,
            audio: OggOpusTestData.TinyOpus(), audioFormat: "opus");
        await Upload(fixture);
        var consent = new AiAsrDestinationConsent(multimodal.Id, multimodal.Revision,
            multimodal.BaseUrl + "chat/completions", "mimo-multimodal", "1", true);
        var start = new StartNoteAsrRequest(Guid.NewGuid(), _owner, fixture.Request.VersionId, consent, "zh",
            new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                routeConfig.ConsentVersion, true, NoteAsrExecutionMode.Realtime));

        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, start));
        await Run(task.TaskId);

        Assert.Equal(1, _calls);
        var view = await Get(task.TaskId);
        Assert.Equal("Succeeded", view.Phase);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.Equal("Succeeded", segment.Status);
        var attempt = Assert.Single(segment.Attempts);
        Assert.Equal("ogg", attempt.ProviderAudioFormat);
        Assert.Equal(fixture.Content[^1], Assert.Single(_received));
        using var scope = _factory.Services.CreateScope();
        var persistedAttempt = await scope.ServiceProvider.GetRequiredService<PimDbContext>()
            .NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == task.AttemptId);
        Assert.Equal("Succeeded", persistedAttempt.State);
        Assert.Equal(1, persistedAttempt.CompletedSegments);
        Assert.Equal(0, persistedAttempt.FailedSegments);
    }

    [Fact]
    public async Task LegacyCloudOpusDecodeFailureBlocksBeforeProviderWithoutLeakingDecoderDetails()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(audioSamples: 1600,
            audio: OggOpusTestData.TinyOpus(), audioFormat: "opus");
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));

        await Run(task.TaskId);

        Assert.Equal(0, _calls);
        Assert.True((await Get(task.TaskId)).StopRequested);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.Equal("Blocked", segment.Status);
        var blocked = Assert.Single(segment.Attempts);
        Assert.Equal("Blocked", blocked.Status);
        Assert.DoesNotContain(_root, blocked.ErrorMessage ?? "");
        Assert.DoesNotContain("missing-ffmpeg", blocked.ErrorMessage ?? "");
    }

    [Fact]
    public async Task LegacyCloudWavReadFailureBlocksBeforeProviderWithoutUnknownOrLeakedPath()
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create();
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        var part = Path.Combine(_root, "binary", _owner.ToString("D"), "note-parts",
            fixture.Request.VersionId.ToString("D"),
            NoteMaterialManifestValidator.Hash("5/0") + ".blob");
        Assert.True(File.Exists(part));
        File.Delete(part);

        await Run(task.TaskId);

        Assert.Equal(0, _calls);
        Assert.True((await Get(task.TaskId)).StopRequested);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.Equal("Blocked", segment.Status);
        var blocked = Assert.Single(segment.Attempts);
        Assert.Equal("Blocked", blocked.Status);
        Assert.DoesNotContain(_root, blocked.ErrorMessage ?? "");
    }

    [Fact]
    public async Task BatchExecutionModeIsFrozenOnAttemptAndNeverDispatchedToSynchronousJob()
    {
        var multimodal = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("Batch冻结", _provider.Urls.Single() + "/v1/",
                "mimo-v2.6-flash", true, [AiModelCapability.Transcription], 30, 1024,
                "synthetic-batch-key", AsrPresetId: "mimo-multimodal")));
        var current = await Data<NoteAsrRouteConfigDto>(await _client.GetAsync(
            "/api/v1/native-notes/asr-routing/config"));
        var routeConfig = await Data<NoteAsrRouteConfigDto>(await _client.PutAsJsonAsync(
            "/api/v1/native-notes/asr-routing/config", new UpdateNoteAsrRouteConfigRequest(
                current.Revision, NoteAsrRoute.CloudMultimodal, null, null, multimodal.Id, "batch-v1")));
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 60);
        await Upload(fixture);
        var consent = new AiAsrDestinationConsent(multimodal.Id, multimodal.Revision,
            multimodal.BaseUrl + "chat/completions", "mimo-multimodal", "1", true);
        var start = new StartNoteAsrRequest(Guid.NewGuid(), _owner, fixture.Request.VersionId, consent, "zh",
            new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                routeConfig.ConsentVersion, true, NoteAsrExecutionMode.Batch, true));

        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, start));
        Assert.Equal(NoteAsrExecutionMode.Batch, task.ExecutionMode);
        await Run(task.TaskId);

        Assert.Equal(0, _calls);
        Assert.Equal("Queued", (await Get(task.TaskId)).Phase);
        using var scope = _factory.Services.CreateScope();
        var attempt = await scope.ServiceProvider.GetRequiredService<PimDbContext>()
            .NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == task.AttemptId);
        Assert.Equal(NoteAsrExecutionMode.Batch, attempt.ExecutionMode);
        Assert.Equal("Queued", attempt.State);
    }

    [Fact]
    public async Task LocalRouteWithNoNodeStaysQueuedWithoutProviderCallAndAckFeedsSegmentsAndDerivedPlan()
    {
        await ConfigureLocalRoute();
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(); await Upload(fixture);
        var started = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        Assert.Equal(NoteAsrRoute.Local, started.Route);
        Assert.NotNull(started.AttemptId);
        await Run(started.TaskId);
        Assert.Equal(0, _calls);
        Assert.Equal("Queued", (await Get(started.TaskId)).Phase);

        var nodeId = Guid.NewGuid();
        _ = await Data<NoteAsrNodeDto>(await _client.PostAsJsonAsync(
            "/api/v1/native-notes/asr-routing/nodes/register", new RegisterNoteAsrNodeRequest(
                nodeId, "synthetic-local-node", true, "local-model", "r1", true, ["transcription"])));
        var claim = await Data<NoteAsrClaimDto>(await _client.PostAsJsonAsync(
            "/api/v1/native-notes/asr-routing/leases/claim",
            new ClaimNoteAsrTaskRequest(nodeId, "local-evidence-claim")));
        Assert.Equal("claimed", claim.Status);
        var execution = claim.Execution!;
        for (var index = 0; index < execution.Segments.Count; index++)
        {
            _ = await Data<NoteAsrAckDto>(await _client.PostAsJsonAsync(
                $"/api/v1/native-notes/asr-routing/leases/{execution.AttemptId}/ack",
                new NoteAsrAckRequest(claim.LeaseId!.Value, claim.Lease!.LeaseToken,
                    claim.Lease.FencingToken, "segment", "Succeeded", index, $"local-{index}",
                    null, null, $"本地合成转写 {index}", $"[{{\"segment\":{index},\"complete\":true}}]")));
        }
        _ = await Data<NoteAsrAckDto>(await _client.PostAsJsonAsync(
            $"/api/v1/native-notes/asr-routing/leases/{execution.AttemptId}/ack",
            new NoteAsrAckRequest(claim.LeaseId.Value, claim.Lease.LeaseToken,
                claim.Lease.FencingToken, "complete", "Succeeded", 0, "local-complete", null, null)));

        var completed = await Get(started.TaskId);
        Assert.Equal("Succeeded", completed.Phase);
        var segments = await Segments(started.TaskId);
        Assert.All(segments.Items, x =>
        {
            Assert.Equal("Succeeded", x.Status);
            Assert.NotNull(x.EvidenceId);
            Assert.Equal("local", x.ReceiptKind);
            Assert.Contains("本地合成转写", x.Transcript);
        });
        using (var scope = _factory.Services.CreateScope())
        {
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<PimDbContext>()
                .AiRequestLogs.CountAsync(x => x.UserId == _owner && x.SourceObjectId == started.TaskId.ToString()));
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var proofAttempt = await db.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == started.AttemptId);
            var proofState = await scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>()
                .ReadAsync(_owner, started.TaskId, default);
            Assert.Single(await NoteAsrAcceptedEvidence.LoadAsync(db, _owner, proofAttempt, proofState, default));
            var originalAttemptId = proofState.AttemptId;
            var originalInputSha = proofState.InputSha256;
            var originalSteps = proofState.Steps;
            try
            {
                proofState.AttemptId = Guid.NewGuid();
                Assert.Empty(await NoteAsrAcceptedEvidence.LoadAsync(db, _owner, proofAttempt, proofState, default));
                proofState.AttemptId = originalAttemptId;
                proofState.InputSha256 = new string('0', 64);
                Assert.Empty(await NoteAsrAcceptedEvidence.LoadAsync(db, _owner, proofAttempt, proofState, default));
                proofState.InputSha256 = originalInputSha;
                proofState.Steps = [];
                Assert.Empty(await NoteAsrAcceptedEvidence.LoadAsync(db, _owner, proofAttempt, proofState, default));
            }
            finally
            {
                proofState.AttemptId = originalAttemptId;
                proofState.InputSha256 = originalInputSha;
                proofState.Steps = originalSteps;
            }
        }

        var text = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models", new SaveAiModelRequest(
            "派生文本", _provider.Urls.Single() + "/v1/", "mimo-v2.6-flash", true,
            [AiModelCapability.Text, AiModelCapability.Vision], 30, 1024, "synthetic-derived-key")));
        var runtime = await Data<AiModelSettingsDto>(await _client.GetAsync("/api/v1/ai/model-settings"));
        _ = await Data<AiModelSettingsDto>(await _client.PutAsJsonAsync("/api/v1/ai/model-settings",
            new SaveAiModelSettingsRequest(runtime.Revision, true, text.Id, text.Id, _model.Id)));
        var derived = await Data<NoteDerivedTaskDto>(await _client.PostAsJsonAsync(
            "/api/v1/native-notes/derived-tasks", new StartNoteDerivedTaskRequest(Guid.NewGuid(), _owner,
                fixture.Request.VersionId, started.TaskId,
                new NoteDerivedGenerationConsent(text.Id, text.Revision, text.BaseUrl, true))));
        Assert.Equal(segments.Total, derived.Coverage.CompletedTranscriptSegments);
        Assert.DoesNotContain(derived.Coverage.Issues, x => x.Code.StartsWith("asr_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SentenceTimelineAndSpeakerCorrectionsUseRequestScopedIdsAndProtectManualAssignments()
    {
        _responseOverride = "0-0.5 | A: 第一句\n0.5-1 | A: 第二句";
        var fixture = Patterned(NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 61));
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        await Run(task.TaskId);
        task = await Get(task.TaskId);

        var segments = await Segments(task.TaskId);
        Assert.Equal(2, segments.Items.Count);
        var firstSegment = segments.Items[0];
        var secondSegment = segments.Items[1];
        Assert.Equal(2, firstSegment.Sentences?.Count);
        Assert.Equal(2, secondSegment.Sentences?.Count);
        Assert.False(string.IsNullOrWhiteSpace(firstSegment.TranscriptResultIdentity));
        Assert.NotEqual(firstSegment.TranscriptResultIdentity, secondSegment.TranscriptResultIdentity);
        Assert.Equal(0, firstSegment.Sentences![0].StartSeconds);
        Assert.Equal(60, secondSegment.Sentences![0].StartSeconds);
        Assert.Equal(firstSegment.Sentences[0].SourceRequestId, firstSegment.Sentences[1].SourceRequestId);
        Assert.NotEqual(firstSegment.Sentences[0].SourceRequestId, secondSegment.Sentences[0].SourceRequestId);

        var speakersPath = $"{Route}/{task.TaskId}/speakers";
        var initialSpeakers = await Data<NoteAsrSpeakersDto>(await _client.GetAsync(speakersPath));
        Assert.NotEqual(Guid.Empty, initialSpeakers.Revision);
        var createTeacher = new NoteAsrSpeakerRenameRequest(Guid.NewGuid(), _owner, task.Revision,
            initialSpeakers.Revision, "老师");
        task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(speakersPath, createTeacher));
        var replayedCreate = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(speakersPath, createTeacher));
        Assert.Equal(task.Revision, replayedCreate.Revision);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(speakersPath,
            new NoteAsrSpeakerRenameRequest(Guid.NewGuid(), _owner, task.Revision, initialSpeakers.Revision, "学生")))
            .StatusCode);

        var roster = await Data<NoteAsrSpeakersDto>(await _client.GetAsync(speakersPath));
        var teacherId = Assert.Single(roster.Items).SpeakerId;
        task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(speakersPath,
            new NoteAsrSpeakerRenameRequest(Guid.NewGuid(), _owner, task.Revision, roster.Revision, "学生")));
        roster = await Data<NoteAsrSpeakersDto>(await _client.GetAsync(speakersPath));
        var studentId = Assert.Single(roster.Items, item => item.Name == "学生").SpeakerId;

        task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/sentences/{firstSegment.Sentences[0].Id}/speaker",
            new NoteAsrSpeakerAssignmentRequest(Guid.NewGuid(), _owner, task.Revision, roster.Revision,
                teacherId, ApplyToMatchingModelSpeaker: true)));
        firstSegment = (await Segments(task.TaskId)).Items[0];
        Assert.All(firstSegment.Sentences!, sentence => Assert.Equal(teacherId, sentence.SpeakerId));
        task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/sentences/{firstSegment.Sentences[1].Id}/speaker",
            new NoteAsrSpeakerAssignmentRequest(Guid.NewGuid(), _owner, task.Revision, roster.Revision,
                Name: "学生")));

        task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{speakersPath}/{studentId}/merge",
            new NoteAsrSpeakerMergeRequest(Guid.NewGuid(), _owner, task.Revision, roster.Revision, teacherId)));
        roster = await Data<NoteAsrSpeakersDto>(await _client.GetAsync(speakersPath));
        Assert.Equal(2, Assert.Single(roster.Items).SentenceCount);
        task = await Data<NoteAsrTaskDto>(await _client.PutAsJsonAsync(
            $"{speakersPath}/{teacherId}",
            new NoteAsrSpeakerRenameRequest(Guid.NewGuid(), _owner, task.Revision, roster.Revision, "讲师")));

        segments = await Segments(task.TaskId);
        firstSegment = segments.Items[0];
        secondSegment = segments.Items[1];
        Assert.All(firstSegment.Sentences!, sentence =>
        {
            Assert.Equal(teacherId, sentence.SpeakerId);
            Assert.Equal("讲师", sentence.SpeakerName);
            Assert.True(sentence.HasSpeakerOverride);
        });
        Assert.Null(secondSegment.Sentences![0].SpeakerId);
        Assert.Equal("A", secondSegment.Sentences[0].ModelSpeaker);
        Assert.False(secondSegment.Sentences[0].HasSpeakerOverride);

        var retry = new RetryNoteAsrRequest(Guid.NewGuid(), _owner, task.Revision, [0], _consent, true);
        var child = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/retranscribe", retry));
        await Run(child.TaskId);
        segments = await Segments(task.TaskId);
        firstSegment = segments.Items[0];
        Assert.Equal("第一句\n第二句", firstSegment.Transcript);
        Assert.Equal("第一句\n第二句", firstSegment.PendingTranscript);
        Assert.All(firstSegment.Sentences!, sentence => Assert.Equal(teacherId, sentence.SpeakerId));
        Assert.All(firstSegment.PendingSentences!, sentence => Assert.Null(sentence.SpeakerId));

        task = await Get(task.TaskId);
        _ = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/transcript-result",
            new NoteAsrSegmentResultRequest(Guid.NewGuid(), _owner, task.Revision, "current")));
        firstSegment = (await Segments(task.TaskId)).Items[0];
        Assert.All(firstSegment.Sentences!, sentence => Assert.Equal(teacherId, sentence.SpeakerId));
    }

    [Fact]
    public async Task CompleteBundleKeepsSentenceTimesRecordingRelativeForLaterSegments()
    {
        _responseOverride = "0-0.5 | A: 后续录音片中的句子";
        var fixture = Patterned(NoteMaterialUploadStoreTests.Fixture.Create(16_000 * 61));
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        await Run(task.TaskId);

        using var response = await _client.GetAsync(
            $"/api/v1/native-notes/versions/{fixture.Request.VersionId}/complete-bundle");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var archiveStream = new MemoryStream(await response.Content.ReadAsByteArrayAsync());
        using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);

        var transcriptEntry = archive.GetEntry("results/transcript.json");
        Assert.NotNull(transcriptEntry);
        await using var transcriptStream = transcriptEntry!.Open();
        var transcript = await JsonSerializer.DeserializeAsync<NoteAsrTranscriptExportDto>(transcriptStream, Json);
        Assert.NotNull(transcript);
        Assert.Equal(2, transcript!.Segments.Count);
        var laterSentence = Assert.Single(transcript.Segments[1].Sentences);
        Assert.Equal(960_000, laterSentence.RecordingStartSamplesEstimate);
        Assert.Equal(968_000, laterSentence.RecordingEndSamplesEstimate);

        var markdownEntry = archive.GetEntry("results/transcript.md");
        Assert.NotNull(markdownEntry);
        await using var markdownStream = markdownEntry!.Open();
        using var markdownReader = new StreamReader(markdownStream, Encoding.UTF8);
        var markdown = await markdownReader.ReadToEndAsync();
        Assert.Contains("≈01:00.000–01:00.500", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SpeakerRegistryChangesResumeAfterTaskCheckpointFailureWithTheSameOperationId()
    {
        _responseOverride = "0-0.5 | A: 第一句\n0.5-1 | B: 第二句";
        var fixture = Patterned(NoteMaterialUploadStoreTests.Fixture.Create(16_000));
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        await Run(task.TaskId);
        task = await Get(task.TaskId);
        var segment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.Equal(2, segment.Sentences?.Count);
        var tasks = _factory.Services.GetRequiredService<NoteAsrTaskStore>();
        var speakersPath = $"{Route}/{task.TaskId}/speakers";

        var roster = await Data<NoteAsrSpeakersDto>(await _client.GetAsync(speakersPath));
        var create = new NoteAsrSpeakerRenameRequest(Guid.NewGuid(), _owner, task.Revision, roster.Revision, "老师");
        task = await FailCheckpointOnceThenRetryAsync(tasks, create.OperationId, "create speaker",
            () => _client.PostAsJsonAsync(speakersPath, create));
        roster = await Data<NoteAsrSpeakersDto>(await _client.GetAsync(speakersPath));
        var teacherId = Assert.Single(roster.Items).SpeakerId;
        segment = Assert.Single((await Segments(task.TaskId)).Items);

        var assignExistingTeacher = new NoteAsrSpeakerAssignmentRequest(Guid.NewGuid(), _owner,
            task.Revision, roster.Revision, Name: " 老师 ");
        task = await FailCheckpointOnceThenRetryAsync(tasks, assignExistingTeacher.OperationId,
            "assign existing speaker",
            () => _client.PostAsJsonAsync(
                $"{Route}/{task.TaskId}/segments/0/sentences/{segment.Sentences![0].Id}/speaker",
                assignExistingTeacher));
        var assignedSegment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.Equal(teacherId, assignedSegment.Sentences![0].SpeakerId);
        Assert.Null(assignedSegment.Sentences[1].SpeakerId);
        segment = assignedSegment;
        roster = await Data<NoteAsrSpeakersDto>(await _client.GetAsync(speakersPath));

        var assignStudent = new NoteAsrSpeakerAssignmentRequest(Guid.NewGuid(), _owner, task.Revision,
            roster.Revision, Name: "学生");
        task = await FailCheckpointOnceThenRetryAsync(tasks, assignStudent.OperationId, "create and assign speaker",
            () => _client.PostAsJsonAsync(
                $"{Route}/{task.TaskId}/segments/0/sentences/{segment.Sentences![1].Id}/speaker", assignStudent));
        roster = await Data<NoteAsrSpeakersDto>(await _client.GetAsync(speakersPath));
        var studentId = Assert.Single(roster.Items, speaker => speaker.Name == "学生").SpeakerId;

        var rename = new NoteAsrSpeakerRenameRequest(Guid.NewGuid(), _owner, task.Revision, roster.Revision, "讲师");
        task = await FailCheckpointOnceThenRetryAsync(tasks, rename.OperationId, "rename speaker",
            () => _client.PutAsJsonAsync($"{speakersPath}/{teacherId}", rename));
        roster = await Data<NoteAsrSpeakersDto>(await _client.GetAsync(speakersPath));

        var merge = new NoteAsrSpeakerMergeRequest(Guid.NewGuid(), _owner, task.Revision,
            roster.Revision, teacherId);
        task = await FailCheckpointOnceThenRetryAsync(tasks, merge.OperationId, "merge speakers",
            () => _client.PostAsJsonAsync($"{speakersPath}/{studentId}/merge", merge));

        var finalRoster = await Data<NoteAsrSpeakersDto>(await _client.GetAsync(speakersPath));
        var teacher = Assert.Single(finalRoster.Items);
        Assert.Equal("讲师", teacher.Name);
        Assert.Equal(2, teacher.SentenceCount);
        var finalSegment = Assert.Single((await Segments(task.TaskId)).Items);
        Assert.All(finalSegment.Sentences!, sentence => Assert.Equal(teacherId, sentence.SpeakerId));
    }

    [Fact]
    public async Task TranscriptEditSessionCoalescesUndoRedoAndPreservesManualClearAsTranscriptState()
    {
        _responseOverride = "machine text";
        var fixture = Patterned(NoteMaterialUploadStoreTests.Fixture.Create(16_000));
        await Upload(fixture);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route, Start(fixture)));
        await Run(task.TaskId);
        task = await Get(task.TaskId);
        Assert.Equal("machine text", (await Segments(task.TaskId)).Items[0].Transcript);

        var sessionId = Guid.NewGuid();
        task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/transcript-edit-session",
            new NoteAsrTranscriptEditSessionRequest(Guid.NewGuid(), _owner, task.Revision, sessionId)));
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/no-content",
            new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), _owner, task.Revision))).StatusCode);
        task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/transcript",
            new NoteAsrSegmentTranscriptRequest(Guid.NewGuid(), _owner, task.Revision, "first edit", sessionId)));
        task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/transcript",
            new NoteAsrSegmentTranscriptRequest(Guid.NewGuid(), _owner, task.Revision, "second edit", sessionId)));

        var historyPath = $"/api/v1/native-notes/{fixture.Request.NoteId}/edit-history";
        var history = await Data<NoteAsrTranscriptHistoryDto>(await _client.GetAsync(historyPath));
        Assert.True(history.CanUndo);
        Assert.False(history.CanRedo);
        var undoOperationId = Guid.NewGuid();
        history = await Data<NoteAsrTranscriptHistoryDto>(await _client.PostAsJsonAsync(
            historyPath + "/undo",
            new NoteAsrTranscriptHistoryOperationRequest(undoOperationId, _owner, history.Revision)));
        Assert.Equal(undoOperationId, history.ConfirmedOperationId);
        var confirmedUndo = await Data<NoteAsrTranscriptHistoryDto>(await _client.GetAsync(
            historyPath + $"?operationId={undoOperationId:D}"));
        Assert.Equal(undoOperationId, confirmedUndo.ConfirmedOperationId);
        Assert.Equal("machine text", (await Segments(task.TaskId)).Items[0].Transcript);
        var redoOperationId = Guid.NewGuid();
        history = await Data<NoteAsrTranscriptHistoryDto>(await _client.PostAsJsonAsync(
            historyPath + "/redo",
            new NoteAsrTranscriptHistoryOperationRequest(redoOperationId, _owner, history.Revision)));
        Assert.Equal(redoOperationId, history.ConfirmedOperationId);
        Assert.Equal("second edit", (await Segments(task.TaskId)).Items[0].Transcript);

        task = await Get(task.TaskId);
        task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/transcript",
            new NoteAsrSegmentTranscriptRequest(Guid.NewGuid(), _owner, task.Revision, "", sessionId)));
        history = await Data<NoteAsrTranscriptHistoryDto>(await _client.GetAsync(historyPath));
        history = await Data<NoteAsrTranscriptHistoryDto>(await _client.PostAsJsonAsync(
            historyPath + "/undo",
            new NoteAsrTranscriptHistoryOperationRequest(Guid.NewGuid(), _owner, history.Revision)));
        Assert.Equal("machine text", (await Segments(task.TaskId)).Items[0].Transcript);
        history = await Data<NoteAsrTranscriptHistoryDto>(await _client.PostAsJsonAsync(
            historyPath + "/redo",
            new NoteAsrTranscriptHistoryOperationRequest(Guid.NewGuid(), _owner, history.Revision)));
        var cleared = (await Segments(task.TaskId)).Items[0];
        Assert.Equal("", cleared.Transcript);
        Assert.True(cleared.TranscriptManuallyCleared);
        Assert.False(cleared.NoContentMarked);

        task = await Get(task.TaskId);
        _ = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(
            $"{Route}/{task.TaskId}/segments/0/transcript-edit-session/end",
            new NoteAsrTranscriptEditSessionRequest(Guid.NewGuid(), _owner, task.Revision, sessionId)));
    }

    private async Task ConfigureLocalRoute()
    {
        var current = await Data<NoteAsrRouteConfigDto>(await _client.GetAsync(
            "/api/v1/native-notes/asr-routing/config"));
        _ = await Data<NoteAsrRouteConfigDto>(await _client.PutAsJsonAsync(
            "/api/v1/native-notes/asr-routing/config", new UpdateNoteAsrRouteConfigRequest(
                current.Revision, NoteAsrRoute.Local, "local-model", "r1", null, "local-v1")));
    }

    private async Task<(NoteAsrTaskDto Task, AiAsrDestinationConsent Consent)> StartMultimodalAsync(
        NoteMaterialUploadStoreTests.Fixture fixture, string name)
    {
        var multimodal = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest(name, _provider.Urls.Single() + "/v1/",
                "mimo-v2.6-flash", true, [AiModelCapability.Transcription], 30, 1024,
                "synthetic-multimodal-key", AsrPresetId: "mimo-multimodal")));
        var current = await Data<NoteAsrRouteConfigDto>(await _client.GetAsync(
            "/api/v1/native-notes/asr-routing/config"));
        var routeConfig = await Data<NoteAsrRouteConfigDto>(await _client.PutAsJsonAsync(
            "/api/v1/native-notes/asr-routing/config", new UpdateNoteAsrRouteConfigRequest(
                current.Revision, NoteAsrRoute.CloudMultimodal, null, null, multimodal.Id, "batch-v1")));
        var consent = new AiAsrDestinationConsent(multimodal.Id, multimodal.Revision,
            multimodal.BaseUrl + "chat/completions", "mimo-multimodal", "1", true);
        var task = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(Route,
            new StartNoteAsrRequest(Guid.NewGuid(), _owner, fixture.Request.VersionId, consent, "zh",
                new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                    routeConfig.ConsentVersion, true, NoteAsrExecutionMode.Realtime))));
        return (task, consent);
    }

    private sealed class RecordedJobs : Hangfire.IBackgroundJobClient
    {
        public List<Hangfire.Common.Job> Items { get; } = [];
        public string Create(Hangfire.Common.Job job, Hangfire.States.IState state) { Items.Add(job); return Items.Count.ToString(); }
        public bool ChangeState(string jobId, Hangfire.States.IState state, string expectedState) => throw new NotSupportedException();
    }

    private StartNoteAsrRequest Start(NoteMaterialUploadStoreTests.Fixture fixture) => StartFor(_owner, fixture, _consent);
    private static StartNoteAsrRequest StartFor(Guid owner, NoteMaterialUploadStoreTests.Fixture fixture,
        AiAsrDestinationConsent consent) => new(Guid.NewGuid(), owner, fixture.Request.VersionId, consent, "zh");
    private static NoteMaterialUploadStoreTests.Fixture Patterned(NoteMaterialUploadStoreTests.Fixture fixture)
    {
        var bytes = fixture.Content[^1];
        for (var i = 44; i < bytes.Length; i += 2) BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i), (short)((i / 32000 + i % 127) % 30000));
        var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!;
        manifest["files"]!.AsArray()[^1]!["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return fixture with { Request = fixture.Request with { ManifestJson = manifest.ToJsonString(Json) } };
    }
    private static NoteMaterialUploadStoreTests.Fixture LongFixture(int minutes)
    {
        var fixture = NoteMaterialUploadStoreTests.Fixture.Create(960_000);
        var input = JsonNode.Parse(fixture.Request.InputJson)!; var manifest = JsonNode.Parse(fixture.Request.ManifestJson)!;
        var content = fixture.Content.Take(4).ToList(); var files = new JsonArray();
        foreach (var file in manifest["files"]!.AsArray().Take(4)) files.Add(file!.DeepClone());
        var recordings = new JsonArray();
        for (var recordingIndex = 0; recordingIndex < 2; recordingIndex++)
        {
            var recording = input["recordings"]![0]!.DeepClone(); var id = Guid.NewGuid(); recording["id"] = id.ToString("D"); recording["currentSegment"] = 2;
            var chunks = new JsonArray(); var count = recordingIndex == 0 ? minutes / 2 : minutes - minutes / 2;
            for (var i = 0; i < count; i++) chunks.Add(new JsonObject { ["segment"] = i < count / 2 ? 1 : 2, ["index"] = i + 1, ["samples"] = 960_000 });
            recording["chunks"] = chunks; recordings.Add(recording);
            var bytes = Encoding.UTF8.GetBytes(recording.ToJsonString(Json));
            content.Add(bytes); files.Add(Descriptor($"recordings/{id:D}/manifest.json", "RecordingManifest", bytes, id));
            for (var i = 0; i < count; i++)
            {
                var segment = i < count / 2 ? 1 : 2; var wave = fixture.Content[^1]; content.Add(wave);
                var file = Descriptor($"recordings/{id:D}/s{segment:D4}-c{i + 1:D6}.wav", "AudioChunk", wave, id);
                file["segment"] = segment; file["chunkIndex"] = i + 1; file["samples"] = 960_000; files.Add(file);
            }
        }
        input["recordings"] = recordings; var inputJson = input.ToJsonString(Json);
        using (var finalInput = JsonDocument.Parse(inputJson))
        {
            content[0] = Encoding.UTF8.GetBytes(finalInput.RootElement.GetProperty("note").GetRawText());
            files[0]!["sha256"] = Convert.ToHexString(SHA256.HashData(content[0])).ToLowerInvariant(); files[0]!["sizeBytes"] = content[0].Length;
            foreach (var recording in finalInput.RootElement.GetProperty("recordings").EnumerateArray())
            {
                var path = $"recordings/{recording.GetProperty("id").GetString()}/manifest.json";
                var index = files.Select((file, index) => (file, index)).Single(x => x.file!["path"]!.GetValue<string>() == path).index;
                content[index] = Encoding.UTF8.GetBytes(recording.GetRawText());
                files[index]!["sha256"] = Convert.ToHexString(SHA256.HashData(content[index])).ToLowerInvariant(); files[index]!["sizeBytes"] = content[index].Length;
            }
        }
        manifest["inputSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(inputJson))).ToLowerInvariant(); manifest["files"] = files;
        return new(fixture.Request with { InputJson = inputJson, ManifestJson = manifest.ToJsonString(Json) }, content);
        static JsonObject Descriptor(string path, string kind, byte[] bytes, Guid recording) => new()
        { ["path"] = path, ["kind"] = kind, ["sizeBytes"] = bytes.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), ["recordingId"] = recording.ToString("D") };
    }
    private static Guid[] RecordingIds(NoteMaterialUploadStoreTests.Fixture fixture)
    {
        using var input = JsonDocument.Parse(fixture.Request.InputJson);
        return input.RootElement.GetProperty("recordings").EnumerateArray()
            .Select(x => x.GetProperty("id").GetGuid()).ToArray();
    }
    private async Task Upload(NoteMaterialUploadStoreTests.Fixture fixture)
        => await UploadAs(_owner, fixture);

    private async Task<NoteAsrTaskDto> FailCheckpointOnceThenRetryAsync(NoteAsrTaskStore tasks,
        Guid operationId, string operationName, Func<Task<HttpResponseMessage>> send)
    {
        var injected = 0;
        tasks.CheckpointWriteFailureForTests = state => state.SegmentOperations.ContainsKey(operationId) &&
            Interlocked.Exchange(ref injected, 1) == 0
                ? new IOException("synthetic speaker checkpoint failure") : null;
        try
        {
            using var failedResponse = await send();
            var failureBody = await failedResponse.Content.ReadAsStringAsync();
            Assert.True(failedResponse.StatusCode == HttpStatusCode.InternalServerError,
                $"Expected the injected checkpoint failure during {operationName}, but received " +
                $"{(int)failedResponse.StatusCode} {failedResponse.StatusCode}: {failureBody}");
        }
        finally
        {
            tasks.CheckpointWriteFailureForTests = null;
        }
        Assert.Equal(1, injected);
        return await Data<NoteAsrTaskDto>(await send());
    }
    private async Task UploadAs(Guid owner, NoteMaterialUploadStoreTests.Fixture fixture)
    {
        var store = _factory.Services.GetRequiredService<NoteMaterialUploadStore>(); await store.BeginAsync(owner, fixture.Request);
        for (var file = 0; file < fixture.Content.Count; file++)
            for (var position = 0; position < fixture.Content[file].Length; position += NoteMaterialUploadOptions.PartSizeBytes)
            {
                var part = fixture.Content[file].AsSpan(position, Math.Min(NoteMaterialUploadOptions.PartSizeBytes, fixture.Content[file].Length - position)).ToArray();
                await store.UploadPartAsync(owner, fixture.Request.VersionId, file, position / NoteMaterialUploadOptions.PartSizeBytes,
                    Convert.ToHexString(SHA256.HashData(part)).ToLowerInvariant(), new MemoryStream(part));
            }
        await store.CompleteAsync(owner, fixture.Request.VersionId);
    }
    private async Task Begin(NoteMaterialUploadStoreTests.Fixture fixture)
        => await BeginAs(_owner, fixture);
    private async Task BeginAs(Guid owner, NoteMaterialUploadStoreTests.Fixture fixture)
        => await _factory.Services.GetRequiredService<NoteMaterialUploadStore>().BeginAsync(owner, fixture.Request);
    private async Task Run(Guid id) => await RunAs(_owner, id);
    private async Task RunAs(Guid owner, Guid id)
    { using var scope = _factory.Services.CreateScope(); await scope.ServiceProvider.GetRequiredService<NoteAsrJob>().RunAsync(owner, id, default); }
    private async Task RunStepAs(Guid owner, Guid id, int stepIndex, CancellationToken ct = default)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<NoteAsrJob>()
            .RunStepAsync(owner, id, stepIndex, ct);
    }
    private async Task WaitForProviderCalls(int expected, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Volatile.Read(ref _calls) >= expected) return;
            await Task.Delay(25);
        }
        Assert.True(Volatile.Read(ref _calls) >= expected,
            $"Expected {expected} provider calls, observed {Volatile.Read(ref _calls)}");
    }
    private async Task WaitForQueuedProviderLease(Guid taskId, TimeSpan timeout)
    {
        using var scope = _factory.Services.CreateScope();
        var tasks = scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var state = await tasks.ReadAsync(_owner, taskId, CancellationToken.None);
            var requestId = state.Steps[0].Current.RequestId;
            var logId = await db.AiRequestLogs.AsNoTracking().Where(log =>
                    log.UserId == _owner && log.ClientRequestId == requestId &&
                    log.Purpose == "ai.asr-call")
                .Select(log => (Guid?)log.Id).SingleOrDefaultAsync();
            if (logId is { } id && await db.AiProviderDispatchLeases.AsNoTracking().AnyAsync(lease =>
                    lease.RequestLogId == id && lease.Status == "queued"))
                return;
            await Task.Delay(25);
        }
        Assert.Fail("The ASR step did not create a queued provider admission record");
    }
    private async Task<bool> WaitForRunningChild(Guid id, TimeSpan timeout)
    {
        var tasks = _factory.Services.GetRequiredService<NoteAsrTaskStore>();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var state = await tasks.ReadAsync(_owner, id, CancellationToken.None);
            if (state.Steps.SelectMany(x => x.Attempts).Any(HasRunningChild))
                return true;
            await Task.Delay(25);
        }
        return false;

        static bool HasRunningChild(NoteAsrAttempt attempt) =>
            attempt.Status == "Running" || attempt.Children.Any(HasRunningChild);
    }
    private async Task<NoteAsrTaskDto> Get(Guid id) => await Data<NoteAsrTaskDto>(await _client.GetAsync($"{Route}/{id}"));
    private async Task<NoteAsrSegmentsDto> Segments(Guid id) => await Data<NoteAsrSegmentsDto>(await _client.GetAsync($"{Route}/{id}/segments"));
    private string LedgerPath() =>
        Path.Combine(_root, "materials", _owner.ToString("D"), "ledger.json");
    private static async Task ExpireUploadingAsync(string ledgerPath, Guid versionId)
    {
        var ledger = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!.AsObject();
        ledger["versions"]![versionId.ToString("D")]!["expiresAt"] =
            DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O");
        await File.WriteAllTextAsync(ledgerPath, ledger.ToJsonString(Json));
    }
    private static async Task MoveVersionToDeletionsAsync(string ledgerPath, Guid versionId)
    {
        var ledger = JsonNode.Parse(await File.ReadAllTextAsync(ledgerPath))!.AsObject();
        var key = versionId.ToString("D");
        ledger["versions"]!.AsObject().Remove(key);
        ledger["deletions"]!.AsArray().Add(key);
        await File.WriteAllTextAsync(ledgerPath, ledger.ToJsonString(Json));
    }
    private static async Task WithReadOnlyFolderAsync(string path, Func<Task> action)
    {
        var original = File.GetUnixFileMode(path);
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await action();
        }
        finally
        {
            File.SetUnixFileMode(path, original);
        }
    }
    private async Task<NoteAsrSegmentsDto> RecordingSegments(Guid owner, Guid taskId, Guid recordingId,
        int offset = 0, int limit = 20)
    {
        using var scope = _factory.Services.CreateScope();
        var service = new NoteAsrService(
            scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>(),
            scope.ServiceProvider.GetRequiredService<NoteMaterialUploadStore>(),
            scope.ServiceProvider.GetRequiredService<PimDbContext>(),
            new FixedCurrentUser(owner),
            scope.ServiceProvider.GetRequiredService<AiAsrPresetRegistry>(),
            scope.ServiceProvider.GetRequiredService<IConfiguration>(),
            scope.ServiceProvider.GetRequiredService<ISecretProtector>(),
            scope.ServiceProvider.GetRequiredService<NoteAsrRoutingService>());
        return await service.SegmentsAsync(taskId, recordingId, offset, limit, CancellationToken.None);
    }
    private string TaskPath(Guid id) => TaskPath(_owner, id);
    private string TaskPath(Guid owner, Guid id) => Path.Combine(_root, "materials", "asr-tasks", owner.ToString("D"), id.ToString("D") + ".json");
    private static async Task<T> Data<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, response.StatusCode + ": " + await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<ApiResponse<T>>())!.Data!; }
    public async Task DisposeAsync()
    {
        _release.TrySetResult(); _client?.Dispose(); if (_factory is not null) await _factory.DisposeAsync();
        if (_provider is not null) await _provider.DisposeAsync(); if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class FixedCurrentUser(Guid id) : ICurrentUserService
    {
        public Guid? UserId => id;
        public string? Role => "user";
    }
}
