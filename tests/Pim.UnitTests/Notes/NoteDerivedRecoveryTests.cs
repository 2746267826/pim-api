using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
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
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteDerivedRecoveryTests : IAsyncLifetime
{
    private const string AsrRoute = "/api/v1/native-notes/asr-tasks";
    private const string DerivedRoute = "/api/v1/native-notes/derived-tasks";
    private const string ArtifactRoute = "/api/v1/native-notes/derived-artifacts";
    private const string RecordMarker = "RECOVERY_RECORD_MARKER";
    private const string AnalysisMarker = "INDEPENDENT_ANALYSIS_MARKER";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-note-derived-recovery",
        Guid.NewGuid().ToString("N"));
    private readonly TaskCompletionSource<bool> _visionStarted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _visionRelease =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private WebApplicationFactory<Program> _factory = null!;
    private WebApplication _provider = null!;
    private HttpClient _client = null!;
    private Guid _owner;
    private AiModelDto _generationModel = null!;
    private AiModelDto _asrModel = null!;
    private NoteDerivedGenerationConsent _consent = null!;
    private AiAsrDestinationConsent _asrConsent = null!;
    private volatile bool _blockVision;
    private string _firstRecordOutcome = "succeeded";
    private int _audioCalls;
    private int _visionCalls;
    private int _recordCalls;
    private int _analysisCalls;
    private string? _lastRecordPrompt;
    private string? _lastAnalysisPrompt;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _provider = builder.Build();
        _provider.MapPost("/v1/chat/completions", async Task<IResult> (HttpRequest request) =>
        {
            using var document = await JsonDocument.ParseAsync(request.Body);
            var root = document.RootElement;
            var messages = root.GetProperty("messages");
            var content = messages[messages.GetArrayLength() - 1].GetProperty("content");
            var prompt = PromptText(content);
            if (prompt.Contains("overview 对象", StringComparison.Ordinal))
            {
                var call = Interlocked.Increment(ref _recordCalls);
                _lastRecordPrompt = prompt;
                if (call == 1 && _firstRecordOutcome == "failed")
                    return Results.Json(new
                    {
                        error = new { message = "Synthetic upstream failure", type = "server_error" }
                    }, statusCode: (int)HttpStatusCode.InternalServerError);
                if (call == 1 && _firstRecordOutcome == "incomplete")
                    return Results.Ok(Completion("PARTIAL_RECORD", "length"));
                return Results.Ok(Completion(JsonSerializer.Serialize(new
                {
                    title = "恢复测试记录",
                    tags = Array.Empty<string>(),
                    summaryMarkdown = $"## {RecordMarker}\n\nComplete source-backed record.",
                    recommendations = Array.Empty<object>(),
                    overview = new
                    {
                        headline = "恢复测试概览",
                        introduction = "完整记录与概览来自同一次多模态调用。",
                        modules = new[]
                        {
                            new
                            {
                                kind = "text",
                                title = "固定来源",
                                contentMarkdown = "完整固定来源已核对。"
                            }
                        },
                        recommendations = Array.Empty<object>()
                    }
                })));
            }
            if (content.ValueKind == JsonValueKind.Array &&
                content.EnumerateArray().Any(part => part.TryGetProperty("input_audio", out _)))
            {
                var call = Interlocked.Increment(ref _audioCalls);
                return Results.Ok(Completion($"ASR_SLICE_{call}"));
            }
            if (content.ValueKind == JsonValueKind.Array &&
                content.EnumerateArray().Any(part => part.TryGetProperty("image_url", out _)))
            {
                var call = Interlocked.Increment(ref _visionCalls);
                _visionStarted.TrySetResult(true);
                if (_blockVision) await _visionRelease.Task;
                return Results.Ok(Completion($"VISION_EVIDENCE_{call}"));
            }

            if (prompt.Contains(RecordMarker, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _analysisCalls);
                _lastAnalysisPrompt = prompt;
                return Results.Ok(Completion(JsonSerializer.Serialize(new
                {
                    headline = AnalysisMarker,
                    introduction = "独立概览已生成。",
                    modules = new[]
                    {
                        new
                        {
                            kind = "text",
                            title = "结论",
                            contentMarkdown = "独立概览已生成。"
                        }
                    },
                    recommendations = Array.Empty<object>()
                })));
            }

            var recordCall = Interlocked.Increment(ref _recordCalls);
            _lastRecordPrompt = prompt;
            if (recordCall == 1 && _firstRecordOutcome == "failed")
            {
                return Results.Json(new
                {
                    error = new { message = "Synthetic upstream failure", type = "server_error" }
                }, statusCode: (int)HttpStatusCode.InternalServerError);
            }
            if (recordCall == 1 && _firstRecordOutcome == "incomplete")
                return Results.Ok(Completion("PARTIAL_RECORD", "length"));
            return Results.Ok(Completion(JsonSerializer.Serialize(new
            {
                title = "恢复测试记录",
                tags = Array.Empty<string>(),
                summaryMarkdown = $"## {RecordMarker}\n\nComplete source-backed record.",
                recommendations = Array.Empty<object>()
            })));
        });
        await _provider.StartAsync();

        _factory = AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("derived-recovery"))
            .WithSyntheticAiInputCapabilities()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test")
                    .UseSetting("NativeNotes:StorageRoot", Path.Combine(_root, "materials"))
                    .UseSetting("ManagedStorage:Root", Path.Combine(_root, "binary"))
                    .UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys"));
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IAiModelInputCapabilityResolver>();
                    services.AddSingleton<IAiModelInputCapabilityResolver>(
                        new RecoveryImageEvidenceCapabilityResolver());
                });
            });
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-recovery-owner", "admin");
        _owner = session.UserId;
        _client = AuthRegistrationTestHost.Authed(_factory, session.AccessToken);

        _generationModel = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("Derived recovery text and vision",
                _provider.Urls.Single() + "/v1/", "derived-model", true,
                [AiModelCapability.Text, AiModelCapability.Vision], 30, 1024,
                "synthetic-derived-recovery-key")));
        _asrModel = await Data<AiModelDto>(await _client.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("Derived recovery ASR", _provider.Urls.Single() + "/v1/",
                "mimo-v2.5-asr", true, [AiModelCapability.Transcription], 30, 123,
                "synthetic-derived-recovery-asr-key", AsrPresetId: "mimo-asr")));
        var runtime = await Data<AiModelSettingsDto>(
            await _client.GetAsync("/api/v1/ai/model-settings"));
        _ = await Data<AiModelSettingsDto>(await _client.PutAsJsonAsync(
            "/api/v1/ai/model-settings", new SaveAiModelSettingsRequest(runtime.Revision, true,
                _generationModel.Id, _generationModel.Id, _asrModel.Id)));
        _consent = new(_generationModel.Id, _generationModel.Revision,
            _generationModel.BaseUrl, true);
        _asrConsent = new(_asrModel.Id, _asrModel.Revision,
            _asrModel.BaseUrl + "chat/completions", "mimo-asr", "1", true);
    }

    [Fact]
    public async Task StopDuringVisionKeepsSuccessfulReceiptAndRecoversOnlyCancelledDownstreamSteps()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await UploadAsync(material);
        var task = await StartDerivedAsync(material);
        _blockVision = true;

        var running = Task.Run(() => RunDerivedAsync(task.TaskId));
        await _visionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        HttpResponseMessage stopResponse;
        try
        {
            stopResponse = await _client.PostAsync($"{DerivedRoute}/{task.TaskId}/stop", null);
        }
        finally
        {
            _visionRelease.TrySetResult(true);
        }
        _ = await Data<NoteDerivedTaskDto>(stopResponse);
        await running;

        var stopped = await GetDerivedAsync(task.TaskId);
        Assert.True(stopped.StopRequested);
        Assert.True(stopped.Steps.All(x => x.Key is "record-synthesis" or "analysis-synthesis"
            ? x.Status == "Cancelled"
            : x.Status == "Succeeded"));
        Assert.Equal(1, _visionCalls);
        Assert.Equal(0, _recordCalls);
        Assert.Equal(0, _analysisCalls);
        Assert.Null(_lastRecordPrompt);
        Assert.Null(_lastAnalysisPrompt);
        await AssertNoVersionsAsync(stopped);
        Assert.False(stopped.Coverage.Complete, JsonSerializer.Serialize(stopped.Coverage));
        Assert.Contains(stopped.Issues, issue => issue.Code == "step_cancelled");

        var replay = await GetDerivedAsync(task.TaskId);
        Assert.Equal(stopped.Revision, replay.Revision);
        Assert.False(replay.Coverage.Complete);
        Assert.Equal(1, _visionCalls);

        var visionRetry = new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner,
            replay.Revision, ["image-batch:0001"], _consent, true);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(
            $"{DerivedRoute}/{task.TaskId}/retry", visionRetry)).StatusCode);
        Assert.Equal(1, _visionCalls);

        var retry = new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner, replay.Revision,
            ["record-synthesis", "analysis-synthesis"], _consent, true);
        var retried = await Data<NoteDerivedTaskDto>(await _client.PostAsJsonAsync(
            $"{DerivedRoute}/{task.TaskId}/retry", retry));
        Assert.False(retried.StopRequested);
        Assert.Equal(1, retried.Steps.Single(x => x.Key == "image-batch:0001").Attempts.Count);
        Assert.Equal(2, retried.Steps.Single(x => x.Key == "record-synthesis").Attempts.Count);
        Assert.Equal(2, retried.Steps.Single(x => x.Key == "analysis-synthesis").Attempts.Count);
        Assert.Equal(1, _visionCalls);
        Assert.Equal(0, _recordCalls);
        Assert.Equal(0, _analysisCalls);

        await RunDerivedAsync(task.TaskId);
        var completed = await GetDerivedAsync(task.TaskId);
        Assert.True(string.Equals("Succeeded", completed.Phase, StringComparison.Ordinal),
            JsonSerializer.Serialize(completed));
        Assert.True(completed.Coverage.Complete, JsonSerializer.Serialize(completed.Coverage));
        Assert.All(completed.Steps, step => Assert.Equal("Succeeded", step.Status));
        Assert.Equal(1, _visionCalls);
        Assert.Equal(1, _recordCalls);
        Assert.Equal(1, _analysisCalls);
        Assert.Contains(material.Markdown, _lastRecordPrompt, StringComparison.Ordinal);
        Assert.Contains(material.Markdown, _lastAnalysisPrompt, StringComparison.Ordinal);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.VisionPurpose &&
                x.SourceObjectId == task.TaskId.ToString("D")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecycleDuringVisionSettlesTheOriginalRequestBeforeManualContinuation(
        bool restoreWhileRunning)
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await UploadAsync(material);
        var task = await StartDerivedAsync(material);
        _blockVision = true;
        var running = RunDerivedAsync(task.TaskId);
        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var materials = services.GetRequiredService<NoteMaterialUploadStore>();
        var store = services.GetRequiredService<NoteDerivedStore>();
        var recycle = services.GetRequiredService<NativeNoteRecycleService>();
        var derived = services.GetRequiredService<NoteDerivedService>();
        NativeNoteDeletedItem deletion;
        try
        {
            await _visionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            deletion = await Data<NativeNoteDeletedItem>(await _client.DeleteAsync(
                $"/api/v1/native-notes/{material.NoteId}"));
            var stopping = await store.ReadTaskAsync(_owner, task.TaskId, default);
            Assert.True(stopping.StopRequested);
            Assert.Equal("Running", stopping.Steps.Single(x => x.Key == "image-batch:0001").Current.Status);
            Assert.All(stopping.Steps.Where(x => x.Key != "image-batch:0001"),
                step => Assert.Equal("Cancelled", step.Current.Status));
            if (restoreWhileRunning)
            {
                Assert.True((await recycle.RestoreAsync(_owner, material.NoteId, deletion.DeletedAt)).Changed);
                var error = await Assert.ThrowsAsync<DomainException>(() =>
                    derived.ResumeForOwnerAsync(_owner, task.TaskId, default));
                Assert.Equal(40901, error.ErrorCode);
            }
            else
            {
                var error = await Assert.ThrowsAsync<DomainException>(() =>
                    recycle.PurgeAsync(_owner, material.NoteId, deletion.DeletedAt));
                Assert.Equal(40901, error.ErrorCode);
                Assert.False(await materials.IsPurgeStartedAsync(_owner, material.NoteId));
            }
        }
        finally
        {
            _visionRelease.TrySetResult(true);
            await running.WaitAsync(TimeSpan.FromSeconds(15));
        }

        // Inspect the durable checkpoint before a read or manual resume can reconcile it.
        var settled = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.True(settled.StopRequested);
        var vision = settled.Steps.Single(x => x.Key == "image-batch:0001").Current;
        Assert.Equal("Succeeded", vision.Status);
        Assert.Equal(task.Steps.Single(x => x.Key == "image-batch:0001").Attempts[0].RequestId,
            vision.RequestId);
        Assert.NotNull(vision.LogId);
        var db = services.GetRequiredService<PimDbContext>();
        var log = await db.AiRequestLogs.AsNoTracking().SingleAsync(row => row.Id == vision.LogId);
        Assert.Equal("succeeded", log.Status);
        Assert.Equal("VISION_EVIDENCE_1", log.ResponseText);
        Assert.Equal(log.OutputHash, vision.ResultSha256);
        Assert.Equal(1, settled.Coverage.CompletedPhotos);
        Assert.Equal(1, settled.Coverage.CompletedInkPreviews);
        Assert.Equal(1, settled.Coverage.CompletedVisionBatches);
        Assert.False(settled.Coverage.Complete);
        var receipt = await Data<NoteDerivedTaskReceiptDto>(
            await _client.GetAsync($"{DerivedRoute}/{task.TaskId}/receipt"));
        var batch = Assert.Single(receipt.Batches);
        Assert.Equal("Consumed", batch.Status);
        Assert.Equal(2, batch.ActualImages);
        Assert.Equal(vision.LogId, batch.Binding?.AiCallLogId);
        Assert.DoesNotContain(receipt.Issues, issue => issue.Code == "material_unavailable");
        await AssertNoVersionsAsync(task);
        if (!restoreWhileRunning)
        {
            Assert.Equal("Recycled", await materials.GetMcpNoteStatusAsync(_owner, material.NoteId));
            await RunDerivedAsync(task.TaskId);
            Assert.Equal(settled.Revision, (await GetDerivedAsync(task.TaskId)).Revision);
            Assert.True((await recycle.RestoreAsync(_owner, material.NoteId, deletion.DeletedAt)).Changed);
        }

        await RunDerivedAsync(task.TaskId);
        Assert.True((await GetDerivedAsync(task.TaskId)).StopRequested);
        Assert.Equal((1, 0, 0), (_visionCalls, _recordCalls, _analysisCalls));
        await derived.ResumeForOwnerAsync(_owner, task.TaskId, default);
        await RunDerivedAsync(task.TaskId);
        var completed = await GetDerivedAsync(task.TaskId);
        Assert.Equal("Succeeded", completed.Phase);
        Assert.True(completed.Coverage.Complete, TaskJson(completed));
        Assert.Equal(vision.LogId, Assert.Single(completed.Steps.Single(x =>
            x.Key == "image-batch:0001").Attempts).LogId);
        Assert.Contains("VISION_EVIDENCE_1", _lastRecordPrompt, StringComparison.Ordinal);
        Assert.Equal((1, 1, 1), (_visionCalls, _recordCalls, _analysisCalls));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PurgeWaitsForTheStoppedTaskLeaseAndLateWorkersCannotRecreateTheNote(
        bool interruptedPurge)
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await UploadAsync(material);
        var task = await StartDerivedAsync(material);
        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var materials = services.GetRequiredService<NoteMaterialUploadStore>();
        var store = services.GetRequiredService<NoteDerivedStore>();
        var recycle = services.GetRequiredService<NativeNoteRecycleService>();
        var deletion = await recycle.SoftDeleteAsync(_owner, material.NoteId);
        var stopped = await store.ReadTaskAsync(_owner, task.TaskId, default);
        Assert.True(stopped.StopRequested);
        Assert.All(stopped.Steps, step => Assert.Equal("Cancelled", step.Current.Status));

        // No running model log can mask a missing lease check on an already stopped task.
        using (var runner = store.TryRunLease(_owner, task.TaskId))
        {
            Assert.NotNull(runner);
            var storeConflict = await Assert.ThrowsAsync<DomainException>(() =>
                store.DeleteNoteAsync(_owner, material.NoteId));
            Assert.Equal(40901, storeConflict.ErrorCode);
            var blocked = await Assert.ThrowsAsync<DomainException>(() =>
                recycle.PurgeAsync(_owner, material.NoteId, deletion.DeletedAt));
            Assert.Equal(40901, blocked.ErrorCode);
            Assert.False(await materials.IsPurgeStartedAsync(_owner, material.NoteId));
            Assert.Equal(2, (await store.ListArtifactsAsync(_owner, material.NoteId, default)).Count);
            Assert.Equal(material.NoteId,
                (await materials.GetForReadOnlyAsync(_owner, material.VersionId)).Upload.NoteId);
        }

        var folder = Path.Combine(_root, "materials", "derived", _owner.ToString("D"));
        var chain = Path.Combine(folder, "chains", $"{material.VersionId:D}.json");
        Assert.True(File.Exists(chain));
        if (interruptedPurge)
        {
            await materials.MarkPurgeStartedAsync(_owner, material.NoteId, deletion.DeletedAt);
            var rejected = await Assert.ThrowsAsync<DomainException>(() => store.UpdateResultAsync(
                _owner, task.TaskId, current => current.Steps.Single(step =>
                    step.Key == NoteDerivedPrompts.RecordKey).Current.ResultSha256 = "late", default));
            Assert.Equal(40901, rejected.ErrorCode);
            File.Delete(chain);
            await RunDerivedAsync(task.TaskId);
            Assert.False(File.Exists(chain));
            Assert.Equal(stopped.Revision, (await store.ReadTaskAsync(_owner, task.TaskId, default)).Revision);
        }

        var purged = await recycle.PurgeAsync(_owner, material.NoteId, deletion.DeletedAt);
        Assert.Equal(1, purged.DerivedTasks);
        Assert.Equal(1, purged.MaterialVersions);
        await RunDerivedAsync(task.TaskId);
        await services.GetRequiredService<NoteDerivedJob>().ReconcileAsync(_owner, task.TaskId, default);
        using var lateLease = store.TryRunLease(_owner, task.TaskId);
        Assert.Null(lateLease);
        var missingTask = await Assert.ThrowsAsync<DomainException>(() => store.UpdateResultAsync(
            _owner, task.TaskId, current => current.Steps.Single(step =>
                step.Key == NoteDerivedPrompts.RecordKey).Current.Status = "Succeeded", default));
        Assert.Equal(40401, missingTask.ErrorCode);
        Assert.Null(await store.TryReadInitialForVersionAsync(_owner, material.VersionId, default));
        Assert.Empty(await store.ListTasksAsync(_owner, material.NoteId, default));
        Assert.Empty(await store.ListArtifactsAsync(_owner, material.NoteId, default));
        var missing = await Assert.ThrowsAsync<DomainException>(() =>
            materials.GetForReadOnlyAsync(_owner, material.VersionId));
        Assert.Equal(40401, missing.ErrorCode);
        Assert.False(File.Exists(chain));
        Assert.False(File.Exists(Path.Combine(folder, "tasks", $"{task.TaskId:D}.json.running")));
        Assert.Equal((0, 0, 0), (_visionCalls, _recordCalls, _analysisCalls));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("incomplete")]
    public async Task TerminalOrUnknownRecordReceiptReplaysWithoutResendAndRetryAddsOnlyOneAttempt(
        string firstRecordOutcome)
    {
        _firstRecordOutcome = firstRecordOutcome;
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await UploadAsync(material);
        var task = await StartDerivedAsync(material);

        var failureLogger = new ListLogger<NoteDerivedJob>();
        await RunDerivedAsync(task.TaskId, failureLogger);
        var failed = await GetDerivedAsync(task.TaskId);
        var visionStep = failed.Steps.Single(x => x.Key == "image-batch:0001");
        Assert.True(visionStep.Status == "Succeeded", TaskJson(failed));
        var record = failed.Steps.Single(x => x.Key == "record-synthesis");
        var failedLogId = record.Attempts[^1].LogId;
        Assert.True(failedLogId is not null, TaskJson(failed));
        var expectedStatus = firstRecordOutcome == "failed" ? "Failed" : "Unknown";
        Assert.True(record.Status == expectedStatus, TaskJson(failed));
        var expectedError = firstRecordOutcome == "failed" ? "ai_call_failed" : "ai_outcome_unknown";
        Assert.True(record.Attempts[^1].ErrorCode == expectedError, TaskJson(failed));
        var failureLog = Assert.Single(failureLogger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains(expectedError, StringComparison.Ordinal));
        Assert.Contains(task.TaskId.ToString(), failureLog.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic upstream failure", failureLog.Message, StringComparison.Ordinal);
        Assert.True(failed.Steps.Single(x => x.Key == "analysis-synthesis").Status == "Cancelled",
            TaskJson(failed));
        Assert.Contains(material.Markdown, _lastRecordPrompt, StringComparison.Ordinal);

        var calls = (_visionCalls, _recordCalls, _analysisCalls);
        var revision = failed.Revision;
        await RunDerivedAsync(task.TaskId);
        _ = await GetDerivedAsync(task.TaskId);
        _ = await GetDerivedAsync(task.TaskId);
        await RunDerivedAsync(task.TaskId);
        Assert.Equal(calls, (_visionCalls, _recordCalls, _analysisCalls));
        Assert.Equal(revision, (await GetDerivedAsync(task.TaskId)).Revision);

        var withoutAck = new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner,
            revision, ["record-synthesis"], _consent, false);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(
            $"{DerivedRoute}/{task.TaskId}/retry", withoutAck)).StatusCode);

        var retry = new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner, revision,
            ["record-synthesis"], _consent, true);
        var retried = await Data<NoteDerivedTaskDto>(await _client.PostAsJsonAsync(
            $"{DerivedRoute}/{task.TaskId}/retry", retry));
        var retriedRecord = retried.Steps.Single(x => x.Key == "record-synthesis");
        Assert.Equal(2, retriedRecord.Attempts.Count);
        Assert.Equal(1, retried.Steps.Single(x => x.Key == "image-batch:0001").Attempts.Count);
        Assert.Equal(1, retried.Steps.Single(x => x.Key == "analysis-synthesis").Attempts.Count);
        Assert.Equal(calls, (_visionCalls, _recordCalls, _analysisCalls));

        await RunDerivedAsync(task.TaskId);
        var completedRecord = await GetDerivedAsync(task.TaskId);
        var completedRecordStep = completedRecord.Steps.Single(x => x.Key == "record-synthesis");
        Assert.True(completedRecordStep.Status == "Succeeded", TaskJson(completedRecord));
        Assert.NotEqual(failedLogId, completedRecordStep.Attempts[^1].LogId);
        Assert.Equal("Cancelled",
            completedRecord.Steps.Single(x => x.Key == "analysis-synthesis").Status);
        Assert.Equal(1, _visionCalls);
        Assert.Equal(2, _recordCalls);
        Assert.Equal(0, _analysisCalls);
        Assert.Contains(material.Markdown, _lastRecordPrompt, StringComparison.Ordinal);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            Assert.Equal(1, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.VisionPurpose &&
                x.SourceObjectId == task.TaskId.ToString("D")));
            Assert.Equal(2, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.RecordPurpose &&
                x.SourceObjectId == task.TaskId.ToString("D")));
            Assert.Equal(0, await db.AiRequestLogs.CountAsync(x => x.UserId == _owner &&
                x.Purpose == NoteDerivedPrompts.AnalysisPurpose &&
                x.SourceObjectId == task.TaskId.ToString("D")));
        }

        var stableCalls = (_visionCalls, _recordCalls, _analysisCalls);
        await RunDerivedAsync(task.TaskId);
        _ = await GetDerivedAsync(task.TaskId);
        Assert.Equal(stableCalls, (_visionCalls, _recordCalls, _analysisCalls));
    }

    [Theory]
    [InlineData("Unknown", false, false)]
    [InlineData("Unknown", true, false)]
    [InlineData("Running", true, true)]
    public async Task GetRecoversLostRecordCheckpointFromRealReceiptWithoutResendOrDuplicateCandidate(
        string checkpointStatus, bool recycleBeforeRead, bool receiptFirst)
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await UploadAsync(material);
        var task = await StartDerivedAsync(material);
        await RunDerivedAsync(task.TaskId);
        var completed = await GetDerivedAsync(task.TaskId);
        Assert.Equal("Succeeded", completed.Phase);

        Guid versionId;
        Guid damagedRevision;
        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
            var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
            var record = state.Steps.Single(x => x.Key == "record-synthesis");
            var artifact = await store.DescribeArtifactAsync(_owner, state.CompleteRecordArtifactId, default);
            versionId = Assert.Single(artifact.Versions, x => x.GenerationTaskId == task.TaskId).VersionId;
            var damaged = await store.UpdateTaskAsync(_owner, task.TaskId, current =>
            {
                var step = current.Steps.Single(x => x.Key == record.Key);
                step.Current.Status = checkpointStatus;
                step.Current.LogId = null;
                if (checkpointStatus == "Running")
                {
                    // A recycle between the real response and its first task-file write
                    // leaves only the send claim and the provider's durable receipt.
                    step.Current.ResultSha256 = null;
                }
                else
                {
                    step.Current.ErrorCode = "checkpoint_unknown";
                    step.Current.ErrorMessage = "Synthetic lost checkpoint";
                }
                current.Steps.Single(x => x.Key == "analysis-synthesis").Current.Status = "Queued";
            }, default);
            damagedRevision = damaged.Revision;
        }

        var versionPath = Assert.Single(Directory.GetFiles(_root, versionId.ToString("D") + ".json",
            SearchOption.AllDirectories));
        File.Delete(versionPath);
        if (recycleBeforeRead)
        {
            _ = await Data<NativeNoteDeletedItem>(await _client.DeleteAsync(
                $"/api/v1/native-notes/{material.NoteId}"));
            var stopped = await _factory.Services.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            Assert.Equal(checkpointStatus, stopped.Steps.Single(x => x.Key == "record-synthesis").Current.Status);
            damagedRevision = stopped.Revision;
        }
        var calls = (_visionCalls, _recordCalls, _analysisCalls);

        if (receiptFirst)
        {
            var receipt = await Data<NoteDerivedTaskReceiptDto>(
                await _client.GetAsync($"{DerivedRoute}/{task.TaskId}/receipt"));
            var record = receipt.Steps.Single(step => step.StepKey == "record-synthesis");
            Assert.Equal("Consumed", record.Status);
            Assert.True(record.Binding?.Verified);
        }
        var recovered = await GetDerivedAsync(task.TaskId);
        Assert.Equal("Succeeded", recovered.Steps.Single(x => x.Key == "record-synthesis").Status);
        Assert.Equal(recycleBeforeRead, recovered.StopRequested);
        var analysisStatus = recycleBeforeRead ? "Cancelled" : "Queued";
        Assert.Equal(analysisStatus, recovered.Steps.Single(x => x.Key == "analysis-synthesis").Status);
        Assert.NotEqual(damagedRevision, recovered.Revision);
        Assert.Equal(calls, (_visionCalls, _recordCalls, _analysisCalls));

        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
            var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
            var artifact = await store.DescribeArtifactAsync(_owner, state.CompleteRecordArtifactId, default);
            Assert.Single(artifact.Versions, x => x.VersionId == versionId);
        }

        var repeated = await GetDerivedAsync(task.TaskId);
        Assert.Equal(recovered.Revision, repeated.Revision);
        Assert.Equal(analysisStatus, repeated.Steps.Single(x => x.Key == "analysis-synthesis").Status);
        Assert.Equal(calls, (_visionCalls, _recordCalls, _analysisCalls));
        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
            var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
            var artifact = await store.DescribeArtifactAsync(_owner, state.CompleteRecordArtifactId, default);
            Assert.Single(artifact.Versions, x => x.VersionId == versionId);
        }
    }

    [Fact]
    public async Task RetryReconcilesActualVisionReceiptBeforeRejectingNewAttempt()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await UploadAsync(material);
        var task = await StartDerivedAsync(material);
        await RunDerivedAsync(task.TaskId);
        _ = await GetDerivedAsync(task.TaskId);

        Guid revision;
        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
            var damaged = await store.UpdateTaskAsync(_owner, task.TaskId, current =>
            {
                var vision = current.Steps.Single(x => x.Key == "image-batch:0001");
                vision.Current.Status = "Unknown";
                vision.Current.LogId = null;
                vision.Current.ErrorCode = "checkpoint_unknown";
                vision.Current.ErrorMessage = "Synthetic lost checkpoint";
                current.Steps.Single(x => x.Key == "record-synthesis").Current.Status = "Queued";
            }, default);
            revision = damaged.Revision;
        }
        var calls = (_visionCalls, _recordCalls, _analysisCalls);

        var retry = new RetryNoteDerivedTaskRequest(Guid.NewGuid(), _owner, revision,
            ["image-batch:0001"], _consent, true);
        var response = await _client.PostAsJsonAsync($"{DerivedRoute}/{task.TaskId}/retry", retry);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        var recovered = await GetDerivedAsync(task.TaskId);
        Assert.Equal("Succeeded", recovered.Steps.Single(x => x.Key == "image-batch:0001").Status);
        Assert.Equal(1, recovered.Steps.Single(x => x.Key == "image-batch:0001").Attempts.Count);
        Assert.Equal("Queued", recovered.Steps.Single(x => x.Key == "record-synthesis").Status);
        Assert.Equal(calls, (_visionCalls, _recordCalls, _analysisCalls));
    }

    [Theory]
    [InlineData("owner", false)]
    [InlineData("source", false)]
    [InlineData("request", false)]
    [InlineData("target", false)]
    [InlineData("source", true)]
    public async Task MismatchedReceiptCannotRecoverUnknownCheckpoint(string defect, bool recycle)
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await UploadAsync(material);
        var task = await StartDerivedAsync(material);
        await RunDerivedAsync(task.TaskId);
        _ = await GetDerivedAsync(task.TaskId);

        Guid requestId;
        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
            var damaged = await store.UpdateTaskAsync(_owner, task.TaskId, current =>
            {
                var record = current.Steps.Single(x => x.Key == "record-synthesis");
                record.Current.Status = "Unknown";
                record.Current.LogId = null;
                record.Current.ErrorCode = "checkpoint_unknown";
                record.Current.ErrorMessage = "Synthetic lost checkpoint";
            }, default);
            requestId = damaged.Steps.Single(x => x.Key == "record-synthesis").Current.RequestId;
        }

        var otherOwner = defect == "owner"
            ? await AuthRegistrationTestHost.SeedUserAsync(_factory, $"other-receipt-{Guid.NewGuid():N}")
            : (Guid?)null;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var receipt = await db.AiRequestLogs.SingleAsync(x =>
                x.UserId == _owner && x.ClientRequestId == requestId);
            switch (defect)
            {
                case "owner": receipt.UserId = otherOwner!.Value; break;
                case "source": receipt.SourceObjectId = Guid.NewGuid().ToString("D"); break;
                case "request": receipt.ClientRequestId = Guid.NewGuid(); break;
                case "target": receipt.ModelRevision = Guid.NewGuid(); break;
            }
            await db.SaveChangesAsync();
        }
        var calls = (_visionCalls, _recordCalls, _analysisCalls);

        var deletion = recycle
            ? await Data<NativeNoteDeletedItem>(await _client.DeleteAsync(
                $"/api/v1/native-notes/{material.NoteId}"))
            : null;
        var current = await GetDerivedAsync(task.TaskId);
        Assert.Equal("Unknown", current.Steps.Single(x => x.Key == "record-synthesis").Status);
        Assert.False(current.Coverage.Complete);
        var repeated = await GetDerivedAsync(task.TaskId);
        Assert.Equal(current.Revision, repeated.Revision);
        if (deletion is not null)
        {
            using var scope = _factory.Services.CreateScope();
            var services = scope.ServiceProvider;
            await services.GetRequiredService<NativeNoteRecycleService>()
                .RestoreAsync(_owner, material.NoteId, deletion.DeletedAt);
            var error = await Assert.ThrowsAsync<DomainException>(() =>
                services.GetRequiredService<NoteDerivedService>()
                    .ResumeForOwnerAsync(_owner, task.TaskId, default));
            Assert.Equal(40901, error.ErrorCode);
            await RunDerivedAsync(task.TaskId);
            Assert.True((await GetDerivedAsync(task.TaskId)).StopRequested);
        }
        Assert.Equal(calls, (_visionCalls, _recordCalls, _analysisCalls));
    }

    [Fact]
    public async Task OneHundredTwentyOneSecondWaveCreatesThreeAsrSlicesWithoutDuplicateCoverage()
    {
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 121);
        await UploadAsync(material);
        var asr = await Data<NoteAsrTaskDto>(await _client.PostAsJsonAsync(AsrRoute,
            new StartNoteAsrRequest(Guid.NewGuid(), _owner, material.VersionId,
                _asrConsent, "zh")));
        await RunAsrAsync(asr.TaskId);
        asr = await Data<NoteAsrTaskDto>(await _client.GetAsync($"{AsrRoute}/{asr.TaskId}"));
        Assert.Equal("Succeeded", asr.Phase);
        Assert.Equal(3, asr.TotalSegments);
        Assert.Equal(3, _audioCalls);

        var task = await StartDerivedAsync(material, asr.TaskId,
            NoteDerivedFixture.SyntheticCapabilities);
        Assert.Equal(task.Steps.Count, task.Steps.Select(x => x.Key).Distinct().Count());
        await RunDerivedAsync(task.TaskId);
        var completed = await GetDerivedAsync(task.TaskId);
        Assert.True(completed.Phase == "Succeeded", TaskJson(completed));
        Assert.True(completed.Coverage.Complete, JsonSerializer.Serialize(completed.Coverage));
        Assert.Equal(3, completed.Coverage.TranscriptSegments);
        Assert.Equal(3, completed.Coverage.CompletedTranscriptSegments);
        Assert.Equal(completed.Steps.Count, completed.Steps.Select(x => x.Key).Distinct().Count());
        Assert.Contains(material.Markdown, _lastRecordPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(completed.Steps, step =>
            step.Kind == NoteDerivedStepDisplayKind.AnalysisSynthesis);
        Assert.Single(completed.Steps, step =>
            step.Kind == NoteDerivedStepDisplayKind.RecordSynthesis);
        using (var planScope = _factory.Services.CreateScope())
        {
            var state = await planScope.ServiceProvider.GetRequiredService<NoteDerivedStore>()
                .ReadTaskAsync(_owner, task.TaskId, default);
            Assert.True(state.Plan.Steps.Single(step =>
                step.Key == NoteDerivedPrompts.RecordKey).SingleCall, TaskJson(completed));
        }
        Assert.Null(_lastAnalysisPrompt);
        Assert.Equal(3, CountOccurrences(_lastRecordPrompt!, "### ASR "));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var receipts = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.UserId == _owner && x.Purpose == "ai.asr-call")
            .ToListAsync();
        Assert.Equal(3, receipts.Count);
        Assert.Equal(3, receipts.Select(x => x.Id).Distinct().Count());
        foreach (var receipt in receipts)
            Assert.Equal(1, CountOccurrences(_lastRecordPrompt!, receipt.Id.ToString("D")));
        for (var segment = 0; segment < 3; segment++)
            Assert.Equal(1, CountOccurrences(_lastRecordPrompt!, $"asrSegment={segment} |"));
    }

    [Theory]
    [InlineData("missing-ink")]
    [InlineData("tampered-ink")]
    public async Task ActualVisionReceiptMustMatchEveryPlannedImageBeforeAnySynthesisIsSent(
        string defect)
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await UploadAsync(material);
        var task = await StartDerivedAsync(material);
        Guid requestId;
        IReadOnlyList<NoteDerivedImageInput> expected;
        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
            var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
            var vision = state.Steps.Single(x => x.Kind == NoteDerivedStepKind.ImageEvidence);
            requestId = vision.Current.RequestId;
            expected = vision.Images.OrderBy(x => x.Ordinal).ToArray();
            await store.UpdateTaskAsync(_owner, task.TaskId, current =>
                current.Steps.Single(x => x.Key == vision.Key).Current.Status = "Running",
                default);

            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var receipt = new AiRequestLogEntity
            {
                Id = Guid.NewGuid(),
                UserId = _owner,
                ClientRequestId = requestId,
                InputHash = NoteDerivedReceipts.VisionFingerprint(state, vision,
                    NoteDerivedPrompts.ImageEvidence(vision.Key, expected))!,
                Module = "notes",
                Purpose = NoteDerivedPrompts.VisionPurpose,
                SourceObjectType = NoteDerivedPrompts.SourceObjectType,
                SourceObjectId = task.TaskId.ToString("D"),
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
                ResponseText = "VISION_EVIDENCE_FROM_RECEIPT",
                MetadataJson = JsonSerializer.Serialize(new
                {
                    providerAttempted = true,
                    requestBodyCaptured = true,
                    responseBodyComplete = true,
                    imageInputsStored = true,
                    providerRequestBodyBytes = 4096,
                    providerRequestBodySha256 = NoteDerivedFixture.Digest([0xA1, 0xB2]),
                    visionMaterialManifestHash = NoteDerivedFixture.Digest([0xC3, 0xD4]),
                    providerRequestImageManifestSha256 = NoteDerivedFixture.Digest([0xC3, 0xD4])
                })
            };
            db.AiRequestLogs.Add(receipt);
            var rows = expected.Select((image, index) => new AiCallImageEntity
            {
                Id = Guid.NewGuid(),
                LogId = receipt.Id,
                Index = index,
                Name = NoteDerivedPrompts.ImageName(image),
                ContentType = image.ContentType,
                SizeBytes = image.SizeBytes,
                Sha256 = defect == "tampered-ink" && image.Kind == "InkPreview"
                    ? new string('0', 64)
                    : image.Sha256,
                ProviderKey = "synthetic-provider-key",
                ObjectKey = $"synthetic/{receipt.Id:D}/{index}"
            }).Where((_, index) => defect != "missing-ink" || index == 0).ToList();
            db.AiCallImages.AddRange(rows);
            await db.SaveChangesAsync();
        }

        await RunDerivedAsync(task.TaskId);
        var failed = await GetDerivedAsync(task.TaskId);
        Assert.Equal("Failed",
            failed.Steps.Single(x => x.Key == "image-batch:0001").Status);
        Assert.Equal("vision_evidence_missing",
            failed.Steps.Single(x => x.Key == "image-batch:0001").Attempts[^1].ErrorCode);
        Assert.Equal("Cancelled",
            failed.Steps.Single(x => x.Key == "record-synthesis").Status);
        Assert.Equal("Cancelled",
            failed.Steps.Single(x => x.Key == "analysis-synthesis").Status);
        Assert.False(failed.Coverage.Complete);
        Assert.Equal(0, _visionCalls);
        Assert.Equal(0, _recordCalls);
        Assert.Equal(0, _analysisCalls);
        Assert.Null(_lastRecordPrompt);
        Assert.Null(_lastAnalysisPrompt);
        await AssertNoVersionsAsync(failed);
    }

    [Fact]
    public async Task RepeatedStartAfterManualRevisionConvergesAndNeverMovesTheHumanHead()
    {
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        await UploadAsync(material);
        var firstTask = await StartDerivedAsync(material);
        await RunDerivedAsync(firstTask.TaskId);

        var artifacts = await Data<IReadOnlyList<NoteDerivedArtifactDto>>(
            await _client.GetAsync($"{ArtifactRoute}?noteId={material.NoteId:D}"));
        var record = artifacts.Single(x => x.Kind == NoteDerivedArtifactKind.CompleteRecord);
        var generated = Assert.Single(record.Versions);
        var selected = await Data<NoteDerivedArtifactDto>(await _client.PostAsJsonAsync(
            $"{ArtifactRoute}/{record.ArtifactId}/select",
            new SelectNoteDerivedVersionRequest(record.Revision, generated.VersionId)));
        Assert.Equal(generated.VersionId, selected.HeadVersionId);

        var manualId = Guid.NewGuid();
        var manual = await Data<NoteDerivedMutationDto>(await _client.PostAsJsonAsync(
            $"{ArtifactRoute}/{record.ArtifactId}/manual-revisions",
            new SaveNoteDerivedManualRevisionRequest(manualId, selected.Revision,
                selected.HeadVersionId, "## MANUAL_HEAD\n\nHuman edit remains selected.")));
        Assert.Equal(manualId, manual.Artifact.HeadVersionId);

        var secondTask = await StartDerivedAsync(material);
        Assert.Equal(firstTask.TaskId, secondTask.TaskId);
        await RunDerivedAsync(secondTask.TaskId);
        var after = await Data<NoteDerivedArtifactDto>(
            await _client.GetAsync($"{ArtifactRoute}/{record.ArtifactId}"));
        Assert.Equal(manualId, after.HeadVersionId);
        Assert.Equal(2, after.Versions.Count);
        Assert.Equal(manualId, Assert.Single(after.Versions, x => x.IsHead).VersionId);
    }

    private async Task UploadAsync(NoteDerivedFixture.Material material)
    {
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, _owner, material);
    }

    private async Task<NoteDerivedTaskDto> StartDerivedAsync(NoteDerivedFixture.Material material,
        Guid? asrTaskId = null, AiModelInputCapabilityDto? capabilities = null)
    {
        if (capabilities is not null)
        {
            using var scope = _factory.Services.CreateScope();
            var services = scope.ServiceProvider;
            var capabilityResolver = new FixedInputCapabilityResolver(capabilities);
            var service = new NoteDerivedService(
                services.GetRequiredService<NoteDerivedStore>(),
                services.GetRequiredService<NoteDerivedJob>(),
                services.GetRequiredService<NoteMaterialUploadStore>(),
                services.GetRequiredService<NoteAsrTaskStore>(),
                services.GetRequiredService<NoteAsrService>(),
                services.GetRequiredService<NoteDerivedSnapshotBuilder>(),
                services.GetRequiredService<PimDbContext>(),
                services.GetRequiredService<ICurrentUserService>(),
                services.GetRequiredService<ISecretProtector>(),
                services.GetRequiredService<IConfiguration>(),
                Options.Create(new NoteDerivedAudioContextOptions()),
                capabilityResolver,
                services.GetRequiredService<ILogger<NoteDerivedService>>());
            return await service.StartForOwnerAsync(_owner,
                new StartNoteDerivedTaskRequest(Guid.NewGuid(), _owner, material.VersionId,
                    asrTaskId, _consent),
                waitForAsr: false, allowIncompleteAsr: false, default);
        }

        return await Data<NoteDerivedTaskDto>(await _client.PostAsJsonAsync(DerivedRoute,
            new StartNoteDerivedTaskRequest(Guid.NewGuid(), _owner, material.VersionId,
                asrTaskId, _consent)));
    }

    private async Task<NoteDerivedTaskDto> GetDerivedAsync(Guid taskId) =>
        await Data<NoteDerivedTaskDto>(await _client.GetAsync($"{DerivedRoute}/{taskId}"));

    private async Task RunAsrAsync(Guid taskId)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<NoteAsrJob>().RunAsync(_owner, taskId, default);
    }

    private async Task RunDerivedAsync(Guid taskId, ILogger<NoteDerivedJob>? logger = null)
    {
        using var scope = _factory.Services.CreateScope();
        var job = new NoteDerivedJob(
            scope.ServiceProvider.GetRequiredService<NoteDerivedStore>(),
            scope.ServiceProvider.GetRequiredService<NoteMaterialUploadStore>(),
            scope.ServiceProvider.GetRequiredService<NoteAsrTaskStore>(),
            scope.ServiceProvider.GetRequiredService<NoteDerivedSnapshotBuilder>(),
            scope.ServiceProvider.GetRequiredService<PimDbContext>(),
            scope.ServiceProvider.GetRequiredService<AiTextCallService>(),
            Options.Create(new NoteDerivedAudioContextOptions()),
            logger ?? NullLogger<NoteDerivedJob>.Instance);
        await job.RunAsync(_owner, taskId, default);
    }

    private sealed class RecoveryImageEvidenceCapabilityResolver
        : IAiModelInputCapabilityResolver
    {
        public AiModelInputCapabilityDto Describe(AiModelProfileEntity profile) =>
            NoteDerivedFixture.SyntheticCapabilities with
            {
                ProviderRequestBodyMaxBytes =
                    NoteDerivedFixture.SyntheticImageEvidenceProviderRequestBodyBudgetBytes,
                EffectiveOutputTokens = 4_096,
                ContextWindowTokens = NoteDerivedFixture.SyntheticImageEvidenceContextWindowTokens
            };
    }

    private sealed class FixedInputCapabilityResolver(AiModelInputCapabilityDto capabilities)
        : IAiModelInputCapabilityResolver
    {
        public AiModelInputCapabilityDto Describe(AiModelProfileEntity profile) => capabilities;
    }

    private async Task AssertNoVersionsAsync(NoteDerivedTaskDto task)
    {
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<NoteDerivedStore>();
        var state = await store.ReadTaskAsync(_owner, task.TaskId, default);
        var record = await store.DescribeArtifactAsync(_owner,
            state.CompleteRecordArtifactId, default);
        var analysis = await store.DescribeArtifactAsync(_owner,
            state.IndependentAnalysisArtifactId, default);
        Assert.Empty(record.Versions);
        Assert.Empty(analysis.Versions);
    }

    private static object Completion(string content, string finishReason = "stop") => new
    {
        id = "synthetic-derived-recovery-" + Guid.NewGuid().ToString("N"),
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

    private static int CountOccurrences(string value, string pattern)
    {
        var count = 0;
        var offset = 0;
        while ((offset = value.IndexOf(pattern, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += pattern.Length;
        }
        return count;
    }

    private static string TaskJson(NoteDerivedTaskDto task) =>
        JsonSerializer.Serialize(task, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ApiResponse<T>>())!.Data!;
    }

    public async Task DisposeAsync()
    {
        _visionRelease.TrySetResult(true);
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        if (_provider is not null) await _provider.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
