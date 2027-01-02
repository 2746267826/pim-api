using System.Buffers.Binary;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Secrets;
using Pim.Infrastructure.Storage;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteDerivedJobTests : IAsyncLifetime
{
    private const string AsrRoute = "/api/v1/native-notes/asr-tasks";
    private const string DerivedRoute = "/api/v1/native-notes/derived-tasks";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-note-derived-job",
        Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<Program> _factory = null!;
    private WebApplication _provider = null!;
    private HttpClient _client = null!;
    private Guid _owner;
    private AiModelDto _generationModel = null!;
    private AiModelDto _asrModel = null!;
    private NoteDerivedGenerationConsent _consent = null!;
    private AiAsrDestinationConsent _asrConsent = null!;
    private readonly List<string> _visionBodies = [];
    private readonly List<string> _recordBodies = [];
    private readonly List<string> _analysisBodies = [];
    private string? _recordRecordingPrompt;
    private string? _recordAnalysisPrompt;
    private int _calls;
    private int _activeAudioBatches;
    private int _maxActiveAudioBatches;
    private bool _failFirstAudioBatchOnce;
    private bool _incompleteFirstAudioBatchOnce;
    private Func<int, Task>? _audioBatchHook;
    private Func<Task>? _visionHook;
    private bool _failFirstRecordOnce;
    private Func<Task>? _recordHook;
    private readonly Dictionary<int, int> _audioBatchAttempts = [];
    private readonly List<(int Index, string Body)> _audioBatchBodies = [];
    private readonly List<(int Index, string Text)> _audioBatchResults = [];
    private readonly List<(int Index, string Body)> _textBatchBodies = [];

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _provider = builder.Build();
        _provider.MapPost("/v1/chat/completions", async (HttpRequest request) =>
        {
            var call = Interlocked.Increment(ref _calls);
            using var document = await JsonDocument.ParseAsync(request.Body);
            var root = document.RootElement;
            var messages = root.GetProperty("messages");
            var content = messages[messages.GetArrayLength() - 1].GetProperty("content");
            var prompt = PromptText(content);
            if (prompt.Contains("overview 对象", StringComparison.Ordinal))
            {
                lock (_recordBodies) _recordBodies.Add(root.GetRawText());
                _recordRecordingPrompt = prompt;
                if (_recordHook is { } hook)
                {
                    _recordHook = null;
                    await hook();
                }
                if (_failFirstRecordOnce)
                {
                    _failFirstRecordOnce = false;
                    request.HttpContext.Response.StatusCode = 500;
                    return Completion(call, "synthetic record failure");
                }
                return Completion(call, StructuredSingleCallCompletion());
            }
            if (content.ValueKind == JsonValueKind.Array &&
                content.EnumerateArray().Any(part => part.TryGetProperty("image_url", out _)))
            {
                lock (_visionBodies) _visionBodies.Add(root.GetRawText());
                if (_visionHook is { } visionHook) await visionHook();
                return Completion(call, "视觉证据：照片与手写预览均已逐图读取。");
            }

            if (prompt.Contains("长录音分批整理器", StringComparison.Ordinal))
            {
                var batch = AudioBatchNumber(prompt);
                var active = Interlocked.Increment(ref _activeAudioBatches);
                lock (_audioBatchAttempts)
                    _maxActiveAudioBatches = Math.Max(_maxActiveAudioBatches, active);
                try
                {
                    if (_audioBatchHook is { } batchHook) await batchHook(batch);
                    await Task.Delay(150);
                    int attempt;
                    lock (_audioBatchAttempts)
                    {
                        _audioBatchAttempts.TryGetValue(batch, out var prior);
                        attempt = prior + 1;
                        _audioBatchAttempts[batch] = attempt;
                    }
                    if (_failFirstAudioBatchOnce && batch == 1 && attempt == 1)
                    {
                        request.HttpContext.Response.StatusCode = 500;
                        return Completion(call, "synthetic upstream failure");
                    }
                    if (_incompleteFirstAudioBatchOnce && batch == 1 && attempt == 1)
                    {
                        _incompleteFirstAudioBatchOnce = false;
                        return Completion(call, "incomplete batch output", "length");
                    }
                    lock (_audioBatchBodies) _audioBatchBodies.Add((batch, root.GetRawText()));
                    var evidence = $"批次证据 {batch}：本批录音已按时间顺序整理。";
                    lock (_audioBatchResults) _audioBatchResults.Add((batch, evidence));
                    return Completion(call, evidence);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeAudioBatches);
                }
            }
            if (prompt.Contains("固定正文的分批证据整理器", StringComparison.Ordinal))
            {
                var batch = TextBatchNumber(prompt);
                lock (_textBatchBodies) _textBatchBodies.Add((batch, root.GetRawText()));
                return Completion(call, $"正文批次证据 {batch}：范围内原文已按顺序完整整理。");
            }
            if (prompt.Contains("必须引用的完整记录版本：", StringComparison.Ordinal))
            {
                lock (_analysisBodies) _analysisBodies.Add(root.GetRawText());
                _recordAnalysisPrompt = prompt;
                return Completion(call, JsonSerializer.Serialize(new
                {
                    headline = "独立分析",
                    introduction = "保留完整记录版本引用并给出独立判断。",
                    modules = new[]
                    {
                        new
                        {
                            kind = "text",
                            title = "判断",
                            contentMarkdown = "独立分析已完成。"
                        }
                    },
                    recommendations = new[]
                    {
                        new
                        {
                            kind = "Event",
                            title = "Schedule follow-up",
                            description = (string?)null,
                            priority = 5,
                            due = (string?)null,
                            start = (string?)null,
                            end = (string?)null,
                            timeZoneId = (string?)null,
                            sourceReference = "Successful ASR transcript for derived fixture",
                            actionReference = "Successful ASR transcript"
                        }
                    }
                }));
            }
            if (prompt.Contains("## 全部 Markdown", StringComparison.Ordinal))
            {
                lock (_recordBodies) _recordBodies.Add(root.GetRawText());
                _recordRecordingPrompt = prompt;
                if (_recordHook is { } hook)
                {
                    _recordHook = null;
                    await hook();
                }
                if (_failFirstRecordOnce)
                {
                    _failFirstRecordOnce = false;
                    request.HttpContext.Response.StatusCode = 500;
                    return Completion(call, "synthetic record failure");
                }
                return Completion(call, StructuredRecordCompletion());
            }
            if (content.ValueKind == JsonValueKind.Array &&
                content.EnumerateArray().Any(part => part.TryGetProperty("input_audio", out _)))
                return Completion(call, "Successful ASR transcript for derived fixture");
            _recordRecordingPrompt = prompt;
            return Completion(call, StructuredRecordCompletion());
        });
        await _provider.StartAsync();

        _factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("derived-job"))
            .WithSyntheticAiInputCapabilities()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Test")
                .UseSetting("NativeNotes:StorageRoot", Path.Combine(_root, "materials"))
                .UseSetting("ManagedStorage:Root", Path.Combine(_root, "binary"))
                .UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys")));
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-job-owner", "admin");
        _owner = session.UserId;
        _client = AuthRegistrationTestHost.Authed(_factory, session.AccessToken);

        _generationModel = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("Derived text, vision and audio", _provider.Urls.Single() + "/v1/",
                "derived-model", true,
                [AiModelCapability.Text, AiModelCapability.Vision, AiModelCapability.AudioUnderstanding],
                30, 1024, "synthetic-derived-key")));
        _asrModel = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("Derived ASR", _provider.Urls.Single() + "/v1/",
                "mimo-v2.5-asr", true, [AiModelCapability.Transcription],
                30, 123, "synthetic-derived-asr-key", AsrPresetId: "mimo-asr")));
        var runtime = await Data<AiModelSettingsDto>(await _client.GetAsync("/api/v1/ai/model-settings"));
        _ = await Data<AiModelSettingsDto>(await _client.PutAsJsonAsync("/api/v1/ai/model-settings",
            new SaveAiModelSettingsRequest(runtime.Revision, true, _generationModel.Id,
                _generationModel.Id, _asrModel.Id)));
        _consent = new(_generationModel.Id, _generationModel.Revision, _generationModel.BaseUrl, true);
        _asrConsent = new(_asrModel.Id, _asrModel.Revision,
            _asrModel.BaseUrl + "chat/completions", "mimo-asr", "1", true);
    }

    [Fact]
    public async Task RecycledNoteResultsRemainReadableOnlyUntilPermanentCleanupStarts()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var asr = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(AsrRoute,
            new StartNoteAsrRequest(Guid.NewGuid(), _owner, material.VersionId, _asrConsent, "zh")));
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<NoteAsrJob>().RunAsync(_owner, asr.TaskId, default);
        var task = await Data<NoteDerivedTaskDto>(await _client.PostAsJsonAsync(DerivedRoute,
            new StartNoteDerivedTaskRequest(Guid.NewGuid(), _owner, material.VersionId, asr.TaskId, _consent)));
        await Run(task.TaskId);
        var deleted = await Data<NativeNoteDeletedItem>(await _client.DeleteAsync(
            $"/api/v1/native-notes/{material.NoteId}"));

        const string artifacts = "/api/v1/native-notes/derived-artifacts";
        var list = await Data<NoteDerivedArtifactDto[]>(await _client.GetAsync($"{artifacts}?noteId={material.NoteId}"));
        var artifact = list.Single(item => item.Kind == NoteDerivedArtifactKind.CompleteRecord);
        var versionId = Assert.Single(artifact.Versions).VersionId;
        var recordUrl = $"{artifacts}/{artifact.ArtifactId}/versions/{versionId}";
        var segmentsUrl = $"{AsrRoute}/{asr.TaskId}/segments";
        var record = await Data<NoteDerivedVersionDto>(await _client.GetAsync(recordUrl));
        Assert.Equal(RecordCompletion(), record.ContentMarkdown);
        Assert.Equal("Review the source", Assert.Single(record.Recommendations!).Title);
        Assert.DoesNotContain("Review the source", record.ContentMarkdown, StringComparison.Ordinal);
        var segments = await Data<NoteAsrSegmentsDto>(await _client.GetAsync(segmentsUrl));
        Assert.Equal("Successful ASR transcript for derived fixture", Assert.Single(segments.Items).Transcript);

        // Simulate interruption after the durable marker but before the task files are removed.
        await materials.MarkPurgeStartedAsync(_owner, material.NoteId, deleted.DeletedAt);
        foreach (var url in new[]
                 {
                     $"{AsrRoute}/{asr.TaskId}", segmentsUrl, $"{DerivedRoute}/{task.TaskId}",
                     $"{DerivedRoute}/{task.TaskId}/steps", $"{DerivedRoute}/{task.TaskId}/receipt",
                     $"{artifacts}?noteId={material.NoteId}", $"{artifacts}/{artifact.ArtifactId}", recordUrl
                 })
        {
            using var response = await _client.GetAsync(url);
            Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{url}: {response.StatusCode}");
        }
        Assert.Empty(await Data<NoteAsrTaskDto[]>(await _client.GetAsync(AsrRoute)));
        Assert.Empty(await Data<NoteDerivedTaskDto[]>(await _client.GetAsync(DerivedRoute)));
    }

    [Fact]
    public async Task CompleteTextPhotoInkAndAudioReachOneSdkCallAndPublishBoundRecordAndOverview()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);

        var asr = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(AsrRoute,
            new StartNoteAsrRequest(Guid.NewGuid(), _owner, material.VersionId, _asrConsent, "zh")));
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<NoteAsrJob>().RunAsync(_owner, asr.TaskId, default);
        asr = await Data<NoteAsrTaskDto>(await _client.GetAsync($"{AsrRoute}/{asr.TaskId}"));
        Assert.Equal("Succeeded", asr.Phase);

        var allowlist = new NoteDerivedAudioContextOptions { ModelNames = ["derived-model"] };
        var task = await StartWithAudioContextAsync(material, allowlist,
            asrTaskId: asr.TaskId);
        var plannedStep = Assert.Single(task.Steps);
        Assert.Equal("record-synthesis", plannedStep.Key);
        var plannedReceipt = await Data<NoteDerivedTaskReceiptDto>(await _client.GetAsync(
            $"{DerivedRoute}/{task.TaskId}/receipt"));
        Assert.Equal(2, plannedReceipt.Sources.Where(source => source.Kind is
            NoteDerivedSourceKind.Photo or NoteDerivedSourceKind.InkPreview)
            .Sum(source => source.ImageViews?.Count ?? 0));
        Assert.Single(plannedReceipt.Sources.Where(source =>
            source.Kind == NoteDerivedSourceKind.AudioSegment));

        await Run(task.TaskId, allowlist);
        task = await Data<NoteDerivedTaskDto>(await _client.GetAsync($"{DerivedRoute}/{task.TaskId}"));
        Assert.True(string.Equals("Succeeded", task.Phase, StringComparison.Ordinal),
            JsonSerializer.Serialize(task));
        Assert.True(task.Coverage.Complete, JsonSerializer.Serialize(task.Coverage));
        Assert.Equal(1, task.Coverage.TranscriptSegments);
        Assert.Equal(1, task.Coverage.CompletedTranscriptSegments);
        Assert.Equal(1, task.Coverage.Photos);
        Assert.Equal(1, task.Coverage.CompletedPhotos);
        Assert.Equal(1, task.Coverage.InkPreviews);
        Assert.Equal(1, task.Coverage.CompletedInkPreviews);
        Assert.Equal(1, task.Coverage.VisionBatches);
        Assert.Equal(1, task.Coverage.CompletedVisionBatches);
        Assert.Single(task.Steps.Where(x => x.Status == "Succeeded"));

        Assert.Empty(_visionBodies);
        var multimodalBody = Assert.Single(_recordBodies);
        using var requestDocument = JsonDocument.Parse(multimodalBody);
        var imageUrls = ImageUrls(requestDocument.RootElement).ToArray();
        Assert.Equal(2, imageUrls.Length);
        var sentPhoto = Convert.FromBase64String(DataUrlPayload(imageUrls[0]));
        var sentInk = Convert.FromBase64String(DataUrlPayload(imageUrls[1]));
        Assert.Equal(NoteDerivedFixture.PhotoBytes, sentPhoto);
        Assert.False(NoteDerivedFixture.InkBytes.SequenceEqual(sentInk));
        Assert.Equal(640, BinaryPrimitives.ReadInt32BigEndian(sentInk.AsSpan(16, 4)));
        Assert.Equal(360, BinaryPrimitives.ReadInt32BigEndian(sentInk.AsSpan(20, 4)));
        Assert.False(sentPhoto.SequenceEqual(sentInk));
        var sourceAudio = material.Content.Single(bytes => bytes.Length > 44 &&
            bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8));
        Assert.Equal(sourceAudio, Assert.Single(AudioPayloads(multimodalBody)));

        Assert.NotNull(_recordRecordingPrompt);
        Assert.Contains(material.Markdown, _recordRecordingPrompt, StringComparison.Ordinal);
        Assert.Contains("Successful ASR transcript for derived fixture", _recordRecordingPrompt,
            StringComparison.Ordinal);
        Assert.Contains("overview 对象", _recordRecordingPrompt, StringComparison.Ordinal);
        Assert.Null(_recordAnalysisPrompt);

        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
            var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
            var recordArtifact = await store.DescribeArtifactAsync(_owner,
                state.CompleteRecordArtifactId, default);
            var analysisArtifact = await store.DescribeArtifactAsync(_owner,
                state.IndependentAnalysisArtifactId, default);
            var recordVersion = Assert.Single(recordArtifact.Versions);
            var analysisVersion = Assert.Single(analysisArtifact.Versions);
            Assert.NotEqual(recordVersion.VersionId, analysisVersion.VersionId);
            Assert.NotEqual(recordArtifact.ArtifactId, analysisArtifact.ArtifactId);
            Assert.Equal(recordVersion.VersionId, recordArtifact.HeadVersionId);
            Assert.Equal(analysisVersion.VersionId, analysisArtifact.HeadVersionId);
            var analysis = await store.GetVersionAsync(_owner, analysisArtifact.ArtifactId,
                analysisVersion.VersionId, default);
            Assert.Equal(recordVersion.VersionId, analysis.SourceCompleteRecordVersionId);
            Assert.Equal(task.TaskId, analysis.GenerationTaskId);
            Assert.Equal("Review the source",
                Assert.Single(analysis.Recommendations!).Title);

            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.RecordPurpose));
            Assert.Equal(0, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                (x.Purpose == NoteDerivedPrompts.AnalysisPurpose ||
                 x.Purpose == NoteDerivedPrompts.VisionPurpose)));
            var multimodalLog = await db.AiRequestLogs.SingleAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.RecordPurpose &&
                x.SourceObjectId == task.TaskId.ToString("D"));
            Assert.Equal("succeeded", multimodalLog.Status);
            var recordStep = state.Steps.Single(x => x.Key == "record-synthesis");
            Assert.True(recordStep.SingleCall);
            Assert.Equal(NoteDerivedReceipts.SynthesisInputFingerprint(state, recordStep,
                _recordRecordingPrompt!), multimodalLog.InputHash);
            var images = await db.AiCallImages.Where(x => x.LogId == multimodalLog.Id)
                .OrderBy(x => x.Index).ToListAsync();
            Assert.Equal(2, images.Count);
            Assert.All(images, image => Assert.NotNull(image.ObjectKey));
            Assert.All(images, image => Assert.NotNull(image.ProviderKey));
            Assert.Contains("providerRequestBodySha256", multimodalLog.MetadataJson,
                StringComparison.Ordinal);
            Assert.Contains("providerRequestBodyBytes", multimodalLog.MetadataJson,
                StringComparison.Ordinal);
        }

        var calls = _calls;
        await Run(task.TaskId);
        Assert.Equal(calls, _calls);
    }

    [Fact]
    public async Task CompleteMultimodalAudioAboveLegacyTwelveMiBUsesOneMeasuredSdkBody()
    {
        var material = NoteDerivedFixture.CreateMaterial(
            audioSamples: 16_000 * 320, withVisuals: true);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var audioContext = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 16 * 1024 * 1024
        };

        var task = await StartWithAudioContextAsync(material, audioContext,
            NoteDerivedFixture.SyntheticCapabilities);
        var recordStep = Assert.Single(task.Steps);
        Assert.Equal("record-synthesis", recordStep.Key);
        var plannedReceipt = await Data<NoteDerivedTaskReceiptDto>(await _client.GetAsync(
            $"{DerivedRoute}/{task.TaskId}/receipt"));
        Assert.Equal(2, plannedReceipt.Sources.Where(source => source.Kind is
            NoteDerivedSourceKind.Photo or NoteDerivedSourceKind.InkPreview)
            .Sum(source => source.ImageViews?.Count ?? 0));
        Assert.Contains(plannedReceipt.Sources, source =>
            source.Kind == NoteDerivedSourceKind.AudioSegment);

        await Run(task.TaskId, audioContext);

        task = await Data<NoteDerivedTaskDto>(await _client.GetAsync(
            $"{DerivedRoute}/{task.TaskId}"));
        Assert.True(string.Equals("Succeeded", task.Phase, StringComparison.Ordinal),
            JsonSerializer.Serialize(task));
        Assert.True(task.Coverage.Complete, JsonSerializer.Serialize(task.Coverage));
        var wireBody = Assert.Single(_recordBodies);
        var wireBytes = Encoding.UTF8.GetBytes(wireBody);
        Assert.True(wireBytes.LongLength > AiTextResponseLimitHandler.MaxRequestBodyBytes);
        using var request = JsonDocument.Parse(wireBody);
        Assert.Equal(2, ImageUrls(request.RootElement).Count());
        Assert.True(AudioPayloads(wireBody).Count > 1);

        using var scope = _factory.Services.CreateScope();
        var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
            .ReadTaskAsync(_owner, task.TaskId, default);
        var step = state.Steps.Single(x => x.Key == "record-synthesis");
        var log = await scope.ServiceProvider.GetRequiredService<PimDbContext>().AiRequestLogs
            .AsNoTracking().SingleAsync(x => x.Id == step.Current.LogId && x.UserId == _owner);
        using var metadata = JsonDocument.Parse(log.MetadataJson);
        var receipt = metadata.RootElement;
        Assert.Equal(wireBytes.LongLength,
            receipt.GetProperty("providerRequestBodyBytes").GetInt64());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(wireBytes)).ToLowerInvariant(),
            receipt.GetProperty("providerRequestBodySha256").GetString());
        Assert.Equal(receipt.GetProperty("visionMaterialManifestHash").GetString(),
            receipt.GetProperty("providerRequestImageManifestSha256").GetString());
        Assert.Equal(NoteDerivedReceipts.SynthesisInputFingerprint(state, step,
            _recordRecordingPrompt!), log.InputHash);
        Assert.True(wireBytes.LongLength <=
            NoteDerivedFixture.SyntheticCapabilities.ProviderRequestBodyMaxBytes!.Value);
        Assert.True(wireBytes.LongLength <=
            NoteDerivedFixture.SyntheticCapabilities.ApplicationRequestBodyCeilingBytes);
        Assert.Empty(NoteDerivedReceipts.ValidateSynthesisAudioWire(state, step, log));
    }

    [Fact]
    public async Task DirectMultimodalCallRejectsChangedAudioManifestBeforeProviderDispatch()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions { ModelNames = ["derived-model"] };
        var task = await StartWithAudioContextAsync(material, allowlist);

        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
            var initial = await store.ReadTaskAsync(_owner, task.TaskId, default);
            var record = Assert.Single(initial.Steps);
            Assert.True(record.SingleCall);
            Assert.NotEmpty(record.Audio);
            await store.UpdateTaskAsync(_owner, task.TaskId,
                current => current.Steps.Single().Audio = [], default);
        }

        await Run(task.TaskId, allowlist);

        using (var scope = _factory.Services.CreateScope())
        {
            var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            var record = Assert.Single(state.Steps);
            Assert.Equal("Blocked", record.Current.Status);
            Assert.Equal("audio_context_manifest_mismatch", record.Current.ErrorCode);
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<PimDbContext>()
                .AiRequestLogs.AsNoTracking().Where(log => log.UserId == _owner &&
                    log.SourceObjectId == task.TaskId.ToString("D")).ToListAsync());
        }
        Assert.Empty(_recordBodies);
        Assert.Empty(_visionBodies);
    }

    [Fact]
    public async Task InheritedTextDefaultIsRejectedForAllowlistedAudioContextWithoutAudioUnderstanding()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);

        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PimDbContext>();
        var runtime = await db.AiModelRuntime.SingleAsync();
        var profile = await db.AiModelProfiles.SingleAsync(x => x.Id == _generationModel.Id);
        var originalCapabilities = profile.Capabilities;
        var originalNoteOrganizationModelId = runtime.NoteOrganizationModelId;
        try
        {
            Assert.Null(runtime.NoteOrganizationModelId);
            Assert.Equal(_generationModel.Id, runtime.TextModelId);
            profile.Capabilities = AiModelCapabilityFlags.Text;
            await db.SaveChangesAsync();

            var service = new NoteDerivedService(
                services.GetRequiredService<NoteDerivedStore>(),
                services.GetRequiredService<NoteDerivedJob>(),
                materials,
                services.GetRequiredService<NoteAsrTaskStore>(),
                services.GetRequiredService<NoteAsrService>(),
                services.GetRequiredService<NoteDerivedSnapshotBuilder>(),
                db,
                services.GetRequiredService<ICurrentUserService>(),
                services.GetRequiredService<ISecretProtector>(),
                services.GetRequiredService<IConfiguration>(),
                Options.Create(new NoteDerivedAudioContextOptions { ModelNames = ["derived-model"] }),
                services.GetRequiredService<IAiModelInputCapabilityResolver>(),
                services.GetRequiredService<ILogger<NoteDerivedService>>());
            var version = await materials.GetAsync(_owner, material.VersionId, default);

            var rejected = await Assert.ThrowsAsync<DomainException>(() =>
                service.ResolveDefaultConsentForProcessingAsync(_owner, version, false, default));

            Assert.Equal(40901, rejected.ErrorCode);
            Assert.Contains("音频理解", rejected.Message, StringComparison.Ordinal);
        }
        finally
        {
            profile.Capabilities = originalCapabilities;
            runtime.NoteOrganizationModelId = originalNoteOrganizationModelId;
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task InheritedTextDefaultIsRejectedEvenWhenAudioContextIsNotAllowlisted()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);

        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PimDbContext>();
        var runtime = await db.AiModelRuntime.SingleAsync();
        var profile = await db.AiModelProfiles.SingleAsync(x => x.Id == _generationModel.Id);
        var originalCapabilities = profile.Capabilities;
        var originalNoteOrganizationModelId = runtime.NoteOrganizationModelId;
        try
        {
            Assert.Null(runtime.NoteOrganizationModelId);
            Assert.Equal(_generationModel.Id, runtime.TextModelId);
            profile.Capabilities = AiModelCapabilityFlags.Text;
            await db.SaveChangesAsync();

            var service = new NoteDerivedService(
                services.GetRequiredService<NoteDerivedStore>(),
                services.GetRequiredService<NoteDerivedJob>(),
                materials,
                services.GetRequiredService<NoteAsrTaskStore>(),
                services.GetRequiredService<NoteAsrService>(),
                services.GetRequiredService<NoteDerivedSnapshotBuilder>(),
                db,
                services.GetRequiredService<ICurrentUserService>(),
                services.GetRequiredService<ISecretProtector>(),
                services.GetRequiredService<IConfiguration>(),
                Options.Create(new NoteDerivedAudioContextOptions()),
                services.GetRequiredService<IAiModelInputCapabilityResolver>(),
                services.GetRequiredService<ILogger<NoteDerivedService>>());
            var version = await materials.GetAsync(_owner, material.VersionId, default);

            var rejected = await Assert.ThrowsAsync<DomainException>(() =>
                service.ResolveDefaultConsentForProcessingAsync(_owner, version, false, default));

            Assert.Equal(40901, rejected.ErrorCode);
            Assert.Contains("替换或清除", rejected.Message, StringComparison.Ordinal);
            Assert.Contains("音频理解", rejected.Message, StringComparison.Ordinal);
        }
        finally
        {
            profile.Capabilities = originalCapabilities;
            runtime.NoteOrganizationModelId = originalNoteOrganizationModelId;
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task AllowlistedDerivedCallCarriesTheExactFixedAudioSliceWithoutAsr()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);

        var allowlist = new NoteDerivedAudioContextOptions { ModelNames = ["derived-model"] };
        var task = await StartWithAudioContextAsync(material, allowlist);

        Assert.Equal("Queued", task.Phase);
        Assert.DoesNotContain(task.Issues, issue => issue.Code == "asr_required");
        Assert.Single(task.Steps);

        await Run(task.TaskId, allowlist);
        using var scope = _factory.Services.CreateScope();
        var completed = NoteDerivedStore.DescribeTask(
            await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default));
        Assert.True(completed.Phase == "Succeeded", JsonSerializer.Serialize(new
        {
            completed.Coverage,
            completed.Steps,
            completed.Issues
        }));
        Assert.True(completed.Coverage.Complete, JsonSerializer.Serialize(completed.Coverage));
        Assert.Equal(0, completed.Coverage.TranscriptSegments);

        var recordBody = Assert.Single(_recordBodies);
        using var record = JsonDocument.Parse(recordBody);
        var recordMessages = record.RootElement.GetProperty("messages");
        var recordContent = recordMessages[recordMessages.GetArrayLength() - 1].GetProperty("content");
        var audio = recordContent.EnumerateArray()
            .Single(part => part.GetProperty("type").GetString() == "input_audio")
            .GetProperty("input_audio");
        var sent = audio.GetProperty("data").GetString();
        Assert.True(sent == Convert.ToBase64String(material.Content[5]) ||
            sent == "data:audio/wav;base64," + Convert.ToBase64String(material.Content[5]));

        Assert.Empty(_analysisBodies);

        var receipt = await CreateJob(scope.ServiceProvider, allowlist)
            .ReceiptAsync(_owner, task.TaskId, default);
        Assert.True(receipt.Complete, JsonSerializer.Serialize(receipt.Issues));
        Assert.Equal(0, receipt.Sources.Count(x => x.Kind == NoteDerivedSourceKind.TranscriptSegment));

        using var verificationScope = _factory.Services.CreateScope();
        var db = verificationScope.ServiceProvider.GetRequiredService<PimDbContext>();
        var audioLogs = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.UserId == _owner &&
                (x.Purpose == NoteDerivedPrompts.RecordPurpose ||
                 x.Purpose == NoteDerivedPrompts.AnalysisPurpose))
            .ToListAsync();
        Assert.Single(audioLogs);
        Assert.All(audioLogs, log => Assert.Contains("pim-ai-audio:", log.RequestMessagesJson,
            StringComparison.Ordinal));
        Assert.All(audioLogs, log => Assert.DoesNotContain(Convert.ToBase64String(material.Content[5]),
            log.RequestPayloadJson, StringComparison.Ordinal));

        var legacyState = await verificationScope.ServiceProvider
            .GetRequiredService<NoteDerivedStore>()
            .ReadTaskAsync(_owner, task.TaskId, default);
        var legacyRecord = legacyState.Steps.Single(x => x.Key == "record-synthesis");
        var legacyReceipt = audioLogs.Single(x =>
            x.Purpose == NoteDerivedPrompts.RecordPurpose);
        Assert.Empty(NoteDerivedReceipts.ValidateSynthesisAudioWire(
            legacyState, legacyRecord, legacyReceipt));
        var legacyOriginalMessages = legacyReceipt.RequestMessagesJson;
        var legacyValidHashes = JsonNode.Parse(legacyReceipt.MetadataJson)!["audioInputsSha256"]!
            .AsArray().Select(x => x?.DeepClone()).ToArray();
        var legacyMessages = JsonNode.Parse(legacyReceipt.RequestMessagesJson)!.AsArray();
        var legacyContent = legacyMessages.OfType<JsonObject>()
            .Select(message => message["content"] as JsonArray)
            .First(array => array is not null)!;
        var legacyAudioPart = legacyContent.OfType<JsonObject>()
            .First(part => part["type"]?.GetValue<string>() == "input_audio");
        legacyContent.Add(legacyAudioPart.DeepClone());
        legacyReceipt.RequestMessagesJson = legacyMessages.ToJsonString();
        Assert.Contains(NoteDerivedReceipts.ValidateSynthesisAudioWire(
                legacyState, legacyRecord, legacyReceipt),
            issue => issue.Code == "audio_wire_mismatch");

        legacyReceipt.RequestMessagesJson = legacyOriginalMessages;
        var legacyMetadata = JsonNode.Parse(legacyReceipt.MetadataJson)!.AsObject();
        var invalidLegacyHashes = new JsonArray();
        foreach (var hash in legacyValidHashes)
        {
            JsonNode? invalid = invalidLegacyHashes.Count == 0 ? JsonValue.Create(7) : hash;
            invalidLegacyHashes.Add(invalid);
        }
        legacyMetadata["audioInputsSha256"] = invalidLegacyHashes;
        legacyReceipt.MetadataJson = legacyMetadata.ToJsonString();
        Assert.Contains(NoteDerivedReceipts.ValidateSynthesisAudioWire(
                legacyState, legacyRecord, legacyReceipt),
            issue => issue.Code == "audio_wire_incomplete");
    }

    [Fact]
    public async Task CanonicalChainChangeAtSendBoundaryPreventsProviderDispatch()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await NoteDerivedFixture.UploadAsync(
            _factory.Services.GetRequiredService<NoteMaterialUploadStore>(), _owner, material);
        var task = await StartWithAudioContextAsync(material,
            new NoteDerivedAudioContextOptions { MaxParallelCalls = 2 });
        var duplicateTaskId = Guid.NewGuid();
        var ownerFolder = Path.Combine(_root, "materials", "derived", _owner.ToString("D"));
        var tasksFolder = Path.Combine(ownerFolder, "tasks");
        var sourcePath = Path.Combine(tasksFolder, task.TaskId.ToString("D") + ".json");
        var duplicatePath = Path.Combine(tasksFolder, duplicateTaskId.ToString("D") + ".json");
        var chainPath = Path.Combine(ownerFolder, "chains", material.VersionId.ToString("D") + ".json");
        var switchStarted = 0;
        var chainSwitch = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        using var scope = _factory.Services.CreateScope();
        var job = CreateJob(scope.ServiceProvider, preProviderSendProbe: async (_, token) =>
        {
            if (Interlocked.Exchange(ref switchStarted, 1) == 0)
            {
                try
                {
                    var duplicate = JsonNode.Parse(await File.ReadAllTextAsync(sourcePath, token))!
                        .AsObject();
                    duplicate["request"]!["taskId"] = duplicateTaskId.ToString("D");
                    await File.WriteAllTextAsync(duplicatePath, duplicate.ToJsonString(), token);
                    await File.WriteAllTextAsync(chainPath,
                        JsonSerializer.Serialize(new { taskId = duplicateTaskId }), token);
                }
                finally
                {
                    chainSwitch.TrySetResult(true);
                }
            }
            else
            {
                await chainSwitch.Task.WaitAsync(token);
            }
        });

        await job.RunAsync(_owner, task.TaskId, CancellationToken.None);

        Assert.Equal(0, _calls);
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var logs = await db.AiRequestLogs.AsNoTracking().Where(x => x.UserId == _owner &&
            x.SourceObjectId == task.TaskId.ToString("D")).ToListAsync();
        Assert.NotEmpty(logs);
        Assert.All(logs, log =>
        {
            using var metadata = JsonDocument.Parse(log.MetadataJson!);
            Assert.False(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());
        });
    }

    [Fact]
    public async Task JobRevalidatesTheAudioAllowlistBeforeSending()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var task = await StartWithAudioContextAsync(material,
            new NoteDerivedAudioContextOptions { ModelNames = ["derived-model"] });

        await Run(task.TaskId);

        using var scope = _factory.Services.CreateScope();
        var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
            .ReadTaskAsync(_owner, task.TaskId, default);
        Assert.True(state.StopRequested);
        Assert.Contains(state.Steps, step =>
            step.Current.ErrorCode == "audio_context_not_allowed");
        Assert.Empty(_recordBodies);
        Assert.Empty(_analysisBodies);
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        Assert.False(await db.AiRequestLogs.AsNoTracking().AnyAsync(x => x.UserId == _owner &&
            (x.Purpose == NoteDerivedPrompts.RecordPurpose ||
             x.Purpose == NoteDerivedPrompts.AnalysisPurpose)));
    }

    [Fact]
    public async Task ProviderTimeoutWhileWaitingForOwnerLeaseStaysKnownAndRetryable()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var asr = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(AsrRoute,
            new StartNoteAsrRequest(Guid.NewGuid(), _owner, material.VersionId, _asrConsent, "zh")));
        using (var asrScope = _factory.Services.CreateScope())
            await asrScope.ServiceProvider.GetRequiredService<NoteAsrJob>()
                .RunAsync(_owner, asr.TaskId, default);

        var task = await StartWithAudioContextAsync(material, new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"]
        }, ImageEvidenceCapabilities, asr.TaskId);
        Interlocked.Exchange(ref _calls, 0);

        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var modelProfile = await db.AiModelProfiles.SingleAsync(x => x.Id == _generationModel.Id);
        modelProfile.TimeoutSeconds = 4;
        await db.SaveChangesAsync();

        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        var imageStep = state.Steps.Single(x => x.Key == "image-batch:0001");
        var ownerLeaseEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOwnerLease = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var providerSendReached = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allowProviderProbeReturn = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutObserved = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutRegistration = default(CancellationTokenRegistration);
        var job = CreateJob(scope.ServiceProvider, preProviderSendProbe: async (key, token) =>
        {
            if (key == imageStep.Key)
            {
                timeoutRegistration = token.Register(() => timeoutObserved.TrySetResult(true));
                providerSendReached.TrySetResult(true);
                await allowProviderProbeReturn.Task;
            }
        });
        Task? run = null;
        Task<bool>? heldOwnerLease = null;

        try
        {
            run = job.RunAsync(_owner, task.TaskId, CancellationToken.None);
            await providerSendReached.Task.WaitAsync(TimeSpan.FromSeconds(30));
            heldOwnerLease = store.WithOwnerLeaseAsync(_owner, async () =>
            {
                ownerLeaseEntered.TrySetResult(true);
                await releaseOwnerLease.Task;
                return true;
            }, CancellationToken.None);
            await ownerLeaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            allowProviderProbeReturn.TrySetResult(true);
            await timeoutObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var receiptDeadline = DateTimeOffset.UtcNow.AddSeconds(2);
            AiRequestLogEntity? receiptWhileWaiting = null;
            while (DateTimeOffset.UtcNow < receiptDeadline)
            {
                receiptWhileWaiting = await db.AiRequestLogs.AsNoTracking()
                    .SingleAsync(x => x.UserId == _owner &&
                        x.ClientRequestId == imageStep.Current.RequestId);
                if (receiptWhileWaiting.Status != "running") break;
                await Task.Delay(25);
            }
            Assert.False(run.IsCompleted);
            Assert.NotNull(receiptWhileWaiting);
            Assert.Equal("timed_out", receiptWhileWaiting.Status);
            Assert.False(JsonDocument.Parse(receiptWhileWaiting.MetadataJson!)
                .RootElement.GetProperty("providerAttempted").GetBoolean());

            releaseOwnerLease.TrySetResult(true);
            Assert.True(await heldOwnerLease.WaitAsync(TimeSpan.FromSeconds(10)));
            await run.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            allowProviderProbeReturn.TrySetResult(true);
            timeoutRegistration.Dispose();
            releaseOwnerLease.TrySetResult(true);
            if (heldOwnerLease is not null) await heldOwnerLease;
            if (run is { IsCompleted: false }) await run.WaitAsync(TimeSpan.FromSeconds(30));
        }

        var completed = await store.ReadTaskAsync(_owner, task.TaskId, default);
        var timedOutStep = completed.Steps.Single(x => x.Key == imageStep.Key);
        Assert.Equal("Failed", timedOutStep.Current.Status);
        Assert.Equal("ai_call_timed_out_before_send", timedOutStep.Current.ErrorCode);
        Assert.Contains("超时", timedOutStep.Current.ErrorMessage);
        Assert.False(completed.StopRequested);

        var receipt = await db.AiRequestLogs.AsNoTracking()
            .SingleAsync(x => x.UserId == _owner && x.ClientRequestId == imageStep.Current.RequestId);
        Assert.Equal("timed_out", receipt.Status);
        Assert.False(JsonDocument.Parse(receipt.MetadataJson!)
            .RootElement.GetProperty("providerAttempted").GetBoolean());
        Assert.Equal(0, _calls);
        Assert.Empty(_visionBodies);
    }

    [Fact]
    public async Task ProviderTimeoutAfterPersistedSendIntentStaysKnownAndRetryable()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var asr = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(AsrRoute,
            new StartNoteAsrRequest(Guid.NewGuid(), _owner, material.VersionId, _asrConsent, "zh")));
        using (var asrScope = _factory.Services.CreateScope())
            await asrScope.ServiceProvider.GetRequiredService<NoteAsrJob>()
                .RunAsync(_owner, asr.TaskId, default);

        var task = await StartWithAudioContextAsync(material, new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"]
        }, ImageEvidenceCapabilities, asr.TaskId);
        Interlocked.Exchange(ref _calls, 0);

        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var modelProfile = await db.AiModelProfiles.SingleAsync(x => x.Id == _generationModel.Id);
        modelProfile.TimeoutSeconds = 4;
        await db.SaveChangesAsync();

        var initialState = await store.ReadTaskAsync(_owner, task.TaskId, default);
        var imageStep = initialState.Steps.Single(x => x.Key == "image-batch:0001");
        var dispatchIntentPersisted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var job = CreateJob(scope.ServiceProvider, beforeProviderDispatchProbe: async (key, token) =>
        {
            if (key != imageStep.Key) return;
            dispatchIntentPersisted.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });

        var run = job.RunAsync(_owner, task.TaskId, CancellationToken.None);
        await dispatchIntentPersisted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        var completed = await store.ReadTaskAsync(_owner, task.TaskId, default);
        var timedOutStep = completed.Steps.Single(x => x.Key == imageStep.Key);
        Assert.Equal("Failed", timedOutStep.Current.Status);
        Assert.Equal("ai_call_timed_out_before_send", timedOutStep.Current.ErrorCode);
        Assert.False(completed.StopRequested);

        var receipt = await db.AiRequestLogs.AsNoTracking()
            .SingleAsync(x => x.UserId == _owner && x.ClientRequestId == imageStep.Current.RequestId);
        Assert.Equal("timed_out", receipt.Status);
        Assert.False(JsonDocument.Parse(receipt.MetadataJson!)
            .RootElement.GetProperty("providerAttempted").GetBoolean());
        Assert.Equal(0, _calls);

        var retry = await Data<NoteDerivedTaskDto>(await _client.PostAsJsonAsync(
            $"{DerivedRoute}/{task.TaskId}/retry",
            new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner, completed.Revision,
                [imageStep.Key], completed.Request.Consent, true)));
        Assert.Equal("Queued", retry.Phase);
    }

    [Fact]
    public async Task StopBeforeDispatchCancelsQueuedStepsWithoutCallingTheProvider()
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 181, withVisuals: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024,
            MaxParallelCalls = 2
        };
        var task = await StartWithAudioContextAsync(material, allowlist);

        var stopped = await Data<NoteDerivedTaskDto>(await _client.PostAsync(
            $"{DerivedRoute}/{task.TaskId}/stop", null));
        Assert.True(stopped.StopRequested);

        await Run(task.TaskId, allowlist);

        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.True(state.StopRequested);
        Assert.Equal("Stopped", NoteDerivedStore.DescribeTask(state).Phase);
        Assert.All(state.Steps, step =>
        {
            Assert.Equal("Cancelled", step.Current.Status);
            Assert.Equal("stopped_by_user", step.Current.ErrorCode);
        });
        Assert.Equal(0, _calls);
        Assert.Empty(_visionBodies);
        Assert.Empty(_audioBatchBodies);
        Assert.Empty(_recordBodies);
        Assert.Empty(_analysisBodies);
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        Assert.False(await db.AiRequestLogs.AsNoTracking().AnyAsync(x => x.UserId == _owner));
    }

    [Fact]
    public async Task RecycleAfterClaimCancelsTheUnsentStepWithoutCreatingAReceipt()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var task = await StartWithAudioContextAsync(material, new());

        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var job = CreateJob(services, afterSendClaimProbe: (_, ct) =>
            materials.SoftDeleteAsync(_owner, material.NoteId, ct));
        await job.RunAsync(_owner, task.TaskId, default);

        var store = services.GetRequiredService<NoteDerivedStore>();
        var stopped = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.True(stopped.StopRequested);
        Assert.All(stopped.Steps, step =>
        {
            Assert.Equal("Cancelled", step.Current.Status);
            Assert.Equal("stopped_by_user", step.Current.ErrorCode);
            Assert.Null(step.Current.LogId);
        });
        Assert.False(await services.GetRequiredService<PimDbContext>().AiRequestLogs
            .AnyAsync(log => log.SourceObjectId == task.TaskId.ToString("D")));
        Assert.Equal(0, _calls);
    }

    [Fact]
    public async Task RecycleAtFinalDispatchPreservesTheInFlightBatchAndResumesOnlyTheRejectedBatch()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false, photoCount: 64);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var batchCapabilities = NoteDerivedFixture.SyntheticCapabilities with
        {
            ProviderRequestBodyMaxBytes = NoteDerivedFixture.SyntheticProviderRequestBodyBudgetBytes
        };
        var task = await StartWithAudioContextAsync(material, new(), batchCapabilities);
        Assert.Contains(task.Steps, step => step.Key == "image-batch:0002");
        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<NoteDerivedStore>();
        var planned = await store.ReadTaskAsync(_owner, task.TaskId, default);
        var imageSteps = planned.Steps.Where(step =>
                step.Kind == NoteDerivedStepKind.ImageEvidence)
            .OrderBy(step => step.Key, StringComparer.Ordinal).ToArray();
        var firstBatchPhotoCount = imageSteps[0].Images.Count(image => image.Kind == "Photo");
        Assert.True(imageSteps.Length > 1);
        var firstReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recycledAtSecondDispatch = 0;
        _visionHook = () =>
        {
            firstReceived.TrySetResult(true);
            return releaseFirst.Task;
        };
        const string secondKey = "image-batch:0002";
        var job = CreateJob(services,
            preProviderSendProbe: (key, ct) => key == secondKey
                ? firstReceived.Task.WaitAsync(ct) : Task.CompletedTask,
            beforeProviderDispatchProbe: (key, ct) => key == secondKey &&
                Interlocked.Exchange(ref recycledAtSecondDispatch, 1) == 0
                ? materials.SoftDeleteAsync(_owner, material.NoteId, ct) : Task.CompletedTask);
        var running = job.RunAsync(_owner, task.TaskId, default);
        try
        {
            var stopping = await WaitForTaskStepStatusAsync(task.TaskId, secondKey, "Cancelled");
            Assert.Equal("Running", stopping.Steps.Single(x => x.Key == "image-batch:0001").Current.Status);
        }
        finally
        {
            releaseFirst.TrySetResult(true);
            await running.WaitAsync(TimeSpan.FromSeconds(15));
        }

        var stopped = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.True(stopped.StopRequested);
        var first = stopped.Steps.Single(step => step.Key == "image-batch:0001").Current;
        Assert.Equal("Succeeded", first.Status);
        Assert.NotNull(first.LogId);
        Assert.Equal(firstBatchPhotoCount, stopped.Coverage.CompletedPhotos);
        Assert.Equal(0, stopped.Coverage.CompletedInkPreviews);
        Assert.Equal(1, stopped.Coverage.CompletedVisionBatches);
        Assert.All(stopped.Steps.Where(step => step.Key != "image-batch:0001"),
            step => Assert.Equal("Cancelled", step.Current.Status));
        var rejected = stopped.Steps.Single(step => step.Key == secondKey).Current;
        Assert.Equal("stopped_by_user", rejected.ErrorCode);
        var log = await services.GetRequiredService<PimDbContext>().AiRequestLogs.AsNoTracking()
            .SingleAsync(row => row.UserId == _owner && row.ClientRequestId == rejected.RequestId);
        Assert.Equal(log.Id, rejected.LogId);
        Assert.Equal("cancelled", log.Status);
        using var metadata = JsonDocument.Parse(log.MetadataJson);
        Assert.False(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());
        Assert.False(metadata.RootElement.GetProperty("requestBodyCaptured").GetBoolean());
        Assert.True(await materials.RestoreSoftDeletedAsync(_owner, material.NoteId));
        await Run(task.TaskId);
        Assert.Equal(1, _calls);

        await services.GetRequiredService<NoteDerivedService>()
            .ResumeForOwnerAsync(_owner, task.TaskId, default);
        await Run(task.TaskId);
        var completed = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.Equal("Succeeded", NoteDerivedStore.DescribePhase(completed));
        Assert.Equal(first.LogId, Assert.Single(completed.Steps.Single(step =>
            step.Key == "image-batch:0001").Attempts).LogId);
        var vision = completed.Steps.Single(step => step.Key == secondKey);
        Assert.Equal(2, vision.Attempts.Count);
        Assert.Equal(rejected.RequestId, vision.Attempts[0].RequestId);
        Assert.NotEqual(rejected.RequestId, vision.Current.RequestId);
        Assert.Equal(imageSteps.Length, completed.Coverage.CompletedVisionBatches);
        Assert.Equal(1, completed.Coverage.CompletedInkPreviews);
        Assert.Equal(imageSteps.Length, _visionBodies.Count);
        Assert.Single(_recordBodies);
        Assert.Single(_analysisBodies);
    }

    [Fact]
    public async Task UnknownSiblingStateBlocksProviderSendAfterReceiptCreation()
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 181, withVisuals: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024,
            MaxParallelCalls = 2
        };
        var task = await StartWithAudioContextAsync(material, allowlist);
        var firstProviderStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstProvider = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReceiptCreated = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondBatch = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _audioBatchHook = async batch =>
        {
            if (batch != 1) return;
            firstProviderStarted.TrySetResult(true);
            await releaseFirstProvider.Task;
        };
        _incompleteFirstAudioBatchOnce = true;

        using var scope = _factory.Services.CreateScope();
        var job = CreateJob(scope.ServiceProvider, allowlist,
            preProviderSendProbe: async (key, _) =>
            {
                if (key != "audio-batch:0002") return;
                secondReceiptCreated.TrySetResult(true);
                await releaseSecondBatch.Task;
            });
        var run = job.RunAsync(_owner, task.TaskId, default);

        try
        {
            await Task.WhenAll(firstProviderStarted.Task, secondReceiptCreated.Task)
                .WaitAsync(TimeSpan.FromSeconds(30));
            using (var dbScope = _factory.Services.CreateScope())
            {
                var db = dbScope.ServiceProvider.GetRequiredService<PimDbContext>();
                Assert.Equal(2, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                    x.Purpose == NoteDerivedPrompts.AudioBatchPurpose));
            }

            var taskStore = _factory.Services.GetRequiredService<NoteDerivedStore>();
            await taskStore.UpdateTaskAsync(_owner, task.TaskId, current =>
            {
                var firstBatch = current.Steps.Single(x => x.Key == "audio-batch:0001");
                firstBatch.Current.Status = "Unknown";
                firstBatch.Current.ErrorCode = "ai_outcome_unknown";
                firstBatch.Current.ErrorMessage = "并发批次的执行结果尚未确认";
            }, CancellationToken.None);
            releaseSecondBatch.TrySetResult(true);
            await WaitForTaskStepStatusAsync(task.TaskId, "audio-batch:0002", "Cancelled");
            releaseFirstProvider.TrySetResult(true);
            await run.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            releaseFirstProvider.TrySetResult(true);
            releaseSecondBatch.TrySetResult(true);
        }

        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.Equal("Unknown", state.Steps.Single(x => x.Key == "audio-batch:0001").Current.Status);
        var cancelledStep = state.Steps.Single(x => x.Key == "audio-batch:0002");
        Assert.Equal("Cancelled", cancelledStep.Current.Status);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<PimDbContext>();
        var receipts = await verifyDb.AiRequestLogs.AsNoTracking()
            .Where(x => x.UserId == _owner && x.Purpose == NoteDerivedPrompts.AudioBatchPurpose)
            .ToListAsync();
        var cancelledReceipt = receipts.Single(x => x.ClientRequestId == cancelledStep.Current.RequestId);
        Assert.Equal("cancelled", cancelledReceipt.Status);
        var metadata = JsonDocument.Parse(cancelledReceipt.MetadataJson!);
        Assert.False(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());
        Assert.False(metadata.RootElement.GetProperty("requestBodyCaptured").GetBoolean());
        Assert.Equal(1, _audioBatchAttempts.GetValueOrDefault(1));
        Assert.False(_audioBatchAttempts.ContainsKey(2));
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task OwnerStateUpdateCannotSlipBetweenSendIntentAndHttpDispatch()
    {
        var material = NoteDerivedFixture.CreateMaterial(
            audioSamples: 16_000 * 181, withVisuals: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024,
            MaxParallelCalls = 2
        };
        var task = await StartWithAudioContextAsync(material, allowlist);
        var firstProviderStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstProvider = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSendIntentPersisted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondDispatch = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _audioBatchHook = async batch =>
        {
            if (batch == 1)
            {
                firstProviderStarted.TrySetResult(true);
                await releaseFirstProvider.Task;
            }
        };
        _incompleteFirstAudioBatchOnce = true;

        using var scope = _factory.Services.CreateScope();
        var job = CreateJob(scope.ServiceProvider, allowlist,
            // Keep batch 2 outside the owner lease until batch 1 reaches the provider.
            // This makes the dispatch ordering independent of thread-pool scheduling.
            beforeSendProbe: async (key, token) =>
            {
                if (key == "audio-batch:0002")
                    await firstProviderStarted.Task.WaitAsync(token);
            },
            beforeProviderDispatchProbe: async (key, _) =>
            {
                if (key != "audio-batch:0002") return;
                secondSendIntentPersisted.TrySetResult(true);
                await releaseSecondDispatch.Task;
            });
        var run = job.RunAsync(_owner, task.TaskId, default);

        try
        {
            await Task.WhenAll(firstProviderStarted.Task, secondSendIntentPersisted.Task)
                .WaitAsync(TimeSpan.FromSeconds(30));
            var taskStore = _factory.Services.GetRequiredService<NoteDerivedStore>();
            var blockedUpdate = taskStore.UpdateTaskAsync(_owner, task.TaskId, current =>
            {
                var firstBatch = current.Steps.Single(x => x.Key == "audio-batch:0001");
                firstBatch.Current.Status = "Unknown";
                firstBatch.Current.ErrorCode = "ai_outcome_unknown";
                firstBatch.Current.ErrorMessage = "并发批次的执行结果尚未确认";
            }, CancellationToken.None);
            Assert.False(blockedUpdate.IsCompleted);

            releaseSecondDispatch.TrySetResult(true);
            await blockedUpdate.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForTaskStepStatusAsync(task.TaskId, "audio-batch:0002", "Succeeded");
            releaseFirstProvider.TrySetResult(true);
            await run.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            releaseFirstProvider.TrySetResult(true);
            releaseSecondDispatch.TrySetResult(true);
        }

        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.Equal("Unknown", state.Steps.Single(x => x.Key == "audio-batch:0001").Current.Status);
        Assert.Equal("Succeeded", state.Steps.Single(x => x.Key == "audio-batch:0002").Current.Status);
        Assert.Equal(1, _audioBatchAttempts.GetValueOrDefault(1));
        Assert.Equal(1, _audioBatchAttempts.GetValueOrDefault(2));
        Assert.Equal(2, _calls);
    }

    [Fact]
    public async Task OpusAudioIsBudgetedAsDecodedWavBytesNotCompressedSourceBytes()
    {
        const int samples = 1600;
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: samples,
            audio: OggOpusTestData.TinyOpus(), audioFormat: "opus");
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024
        };

        var task = await StartWithAudioContextAsync(material, allowlist);

        using var scope = _factory.Services.CreateScope();
        var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
            .ReadTaskAsync(_owner, task.TaskId, default);
        var planned = Assert.Single(state.Plan.Input.Audio);
        Assert.Equal(44L + samples * 2L, planned.SizeBytes);
        Assert.NotEqual(material.Content[^1].LongLength, planned.SizeBytes);
        var record = state.Steps.Single(step =>
            step.Kind == NoteDerivedStepKind.RecordSynthesis);
        Assert.Equal(planned.SizeBytes, Assert.Single(record.Audio!).SizeBytes);
        Assert.False(state.Blocked);
    }

    [Fact]
    public async Task MissingOpusDecoderBlocksRecordSynthesisBeforeProviderWithoutUnknown()
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 1600,
            audio: OggOpusTestData.TinyOpus(), audioFormat: "opus");
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions { ModelNames = ["derived-model"] };
        var task = await StartWithAudioContextAsync(material, allowlist);
        using var di = _factory.Services.CreateScope();
        var broken = new NoteMaterialUploadStore(Options.Create(new NoteMaterialUploadOptions
        {
            StorageRoot = Path.Combine(_root, "materials"),
            MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024,
            FfmpegPath = Path.Combine(_root, "missing-ffmpeg")
        }), binaries: di.ServiceProvider.GetRequiredService<ManagedBinaryStore>());

        await Run(task.TaskId, allowlist, broken);

        using var scope = _factory.Services.CreateScope();
        var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
            .ReadTaskAsync(_owner, task.TaskId, default);
        var record = state.Steps.Single(step => step.Kind == NoteDerivedStepKind.RecordSynthesis);
        Assert.Equal("Blocked", record.Current.Status);
        Assert.Equal("audio_context_unreadable", record.Current.ErrorCode);
        Assert.True(state.StopRequested);
        Assert.DoesNotContain(state.Steps, step => step.Current.Status == "Unknown");
        Assert.Empty(_recordBodies);
        Assert.Empty(_analysisBodies);
    }

    [Fact]
    public async Task UnlistedDerivedModelKeepsTheExistingAsrRequirement()
    {
        var material = NoteDerivedFixture.CreateMaterial();
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);

        using var scope = _factory.Services.CreateScope();
        var logger = new ListLogger<NoteDerivedService>();
        var service = new NoteDerivedService(
            scope.ServiceProvider.GetRequiredService<NoteDerivedStore>(),
            scope.ServiceProvider.GetRequiredService<NoteDerivedJob>(),
            materials,
            scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>(),
            scope.ServiceProvider.GetRequiredService<NoteAsrService>(),
            scope.ServiceProvider.GetRequiredService<NoteDerivedSnapshotBuilder>(),
            scope.ServiceProvider.GetRequiredService<PimDbContext>(),
            scope.ServiceProvider.GetRequiredService<ICurrentUserService>(),
            scope.ServiceProvider.GetRequiredService<ISecretProtector>(),
            scope.ServiceProvider.GetRequiredService<IConfiguration>(),
            Options.Create(new NoteDerivedAudioContextOptions()),
            scope.ServiceProvider.GetRequiredService<IAiModelInputCapabilityResolver>(), logger);
        var task = await service.StartForOwnerAsync(_owner,
            new StartNoteDerivedTaskRequest(Guid.NewGuid(), _owner, material.VersionId, null, _consent),
            waitForAsr: false, allowIncompleteAsr: false, default);

        Assert.Equal("Blocked", task.Phase);
        var issue = Assert.Single(task.Issues.Where(item => item.Code == "asr_required"));
        Assert.Equal("asr_required", issue.Code);
        var log = Assert.Single(logger.Entries.Where(entry =>
            entry.Message.Contains(issue.Code, StringComparison.Ordinal)));
        Assert.Equal(LogLevel.Warning, log.Level);
        Assert.Contains(task.TaskId.ToString("D"), log.Message, StringComparison.Ordinal);
        Assert.Contains(issue.Code, log.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(issue.Message, log.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LongAudioIsSplitIntoBoundedBatchesThenMergedWithoutReplayingAudio()
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 181);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024,
            MaxParallelCalls = 2
        };

        var task = await StartWithAudioContextAsync(material, allowlist);

        Assert.Equal(new[]
        {
            "image-batch:0001",
            "audio-batch:0001", "audio-batch:0002", "audio-batch:0003",
            "record-synthesis", "analysis-synthesis"
        }, task.Steps.Select(x => x.Key));
        await Run(task.TaskId, allowlist);

        using var scope = _factory.Services.CreateScope();
        var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
            .ReadTaskAsync(_owner, task.TaskId, default);
        var completed = NoteDerivedStore.DescribeTask(state);
        Assert.True(completed.Phase == "Succeeded", JsonSerializer.Serialize(new
        {
            completed.Coverage,
            completed.Steps,
            completed.Issues
        }));
        Assert.True(completed.Coverage.Complete, JsonSerializer.Serialize(completed.Coverage));
        Assert.Equal(3, state.Steps.Count(x =>
            x.Kind == NoteDerivedStepKind.AudioBatchEvidence &&
            x.Current.Status == "Succeeded"));
        Assert.Equal(2, _maxActiveAudioBatches);

        var ordered = _audioBatchBodies.OrderBy(x => x.Index).ToArray();
        Assert.Equal(new[] { 1, 2, 3 }, ordered.Select(x => x.Index));
        var payloads = ordered.Select(item => AudioPayloads(item.Body)).ToArray();
        Assert.Equal(new[] { 1, 1, 2 }, payloads.Select(x => x.Count));
        var payloadBytes = payloads.Select(items => items.Sum(item => (long)item.Length)).ToArray();
        Assert.All(payloadBytes, bytes => Assert.InRange(bytes, 1, allowlist.MaxBatchBytes));
        Assert.All(payloads.SelectMany(items => items), wav =>
        {
            var dataBytes = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40));
            Assert.Equal(44L + dataBytes, wav.LongLength);
            Assert.Equal(0u, dataBytes % 2);
        });
        var pcm = payloads.SelectMany(x => x)
            .SelectMany(wav => wav.AsSpan(44).ToArray()).ToArray();
        var expected = material.Content[^1].AsSpan(44).ToArray();
        Assert.Equal(expected, pcm);

        var record = Assert.Single(_recordBodies);
        Assert.DoesNotContain("input_audio", record, StringComparison.Ordinal);
        Assert.DoesNotContain("pim-ai-audio:", record, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(material.Content[^1]), record,
            StringComparison.Ordinal);
        Assert.Contains("批次证据 1", record, StringComparison.Ordinal);
        Assert.Contains("批次证据 2", record, StringComparison.Ordinal);
        Assert.Contains("批次证据 3", record, StringComparison.Ordinal);
        var analysis = Assert.Single(_analysisBodies);
        Assert.DoesNotContain("input_audio", analysis, StringComparison.Ordinal);
        Assert.DoesNotContain("pim-ai-audio:", analysis, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(material.Content[^1]), analysis,
            StringComparison.Ordinal);
        Assert.Contains("批次证据 1", analysis, StringComparison.Ordinal);
        Assert.DoesNotContain("input_audio", _recordRecordingPrompt!, StringComparison.Ordinal);
        Assert.DoesNotContain("pim-ai-audio:", _recordRecordingPrompt!, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(material.Content[^1]), _recordRecordingPrompt!,
            StringComparison.Ordinal);

        var receipt = await CreateJob(scope.ServiceProvider, allowlist)
            .ReceiptAsync(_owner, task.TaskId, default);
        Assert.True(receipt.Complete, JsonSerializer.Serialize(receipt.Issues));
        Assert.Equal(3, receipt.Batches.Count(x => x.StepKey.StartsWith("audio-batch:", StringComparison.Ordinal)));
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        Assert.Equal(3, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
            x.Purpose == NoteDerivedPrompts.AudioBatchPurpose));
        Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
            x.Purpose == NoteDerivedPrompts.RecordPurpose));
        Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
            x.Purpose == NoteDerivedPrompts.AnalysisPurpose));
    }

    [Fact]
    public async Task OversizedDocumentBatchesReachSdkAndReceiptsBindExactRangesAndWireBodies()
    {
        var oversized = string.Concat(Enumerable.Repeat("前置正文😀；连续来源必须完整保留。\n", 12_000)) +
            "UNIQUE_DOCUMENT_TAIL";
        var material = WithDocumentMarkdown(
            NoteDerivedFixture.CreateMaterial(withAudio: false, withVisuals: false), oversized);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);

        var task = await StartWithAudioContextAsync(material, new());
        var initialState = await _factory.Services.GetRequiredService<NoteDerivedStore>()
            .ReadTaskAsync(_owner, task.TaskId, default);
        var textBatchCount = initialState.Steps.Count(step =>
            step.Kind == NoteDerivedStepKind.TextEvidence);
        Assert.True(textBatchCount > 1);
        Assert.Empty(NoteDerivedReceipts.ValidateTextBatchCoverage(initialState));
        var firstBatch = initialState.Steps.First(step =>
            step.Kind == NoteDerivedStepKind.TextEvidence);
        var originalRanges = firstBatch.TextRanges;
        firstBatch.TextRanges = [originalRanges[0] with { Start = originalRanges[0].Start + 1 }];
        Assert.Contains(NoteDerivedReceipts.ValidateTextBatchCoverage(initialState),
            issue => issue.Code == "text_batch_source_coverage_gap");
        firstBatch.TextRanges = originalRanges;

        await Run(task.TaskId);

        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        var completed = NoteDerivedStore.DescribeTask(state);
        Assert.Equal("Succeeded", completed.Phase);
        Assert.True(completed.Coverage.Complete, JsonSerializer.Serialize(completed.Coverage));
        Assert.Empty(NoteDerivedReceipts.ValidateTextBatchCoverage(state));
        var textBatchIndices = _textBatchBodies.OrderBy(item => item.Index)
            .Select(item => item.Index).ToArray();
        Assert.Equal(Enumerable.Range(1, textBatchCount), textBatchIndices);
        Assert.Contains("UNIQUE_DOCUMENT_TAIL", _textBatchBodies
            .Single(item => item.Index == textBatchCount).Body, StringComparison.Ordinal);
        Assert.Single(_recordBodies);
        Assert.Single(_analysisBodies);
        Assert.Contains("正文批次证据 1", _recordRecordingPrompt!, StringComparison.Ordinal);
        Assert.Contains($"正文批次证据 {textBatchCount}", _recordRecordingPrompt!, StringComparison.Ordinal);

        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        foreach (var step in state.Steps.Where(step =>
                     step.Kind == NoteDerivedStepKind.TextEvidence))
        {
            var log = await db.AiRequestLogs.AsNoTracking().SingleAsync(item =>
                item.Id == step.Current.LogId && item.UserId == _owner);
            Assert.Empty(NoteDerivedReceipts.ValidateTextBatchReceipt(state, step, log));
            using var metadata = JsonDocument.Parse(log.MetadataJson);
            Assert.True(metadata.RootElement.GetProperty("providerRequestBodyBytes").GetInt64() > 0);
            Assert.False(string.IsNullOrWhiteSpace(metadata.RootElement
                .GetProperty("providerRequestBodySha256").GetString()));
        }
        var receipt = await CreateJob(scope.ServiceProvider)
            .ReceiptAsync(_owner, task.TaskId, default);
        Assert.True(receipt.Complete, JsonSerializer.Serialize(receipt.Issues));
        Assert.Contains(receipt.Sources, source =>
            source.Kind == NoteDerivedSourceKind.DocumentMarkdown && source.Bindings.Count == 2);
    }

    [Fact]
    public async Task SucceededAudioBatchWithoutWireEvidenceCannotFeedRecordOnRetry()
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 181);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024,
            MaxParallelCalls = 2
        };
        var task = await StartWithAudioContextAsync(material, allowlist);
        await Run(task.TaskId, allowlist);
        Assert.Single(_recordBodies);
        Assert.Single(_analysisBodies);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var batchLog = await db.AiRequestLogs
                .Where(x => x.UserId == _owner &&
                    x.Purpose == NoteDerivedPrompts.AudioBatchPurpose)
                .OrderBy(x => x.Id)
                .FirstAsync();
            batchLog.MetadataJson = "{}";
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .UpdateTaskAsync(_owner, task.TaskId, current =>
                {
                    var record = current.Steps.Single(x => x.Key == "record-synthesis");
                    record.Current.Status = "Cancelled";
                    record.Current.ErrorCode = "synthetic_cancelled";
                    record.Current.ErrorMessage = "Synthetic cancelled record for gate test";
                }, default);
        }

        var current = await Data<NoteDerivedTaskDto>(
            await _client.GetAsync($"{DerivedRoute}/{task.TaskId}"));
        Assert.Equal("Cancelled", current.Steps.Single(x =>
            x.Key == "record-synthesis").Status);
        var recordCalls = _recordBodies.Count;
        var retry = await Data<NoteDerivedTaskDto>(await _client.PostAsJsonAsync(
            $"{DerivedRoute}/{task.TaskId}/retry",
            new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner, current.Revision,
                ["record-synthesis"], current.Destination, true)));
        Assert.Equal("Queued", retry.Phase);

        await Run(task.TaskId, allowlist);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            var record = state.Steps.Single(x => x.Key == "record-synthesis");
            Assert.Equal("Blocked", record.Current.Status);
            Assert.Equal("audio_batch_wire_incomplete", record.Current.ErrorCode);
            Assert.Equal(recordCalls, _recordBodies.Count);
            Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.RecordPurpose));
            Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.AnalysisPurpose));
        }
    }

    [Fact]
    public async Task RetryRunsOnlyExplicitStepsThenRestoresDownstreamWhenSelected()
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 181);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024,
            MaxParallelCalls = 2
        };
        _failFirstAudioBatchOnce = true;
        var task = await StartWithAudioContextAsync(material, allowlist);

        await Run(task.TaskId, allowlist);

        using (var scope = _factory.Services.CreateScope())
        {
            var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            Assert.Equal("NeedsAttention", NoteDerivedStore.DescribeTask(state).Phase);
            Assert.Equal("Failed", state.Steps.Single(x => x.Key == "audio-batch:0001").Current.Status);
            Assert.Equal("Succeeded", state.Steps.Single(x => x.Key == "audio-batch:0002").Current.Status);
            Assert.Equal("Succeeded", state.Steps.Single(x => x.Key == "audio-batch:0003").Current.Status);
            Assert.Equal("Cancelled", state.Steps.Single(x => x.Key == "record-synthesis").Current.Status);
            Assert.Equal("Cancelled", state.Steps.Single(x => x.Key == "analysis-synthesis").Current.Status);
            Assert.Empty(_recordBodies);
            Assert.Empty(_analysisBodies);
            _failFirstAudioBatchOnce = false;

            var unmetPrerequisite = await _client.PostAsJsonAsync(
                $"{DerivedRoute}/{task.TaskId}/retry",
                new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner, state.Revision,
                    ["record-synthesis"], state.Request.Consent, true));
            Assert.Equal(HttpStatusCode.Conflict, unmetPrerequisite.StatusCode);
            Assert.Empty(_recordBodies);
            Assert.Empty(_analysisBodies);
            var retry = await Data<NoteDerivedTaskDto>(await _client.PostAsJsonAsync(
                $"{DerivedRoute}/{task.TaskId}/retry",
                new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner, state.Revision,
                    ["audio-batch:0001"], state.Request.Consent, true)));
            Assert.Equal("Queued", retry.Phase);
        }

        await Run(task.TaskId, allowlist);

        using (var scope = _factory.Services.CreateScope())
        {
            var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            Assert.Equal("NeedsAttention", NoteDerivedStore.DescribeTask(state).Phase);
            Assert.Equal(2, _audioBatchAttempts[1]);
            Assert.Equal(1, _audioBatchAttempts[2]);
            Assert.Equal(1, _audioBatchAttempts[3]);
            var retried = Assert.Single(_audioBatchBodies.Where(item => item.Index == 1));
            var retriedAudio = Assert.Single(AudioPayloads(retried.Body));
            Assert.InRange(retriedAudio.LongLength, 1, allowlist.MaxBatchBytes);
            Assert.Equal(material.Content[^1].AsSpan(44, NoteAsrPlan.SamplesPerCall * 2).ToArray(),
                retriedAudio.AsSpan(44).ToArray());
            Assert.Equal("Cancelled", state.Steps.Single(x =>
                x.Key == "record-synthesis").Current.Status);
            Assert.Equal("Cancelled", state.Steps.Single(x =>
                x.Key == "analysis-synthesis").Current.Status);
            Assert.Empty(_recordBodies);
            Assert.Empty(_analysisBodies);
            var downstreamRetry = await Data<NoteDerivedTaskDto>(await _client.PostAsJsonAsync(
                $"{DerivedRoute}/{task.TaskId}/retry",
                new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner, state.Revision,
                    ["record-synthesis", "analysis-synthesis"], state.Request.Consent, true)));
            Assert.Equal("Queued", downstreamRetry.Phase);
        }

        await Run(task.TaskId, allowlist);

        using (var scope = _factory.Services.CreateScope())
        {
            var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            var completed = NoteDerivedStore.DescribeTask(state);
            Assert.True(completed.Phase == "Succeeded", JsonSerializer.Serialize(new
            {
                completed.Coverage,
                completed.Steps,
                completed.Issues
            }));
            Assert.Single(_recordBodies);
            Assert.Single(_analysisBodies);
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            Assert.Equal(4, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.AudioBatchPurpose));
            Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.RecordPurpose));
            Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.AnalysisPurpose));
        }
    }

    [Fact]
    public async Task RecordPublishRevalidatesAudioBatchAfterProviderCallBeforeCreatingVersion()
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 181);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024,
            MaxParallelCalls = 2
        };
        var task = await StartWithAudioContextAsync(material, allowlist);
        _recordHook = CorruptFirstAudioBatchAsync;

        await Run(task.TaskId, allowlist);

        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
            var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
            var record = state.Steps.Single(x => x.Key == "record-synthesis");
            Assert.Equal("Blocked", record.Current.Status);
            Assert.StartsWith("audio_batch_", record.Current.ErrorCode);
            Assert.Single(_recordBodies);
            Assert.Empty(_analysisBodies);
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.RecordPurpose));
        }
        await AssertNoDerivedVersionsAsync(task.TaskId);
    }

    [Theory]
    [InlineData("metadata", "audio_batch_wire_incomplete")]
    [InlineData("delete", "audio_batch_receipt_missing")]
    [InlineData("fingerprint", "publish_evidence_changed")]
    public async Task RecordPublishRejectsAudioBatchReceiptChangeInsidePublishBoundary(
        string corruption, string expectedCode)
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 181);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024,
            MaxParallelCalls = 2
        };
        var task = await StartWithAudioContextAsync(material, allowlist);
        var mutated = 0;

        await Run(task.TaskId, allowlist, publishProbe: async _ =>
        {
            if (Interlocked.Increment(ref mutated) == 1)
                await MutateFirstAudioBatchAsync(corruption);
        });

        using (var scope = _factory.Services.CreateScope())
        {
            var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            var record = state.Steps.Single(x => x.Key == "record-synthesis");
            Assert.True(record.SingleCall, JsonSerializer.Serialize(state.Plan.Steps));
            Assert.Equal("Blocked", record.Current.Status);
            Assert.Equal(expectedCode, record.Current.ErrorCode);
            Assert.Empty(_analysisBodies);
        }
        await AssertNoDerivedVersionsAsync(task.TaskId);
    }

    [Theory]
    [InlineData("metadata", "synthesis_image_wire_incomplete")]
    [InlineData("delete", "synthesis_receipt_missing")]
    [InlineData("purpose", "synthesis_purpose_mismatch")]
    [InlineData("input", "synthesis_input_mismatch")]
    [InlineData("body", "synthesis_output_mismatch")]
    public async Task RecordPublishRejectsDirectMultimodalImageReceiptChangeInsidePublishBoundary(
        string corruption, string expectedCode)
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions { ModelNames = ["derived-model"] };
        var task = await StartWithAudioContextAsync(material, allowlist,
            NoteDerivedFixture.SyntheticCapabilities);
        var mutated = 0;

        await Run(task.TaskId, allowlist, publishProbe: async _ =>
        {
            if (Interlocked.Increment(ref mutated) == 1)
                await MutateImageReceiptAsync(corruption);
        });

        using (var scope = _factory.Services.CreateScope())
        {
            var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            var record = state.Steps.Single(x => x.Key == "record-synthesis");
            Assert.True(record.SingleCall, JsonSerializer.Serialize(state.Plan.Steps));
            Assert.Equal("Blocked", record.Current.Status);
            Assert.Equal(expectedCode, record.Current.ErrorCode);
            Assert.Empty(_analysisBodies);
        }
        await AssertNoDerivedVersionsAsync(task.TaskId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecycleDuringSynthesisKeepsTheVerifiedCandidateAndCancelsAnalysis(
        bool recycleAtPublication)
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: !recycleAtPublication);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions { ModelNames = ["derived-model"] };
        var task = await StartWithAudioContextAsync(material, allowlist);

        if (recycleAtPublication)
        {
            // The owner lease is held here. Move only the ledger before the final append.
            await Run(task.TaskId, allowlist, publishProbe: ct =>
                materials.SoftDeleteAsync(_owner, material.NoteId, ct));
        }
        else
        {
            // The real recycle endpoint also checkpoints StopRequested before the reply.
            _recordHook = async () =>
            {
                var deleted = await Data<NativeNoteDeletedItem>(await _client.DeleteAsync(
                    $"/api/v1/native-notes/{material.NoteId}"));
                Assert.Equal(material.NoteId, deleted.NoteId);
            };
            await Run(task.TaskId, allowlist);
        }

        var deletion = await materials.GetDeletedAsync(_owner, material.NoteId);
        Assert.NotNull(deletion);
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.True(state.StopRequested);
        var record = state.Steps.Single(x => x.Key == "record-synthesis").Current;
        Assert.Equal("Succeeded", record.Status);
        Assert.NotNull(record.LogId);
        Assert.DoesNotContain(state.Steps, x => x.Key == "analysis-synthesis");
        Assert.True(state.Steps.Single(x => x.Key == NoteDerivedPrompts.RecordKey).SingleCall);
        var artifact = await store.DescribeArtifactAsync(_owner, state.CompleteRecordArtifactId, default);
        var candidate = Assert.Single(artifact.Versions);
        Assert.Equal(candidate.VersionId, artifact.HeadVersionId);
        var version = await store.GetVersionAsync(_owner, artifact.ArtifactId, candidate.VersionId, default);
        Assert.Equal(task.TaskId, version.GenerationTaskId);
        Assert.Equal(record.LogId, version.AiCallLogId);
        Assert.Equal(Hash(version.ContentMarkdown), version.ContentSha256);
        Assert.Equal(RecordCompletion(), version.ContentMarkdown);
        Assert.Empty((await store.DescribeArtifactAsync(_owner,
            state.IndependentAnalysisArtifactId, default)).Versions);

        await Run(task.TaskId, allowlist);
        Assert.Equal(state.Revision, (await store.ReadTaskAsync(_owner, task.TaskId, default)).Revision);
        Assert.Single((await store.DescribeArtifactAsync(_owner, artifact.ArtifactId, default)).Versions);
        Assert.Empty(_visionBodies);
        var requestBody = Assert.Single(_recordBodies);
        if (!recycleAtPublication) Assert.Single(AudioPayloads(requestBody));
        Assert.Empty(_analysisBodies);
        Assert.Equal(1, _calls);

        using var scope = _factory.Services.CreateScope();
        var recycle = scope.ServiceProvider.GetRequiredService<NativeNoteRecycleService>();
        Assert.True((await recycle.RestoreAsync(_owner, material.NoteId, deletion.DeletedAt)).Changed);
        var restored = await Data<NoteDerivedVersionDto>(await _client.GetAsync(
            $"/api/v1/native-notes/derived-artifacts/{artifact.ArtifactId}/versions/{version.VersionId}"));
        Assert.Equal(RecordCompletion(), restored.ContentMarkdown);
        await Run(task.TaskId, allowlist);
        Assert.Equal(2, _calls);

        await scope.ServiceProvider.GetRequiredService<NoteDerivedService>()
            .ResumeForOwnerAsync(_owner, task.TaskId, default);
        await Run(task.TaskId, allowlist);
        var analysis = await store.DescribeArtifactAsync(_owner, state.IndependentAnalysisArtifactId, default);
        Assert.Equal(version.VersionId, Assert.Single(analysis.Versions).SourceCompleteRecordVersionId);
        Assert.Single((await store.DescribeArtifactAsync(_owner, artifact.ArtifactId, default)).Versions);
        Assert.Single(_recordBodies);
        Assert.Single(_analysisBodies);
        Assert.Equal(3, _calls);
    }

    [Fact]
    public async Task RecordPublicationHoldsOwnerLeaseUntilCandidateAppend()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions { ModelNames = ["derived-model"] };
        var task = await StartWithAudioContextAsync(material, allowlist);
        Task<NoteDerivedTaskState>? concurrentStop = null;
        var probes = 0;

        await Run(task.TaskId, allowlist, publishProbe: async ct =>
        {
            if (Interlocked.Increment(ref probes) != 1) return;
            // StopTaskAsync must wait for the same owner lease as the candidate append.
            concurrentStop = Task.Run(async () =>
            {
                using var scope = _factory.Services.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                    .StopTaskAsync(_owner, task.TaskId, CancellationToken.None);
            });
            await Task.WhenAny(concurrentStop, Task.Delay(300, ct));
            Assert.False(concurrentStop.IsCompleted,
                "stop must not land between the final evidence check and the candidate append");
        });

        Assert.NotNull(concurrentStop);
        await concurrentStop!.WaitAsync(TimeSpan.FromSeconds(10));
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.True(state.StopRequested);
        Assert.Equal("Succeeded",
            state.Steps.Single(x => x.Key == "record-synthesis").Current.Status);
        var record = await store.DescribeArtifactAsync(_owner,
            state.CompleteRecordArtifactId, default);
        var published = Assert.Single(record.Versions);
        Assert.Equal(published.VersionId, record.HeadVersionId);
    }

    [Theory]
    [InlineData("owner", "synthesis_receipt_missing")]
    [InlineData("delete", "synthesis_receipt_missing")]
    [InlineData("request", "synthesis_request_mismatch")]
    [InlineData("purpose", "synthesis_purpose_mismatch")]
    [InlineData("source", "synthesis_source_mismatch")]
    [InlineData("model", "synthesis_model_mismatch")]
    [InlineData("input", "synthesis_input_mismatch")]
    [InlineData("body", "synthesis_output_mismatch")]
    [InlineData("output", "synthesis_output_mismatch")]
    [InlineData("result", "synthesis_result_mismatch")]
    [InlineData("fingerprint", "publish_evidence_changed")]
    public async Task RecordPublishRejectsSynthesisReceiptChangeInsidePublishBoundary(
        string corruption, string expectedCode)
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions { ModelNames = ["derived-model"] };
        var task = await StartWithAudioContextAsync(material, allowlist);
        var mutated = 0;

        await Run(task.TaskId, allowlist, publishProbe: async _ =>
        {
            if (Interlocked.Increment(ref mutated) == 1)
                await MutateRecordReceiptAsync(corruption);
        });

        using (var scope = _factory.Services.CreateScope())
        {
            var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            var record = state.Steps.Single(x => x.Key == "record-synthesis");
            Assert.Equal("Blocked", record.Current.Status);
            Assert.Equal(expectedCode, record.Current.ErrorCode);
            Assert.Empty(_analysisBodies);
        }
        await AssertNoDerivedVersionsAsync(task.TaskId);
    }

    [Theory]
    [InlineData("owner", "synthesis_receipt_missing")]
    [InlineData("delete", "synthesis_receipt_missing")]
    [InlineData("request", "synthesis_request_mismatch")]
    [InlineData("purpose", "synthesis_purpose_mismatch")]
    [InlineData("source", "synthesis_source_mismatch")]
    [InlineData("model", "synthesis_model_mismatch")]
    [InlineData("body", "synthesis_result_mismatch")]
    [InlineData("input", "synthesis_input_mismatch")]
    [InlineData("output", "synthesis_output_mismatch")]
    [InlineData("result", "synthesis_result_mismatch")]
    public async Task RecoveredRecordReceiptUsesTheSameSynthesisReceiptGate(
        string corruption, string expectedCode)
    {
        var (task, allowlist) = await StartRecordRetryAsync();
        await AddRecoveredRecordReceiptAsync(task.TaskId, "Running", "none", corruption);

        var calls = _recordBodies.Count;
        await Run(task.TaskId, allowlist);

        using var scope = _factory.Services.CreateScope();
        var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
            .ReadTaskAsync(_owner, task.TaskId, default);
        var record = state.Steps.Single(x => x.Key == "record-synthesis");
        Assert.Equal("Blocked", record.Current.Status);
        Assert.Equal(expectedCode, record.Current.ErrorCode);
        Assert.Equal(calls, _recordBodies.Count);
        Assert.Empty(_analysisBodies);
        await AssertNoDerivedVersionsAsync(task.TaskId);
    }

    [Theory]
    [InlineData("Running", "delete", "synthesis_receipt_missing")]
    [InlineData("Unknown", "delete", "synthesis_receipt_missing")]
    [InlineData("Running", "request", "synthesis_request_mismatch")]
    [InlineData("Unknown", "request", "synthesis_request_mismatch")]
    [InlineData("Running", "purpose", "synthesis_purpose_mismatch")]
    [InlineData("Unknown", "model", "synthesis_model_mismatch")]
    [InlineData("Running", "body", "synthesis_result_mismatch")]
    [InlineData("Unknown", "output", "synthesis_output_mismatch")]
    [InlineData("Running", "result", "synthesis_result_mismatch")]
    [InlineData("Unknown", "result", "synthesis_result_mismatch")]
    public async Task ReconcilingRecoveredRecordBlocksCorruptedSynthesisReceipt(
        string checkpointStatus, string corruption, string expectedCode)
    {
        var (task, _) = await StartRecordRetryAsync();
        await AddRecoveredRecordReceiptAsync(task.TaskId, checkpointStatus, "none", corruption);

        var calls = _recordBodies.Count;
        var reconciled = await Data<NoteDerivedTaskDto>(
            await _client.GetAsync($"{DerivedRoute}/{task.TaskId}"));
        var recordAfter = reconciled.Steps.Single(x => x.Key == "record-synthesis");
        Assert.Equal("Blocked", recordAfter.Status);
        Assert.Equal(expectedCode, recordAfter.Attempts[^1].ErrorCode);
        Assert.Equal(calls, _recordBodies.Count);
        Assert.Empty(_analysisBodies);
        await AssertNoDerivedVersionsAsync(task.TaskId);
    }

    [Fact]
    public async Task RecoveredRecordReceiptWithValidEvidencePublishesCandidate()
    {
        var (task, allowlist) = await StartRecordRetryAsync();
        await AddRecoveredRecordReceiptAsync(task.TaskId, "Running", "none");

        var calls = _recordBodies.Count;
        await Run(task.TaskId, allowlist);

        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        var record = state.Steps.Single(x => x.Key == "record-synthesis");
        Assert.True(record.Current.Status == "Succeeded", JsonSerializer.Serialize(new
        {
            state.Coverage,
            state.Steps,
            state.Issues
        }));
        Assert.Equal(calls, _recordBodies.Count);

        var artifact = await store.DescribeArtifactAsync(_owner,
            state.CompleteRecordArtifactId, default);
        var version = Assert.Single(artifact.Versions);
        var stored = await store.GetVersionAsync(_owner, artifact.ArtifactId,
            version.VersionId, default);
        Assert.Equal("## synthetic recovered record\n\nBatch evidence was validated again.",
            stored.ContentMarkdown);
    }

    [Theory]
    [InlineData("Running", "metadata")]
    [InlineData("Unknown", "missing")]
    public async Task ReconcilingRecoveredRecordReceiptRevalidatesAudioBatchesBeforePublishing(
        string checkpointStatus, string corruption)
    {
        var (task, _) = await StartRecordRetryAsync();
        await AddRecoveredRecordReceiptAsync(task.TaskId, checkpointStatus, corruption);

        var calls = _recordBodies.Count;
        var reconciled = await Data<NoteDerivedTaskDto>(
            await _client.GetAsync($"{DerivedRoute}/{task.TaskId}"));
        var recordAfter = reconciled.Steps.Single(x => x.Key == "record-synthesis");
        Assert.Equal("Blocked", recordAfter.Status);
        Assert.StartsWith("audio_batch_", recordAfter.Attempts[^1].ErrorCode);
        Assert.Equal(calls, _recordBodies.Count);
        Assert.Empty(_analysisBodies);
        await AssertNoDerivedVersionsAsync(task.TaskId);
    }

    [Fact]
    public async Task RecoveredRecordReceiptRevalidatesAudioBatchesBeforePublishing()
    {
        var (task, allowlist) = await StartRecordRetryAsync();
        await AddRecoveredRecordReceiptAsync(task.TaskId, "Running", "metadata");

        var calls = _recordBodies.Count;
        await Run(task.TaskId, allowlist);

        using (var scope = _factory.Services.CreateScope())
        {
            var state = await scope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            var record = state.Steps.Single(x => x.Key == "record-synthesis");
            Assert.Equal("Blocked", record.Current.Status);
            Assert.StartsWith("audio_batch_", record.Current.ErrorCode);
        }
        Assert.Equal(calls, _recordBodies.Count);
        Assert.Empty(_analysisBodies);
        await AssertNoDerivedVersionsAsync(task.TaskId);
    }

    [Fact]
    public async Task AudioBatchReceiptRejectsNonExactHashesAndRequestParts()
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 181);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024,
            MaxParallelCalls = 2
        };
        var task = await StartWithAudioContextAsync(material, allowlist);
        await Run(task.TaskId, allowlist);

        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        var step = state.Steps.First(x => x.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var log = await db.AiRequestLogs.AsNoTracking()
            .SingleAsync(x => x.Id == step.Current.LogId);
        Assert.Empty(NoteDerivedReceipts.ValidateAudioBatchReceipt(state, step, log));

        var metadata = JsonNode.Parse(log.MetadataJson)!.AsObject();
        var validHashes = metadata["audioInputsSha256"]!.AsArray();
        metadata["audioInputsSha256"] = new JsonArray(
            validHashes.Select(x => x?.DeepClone()).Append(JsonValue.Create("extra")).ToArray());
        log.MetadataJson = metadata.ToJsonString();
        Assert.Contains(NoteDerivedReceipts.ValidateAudioBatchReceipt(state, step, log),
            issue => issue.Code == "audio_batch_wire_mismatch");

        var invalidHashes = new JsonArray();
        foreach (var hash in validHashes)
            invalidHashes.Add(invalidHashes.Count == 0 ? JsonValue.Create(7) : hash?.DeepClone());
        metadata["audioInputsSha256"] = invalidHashes;
        log.MetadataJson = metadata.ToJsonString();
        Assert.Contains(NoteDerivedReceipts.ValidateAudioBatchReceipt(state, step, log),
            issue => issue.Code == "audio_batch_wire_mismatch");

        metadata["audioInputsSha256"] = new JsonArray(
            validHashes.Select(x => x?.DeepClone()).ToArray());
        log.MetadataJson = metadata.ToJsonString();
        var messages = JsonNode.Parse(log.RequestMessagesJson)!.AsArray();
        var content = messages.OfType<JsonObject>()
            .Select(message => message["content"] as JsonArray)
            .First(array => array is not null)!;
        var audioPart = content.OfType<JsonObject>()
            .First(part => part["type"]?.GetValue<string>() == "input_audio");
        content.Add(audioPart.DeepClone());
        log.RequestMessagesJson = messages.ToJsonString();
        Assert.Contains(NoteDerivedReceipts.ValidateAudioBatchReceipt(state, step, log),
            issue => issue.Code == "audio_batch_wire_snapshot_mismatch");
    }

    private NoteDerivedJob CreateJob(IServiceProvider services,
        NoteDerivedAudioContextOptions? audioContext = null,
        NoteMaterialUploadStore? materials = null,
        Func<CancellationToken, Task>? publishProbe = null,
        Func<string, CancellationToken, Task>? beforeSendProbe = null,
        Func<string, CancellationToken, Task>? afterSendClaimProbe = null,
        Func<string, CancellationToken, Task>? preProviderSendProbe = null,
        Func<string, CancellationToken, Task>? beforeProviderDispatchProbe = null) => new(
        services.GetRequiredService<NoteDerivedStore>(),
        materials ?? services.GetRequiredService<NoteMaterialUploadStore>(),
        services.GetRequiredService<NoteAsrTaskStore>(),
        services.GetRequiredService<NoteDerivedSnapshotBuilder>(),
        services.GetRequiredService<PimDbContext>(),
        services.GetRequiredService<AiTextCallService>(),
        Options.Create(audioContext ?? new NoteDerivedAudioContextOptions()),
        NullLogger<NoteDerivedJob>.Instance,
        services.GetRequiredService<IServiceScopeFactory>(),
        publishProbe,
        beforeSendProbe,
        afterSendClaimProbe,
        preProviderSendProbe,
        beforeProviderDispatchProbe);

    private async Task<NoteDerivedTaskState> WaitForTaskStepStatusAsync(Guid taskId, string stepKey,
        string status)
    {
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var state = await store.ReadTaskAsync(_owner, taskId, default);
            if (state.Steps.Single(x => x.Key == stepKey).Current.Status == status) return state;
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Step {stepKey} did not reach {status}");
            await Task.Delay(20);
        }
    }

    private async Task<NoteDerivedTaskDto> StartWithAudioContextAsync(
        NoteDerivedFixture.Material material, NoteDerivedAudioContextOptions audioContext,
        AiModelInputCapabilityDto? capabilityOverride = null, Guid? asrTaskId = null)
    {
        using var scope = _factory.Services.CreateScope();
        IAiModelInputCapabilityResolver capabilityResolver = capabilityOverride is null
            ? scope.ServiceProvider.GetRequiredService<IAiModelInputCapabilityResolver>()
            : new FixedInputCapabilityResolver(capabilityOverride);
        var service = new NoteDerivedService(
            scope.ServiceProvider.GetRequiredService<NoteDerivedStore>(),
            scope.ServiceProvider.GetRequiredService<NoteDerivedJob>(),
            _factory.Services.GetRequiredService<NoteMaterialUploadStore>(),
            scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>(),
            scope.ServiceProvider.GetRequiredService<NoteAsrService>(),
            scope.ServiceProvider.GetRequiredService<NoteDerivedSnapshotBuilder>(),
            scope.ServiceProvider.GetRequiredService<PimDbContext>(),
            scope.ServiceProvider.GetRequiredService<ICurrentUserService>(),
            scope.ServiceProvider.GetRequiredService<ISecretProtector>(),
            scope.ServiceProvider.GetRequiredService<IConfiguration>(),
            Options.Create(audioContext),
            capabilityResolver,
            scope.ServiceProvider.GetRequiredService<ILogger<NoteDerivedService>>());
        return await service.StartForOwnerAsync(_owner,
            new StartNoteDerivedTaskRequest(Guid.NewGuid(), _owner, material.VersionId,
                asrTaskId, _consent),
            waitForAsr: false, allowIncompleteAsr: false, default);
    }

    private static AiModelInputCapabilityDto ImageEvidenceCapabilities =>
        NoteDerivedFixture.SyntheticCapabilities with
        {
            ProviderRequestBodyMaxBytes =
                NoteDerivedFixture.SyntheticImageEvidenceProviderRequestBodyBudgetBytes,
            EffectiveOutputTokens = 4_096,
            ContextWindowTokens = NoteDerivedFixture.SyntheticImageEvidenceContextWindowTokens
        };

    private sealed class FixedInputCapabilityResolver(AiModelInputCapabilityDto capabilities)
        : IAiModelInputCapabilityResolver
    {
        public AiModelInputCapabilityDto Describe(AiModelProfileEntity profile) => capabilities;
    }

    private async Task Run(Guid taskId, NoteDerivedAudioContextOptions? audioContext = null,
        NoteMaterialUploadStore? materials = null,
        Func<CancellationToken, Task>? publishProbe = null,
        Func<string, CancellationToken, Task>? beforeSendProbe = null)
    {
        using var scope = _factory.Services.CreateScope();
        var job = CreateJob(scope.ServiceProvider, audioContext, materials, publishProbe,
            beforeSendProbe);
        await job.RunAsync(_owner, taskId, default);
    }

    private async Task<(NoteDerivedTaskDto Task, NoteDerivedAudioContextOptions Allowlist)>
        StartRecordRetryAsync()
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 181);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
        var allowlist = new NoteDerivedAudioContextOptions
        {
            ModelNames = ["derived-model"],
            MaxBatchBytes = 2 * 1024 * 1024,
            MaxParallelCalls = 2
        };
        _failFirstRecordOnce = true;
        var task = await StartWithAudioContextAsync(material, allowlist);
        await Run(task.TaskId, allowlist);
        Assert.Empty(_analysisBodies);

        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.True(string.Equals("Failed",
                state.Steps.Single(x => x.Key == "record-synthesis").Current.Status,
                StringComparison.Ordinal),
            JsonSerializer.Serialize(state));
        var retry = await Data<NoteDerivedTaskDto>(await _client.PostAsJsonAsync(
            $"{DerivedRoute}/{task.TaskId}/retry",
            new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner, state.Revision,
                ["record-synthesis"], state.Request.Consent, true)));
        Assert.Equal("Queued", retry.Phase);
        return (task, allowlist);
    }

    private async Task AddRecoveredRecordReceiptAsync(Guid taskId, string checkpointStatus,
        string corruption, string? synthesisCorruption = null)
    {
        const string recoveredRecord =
            "{\"title\":\"Synthetic recovered record\",\"tags\":[\"synthetic\"]," +
            "\"summaryMarkdown\":\"## synthetic recovered record\\n\\n" +
            "Batch evidence was validated again.\",\"recommendations\":[]}";
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var state = await store.ReadTaskAsync(_owner, taskId, default);
        var record = state.Steps.Single(x => x.Key == "record-synthesis");
        var batch = state.Steps.First(x => x.Kind == NoteDerivedStepKind.AudioBatchEvidence);
        var vision = state.Steps
            .Where(x => x.Kind == NoteDerivedStepKind.ImageEvidence &&
                x.Current.Status == "Succeeded" && x.Current.LogId is not null)
            .ToArray();
        var batches = state.Steps
            .Where(x => x.Kind == NoteDerivedStepKind.AudioBatchEvidence)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .ToArray();
        var receiptIds = vision.Concat(batches)
            .Select(x => x.Current.LogId!.Value)
            .ToArray();
        var receipts = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.UserId == _owner && receiptIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id);
        var dispatchedRecord = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.UserId == _owner &&
                x.SourceObjectId == taskId.ToString("D") &&
                x.Purpose == NoteDerivedPrompts.RecordPurpose)
            .OrderByDescending(x => x.StartedAt)
            .FirstAsync();
        var evidence = vision.Select(step =>
            {
                var receipt = receipts[step.Current.LogId!.Value];
                return new NoteDerivedEvidence(step.Key, receipt.Id, receipt.ResponseText!,
                    step.Images);
            })
            .Concat(batches.Select(step =>
            {
                var receipt = receipts[step.Current.LogId!.Value];
                return new NoteDerivedEvidence(step.Key, receipt.Id, receipt.ResponseText!, []);
            }))
            .ToArray();
        var prompt = NoteDerivedPrompts.Record(state.Plan.Input, evidence, audioBatched: true,
            compactImageInventory: NoteDerivedPrompts.UsesCompactImageInventory(
                state.Plan.PlanVersion));
        var inputHash = NoteDerivedReceipts.SynthesisInputFingerprint(state, record, prompt);
        var receipt = new AiRequestLogEntity
        {
            Id = Guid.NewGuid(),
            UserId = _owner,
            ClientRequestId = record.Current.RequestId,
            Module = "notes",
            Purpose = NoteDerivedPrompts.RecordPurpose,
            SourceObjectType = NoteDerivedPrompts.SourceObjectType,
            SourceObjectId = taskId.ToString("D"),
            Provider = "openai-compatible",
            Model = "derived-model",
            ModelProfileId = _generationModel.Id,
            ModelProfileName = _generationModel.Name,
            ModelRevision = _generationModel.Revision,
            ModelEndpoint = _generationModel.BaseUrl,
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = "succeeded",
            AttemptNumber = 1,
            MaxAttempts = 1,
            StartedAt = DateTimeOffset.UtcNow,
            FinishedAt = DateTimeOffset.UtcNow,
            ExecutionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            ResponseText = recoveredRecord,
            OutputHash = Hash(recoveredRecord),
            InputHash = inputHash,
            MetadataJson = dispatchedRecord.MetadataJson,
            RequestMessagesJson = dispatchedRecord.RequestMessagesJson
        };
        switch (synthesisCorruption)
        {
            case null:
                break;
            case "owner":
                receipt.UserId = Guid.NewGuid();
                break;
            case "delete":
                break;
            case "body":
                receipt.ResponseText = "## synthetic tampered recovered record body";
                break;
            case "request":
                receipt.ClientRequestId = Guid.NewGuid();
                break;
            case "purpose":
                receipt.Purpose = "note.derived.tampered";
                break;
            case "source":
                receipt.SourceObjectId = Guid.NewGuid().ToString("D");
                break;
            case "model":
                receipt.ModelProfileId = Guid.NewGuid();
                break;
            case "input":
                receipt.InputHash = Hash("tampered input");
                break;
            case "output":
                receipt.OutputHash = Hash("tampered output");
                break;
            case "result":
                receipt.ResponseText = "## synthetic tampered recovered record";
                receipt.OutputHash = Hash(receipt.ResponseText);
                break;
            default:
                throw new InvalidOperationException("unknown synthesis corruption " +
                    synthesisCorruption);
        }
        if (synthesisCorruption != "delete")
            db.AiRequestLogs.Add(receipt);
        var batchLog = await db.AiRequestLogs.SingleAsync(x => x.Id == batch.Current.LogId);
        if (corruption == "metadata") batchLog.MetadataJson = "{}";
        await db.SaveChangesAsync();
        await store.UpdateTaskAsync(_owner, taskId, current =>
        {
            var step = current.Steps.Single(x => x.Key == "record-synthesis");
            step.Current.Status = checkpointStatus;
            step.Current.LogId = receipt.Id;
            step.Current.ResultSha256 = Hash(recoveredRecord);
            if (corruption == "missing")
                current.Steps.Single(x => x.Key == batch.Key).Current.LogId = Guid.NewGuid();
            step.Current.ErrorCode = "synthetic_checkpoint_unknown";
            step.Current.ErrorMessage = "Synthetic recovered checkpoint";
        }, default);
    }

    private Task CorruptFirstAudioBatchAsync() => MutateFirstAudioBatchAsync("metadata");

    private async Task MutateFirstAudioBatchAsync(string corruption)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var log = await db.AiRequestLogs
            .Where(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.AudioBatchPurpose)
            .OrderBy(x => x.Id)
            .FirstAsync();
        if (corruption == "delete") db.AiRequestLogs.Remove(log);
        else if (corruption == "fingerprint")
        {
            var metadata = JsonNode.Parse(log.MetadataJson)!.AsObject();
            metadata["publishProbe"] = "changed";
            log.MetadataJson = metadata.ToJsonString();
        }
        else log.MetadataJson = "{}";
        await db.SaveChangesAsync();
    }

    private async Task MutateImageReceiptAsync(string corruption)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var log = await db.AiRequestLogs
            .Where(x => x.UserId == _owner &&
                (x.Purpose == NoteDerivedPrompts.VisionPurpose ||
                 x.Purpose == NoteDerivedPrompts.RecordPurpose))
            .OrderBy(x => x.Purpose == NoteDerivedPrompts.RecordPurpose ? 1 : 0)
            .FirstAsync();
        switch (corruption)
        {
            case "metadata":
            {
                var metadata = JsonNode.Parse(log.MetadataJson)!.AsObject();
                metadata.Remove("visionMaterialManifestHash");
                metadata.Remove("providerRequestImageManifestSha256");
                log.MetadataJson = metadata.ToJsonString();
                break;
            }
            case "delete":
                db.AiRequestLogs.Remove(log);
                break;
            case "purpose":
                log.Purpose = "note.derived.tampered";
                break;
            case "input":
                log.InputHash = Hash("tampered vision input");
                break;
            case "body":
                log.ResponseText = "视觉证据：被替换的正文。";
                break;
            default:
                throw new InvalidOperationException("unknown vision corruption " + corruption);
        }
        await db.SaveChangesAsync();
    }

    private async Task MutateRecordReceiptAsync(string corruption)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var log = await db.AiRequestLogs
            .SingleAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.RecordPurpose);
        switch (corruption)
        {
            case "owner":
                log.UserId = Guid.NewGuid();
                break;
            case "delete":
                db.AiRequestLogs.Remove(log);
                break;
            case "request":
                log.ClientRequestId = Guid.NewGuid();
                break;
            case "purpose":
                log.Purpose = "note.derived.tampered";
                break;
            case "source":
                log.SourceObjectId = Guid.NewGuid().ToString("D");
                break;
            case "model":
                log.ModelProfileId = Guid.NewGuid();
                break;
            case "input":
                log.InputHash = Hash("tampered input");
                break;
            case "body":
                log.ResponseText = "## tampered record body only\n\nOutput hash is unchanged.";
                break;
            case "output":
                log.OutputHash = Hash("tampered output");
                break;
            case "result":
                log.ResponseText = "## tampered record\n\nDifferent provider text.";
                log.OutputHash = Hash(log.ResponseText);
                break;
            case "fingerprint":
                log.RequestMessagesJson = " " + log.RequestMessagesJson + " ";
                break;
            default:
                throw new InvalidOperationException("unknown corruption " + corruption);
        }
        await db.SaveChangesAsync();
    }

    private async Task AssertNoDerivedVersionsAsync(Guid taskId)
    {
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, taskId, default);
        var record = await store.DescribeArtifactAsync(_owner,
            state.CompleteRecordArtifactId, default);
        var analysis = await store.DescribeArtifactAsync(_owner,
            state.IndependentAnalysisArtifactId, default);
        Assert.Empty(record.Versions);
        Assert.Empty(analysis.Versions);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static object Completion(int call, string content, string finishReason = "stop") => new
    {
        id = "synthetic-derived-" + call,
        @object = "chat.completion",
        created = 1780000000,
        model = "derived-model",
        choices = new[]
        {
            new { index = 0, finish_reason = finishReason,
                message = new { role = "assistant", content } }
        },
        usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
    };

    private static string PromptText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        return string.Join("\n", content.EnumerateArray()
            .Where(part => part.TryGetProperty("text", out _))
            .Select(part => part.GetProperty("text").GetString()));
    }

    private string RecordCompletion()
    {
        var text = new StringBuilder("## 完整记录\n\n全部 Markdown、ASR 与图片证据均已纳入。");
        lock (_audioBatchResults)
        {
            foreach (var batch in _audioBatchResults.OrderBy(x => x.Index))
                text.Append($"\n\n### 录音批次 {batch.Index}\n{batch.Text}");
        }
        return text.ToString();
    }

    private string StructuredRecordCompletion() => JsonSerializer.Serialize(new
    {
        title = "派生测试标题",
        tags = Array.Empty<string>(),
        summaryMarkdown = RecordCompletion(),
        recommendations = new[]
        {
            new
            {
                kind = "Task",
                title = "Review the source",
                description = (string?)null,
                priority = 5,
                due = (string?)null,
                start = (string?)null,
                end = (string?)null,
                timeZoneId = (string?)null,
                sourceReference = "Every source line must remain visible.",
                actionReference = "Every source line must remain visible."
            }
        }
    });

    private string StructuredSingleCallCompletion()
    {
        var recommendations = new[]
        {
            new
            {
                kind = "Task",
                title = "Review the source",
                description = (string?)null,
                priority = 5,
                due = (string?)null,
                start = (string?)null,
                end = (string?)null,
                timeZoneId = (string?)null,
                sourceReference = "Every source line must remain visible.",
                actionReference = "Every source line must remain visible."
            }
        };
        return JsonSerializer.Serialize(new
        {
            title = "派生测试标题",
            tags = Array.Empty<string>(),
            summaryMarkdown = RecordCompletion(),
            recommendations,
            overview = new
            {
                headline = "多模态概览",
                introduction = "概览覆盖同一份固定输入。",
                modules = new[]
                {
                    new
                    {
                        kind = "text",
                        title = "输入范围",
                        contentMarkdown = "照片、手写图与录音均已读取。"
                    }
                },
                recommendations
            }
        });
    }

    private static int AudioBatchNumber(string prompt)
    {
        const string marker = "（第 ";
        var start = prompt.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return 0;
        start += marker.Length;
        var end = prompt.IndexOf(" /", start, StringComparison.Ordinal);
        return end > start && int.TryParse(prompt[start..end], out var number) ? number : 0;
    }

    private static int TextBatchNumber(string prompt)
    {
        const string marker = "步骤：text-batch:";
        var start = prompt.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return 0;
        start += marker.Length;
        var end = prompt.IndexOf(" |", start, StringComparison.Ordinal);
        return end > start && int.TryParse(prompt[start..end], out var number) ? number : 0;
    }

    private static NoteDerivedFixture.Material WithDocumentMarkdown(
        NoteDerivedFixture.Material material, string markdown)
    {
        var note = JsonNode.Parse(material.Content[0])!.AsObject();
        var blocks = note["blocks"]!.AsArray();
        var markdownBlock = blocks.Single(block =>
            block?["kind"]?.GetValue<string>() == "markdown")!.AsObject();
        markdownBlock["text"] = markdown;
        var noteJson = note.ToJsonString();
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var markdownBytes = Encoding.UTF8.GetBytes(markdown);

        var input = JsonNode.Parse(material.Request.InputJson)!.AsObject();
        input["note"] = JsonNode.Parse(noteJson);
        var inputJson = input.ToJsonString();
        var manifest = JsonNode.Parse(material.Request.ManifestJson)!.AsObject();
        var files = manifest["files"]!.AsArray();
        var noteFile = files[0]!.AsObject();
        noteFile["sha256"] = NoteDerivedFixture.Digest(noteBytes);
        noteFile["sizeBytes"] = noteBytes.Length;
        var markdownFile = files[1]!.AsObject();
        markdownFile["sha256"] = NoteDerivedFixture.Digest(markdownBytes);
        markdownFile["sizeBytes"] = markdownBytes.Length;
        manifest["inputSha256"] = NoteDerivedFixture.Digest(Encoding.UTF8.GetBytes(inputJson));

        var content = material.Content.ToList();
        content[0] = noteBytes;
        content[1] = markdownBytes;
        return material with
        {
            Request = material.Request with
            {
                InputJson = inputJson,
                ManifestJson = manifest.ToJsonString()
            },
            Content = content,
            Markdown = markdown
        };
    }

    private static IReadOnlyList<byte[]> AudioPayloads(string body)
    {
        using var document = JsonDocument.Parse(body);
        var messages = document.RootElement.GetProperty("messages");
        var content = messages[messages.GetArrayLength() - 1].GetProperty("content");
        const string prefix = "data:audio/wav;base64,";
        var payloads = new List<byte[]>();
        foreach (var part in content.EnumerateArray())
        {
            if (part.GetProperty("type").GetString() != "input_audio") continue;
            var data = part.GetProperty("input_audio").GetProperty("data").GetString()!;
            var bytes = Convert.FromBase64String(data.StartsWith(prefix, StringComparison.Ordinal)
                ? data[prefix.Length..] : data);
            Assert.True(bytes.Length > 44, "Each audio part must contain a WAV header and PCM bytes");
            payloads.Add(bytes);
        }
        return payloads;
    }

    private static IEnumerable<string> ImageUrls(JsonElement root)
    {
        var messages = root.GetProperty("messages");
        foreach (var message in messages.EnumerateArray())
        {
            if (!message.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array) continue;
            foreach (var part in content.EnumerateArray())
            {
                if (part.TryGetProperty("image_url", out var image) &&
                    image.TryGetProperty("url", out var url) &&
                    url.GetString() is { } value)
                    yield return value;
            }
        }
    }

    private static string DataUrlPayload(string url)
    {
        var comma = url.IndexOf(',');
        Assert.True(comma > 0);
        return url[(comma + 1)..];
    }

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ApiResponse<T>>())!.Data!;
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        if (_provider is not null) await _provider.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
