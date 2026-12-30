using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Secrets;
using Xunit;

namespace Pim.UnitTests.Notes;

/// <summary>Synthetic PostgreSQL/HTTP only: no paid request, credential, or real audio.</summary>
[Collection("NoteAsrBatchSyntheticPg")]
public sealed class NoteAsrBatchPersistenceTests
{
    private static readonly Uri Origin = new("https://batch-api-cn.xiaomimimo.com/v1/");
    // PIM_ASR516_PG remains the dedicated local/reviewer switch. CI provisions the same
    // disposable PostgreSQL through PIM_TEST_CONN, so the Batch suite must run there rather
    // than disappearing as skipped evidence. Both point at throwaway databases only.
    private static string? ConnectionString =>
        Environment.GetEnvironmentVariable("PIM_ASR516_PG") ??
        Environment.GetEnvironmentVariable("PIM_TEST_CONN");

    [SkippableFact]
    public async Task Input_is_bounded_and_custom_ids_cannot_escape_attempt_segments()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("must not send"));

        await AssertRejected(JsonlBytes(seed, "seg-0", "seg-99"), null, 40301);
        await AssertRejected(JsonlBytes(seed, "seg-0"), null, 40901);
        await AssertRejected(JsonlBytes(seed, "seg-0", "seg-0"), null, 40001);
        await AssertRejected(Encoding.UTF8.GetBytes("{\n"), null, 40001);
        await AssertRejected([0xff, 0x0a], null, 40001);
        await AssertRejected(Encoding.UTF8.GetBytes(BatchLine("seg-0", seed, model: "other-model") + "\n" +
                                                     BatchLine("seg-1", seed) + "\n"), null, 40001);
        await AssertRejected(Encoding.UTF8.GetBytes(BatchLine("seg-0", seed, includeAudio: false) + "\n" +
                                                     BatchLine("seg-1", seed) + "\n"), null, 40001);
        await AssertRejected(Encoding.UTF8.GetBytes(
            "{\"custom_id\":\"seg-0\",\"method\":\"POST\",\"url\":\"/v1/chat/completions\",\"body\":{}}\n" +
            BatchLine("seg-1", seed) + "\n"), null, 40001);
        var valid = JsonlBytes(seed, "seg-0", "seg-1");
        await AssertRejected(valid, valid.Length + 1L, 40001);
        await AssertRejected(valid, MimoBatchDefaults.MaxJsonlBytes + 1L, 41301);

        await using var db = NewDb(seed.Owner);
        Assert.Equal(0, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == seed.Owner));
        Assert.Empty(factory.Requests);
        await CleanupAsync(seed.Owner);

        async Task AssertRejected(byte[] bytes, long? declaredLength, int expectedCode)
        {
            await using var db = NewDb(seed.Owner);
            var service = NewService(db, seed.Owner, factory);
            var error = await Assert.ThrowsAsync<DomainException>(() => StartAsync(
                service, seed, bytes, declaredLength));
            Assert.Equal(expectedCode, error.ErrorCode);
        }
    }

    [SkippableFact]
    public async Task Route_consent_drift_at_batch_freeze_creates_no_job_or_provider_call()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((_, _) =>
            throw new InvalidOperationException("must not send"));

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            service.BeforeFreezeForTests = async ct =>
            {
                await using var driftDb = NewDb(seed.Owner);
                var config = await driftDb.NoteAsrRouteConfigs.SingleAsync(x =>
                    x.OwnerId == seed.Owner, ct);
                config.ConsentVersion = "consent-2";
                await driftDb.SaveChangesAsync(ct);
            };
            var error = await Assert.ThrowsAsync<DomainException>(() => StartAsync(service, seed));
            Assert.Equal(40901, error.ErrorCode);
        }

        Assert.Empty(factory.Requests);
        await using (var check = NewDb(seed.Owner))
        {
            Assert.Equal(0, await check.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == seed.Owner));
            Assert.Equal(0, await check.NoteAsrLeases.CountAsync(x => x.OwnerId == seed.Owner));
            var attempt = await check.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == seed.AttemptId);
            Assert.Equal("Queued", attempt.State);
        }
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Route_consent_drift_before_batch_upload_never_uploads_or_creates()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((_, _) =>
            throw new InvalidOperationException("must not send"));
        NoteAsrBatchJobDto job;

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            service.BeforeUploadForTests = async ct =>
            {
                await using var driftDb = NewDb(seed.Owner);
                var config = await driftDb.NoteAsrRouteConfigs.SingleAsync(x =>
                    x.OwnerId == seed.Owner, ct);
                config.ConsentVersion = "consent-2";
                await driftDb.SaveChangesAsync(ct);
            };
            job = await StartAsync(service, seed);
        }

        Assert.Equal("Failed", job.Status);
        Assert.Equal("batch_route_consent_drift", job.LastErrorCode);
        Assert.Null(job.BatchId);
        Assert.Null(job.InputFileId);
        Assert.Empty(factory.Requests);
        await AssertBatchAttemptRevokedAsync(seed, expectUpload: false);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Cancellation_after_freeze_before_provider_upload_persists_failed_and_releases_parent_lease()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var connectionId = await ConfigureDispatchAsync(seed);
        var scheduler = NewScheduler(seed.Owner);
        var factory = new SyntheticFactory((_, _) =>
            throw new InvalidOperationException("provider must not be reached after pre-upload cancellation"));
        using var caller = new CancellationTokenSource();
        NoteAsrBatchJobDto job;

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, dispatchScheduler: scheduler);
            service.BeforeProviderAudioForTests = async _ =>
            {
                var jobId = await db.NoteAsrBatchJobs.AsNoTracking()
                    .Where(x => x.OwnerId == seed.Owner).Select(x => x.Id).SingleAsync();
                await scheduler.AcquireAsync(connectionId, null, $"note-asr-batch:{jobId:N}",
                    "native-note-asr-batch", AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2),
                    holdUntilReleased: true);
                caller.Cancel();
                throw new OperationCanceledException(caller.Token);
            };
            job = await StartAsync(service, seed, ct: caller.Token);
        }

        Assert.Equal("Failed", job.Status);
        Assert.Equal("batch_pre_upload_cancelled", job.LastErrorCode);
        Assert.Null(job.InputFileId);
        Assert.Null(job.BatchId);
        Assert.Empty(factory.Requests);

        await using var read = NewDb(seed.Owner);
        var dispatch = await read.AiProviderDispatchLeases.AsNoTracking()
            .SingleAsync(x => x.RequestKey == $"note-asr-batch:{job.Id:N}");
        Assert.Equal(connectionId, dispatch.ConnectionId);
        Assert.Equal("released", dispatch.Status);
        Assert.NotEqual("unknown", dispatch.Status);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Route_consent_drift_after_create_gate_check_never_creates_paid_batch()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post &&
                request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            throw new InvalidOperationException("must not create a provider batch");
        });
        NoteAsrBatchJobDto job;

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            service.AfterCreateGateForTests = async ct =>
            {
                await using var driftDb = NewDb(seed.Owner);
                var config = await driftDb.NoteAsrRouteConfigs.SingleAsync(x =>
                    x.OwnerId == seed.Owner, ct);
                config.ConsentVersion = "consent-2";
                await driftDb.SaveChangesAsync(ct);
            };
            job = await StartAsync(service, seed);
        }

        Assert.Equal("Failed", job.Status);
        Assert.Equal("batch_route_consent_drift", job.LastErrorCode);
        Assert.Null(job.BatchId);
        Assert.Equal("file-in-1", job.InputFileId);
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(0, factory.CreateCalls);
        await AssertBatchAttemptRevokedAsync(seed, expectUpload: true);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Route_consent_drift_while_waiting_for_batch_capacity_never_uploads()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var connectionId = await ConfigureDispatchAsync(seed);
        var scheduler = NewScheduler(seed.Owner);
        var occupied = await scheduler.AcquireAsync(connectionId, null, "route-drift-capacity-holder",
            "native-note-asr-batch-test-holder", AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2),
            holdUntilReleased: true);
        var factory = new SyntheticFactory((_, _) =>
            throw new InvalidOperationException("Provider must not be called after route consent changes"));

        try
        {
            await using var db = NewDb(seed.Owner);
            var service = NewService(db, seed.Owner, factory, dispatchScheduler: scheduler);
            var start = StartAsync(service, seed);
            Guid? batchJobId = null;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            var queued = false;
            while (DateTimeOffset.UtcNow < deadline)
            {
                await using var observe = NewDb(seed.Owner);
                batchJobId = await observe.NoteAsrBatchJobs.AsNoTracking()
                    .Where(x => x.OwnerId == seed.Owner && x.TaskId == seed.TaskId)
                    .Select(x => (Guid?)x.Id).SingleOrDefaultAsync();
                queued = batchJobId is { } jobId && await observe.AiProviderDispatchLeases.AsNoTracking().AnyAsync(x =>
                    x.ConnectionId == connectionId && x.RequestKey == $"note-asr-batch:{jobId:N}" &&
                    x.Status == "queued");
                if (queued) break;
                await Task.Delay(20);
            }
            Assert.True(queued, "Batch request did not reach the capacity queue");

            await using (var driftDb = NewDb(seed.Owner))
            {
                var config = await driftDb.NoteAsrRouteConfigs.SingleAsync(x => x.OwnerId == seed.Owner);
                config.ConsentVersion = "consent-after-queue";
                await driftDb.SaveChangesAsync();
            }
            await scheduler.ReleaseAsync(occupied);
            var job = await start;

            Assert.Equal("Failed", job.Status);
            Assert.Equal("batch_route_consent_drift", job.LastErrorCode);
            Assert.Null(job.InputFileId);
            Assert.Equal(0, factory.UploadCalls);
            Assert.Equal(0, factory.CreateCalls);
            await AssertBatchAttemptRevokedAsync(seed, expectUpload: false);
        }
        finally
        {
            await scheduler.ReleaseAsync(occupied);
            await CleanupAsync(seed.Owner);
        }
    }

    [SkippableFact]
    public async Task Stop_before_final_create_gate_prevents_provider_create()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            throw new InvalidOperationException("Provider create must be stopped before dispatch");
        });

        try
        {
            await using var submitDb = NewDb(seed.Owner);
            var service = NewService(submitDb, seed.Owner, factory);
            service.BeforeCreateForTests = async token =>
            {
                await using var stopDb = NewDb(seed.Owner);
                await RealNoteAsr(stopDb, seed.Owner).StopForOwnerAsync(
                    seed.Owner, seed.TaskId, token);
            };

            var job = await StartAsync(service, seed);
            Assert.Equal("Failed", job.Status);
            Assert.Equal("batch_stop_requested", job.LastErrorCode);
            Assert.Equal("file-in-1", job.InputFileId);
            Assert.Equal(1, factory.UploadCalls);
            Assert.Equal(0, factory.CreateCalls);
            await using var verify = NewDb(seed.Owner);
            var attempt = await verify.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == seed.AttemptId);
            Assert.True(attempt.StopRequested);
            Assert.Equal("Failed", attempt.State);
        }
        finally { await CleanupAsync(seed.Owner); }
    }

    private static async Task AssertBatchAttemptRevokedAsync(Seeded seed, bool expectUpload)
    {
        await using var check = NewDb(seed.Owner);
        var attempt = await check.NoteAsrAttempts.AsNoTracking()
            .SingleAsync(x => x.Id == seed.AttemptId);
        Assert.Equal("Failed", attempt.State);
        Assert.True(attempt.StopRequested);
        Assert.Equal("route_consent_drift", attempt.LastErrorCode);
        var job = await check.NoteAsrBatchJobs.AsNoTracking()
            .SingleAsync(x => x.OwnerId == seed.Owner && x.AttemptId == seed.AttemptId);
        Assert.Equal("Failed", job.Status);
        Assert.Null(job.BatchId);
        Assert.Equal(expectUpload ? "file-in-1" : null, job.InputFileId);
        Assert.False(await check.AiRequestLogs.AnyAsync(x => x.UserId == seed.Owner));
        var task = await Tasks(seed.Owner).ReadAsync(seed.Owner, seed.TaskId,
            CancellationToken.None);
        Assert.True(task.StopRequested);
        Assert.All(task.Steps, step => Assert.Equal("Blocked", step.Current.Status));
    }

    [SkippableFact]
    public async Task Batch_jsonl_uses_the_frozen_profile_output_limit()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        const int configuredMaxOutputTokens = 4096;
        var seed = await SeedAsync(configuredMaxOutputTokens);
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-profile-tokens"));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        var mismatched = Encoding.UTF8.GetBytes(
            string.Join('\n', Enumerable.Range(0, seed.ExpectedSegments)
                .Select(index => BatchLine($"seg-{index}", seed, maxCompletionTokens: 8192))) + "\n");

        await using (var db = NewDb(seed.Owner))
        {
            var error = await Assert.ThrowsAsync<DomainException>(() =>
                StartAsync(NewService(db, seed.Owner, factory), seed, mismatched));
            Assert.Equal(40001, error.ErrorCode);
        }
        Assert.Empty(factory.Requests);
        await using (var db = NewDb(seed.Owner))
            Assert.Equal(0, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == seed.Owner));

        await using (var db = NewDb(seed.Owner))
        {
            var job = await StartAsync(NewService(db, seed.Owner, factory), seed);
            Assert.Equal("Validating", job.Status);
            Assert.Equal("file-in-1", job.InputFileId);
        }
        Assert.Equal(configuredMaxOutputTokens, seed.MaxOutputTokens);
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(1, factory.CreateCalls);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Jsonl_audio_must_match_the_immutable_material_plan_and_frozen_prompt()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("must not send"));
        var replaced = Encoding.UTF8.GetBytes(
            BatchLine("seg-0", seed, audioOverride: seed.AudioSlices[1]) + "\n" +
            BatchLine("seg-1", seed) + "\n");
        var invalidBase64 = Encoding.UTF8.GetBytes(
            BatchLine("seg-0", seed, dataUrlOverride: "data:audio/wav;base64,%%%%") + "\n" +
            BatchLine("seg-1", seed) + "\n");
        var wrongPrompt = Encoding.UTF8.GetBytes(
            BatchLine("seg-0", seed, promptOverride: "分析并总结这段录音") + "\n" +
            BatchLine("seg-1", seed) + "\n");
        var wrongFormat = Encoding.UTF8.GetBytes(
            BatchLine("seg-0", seed, formatOverride: "mp3",
                dataUrlOverride: MimoAudioFormats.DataUrl("mp3", seed.AudioSlices[0])) + "\n" +
            BatchLine("seg-1", seed) + "\n");
        var wrongSignatureAudio = seed.AudioSlices[0].ToArray();
        wrongSignatureAudio[0] ^= 1;
        var wrongSignature = Encoding.UTF8.GetBytes(
            BatchLine("seg-0", seed, audioOverride: wrongSignatureAudio) + "\n" +
            BatchLine("seg-1", seed) + "\n");
        var extraBodyField = Encoding.UTF8.GetBytes(
            BatchLine("seg-0", seed).Replace("\"stream\":false", "\"stream\":false,\"metadata\":{}",
                StringComparison.Ordinal) + "\n" + BatchLine("seg-1", seed) + "\n");

        await AssertRejected(replaced, 40301);
        await AssertRejected(invalidBase64, 40001);
        await AssertRejected(wrongPrompt, 40001);
        await AssertRejected(wrongFormat, 40001);
        await AssertRejected(wrongSignature, 40301);
        await AssertRejected(extraBodyField, 40001);
        await AssertRejected(JsonlBytes(seed, "seg-0", "seg-1", "seg-2"), 40301);

        await UpdateAttemptAsync(seed, attempt => attempt.VersionId = Guid.NewGuid());
        await AssertRejected(JsonlBytes(seed, "seg-0", "seg-1"), 40401);
        Assert.Empty(factory.Requests);
        await CleanupAsync(seed.Owner);

        async Task AssertRejected(byte[] bytes, int expectedCode)
        {
            await using var db = NewDb(seed.Owner);
            var error = await Assert.ThrowsAsync<DomainException>(() => StartAsync(
                NewService(db, seed.Owner, factory), seed, bytes));
            Assert.Equal(expectedCode, error.ErrorCode);
        }
    }

    [SkippableFact]
    public async Task Frozen_prompt_template_and_rendered_hashes_must_be_exact()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("must not send"));

        await AssertRejected(attempt => attempt.PromptTemplate = "", 40901);
        await AssertRejected(attempt => attempt.PromptRendered = "", 40901);
        await AssertRejected(attempt => attempt.PromptTemplateSha256 = new string('0', 64), 40901);
        await AssertRejected(attempt => attempt.PromptTemplateRevision = "asr-prompt-v1:0000000000000000", 40901);
        await AssertRejected(attempt => attempt.PromptSha256 = new string('0', 64), 40901);
        await AssertRejected(attempt => attempt.PromptRevision = "asr-prompt-v1:0000000000000000", 40901);
        await AssertRejected(attempt => attempt.PromptRendered += "\n分析并总结", 40901);

        Assert.Empty(factory.Requests);
        await CleanupAsync(seed.Owner);

        async Task AssertRejected(Action<NoteAsrAttemptEntity> mutate, int expectedCode)
        {
            await UpdateAttemptAsync(seed, mutate);
            await using var db = NewDb(seed.Owner);
            var error = await Assert.ThrowsAsync<DomainException>(() => StartAsync(
                NewService(db, seed.Owner, factory), seed));
            Assert.Equal(expectedCode, error.ErrorCode);
            await RestorePromptAsync(seed);
        }
    }

    [SkippableFact]
    public async Task Cross_owner_task_consent_and_state_bindings_are_rejected_before_network()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        // Seed order matters: SeedAsync prunes rows owned by anyone else, so the owner under
        // test must be seeded last or its attempt/task rows would be removed.
        var other = await SeedAsync();
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("must not send"));

        await using (var db = NewDb(other.Owner))
        {
            var service = NewService(db, other.Owner, factory);
            var error = await Assert.ThrowsAsync<DomainException>(() => StartAsync(service, seed));
            Assert.Equal(40401, error.ErrorCode);
        }
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var wrongTask = await Assert.ThrowsAsync<DomainException>(() => StartAsync(service, seed,
                taskId: Guid.NewGuid()));
            Assert.Equal(40901, wrongTask.ErrorCode);
            var wrongConsent = await Assert.ThrowsAsync<DomainException>(() => StartAsync(service, seed,
                consentRef: "other-consent"));
            Assert.Equal(40901, wrongConsent.ErrorCode);
        }

        await UpdateAttemptAsync(seed, attempt => attempt.State = "Leased");
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var staleState = await Assert.ThrowsAsync<DomainException>(() => StartAsync(service, seed));
            Assert.Equal(40901, staleState.ErrorCode);
        }

        Assert.Empty(factory.Requests);
        await CleanupAsync(seed.Owner);
        await CleanupAsync(other.Owner);
    }

    [SkippableFact]
    public async Task Disabled_capability_gate_blocks_every_submission_entry_before_any_mutation()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var routeConfig = await AddRouteConfigAsync(seed.Owner, seed.ProfileId, "route-consent-1");
        var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("must not send"));

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, allowBatch: false);
            await using var stream = new MemoryStream(JsonlBytes(seed, "seg-0", "seg-1"), writable: false);
            var multipart = await Assert.ThrowsAsync<DomainException>(() => service.StartAsync(
                new StartNoteAsrBatchRequest(seed.TaskId, seed.AttemptId, seed.ProfileId, "consent-1",
                    true), stream, stream.Length, "input.jsonl", CancellationToken.None));
            Assert.Equal(40901, multipart.ErrorCode);

            var sourceRevision = (await Tasks(seed.Owner)
                .ReadAsync(seed.Owner, seed.TaskId, CancellationToken.None)).Revision;
            var fromTask = await Assert.ThrowsAsync<DomainException>(() => service.StartFromTaskAsync(
                new StartNoteAsrBatchFromTaskRequest(Guid.NewGuid(), seed.TaskId, sourceRevision, seed.Owner,
                    new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                        routeConfig.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                    new NoteAsrBatchTarget(seed.ProfileId, seed.ProfileRevision, "consent-1", true, true),
                    new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "gate closed")),
                CancellationToken.None));
            Assert.Equal(40901, fromTask.ErrorCode);

            var retry = await Assert.ThrowsAsync<DomainException>(() => service.RetryFailedItemsAsync(
                new RetryFailedNoteAsrBatchRequest(Guid.NewGuid(), Guid.NewGuid(), seed.Owner,
                    new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                        routeConfig.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                    new NoteAsrBatchTarget(seed.ProfileId, seed.ProfileRevision, "consent-1", true, true),
                    new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Quality, "gate closed")),
                CancellationToken.None));
            Assert.Equal(40901, retry.ErrorCode);
        }

        Assert.Empty(factory.Requests);
        await using (var db = NewDb(seed.Owner))
        {
            Assert.Equal(0, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == seed.Owner));
            Assert.Equal(1, await db.NoteAsrAttempts.CountAsync(x => x.OwnerId == seed.Owner));
            Assert.Equal(1, Tasks(seed.Owner).Enumerate(seed.Owner).Count());
        }
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Batch_scope_confirmation_must_be_frozen_in_the_request_and_task_route()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("must not send"));

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var error = await Assert.ThrowsAsync<DomainException>(() => StartAsync(
                service, seed, batchScopeConfirmed: false));
            Assert.Equal(40001, error.ErrorCode);
        }

        var tasks = Tasks(seed.Owner);
        await tasks.UpdateAsync(seed.Owner, seed.TaskId, current =>
        {
            current.Request = current.Request with
            {
                Route = current.Request.Route! with { BatchScopeConfirmed = false }
            };
        }, CancellationToken.None);
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var error = await Assert.ThrowsAsync<DomainException>(() => StartAsync(service, seed));
            Assert.Equal(40901, error.ErrorCode);
        }

        Assert.Empty(factory.Requests);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Missing_provider_connection_fails_closed_before_batch_upload()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        await UpdateProfileAsync(seed, profile => profile.ProviderConnectionId = null);
        var factory = new SyntheticFactory((_, _) =>
            throw new InvalidOperationException("provider must not be reached without a connection"));

        NoteAsrBatchJobDto job;
        await using (var db = NewDb(seed.Owner))
            job = await StartAsync(NewService(db, seed.Owner, factory), seed);

        Assert.Equal("Failed", job.Status);
        Assert.Equal("batch_dispatch_unavailable", job.LastErrorCode);
        Assert.Null(job.InputFileId);
        Assert.Null(job.BatchId);
        Assert.Empty(factory.Requests);
        await using var read = NewDb(seed.Owner);
        Assert.Empty(await read.AiProviderDispatchLeases.AsNoTracking()
            .Where(x => x.RequestKey == $"note-asr-batch:{job.Id:N}")
            .ToListAsync());
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Missing_batch_dispatch_scheduler_fails_closed_before_batch_upload()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((_, _) =>
            throw new InvalidOperationException("provider must not be reached without a scheduler"));

        NoteAsrBatchJobDto job;
        await using (var db = NewDb(seed.Owner))
            job = await StartAsync(NewService(db, seed.Owner, factory, disableDispatch: true), seed);

        Assert.Equal("Failed", job.Status);
        Assert.Equal("batch_dispatch_unavailable", job.LastErrorCode);
        Assert.Null(job.InputFileId);
        Assert.Null(job.BatchId);
        Assert.Empty(factory.Requests);
        await using var read = NewDb(seed.Owner);
        Assert.Empty(await read.AiProviderDispatchLeases.AsNoTracking()
            .Where(x => x.RequestKey == $"note-asr-batch:{job.Id:N}")
            .ToListAsync());
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Profile_permissions_and_credentials_are_checked_before_submission()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("must not send"));

        await RejectProfile(profile => profile.Enabled = false);
        await RejectProfile(profile => profile.Capabilities = AiModelCapabilityFlags.Text);
        await RejectProfile(profile => profile.ApiKeySecret = "");
        await RejectProfile(profile => profile.AsrPresetId = "mimo-asr");
        await RejectProfile(profile => profile.Model = "MIMO-V2.6-PRO");
        await RejectProfile(profile => profile.AsrBatchBaseUrl = "https://api.example.invalid/v1/");
        await RejectProfile(profile => profile.AsrBatchBaseUrl = "http://batch-api.example.invalid/v1/");
        await RejectProfile(profile => profile.Revision = Guid.NewGuid());
        await UpdateRuntimeAsync(false);
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var disabledRuntime = await Assert.ThrowsAsync<DomainException>(() => StartAsync(service, seed));
            Assert.Equal(40901, disabledRuntime.ErrorCode);
        }
        await UpdateRuntimeAsync(true);

        Assert.Empty(factory.Requests);
        await CleanupAsync(seed.Owner);

        async Task RejectProfile(Action<AiModelProfileEntity> mutate)
        {
            await UpdateProfileAsync(seed, mutate);
            await using var db = NewDb(seed.Owner);
            var service = NewService(db, seed.Owner, factory);
            var error = await Assert.ThrowsAsync<DomainException>(() => StartAsync(service, seed));
            Assert.Equal(40901, error.ErrorCode);
            await ResetProfileAsync(seed);
        }
    }

    [SkippableTheory]
    [InlineData("upload", 400, "Failed", "batch_upload_rejected")]
    [InlineData("upload", 503, "Unknown", "batch_upload_unknown")]
    [InlineData("upload", 429, "Unknown", "batch_upload_unknown")]
    [InlineData("create", 400, "Failed", "batch_create_rejected")]
    [InlineData("create", 500, "Unknown", "batch_create_unknown")]
    [InlineData("create", 429, "Unknown", "batch_create_unknown")]
    [InlineData("create_timeout", 0, "Unknown", "batch_create_unknown")]
    public async Task Explicit_rejections_and_uncertain_create_outcomes_are_not_retried(
        string surface, int statusCode, string expectedStatus, string expectedError)
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var status = (HttpStatusCode)statusCode;
        var factory = new SyntheticFactory(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return surface == "upload" ? JsonResponse(status, new { error = "synthetic" }) : UploadOk();
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
            {
                if (surface == "create_timeout")
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    return BatchOk("batch-timeout");
                }
                return JsonResponse(status, new { error = "synthetic" });
            }
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        })
        {
            CreateTimeout = TimeSpan.FromMilliseconds(50)
        };

        NoteAsrBatchJobDto job;
        await using (var db = NewDb(seed.Owner))
        {
            job = await StartAsync(NewService(db, seed.Owner, factory), seed);
        }

        Assert.Equal(expectedStatus, job.Status);
        Assert.Equal(expectedError, job.LastErrorCode);
        Assert.Null(job.BatchId);
        Assert.Equal(surface == "upload" ? 0 : 1, factory.CreateCalls);
        Assert.Equal(1, factory.UploadCalls);
        await using (var check = NewDb(seed.Owner))
        {
            var attempt = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == seed.AttemptId);
            Assert.Equal(expectedStatus, attempt.State);
            var logs = await check.AiRequestLogs.AsNoTracking().Where(x => x.UserId == seed.Owner).ToListAsync();
            Assert.Equal(surface == "upload" ? 0 : seed.ExpectedSegments, logs.Count);
            Assert.All(logs, row =>
            {
                Assert.Equal(expectedStatus == "Failed" ? "failed" : "incomplete", row.Status);
                Assert.NotNull(row.FinishedAt);
                Assert.Null(row.TotalTokens);
                Assert.Null(AiRequestBilling.Describe(row).ConfiguredEstimate);
            });
        }
        var task = await Tasks(seed.Owner).ReadAsync(seed.Owner, seed.TaskId, CancellationToken.None);
        Assert.All(task.Steps.Where(x => !x.NoContentMarked && !x.AwaitingExplicitRetranscription),
            step => Assert.Equal(expectedStatus, step.Current.Status));
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Uploaded_input_file_reference_survives_a_batch_revision_conflict()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var injected = 0;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());

            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-upload-reference-retry"));

            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        try
        {
            await using var db = NewDb(seed.Owner);
            var service = NewService(db, seed.Owner, factory);
            service.BeforeInputReferencePersistForTests = async (jobId, attempt, token) =>
            {
                if (attempt != 0 || Interlocked.Exchange(ref injected, 1) != 0) return;
                await using var competing = NewDb(seed.Owner);
                await competing.NoteAsrBatchJobs.Where(x => x.OwnerId == seed.Owner && x.Id == jobId)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.Revision, Guid.NewGuid()), token);
            };
            var job = await StartAsync(service, seed);
            Assert.Equal("batch-upload-reference-retry", job.BatchId);
            Assert.Equal("file-in-1", job.InputFileId);
            Assert.Equal(1, factory.UploadCalls);
            Assert.Equal(1, factory.CreateCalls);

            await using var verify = NewDb(seed.Owner);
            var persisted = await verify.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
            Assert.Equal("file-in-1", persisted.InputFileId);
            Assert.Equal("batch-upload-reference-retry", persisted.BatchId);
        }
        finally
        {
            await CleanupAsync(seed.Owner);
        }
    }

    [SkippableFact]
    public async Task Exhausted_upload_reference_cas_keeps_the_file_id_and_never_creates_a_batch()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-must-not-be-created"));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        try
        {
            await using var db = NewDb(seed.Owner);
            var service = NewService(db, seed.Owner, factory);
            var conflicts = 0;
            service.BeforeInputReferencePersistForTests = async (jobId, _, token) =>
            {
                Interlocked.Increment(ref conflicts);
                await using var competing = NewDb(seed.Owner);
                await competing.NoteAsrBatchJobs.Where(x => x.OwnerId == seed.Owner && x.Id == jobId)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.Revision, Guid.NewGuid()), token);
            };

            var result = await StartAsync(service, seed);
            Assert.Equal("Unknown", result.Status);
            Assert.Equal("batch_upload_reference_unpersisted", result.LastErrorCode);
            Assert.Equal("file-in-1", result.InputFileId);
            Assert.Equal(5, conflicts);
            Assert.Equal(1, factory.UploadCalls);
            Assert.Equal(0, factory.CreateCalls);

            await using var verify = NewDb(seed.Owner);
            var persisted = await verify.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == result.Id);
            Assert.Equal("Unknown", persisted.Status);
            Assert.Equal("file-in-1", persisted.InputFileId);
            Assert.Equal(1, await verify.NoteAsrAttempts.CountAsync(x => x.Id == seed.AttemptId));
        }
        finally
        {
            await CleanupAsync(seed.Owner);
        }
    }

    [SkippableFact]
    public async Task Upload_reference_persistence_exception_keeps_file_id_and_releases_dispatch_capacity()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-must-not-be-created"));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        var scheduler = NewScheduler(seed.Owner);

        try
        {
            await using var db = NewDb(seed.Owner);
            var service = NewService(db, seed.Owner, factory, dispatchScheduler: scheduler);
            service.BeforeInputReferencePersistForTests = (_, _, _) =>
                Task.FromException(new IOException("synthetic database write failure after upload"));

            var result = await StartAsync(service, seed);
            Assert.Equal("Unknown", result.Status);
            Assert.Equal("batch_upload_reference_unpersisted", result.LastErrorCode);
            Assert.Equal("file-in-1", result.InputFileId);
            Assert.Equal(1, factory.UploadCalls);
            Assert.Equal(0, factory.CreateCalls);

            await using var verify = NewDb(seed.Owner);
            var persisted = await verify.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == result.Id);
            Assert.Equal("Unknown", persisted.Status);
            Assert.Equal("file-in-1", persisted.InputFileId);
            var lease = await verify.AiProviderDispatchLeases.AsNoTracking()
                .SingleAsync(x => x.RequestKey == $"note-asr-batch:{result.Id:N}");
            Assert.Equal("released", lease.Status);
            var attempt = await verify.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == seed.AttemptId);
            Assert.Equal("Unknown", attempt.State);
        }
        finally
        {
            await CleanupAsync(seed.Owner);
        }
    }

    [SkippableFact]
    public async Task Unknown_create_reconciles_a_failed_terminal_task_checkpoint()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var taskStore = Tasks(seed.Owner);
        var injected = 0;
        taskStore.CheckpointWriteFailureForTests = state =>
            state.Steps.Any(step => step.Current.Status == "Unknown") &&
            Interlocked.Exchange(ref injected, 1) == 0
                ? new IOException("synthetic batch terminal checkpoint failure")
                : null;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(HttpStatusCode.InternalServerError,
                    new { error = "synthetic uncertain create" }));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, taskStore: taskStore);
            var job = await StartAsync(service, seed);
            Assert.Equal("Unknown", job.Status);
            Assert.Equal("batch_create_unknown", job.LastErrorCode);
            Assert.Equal(1, factory.CreateCalls);
            string originalIntent;
            await using (var intentDb = NewDb(seed.Owner))
                originalIntent = await intentDb.NoteAsrBatchJobs.AsNoTracking()
                    .Where(x => x.Id == job.Id).Select(x => x.IntentJson).SingleAsync();

            await using var check = NewDb(seed.Owner);
            var attempt = await check.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == seed.AttemptId);
            Assert.Equal("Unknown", attempt.State);
            Assert.Equal("batch_task_checkpoint_pending", attempt.LastErrorCode);

            taskStore.CheckpointWriteFailureForTests = null;
            await using (var stopDb = NewDb(seed.Owner))
                await RealNoteAsr(stopDb, seed.Owner).StopForOwnerAsync(
                    seed.Owner, seed.TaskId, CancellationToken.None);
            var beforeCorruptSnapshotRepair = await taskStore.ReadAsync(
                seed.Owner, seed.TaskId, CancellationToken.None);
            await using (var corruptDb = NewDb(seed.Owner))
                await corruptDb.NoteAsrBatchJobs.Where(x => x.Id == job.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.IntentJson, "{"));
            await service.ReconcileTerminalBatchAttemptsAsync(CancellationToken.None);
            await using (var corruptCheck = NewDb(seed.Owner))
            {
                var repairedAttempt = await corruptCheck.NoteAsrAttempts.AsNoTracking()
                    .SingleAsync(x => x.Id == seed.AttemptId);
                Assert.Equal("batch_task_checkpoint_pending", repairedAttempt.LastErrorCode);
                Assert.Contains("执行意图快照无法解析", repairedAttempt.LastErrorMessage);
            }
            var afterCorruptSnapshotRepair = await taskStore.ReadAsync(
                seed.Owner, seed.TaskId, CancellationToken.None);
            Assert.Equal(beforeCorruptSnapshotRepair.Steps.Select(x => x.Current.Status),
                afterCorruptSnapshotRepair.Steps.Select(x => x.Current.Status));
            await using (var repairDb = NewDb(seed.Owner))
                await repairDb.NoteAsrBatchJobs.Where(x => x.Id == job.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.IntentJson, originalIntent));
            await service.ReconcileTerminalBatchAttemptsAsync(CancellationToken.None);
        }

        await using (var check = NewDb(seed.Owner))
        {
            var attempt = await check.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == seed.AttemptId);
            Assert.Equal("Unknown", attempt.State);
            Assert.Equal("batch_create_unknown", attempt.LastErrorCode);
            Assert.True(attempt.StopRequested);
            var task = await taskStore.ReadAsync(seed.Owner, seed.TaskId, CancellationToken.None);
            Assert.All(task.Steps, step => Assert.Equal("Unknown", step.Current.Status));
        }
        Assert.Equal(1, injected);
        Assert.Equal(1, factory.CreateCalls);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Batch_dispatch_waits_for_batch_capacity_without_uploading_provider_input()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var connectionId = await ConfigureDispatchAsync(seed);
        var factory = new SyntheticFactory((_, _) =>
            throw new InvalidOperationException("provider must not be reached while Batch capacity is full"));
        var scheduler = NewScheduler(seed.Owner);
        var occupied = await scheduler.AcquireAsync(connectionId, null, "occupied-parent", "other-batch",
            AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2), holdUntilReleased: true);
        using var caller = new CancellationTokenSource();
        var uploadBoundary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        NoteAsrBatchJobDto job;
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, dispatchScheduler: scheduler);
            service.BeforeUploadForTests = _ =>
            {
                uploadBoundary.TrySetResult();
                return Task.CompletedTask;
            };
            var start = StartAsync(service, seed, ct: caller.Token);
            await uploadBoundary.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await using var observe = NewDb(seed.Owner);
                var candidate = await observe.NoteAsrBatchJobs.AsNoTracking()
                    .Where(x => x.OwnerId == seed.Owner).Select(x => x.Id).SingleAsync();
                if (await observe.AiProviderDispatchLeases.AsNoTracking().AnyAsync(
                        x => x.RequestKey == $"note-asr-batch:{candidate:N}"))
                    break;
                await Task.Delay(20);
            }
            caller.Cancel();
            job = await start;
        }

        Assert.Equal("Failed", job.Status);
        Assert.Equal("batch_dispatch_cancelled", job.LastErrorCode);
        Assert.Null(job.InputFileId);
        Assert.Null(job.BatchId);
        Assert.Equal(0, factory.UploadCalls);
        Assert.Equal(0, factory.CreateCalls);

        await scheduler.ReleaseAsync(occupied);
        await using var read = NewDb(seed.Owner);
        var dispatch = await read.AiProviderDispatchLeases.AsNoTracking()
            .SingleAsync(x => x.RequestKey == $"note-asr-batch:{job.Id:N}");
        Assert.Equal("released", dispatch.Status);
        Assert.NotEqual("unknown", dispatch.Status);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Batch_create_unknown_keeps_capacity_until_a_verified_release_without_replaying_parent_key()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var connectionId = await ConfigureDispatchAsync(seed);
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(HttpStatusCode.InternalServerError, new { error = "synthetic" }));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        var scheduler = NewScheduler(seed.Owner);

        NoteAsrBatchJobDto first;
        await using (var db = NewDb(seed.Owner))
            first = await StartAsync(NewService(db, seed.Owner, factory, dispatchScheduler: scheduler), seed);

        Assert.Equal("Unknown", first.Status);
        Assert.Equal("batch_create_unknown", first.LastErrorCode);
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(1, factory.CreateCalls);

        await using (var db = NewDb(seed.Owner))
        {
            var replay = await StartAsync(NewService(db, seed.Owner, factory, dispatchScheduler: scheduler), seed);
            Assert.Equal(first.Id, replay.Id);
            Assert.Equal("Unknown", replay.Status);
        }
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(1, factory.CreateCalls);

        await using var read = NewDb(seed.Owner);
        var dispatch = await read.AiProviderDispatchLeases.AsNoTracking()
            .SingleAsync(x => x.RequestKey == $"note-asr-batch:{first.Id:N}");
        Assert.Equal("unknown", dispatch.Status);
        Assert.Null(dispatch.LeaseExpiresAt);

        using var waitForCapacity = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduler.AcquireAsync(
            connectionId, null, "note-asr-batch:unknown-capacity-check", "native-note-asr-batch",
            AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2), waitForCapacity.Token,
            holdUntilReleased: true));
        Assert.Equal(connectionId, dispatch.ConnectionId);
        await scheduler.ReleaseAsync(new AiProviderDispatchLease(dispatch.Id, dispatch.ConnectionId,
            dispatch.Kind, dispatch.SchedulingRevision));
        await scheduler.ReleaseAsync(connectionId, dispatch.RequestKey, dispatch.Kind);
        var unchanged = await read.AiProviderDispatchLeases.AsNoTracking()
            .SingleAsync(x => x.Id == dispatch.Id);
        Assert.Equal("released", unchanged.Status);
        var replacement = await scheduler.AcquireAsync(connectionId, null,
            "note-asr-batch:unknown-capacity-replacement", "native-note-asr-batch",
            AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2), CancellationToken.None,
            holdUntilReleased: true);
        await scheduler.ReleaseAsync(replacement);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Cancellation_after_verified_batch_handle_preserves_handle_and_dispatch_capacity()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var connectionId = await ConfigureDispatchAsync(seed);
        var scheduler = NewScheduler(seed.Owner);
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-known-after-cancel", "validating"));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        NoteAsrBatchJobDto result;
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, dispatchScheduler: scheduler);
            service.AfterCreateHandleForTests = _ =>
                throw new OperationCanceledException("synthetic cancellation after verified Batch handle");
            result = await StartAsync(service, seed);
        }

        Assert.Equal("Validating", result.Status);
        Assert.Equal("validating", result.StatusRaw);
        Assert.Equal("batch-known-after-cancel", result.BatchId);
        Assert.Equal(1, factory.CreateCalls);
        await using var read = NewDb(seed.Owner);
        var attempt = await read.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == seed.AttemptId);
        Assert.NotEqual("Unknown", attempt.State);
        var dispatch = await read.AiProviderDispatchLeases.AsNoTracking().SingleAsync(x =>
            x.RequestKey == $"note-asr-batch:{result.Id:N}" && x.Kind == AiProviderDispatchKinds.Batch);
        Assert.Equal(connectionId, dispatch.ConnectionId);
        Assert.Equal("running", dispatch.Status);
        Assert.Null(dispatch.LeaseExpiresAt);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Poll_releases_an_unknown_lease_for_an_upload_reference_failure()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var connectionId = await ConfigureDispatchAsync(seed);
        try
        {
            var (jobId, _) = await SeedPendingJobAsync(seed);
            await using (var update = NewDb(seed.Owner))
            {
                await update.NoteAsrBatchJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, "Unknown")
                    .SetProperty(x => x.LastErrorCode, "batch_upload_reference_unpersisted"));
            }

            var scheduler = NewScheduler(seed.Owner);
            var requestKey = $"note-asr-batch:{jobId:N}";
            await scheduler.AcquireAsync(connectionId, null, requestKey, "native-note-asr-batch",
                AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2), holdUntilReleased: true);
            await scheduler.MarkUnknownAsync(connectionId, requestKey, AiProviderDispatchKinds.Batch);

            await using var db = NewDb(seed.Owner);
            var service = NewService(db, seed.Owner,
                new SyntheticFactory((_, _) => throw new InvalidOperationException("No provider call is expected")),
                dispatchScheduler: scheduler);
            var job = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Unknown", job.Status);

            await using var verify = NewDb(seed.Owner);
            var lease = await verify.AiProviderDispatchLeases.AsNoTracking()
                .SingleAsync(x => x.RequestKey == requestKey);
            Assert.Equal("released", lease.Status);
        }
        finally
        {
            await CleanupAsync(seed.Owner);
        }
    }

    [SkippableFact]
    public async Task Terminal_batch_poll_releases_dispatch_and_deleted_cleanup_is_idempotent()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        await ConfigureDispatchAsync(seed);
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-terminal", "validating"));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-terminal")
                return Task.FromResult(BatchOk("batch-terminal", "completed", total: 2, completed: 2));
            if (request.Method == HttpMethod.Delete && request.Path == "/v1/batches/batch-terminal")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        var scheduler = NewScheduler(seed.Owner);

        Guid jobId;
        await using (var db = NewDb(seed.Owner))
            jobId = (await StartAsync(NewService(db, seed.Owner, factory, dispatchScheduler: scheduler), seed)).Id;

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, dispatchScheduler: scheduler);
            var terminal = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Completed", terminal.Status);
            Assert.False(terminal.OutputImported);
            await service.DeleteTerminalAsync(jobId, CancellationToken.None);
            await service.DeleteTerminalAsync(jobId, CancellationToken.None);
        }

        await using var read = NewDb(seed.Owner);
        var dispatch = await read.AiProviderDispatchLeases.AsNoTracking().SingleAsync(x =>
            x.RequestKey == $"note-asr-batch:{jobId:N}" && x.Kind == AiProviderDispatchKinds.Batch);
        Assert.Equal("released", dispatch.Status);
        Assert.Equal(AiProviderDispatchKinds.Batch, dispatch.Kind);
        Assert.Equal($"note-asr-batch:{jobId:N}", dispatch.RequestKey);
        Assert.Equal(1, await read.AiProviderDispatchLeases.CountAsync(
            x => x.ConnectionId == dispatch.ConnectionId && x.Kind == AiProviderDispatchKinds.Batch));
        Assert.Equal(1, factory.Requests.Count(x => x.Method == HttpMethod.Delete));
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Caller_cancellation_during_create_persists_unknown_and_poll_never_recreates()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var createStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SyntheticFactory(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return UploadOk();
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
            {
                createStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        using var caller = new CancellationTokenSource();
        Task<NoteAsrBatchJobDto> start;
        await using (var db = NewDb(seed.Owner))
        {
            start = StartAsync(NewService(db, seed.Owner, factory), seed, ct: caller.Token);
            await createStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            caller.Cancel();
            var job = await start;
            Assert.Equal("Unknown", job.Status);
            Assert.Equal("batch_create_unknown", job.LastErrorCode);
            Assert.Equal("file-in-1", job.InputFileId);
            Assert.Null(job.BatchId);
        }

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var polled = await service.PollAsync(
                await db.NoteAsrBatchJobs.Where(x => x.OwnerId == seed.Owner).Select(x => x.Id).SingleAsync(),
                CancellationToken.None);
            Assert.Equal("Unknown", polled.Status);
            Assert.Equal(1, factory.CreateCalls);
            var cancel = await Assert.ThrowsAsync<DomainException>(() =>
                service.CancelAsync(polled.Id, CancellationToken.None));
            Assert.Equal(40901, cancel.ErrorCode);
        }

        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Batch_transcripts_are_hidden_while_purge_is_waiting_for_database_cleanup()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        try
        {
            var (jobId, _) = await SeedPendingJobAsync(seed);
            await using var db = NewDb(seed.Owner);
            var job = await db.NoteAsrBatchJobs.SingleAsync(item => item.Id == jobId);
            job.Status = "Completed";
            job.ResultJson = "{\"content\":\"stored transcript\"}";
            await db.SaveChangesAsync();
            var materials = Materials(seed.Owner);
            var noteId = (await materials.PromoteAsync(seed.Owner, seed.VersionId, null)).NoteId;
            var deleted = await materials.SoftDeleteAsync(seed.Owner, noteId);
            var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("unexpected provider call"));
            var service = NewService(db, seed.Owner, factory);
            Assert.Equal(job.ResultJson, (await service.GetAsync(jobId, default)).ResultJson);
            Assert.Equal(jobId, Assert.Single(await service.ListAsync(default)).Id);

            await materials.MarkPurgeStartedAsync(seed.Owner, noteId, deleted.DeletedAt);
            Assert.Empty(await service.ListAsync(default));
            var error = await Assert.ThrowsAsync<DomainException>(() => service.GetAsync(jobId, default));
            Assert.Equal(40901, error.ErrorCode);
            var poll = await Assert.ThrowsAsync<DomainException>(() => service.PollAsync(jobId, default));
            Assert.Equal(40901, poll.ErrorCode);
        }
        finally
        {
            await CleanupAsync(seed.Owner);
        }
    }

    [SkippableFact]
    public async Task Known_handle_survives_canceled_caller_and_sink_rejects_wrong_binding()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var (jobId, intent) = await SeedPendingJobAsync(seed);
        var known = new MimoBatchRef("batch-known", "validating", MimoBatchStatusKind.Validating,
            DateTimeOffset.FromUnixTimeSeconds(1780009000), 2, 0, 0, "file-in-1", "file-out", "file-err");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        await using (var db = NewDb(seed.Owner))
        {
            var sink = new EfMimoBatchHandleSink(db);
            await sink.SaveAsync(new MimoBatchCreateOutcome.Known(known), intent, canceled.Token);
        }
        await using (var db = NewDb(seed.Owner))
        {
            var job = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            Assert.Equal("batch-known", job.BatchId);
            Assert.Equal("file-out", job.OutputFileId);
            Assert.Equal("file-err", job.ErrorFileId);
            var sink = new EfMimoBatchHandleSink(db);
            await Assert.ThrowsAsync<InvalidOperationException>(() => sink.SaveAsync(
                new MimoBatchCreateOutcome.Known(known),
                intent with { MaterialVersion = Guid.NewGuid().ToString("D") }, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => sink.SaveAsync(
                new MimoBatchCreateOutcome.Known(known),
                intent with { Owner = Guid.NewGuid() }, CancellationToken.None));
        }

        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Restart_uses_immutable_snapshot_and_imports_partial_files_only_once()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var polls = 0;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-1"));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-1")
            {
                var poll = Interlocked.Increment(ref polls);
                return Task.FromResult(poll == 1
                    ? BatchOk("batch-1", "in_progress", null, null, 2, 0, 0)
                    : BatchOk("batch-1", "completed", "file-out", "file-err", 2, 2, 0));
            }
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-out/content")
                return Task.FromResult(FileContent(OutputJsonl()));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-err/content")
                return Task.FromResult(FileContent(ErrorJsonl()));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        Guid jobId;
        var pricing = new AiModelPricingEntity
        {
            ModelId = seed.ProfileId,
            StandardJson = JsonSerializer.Serialize(new AiPriceRateDto("USD", AiPricingUnits.Tokens, 9m, 12m)),
            BatchJson = JsonSerializer.Serialize(new AiPriceRateDto("CNY", AiPricingUnits.Tokens, 1m, 3m))
        };
        var rateRevision = pricing.Revision;
        Dictionary<Guid, DateTimeOffset?> submitted;
        await using (var db = NewDb(seed.Owner))
        {
            db.AiModelPricing.Add(pricing);
            await db.SaveChangesAsync();
            var job = await StartAsync(NewService(db, seed.Owner, factory), seed);
            jobId = job.Id;
            Assert.Equal("Validating", job.Status);
            Assert.Equal("file-in-1", job.InputFileId);
            var pending = await db.AiRequestLogs.AsNoTracking().Where(x => x.UserId == seed.Owner).ToListAsync();
            Assert.Equal(seed.ExpectedSegments, pending.Count);
            submitted = pending.ToDictionary(x => x.Id, x => x.InitiatedAt);
            Assert.NotNull(Assert.Single(submitted.Values.Distinct()));
            Assert.All(pending, row =>
            {
                Assert.Equal("running", row.Status);
                Assert.Equal(jobId.ToString("D"), row.SourceObjectId);
                Assert.Null(row.TotalTokens);
                Assert.True(AiRequestBilling.Describe(row).Batch);
            });
            var changed = await db.AiModelPricing.SingleAsync(x => x.ModelId == seed.ProfileId);
            changed.BatchJson = null;
            changed.Revision = Guid.NewGuid();
            await db.SaveChangesAsync();
        }

        await UpdateProfileAsync(seed, profile =>
        {
            profile.Revision = Guid.NewGuid();
            profile.BaseUrl = "https://changed.example.invalid/v1/";
            profile.AsrBatchBaseUrl = "https://batch-api-changed.invalid/v1/";
            profile.ApiKeySecret = "changed-key";
        });
        await UpdateRuntimeAsync(false);

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var running = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("InProgress", running.Status);
            var completed = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Completed", completed.Status);
            Assert.True(completed.OutputImported);
            Assert.Equal("partial_or_failed_items", completed.LastErrorCode);
            Assert.Contains("seg-0", completed.ResultJson);
            Assert.Contains("seg-1", completed.ResultJson);
            Assert.Contains("attempt", completed.LastErrorMessage);
            Assert.Equal("batch", await db.NoteAsrSegmentEvidence.Where(x =>
                    x.OwnerId == seed.Owner && x.AttemptId == seed.AttemptId && x.SegmentIndex == 0)
                .Select(x => x.ReceiptKind).SingleAsync());
            Assert.Equal("Failed", await db.NoteAsrAttempts.Where(x => x.Id == seed.AttemptId)
                .Select(x => x.State).SingleAsync());
        }

        var downloadCount = factory.ContentCalls;
        Assert.Equal(2, downloadCount);
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var replayed = await service.PollAsync(jobId, CancellationToken.None);
            Assert.True(replayed.OutputImported);
            var logs = await db.AiRequestLogs.AsNoTracking().Where(x => x.UserId == seed.Owner).ToListAsync();
            Assert.Equal(submitted.Count, logs.Count);
            Assert.All(logs, row =>
            {
                Assert.Equal(submitted[row.Id], row.InitiatedAt);
                Assert.Equal(rateRevision, AiRequestBilling.Describe(row).PricingRevision);
            });
            var success = Assert.Single(logs, x => x.Status == "succeeded");
            Assert.Equal(12, success.TotalTokens);
            Assert.Equal(new AiUsageAmountDto(.000016m, "CNY"), AiRequestBilling.Describe(success).ConfiguredEstimate);
            var failed = Assert.Single(logs, x => x.Status == "failed");
            Assert.Null(failed.TotalTokens);
            Assert.Null(AiRequestBilling.Describe(failed).ConfiguredEstimate);
        }
        Assert.Equal(downloadCount, factory.ContentCalls);
        Assert.All(factory.Origins, value => Assert.Equal(Origin, value));
        Assert.All(factory.ApiKeys, value => Assert.Equal("synthetic-key", value));
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Official_validating_zero_count_cannot_rewrite_expected_mapping_across_sink_and_polls()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var polls = 0;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-official-zero", "validating", total: 0));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-official-zero")
            {
                var poll = Interlocked.Increment(ref polls);
                return Task.FromResult(poll == 1
                    ? BatchOk("batch-official-zero", "in_progress", total: 0)
                    : BatchOk("batch-official-zero", "completed", "file-out", total: 2, completed: 2));
            }
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-out/content")
                return Task.FromResult(FileContent(SuccessJsonl("seg-0", "seg-1")));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        NoteAsrBatchJobDto started;
        await using (var db = NewDb(seed.Owner))
        {
            started = await StartAsync(NewService(db, seed.Owner, factory), seed);
            Assert.Equal("Validating", started.Status);
            Assert.Equal(seed.ExpectedSegments, started.TotalItems);
            Assert.Equal(0, started.CompletedItems);
            var job = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == started.Id);
            var intent = JsonSerializer.Deserialize<MimoBatchIntent>(job.IntentJson)!;
            await new EfMimoBatchHandleSink(db).SaveAsync(new MimoBatchCreateOutcome.Known(
                new MimoBatchRef("batch-official-zero", "validating", MimoBatchStatusKind.Validating,
                    DateTimeOffset.FromUnixTimeSeconds(1780009000), 0, 0, 0,
                    "file-in-1", null, null)), intent, CancellationToken.None);
        }

        await using (var db = NewDb(seed.Owner))
        {
            var replay = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == started.Id);
            Assert.Equal(seed.ExpectedSegments, replay.TotalItems);
            var service = NewService(db, seed.Owner, factory);
            var inProgress = await service.PollAsync(started.Id, CancellationToken.None);
            Assert.Equal("InProgress", inProgress.Status);
            Assert.Equal(seed.ExpectedSegments, inProgress.TotalItems);
            Assert.Equal(0, inProgress.CompletedItems);
            var completed = await service.PollAsync(started.Id, CancellationToken.None);
            Assert.Equal("Completed", completed.Status);
            Assert.Equal(seed.ExpectedSegments, completed.TotalItems);
            Assert.Equal(2, completed.CompletedItems);
            Assert.True(completed.OutputImported);
            Assert.Equal(2, await db.NoteAsrSegmentEvidence.CountAsync(x =>
                x.OwnerId == seed.Owner && x.AttemptId == seed.AttemptId));
            Assert.Equal("Succeeded", await db.NoteAsrAttempts.Where(x => x.Id == seed.AttemptId)
                .Select(x => x.State).SingleAsync());
        }

        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Start_returns_persisted_handle_when_sink_commits_through_independent_context()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-independent", "validating", total: 0));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        NoteAsrBatchJobDto started;
        await using (var db = NewDb(seed.Owner))
        await using (var sinkDb = NewDb(seed.Owner))
        {
            // The sink commits through a different DbContext, mirroring production wiring;
            // the service context still tracks the pre-commit "Creating" entity.
            started = await StartAsync(NewService(db, seed.Owner, factory, sink: new EfMimoBatchHandleSink(sinkDb)), seed);
        }

        Assert.Equal("batch-independent", started.BatchId);
        Assert.Equal("validating", started.StatusRaw);
        Assert.Equal("Validating", started.Status);
        Assert.Equal(seed.ExpectedSegments, started.TotalItems);
        await using (var db = NewDb(seed.Owner))
        {
            var row = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == started.Id);
            Assert.Equal(started.BatchId, row.BatchId);
            Assert.Equal(started.Status, row.Status);
        }
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Concurrent_start_has_one_submission_winner_and_one_existing_job_reader()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var uploadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploads = 0;
        var factory = new SyntheticFactory(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref uploads) == 1)
                {
                    uploadStarted.TrySetResult();
                    await releaseUpload.Task.WaitAsync(ct);
                }
                return UploadOk();
            }
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return BatchOk("batch-one-winner");
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        NoteAsrBatchJobDto[] results;
        await using (var left = NewDb(seed.Owner))
        await using (var right = NewDb(seed.Owner))
        {
            var leftStart = StartAsync(NewService(left, seed.Owner, factory), seed);
            var rightStart = StartAsync(NewService(right, seed.Owner, factory), seed);
            await uploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var loserDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (!leftStart.IsCompleted && !rightStart.IsCompleted)
            {
                Assert.True(DateTimeOffset.UtcNow < loserDeadline, "the non-winning Start did not return");
                await Task.Delay(20);
            }
            releaseUpload.TrySetResult();
            results = await Task.WhenAll(leftStart, rightStart);
        }

        Assert.Single(results.Select(x => x.Id).Distinct());
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(1, factory.CreateCalls);
        Assert.Contains(results, x => x.Status == "Validating");
        Assert.Contains(results, x => x.Status == "Creating");
        await using (var db = NewDb(seed.Owner))
        {
            Assert.Equal(1, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == seed.Owner));
            var rows = await db.AiRequestLogs.AsNoTracking().Where(x => x.UserId == seed.Owner).ToListAsync();
            Assert.Equal(seed.ExpectedSegments, rows.Count);
            Assert.Equal(seed.ExpectedSegments, rows.Select(x => x.CorrelationId).Distinct().Count());
            Assert.Equal("Running", await db.NoteAsrAttempts.Where(x => x.Id == seed.AttemptId)
                .Select(x => x.State).SingleAsync());
        }
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Stop_before_provider_create_is_invoked_prevents_the_paid_batch()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-stop-fence"));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        var gateReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var submitDb = NewDb(seed.Owner);
        var service = NewService(submitDb, seed.Owner, factory);
        service.AfterCreateGateForTests = async token =>
        {
            gateReached.TrySetResult();
            await releaseGate.Task.WaitAsync(token);
        };
        var start = StartAsync(service, seed);
        await using var stopDb = NewDb(seed.Owner);
        Task<NoteAsrTaskDto>? stop = null;
        try
        {
            await gateReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop = RealNoteAsr(stopDb, seed.Owner).StopForOwnerAsync(
                seed.Owner, seed.TaskId, CancellationToken.None);
            await stop;
        }
        finally
        {
            releaseGate.TrySetResult();
        }
        var job = await start;
        if (stop is not null) await stop;
        Assert.Null(job.BatchId);
        Assert.Equal(0, factory.CreateCalls);
        await using var check = NewDb(seed.Owner);
        var persisted = await check.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
        Assert.Null(persisted.BatchId);
        Assert.Equal("Failed", persisted.Status);
        var attempt = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == seed.AttemptId);
        Assert.True(attempt.StopRequested);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Realtime_attempt_cannot_enter_the_batch_provider_path()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        await UpdateAttemptAsync(seed, attempt => attempt.ExecutionMode = NoteAsrExecutionMode.Realtime);
        var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("must not send"));

        await using (var db = NewDb(seed.Owner))
        {
            var error = await Assert.ThrowsAsync<DomainException>(() =>
                StartAsync(NewService(db, seed.Owner, factory), seed));
            Assert.Equal(40901, error.ErrorCode);
        }
        Assert.Empty(factory.Requests);
        await using (var db = NewDb(seed.Owner))
        {
            Assert.Equal("Queued", await db.NoteAsrAttempts.Where(x => x.Id == seed.AttemptId)
                .Select(x => x.State).SingleAsync());
            Assert.Equal(0, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == seed.Owner));
        }
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Stale_poll_cannot_regress_terminal_or_resurrect_deleted_job()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var (jobId, _) = await SeedPendingJobAsync(seed);
        await using (var db = NewDb(seed.Owner))
        {
            var job = await db.NoteAsrBatchJobs.SingleAsync(x => x.Id == jobId);
            job.BatchId = "batch-1";
            job.StatusRaw = "in_progress";
            job.Status = "InProgress";
            await db.SaveChangesAsync();
        }
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-1")
                return Task.FromResult(BatchOk("batch-1", "in_progress", total: 2, completed: 0));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        await using (var staleDb = NewDb(seed.Owner))
        {
            // Track the in-progress row first, then let another context commit terminal.
            _ = await staleDb.NoteAsrBatchJobs.SingleAsync(x => x.Id == jobId);
            await using (var other = NewDb(seed.Owner))
            {
                var job = await other.NoteAsrBatchJobs.SingleAsync(x => x.Id == jobId);
                job.StatusRaw = "completed";
                job.Status = "Completed";
                job.CompletedItems = seed.ExpectedSegments;
                job.OutputFileId = "file-out";
                job.OutputImportedAt = DateTimeOffset.UtcNow;
                job.ResultJson = "{}";
                await other.SaveChangesAsync();
            }
            var service = NewService(staleDb, seed.Owner, factory);
            var stale = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Completed", stale.Status);
            Assert.Equal("completed", stale.StatusRaw);
            Assert.Equal(seed.ExpectedSegments, stale.CompletedItems);
        }

        await using (var db = NewDb(seed.Owner))
        {
            var job = await db.NoteAsrBatchJobs.SingleAsync(x => x.Id == jobId);
            job.Status = "Deleted";
            job.StatusRaw = null;
            await db.SaveChangesAsync();
        }
        var getsBefore = factory.Requests.Count(x =>
            x.Method == HttpMethod.Get && x.Path == "/v1/batches/batch-1");
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var deleted = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Deleted", deleted.Status);
            var cancel = await Assert.ThrowsAsync<DomainException>(() =>
                service.CancelAsync(jobId, CancellationToken.None));
            Assert.Equal(40901, cancel.ErrorCode);
            await service.DeleteTerminalAsync(jobId, CancellationToken.None);
        }
        Assert.Equal(getsBefore, factory.Requests.Count(x =>
            x.Method == HttpMethod.Get && x.Path == "/v1/batches/batch-1"));
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Cancel_is_async_then_terminal_poll_imports_and_delete_keeps_history()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var polls = 0;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-1"));
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/cancel", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-1", "cancelling", "file-out", null, 2, 1, 0));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-1")
            {
                Interlocked.Increment(ref polls);
                return Task.FromResult(BatchOk("batch-1", "cancelled", "file-out", "file-err", 2, 1, 1));
            }
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-out/content")
                return Task.FromResult(FileContent(OutputJsonl()));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-err/content")
                return Task.FromResult(FileContent(ErrorJsonl()));
            if (request.Method == HttpMethod.Delete && request.Path == "/v1/batches/batch-1")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        Guid jobId;
        await using (var db = NewDb(seed.Owner))
        {
            jobId = (await StartAsync(NewService(db, seed.Owner, factory), seed)).Id;
        }
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var cancelling = await service.CancelAsync(jobId, CancellationToken.None);
            Assert.Equal("Cancelling", cancelling.Status);
            Assert.Equal("file-out", cancelling.OutputFileId);
            Assert.False(cancelling.OutputImported);
            Assert.Equal(0, factory.ContentCalls);
            var earlyDelete = await Assert.ThrowsAsync<DomainException>(() =>
                service.DeleteTerminalAsync(jobId, CancellationToken.None));
            Assert.Equal(40901, earlyDelete.ErrorCode);
            var cancelled = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Cancelled", cancelled.Status);
            Assert.True(cancelled.OutputImported);
            Assert.NotNull(cancelled.ResultJson);
            await service.DeleteTerminalAsync(jobId, CancellationToken.None);
            var deleted = await service.GetAsync(jobId, CancellationToken.None);
            Assert.Equal("Deleted", deleted.Status);
            Assert.Equal(cancelled.ResultJson, deleted.ResultJson);
        }

        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Error_only_terminal_file_is_imported_and_failed_items_are_recorded_without_automatic_retry()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-1"));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-1")
                return Task.FromResult(BatchOk("batch-1", "failed", null, "file-err", 2, 0, 2));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-err/content")
                return Task.FromResult(FileContent(AllErrorsJsonl()));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        Guid jobId;
        await using (var db = NewDb(seed.Owner))
        {
            jobId = (await StartAsync(NewService(db, seed.Owner, factory), seed)).Id;
        }
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var failed = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Failed", failed.Status);
            Assert.True(failed.OutputImported);
            Assert.Equal("partial_or_failed_items", failed.LastErrorCode);
            Assert.Contains("attempt", failed.LastErrorMessage);
            Assert.Contains("seg-0", failed.ResultJson);
            Assert.Contains("seg-1", failed.ResultJson);
            Assert.Equal(1, await db.NoteAsrAttempts.CountAsync(x => x.OwnerId == seed.Owner));
            Assert.Equal(1, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == seed.Owner));
            Assert.Equal(1, factory.CreateCalls);
            Assert.Equal(1, factory.UploadCalls);
            Assert.Equal(1, factory.ContentCalls);
            Assert.Contains(factory.Requests, x => x.Path == "/v1/files/file-err/content");
            Assert.DoesNotContain(factory.Requests, x => x.Path.StartsWith("/v1/files/file-out", StringComparison.Ordinal));
        }

        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Import_checkpoint_failure_after_evidence_write_is_persisted_and_retried()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var taskStore = Tasks(seed.Owner);
        var injected = 0;
        taskStore.CheckpointWriteFailureForTests = state =>
            state.Steps.Any(step => step.Current.Status == "Succeeded") &&
            Interlocked.Exchange(ref injected, 1) == 0
                ? new IOException("synthetic imported evidence checkpoint failure")
                : null;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-1"));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-1")
                return Task.FromResult(BatchOk("batch-1", "completed", "file-out", null, 2, 2, 0));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-out/content")
                return Task.FromResult(FileContent(SuccessJsonl("seg-0", "seg-1")));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        try
        {
            await using var db = NewDb(seed.Owner);
            var service = NewService(db, seed.Owner, factory, taskStore: taskStore);
            var jobId = (await StartAsync(service, seed)).Id;
            var failedImport = await service.PollAsync(jobId, CancellationToken.None);
            Assert.False(failedImport.OutputImported);
            Assert.Equal("result_import_failed", failedImport.LastErrorCode);
            Assert.Equal(1, injected);

            taskStore.CheckpointWriteFailureForTests = null;
            var retriedImport = await service.PollAsync(jobId, CancellationToken.None);
            Assert.True(retriedImport.OutputImported);
            Assert.Null(retriedImport.LastErrorCode);
            Assert.Equal(1, factory.CreateCalls);
            Assert.Equal(2, factory.ContentCalls);
        }
        finally
        {
            taskStore.CheckpointWriteFailureForTests = null;
            await CleanupAsync(seed.Owner);
        }
    }

    [SkippableFact]
    public async Task Terminal_attempt_checkpoint_failure_with_known_handle_is_reconciled()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var taskStore = Tasks(seed.Owner);
        var injected = 0;
        taskStore.CheckpointWriteFailureForTests = state =>
            state.Steps.Any(step => step.Current.Status == "Failed") &&
            Interlocked.Exchange(ref injected, 1) == 0
                ? new IOException("synthetic terminal task checkpoint failure")
                : null;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-terminal-without-files", "validating"));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-terminal-without-files")
                return Task.FromResult(BatchOk("batch-terminal-without-files", "completed", null, null, 2, 2, 0));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        try
        {
            await using var db = NewDb(seed.Owner);
            var service = NewService(db, seed.Owner, factory, taskStore: taskStore);
            var jobId = (await StartAsync(service, seed)).Id;
            var terminal = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Completed", terminal.Status);
            Assert.Equal("result_files_missing", terminal.LastErrorCode);
            Assert.Equal(1, injected);
            await db.NoteAsrBatchJobs.Where(x => x.Id == jobId)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.LastPolledAt,
                    DateTimeOffset.UtcNow.AddHours(-1)));
            var pollSettings = new NoteAsrBatchPollOptions
            {
                PageSize = 10,
                PollBackoff = TimeSpan.Zero
            };
            var backgroundPoll = NewPollJob(service, db, pollSettings);
            Assert.Equal(0, await backgroundPoll.RunPageAsync(
                DateTimeOffset.UtcNow, pollSettings, CancellationToken.None));
            Assert.Single(factory.Requests.Where(x =>
                x.Method == HttpMethod.Get && x.Path == "/v1/batches/batch-terminal-without-files"));

            await using (var check = NewDb(seed.Owner))
            {
                var job = await check.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                Assert.Equal("batch-terminal-without-files", job.BatchId);
                var attempt = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == seed.AttemptId);
                Assert.Equal("Failed", attempt.State);
                Assert.Equal("batch_task_checkpoint_pending", attempt.LastErrorCode);
            }

            taskStore.CheckpointWriteFailureForTests = null;
            await service.ReconcileTerminalBatchAttemptsAsync(CancellationToken.None);

            var task = await taskStore.ReadAsync(seed.Owner, seed.TaskId, CancellationToken.None);
            Assert.All(task.Steps, step => Assert.Equal("Failed", step.Current.Status));
            await using var final = NewDb(seed.Owner);
            var finalAttempt = await final.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == seed.AttemptId);
            Assert.Equal("Failed", finalAttempt.State);
            Assert.Equal("result_files_missing", finalAttempt.LastErrorCode);
            Assert.Equal(1, factory.CreateCalls);
            Assert.Equal(1, factory.Requests.Count(x =>
                x.Path == "/v1/batches/batch-terminal-without-files"));
        }
        finally
        {
            taskStore.CheckpointWriteFailureForTests = null;
            await CleanupAsync(seed.Owner);
        }
    }

    [SkippableFact]
    public async Task Terminal_attempt_database_update_failure_with_known_handle_is_reconciled()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var taskStore = Tasks(seed.Owner);
        var injected = 0;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-terminal-db-failure", "validating"));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-terminal-db-failure")
                return Task.FromResult(BatchOk("batch-terminal-db-failure", "completed", null, null, 2, 2, 0));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        try
        {
            await using var db = NewDb(seed.Owner);
            var service = NewService(db, seed.Owner, factory, taskStore: taskStore);
            var jobId = (await StartAsync(service, seed)).Id;
            service.BeforeAttemptOutcomeSaveForTests = attemptId => attemptId == seed.AttemptId &&
                Interlocked.Exchange(ref injected, 1) == 0
                    ? new IOException("synthetic terminal attempt update failure")
                    : null;

            await Assert.ThrowsAsync<IOException>(() => service.PollAsync(jobId, CancellationToken.None));
            await using (var check = NewDb(seed.Owner))
            {
                var job = await check.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                Assert.Equal("Completed", job.Status);
                Assert.Null(job.OutputFileId);
                Assert.Null(job.ErrorFileId);
                var attempt = await check.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == seed.AttemptId);
                Assert.Equal("Running", attempt.State);
            }
            var checkpoint = await taskStore.ReadAsync(seed.Owner, seed.TaskId, CancellationToken.None);
            Assert.All(checkpoint.Steps, step => Assert.Equal("Failed", step.Current.Status));

            service.BeforeAttemptOutcomeSaveForTests = null;
            await service.ReconcileTerminalBatchAttemptsAsync(CancellationToken.None);

            await using var final = NewDb(seed.Owner);
            var finalAttempt = await final.NoteAsrAttempts.AsNoTracking()
                .SingleAsync(x => x.Id == seed.AttemptId);
            Assert.Equal("Failed", finalAttempt.State);
            Assert.Equal("result_files_missing", finalAttempt.LastErrorCode);
            Assert.Equal(1, factory.CreateCalls);
            Assert.Equal(1, factory.Requests.Count(x =>
                x.Path == "/v1/batches/batch-terminal-db-failure"));
        }
        finally
        {
            await CleanupAsync(seed.Owner);
        }
    }

    [SkippableFact]
    public async Task Fresh_creating_job_stays_creating_until_stale_recovery()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var (jobId, _) = await SeedPendingJobAsync(seed);
        var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("must not send"));

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory);
            var recovered = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Creating", recovered.Status);
            Assert.Null(recovered.LastErrorCode);
            Assert.Null(recovered.BatchId);
            var cancel = await Assert.ThrowsAsync<DomainException>(() =>
                service.CancelAsync(jobId, CancellationToken.None));
            Assert.Equal(40901, cancel.ErrorCode);
        }

        Assert.Empty(factory.Requests);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Known_batch_with_unknown_raw_status_stays_unknown_and_is_never_recreated()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                return Task.FromResult(BatchOk("batch-1", "mystery"));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-1")
                return Task.FromResult(BatchOk("batch-1", "mystery"));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        Guid jobId = Guid.Empty;
        await using (var db = NewDb(seed.Owner))
        {
            var started = await StartAsync(NewService(db, seed.Owner, factory), seed);
            jobId = started.Id;
            Assert.Equal("Unknown", started.Status);
            Assert.Equal("batch-1", started.BatchId);
            Assert.Equal("mystery", started.StatusRaw);
            var lease = await db.AiProviderDispatchLeases.AsNoTracking().SingleAsync(x =>
                x.RequestKey == $"note-asr-batch:{started.Id:N}" &&
                x.Kind == AiProviderDispatchKinds.Batch);
            Assert.Equal("running", lease.Status);
        }
        await using (var db = NewDb(seed.Owner))
        {
            var polled = await NewService(db, seed.Owner, factory)
                .PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Unknown", polled.Status);
            Assert.Equal("batch_status_unknown", polled.LastErrorCode);
            Assert.Equal("batch-1", polled.BatchId);
            Assert.Equal(1, factory.CreateCalls);
        }

        await CleanupAsync(seed.Owner);
    }

    [Fact]
    public void Factory_rejects_empty_or_control_character_credentials()
    {
        var factory = new MimoBatchClientFactory();
        Assert.Throws<ArgumentException>(() => factory.Create(Origin, ""));
        Assert.Throws<ArgumentException>(() => factory.Create(Origin, "synthetic\rkey"));
        using var lease = factory.Create(Origin, "synthetic-key");
        Assert.Equal("Bearer", lease.Http.DefaultRequestHeaders.Authorization?.Scheme);
        Assert.Equal("synthetic-key", lease.Http.DefaultRequestHeaders.Authorization?.Parameter);
    }

    [Fact]
    public void Background_poll_options_are_clamped_into_finite_bounds()
    {
        var low = new NoteAsrBatchPollOptions
        {
            PageSize = -10,
            MaxPagesPerRun = -1,
            PerJobTimeout = TimeSpan.FromSeconds(-1),
            PollBackoff = TimeSpan.FromSeconds(-1),
            UnknownCreateGrace = TimeSpan.FromSeconds(-1)
        }.Normalized();
        Assert.Equal(1, low.PageSize);
        Assert.Equal(1, low.MaxPagesPerRun);
        Assert.Equal(TimeSpan.FromSeconds(1), low.PerJobTimeout);
        Assert.Equal(TimeSpan.FromSeconds(1), low.PollBackoff);
        Assert.Equal(TimeSpan.FromMinutes(1), low.UnknownCreateGrace);

        var high = new NoteAsrBatchPollOptions
        {
            PageSize = int.MaxValue,
            MaxPagesPerRun = int.MaxValue,
            PerJobTimeout = TimeSpan.MaxValue,
            PollBackoff = TimeSpan.MaxValue,
            UnknownCreateGrace = TimeSpan.MaxValue
        }.Normalized();
        Assert.Equal(100, high.PageSize);
        Assert.Equal(20, high.MaxPagesPerRun);
        Assert.Equal(TimeSpan.FromMinutes(2), high.PerJobTimeout);
        Assert.Equal(TimeSpan.FromHours(1), high.PollBackoff);
        Assert.Equal(TimeSpan.FromDays(7), high.UnknownCreateGrace);
    }

    [SkippableFact]
    public async Task Background_job_only_polls_known_ids_and_marks_stale_creating_unknown()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var (knownJobId, _) = await SeedPendingJobAsync(seed, Guid.NewGuid());
        await using (var db = NewDb(seed.Owner))
        {
            var job = await db.NoteAsrBatchJobs.SingleAsync(x => x.Id == knownJobId);
            job.BatchId = "batch-known";
            job.StatusRaw = "in_progress";
            job.Status = "InProgress";
            await db.SaveChangesAsync();
        }
        var (staleId, _) = await SeedPendingJobAsync(seed);
        var scheduler = NewScheduler(seed.Owner);
        var staleLease = await scheduler.AcquireAsync(seed.ProviderConnectionId, null,
            $"note-asr-batch:{staleId:N}", "native-note-asr-batch", AiProviderDispatchKinds.Batch,
            TimeSpan.FromMinutes(2), holdUntilReleased: true);
        await using (var db = NewDb(seed.Owner))
        {
            var old = DateTimeOffset.UtcNow.AddHours(-2);
            var stale = await db.NoteAsrBatchJobs.SingleAsync(x => x.Id == staleId);
            stale.CreatedAt = old;
            stale.UpdatedAt = old;
            await db.SaveChangesAsync();
        }
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-known")
                return Task.FromResult(BatchOk("batch-known", "in_progress", total: 2, completed: 0));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        var settings = new NoteAsrBatchPollOptions { PageSize = 25, PollBackoff = TimeSpan.Zero };
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, dispatchScheduler: scheduler);
            var pollJob = NewPollJob(service, db, settings);
            using (service.TryAcquireTaskRunLease(seed.Owner, seed.TaskId))
            {
                await pollJob.MarkStaleCreatingUnknownAsync(DateTimeOffset.UtcNow, settings, CancellationToken.None);
                var active = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == staleId);
                Assert.Equal("Creating", active.Status);
            }
            await pollJob.MarkStaleCreatingUnknownAsync(DateTimeOffset.UtcNow, settings, CancellationToken.None);
            Assert.Equal(1, await pollJob.RunPageAsync(DateTimeOffset.UtcNow, settings, CancellationToken.None));
        }
        await using (var db = NewDb(seed.Owner))
        {
            var known = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == knownJobId);
            Assert.Equal("InProgress", known.Status);
            Assert.NotNull(known.LastPolledAt);
            var stale = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == staleId);
            Assert.Equal("Unknown", stale.Status);
            Assert.Equal("batch_create_unknown", stale.LastErrorCode);
            Assert.Null(stale.BatchId);
            var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == seed.AttemptId);
            Assert.Equal("Unknown", attempt.State);
            var task = await Tasks(seed.Owner).ReadAsync(seed.Owner, seed.TaskId, CancellationToken.None);
            Assert.All(task.Steps.Where(x => !x.NoContentMarked && !x.AwaitingExplicitRetranscription),
                step => Assert.Equal("Unknown", step.Current.Status));
            var intent = JsonSerializer.Deserialize<MimoBatchIntent>(stale.IntentJson);
            Assert.NotNull(intent);
            Assert.Equal(seed.ProviderConnectionId, intent!.ProviderConnectionId);
            Assert.Equal(seed.TaskId.ToString("D"), intent.Segment);
            var lease = await db.AiProviderDispatchLeases.AsNoTracking()
                .SingleAsync(x => x.RequestKey == $"note-asr-batch:{staleId:N}");
            Assert.Equal("unknown", lease.Status);
            Assert.Null(lease.LeaseExpiresAt);
        }
        Assert.Single(factory.Requests);
        Assert.Equal(0, factory.UploadCalls);
        Assert.Equal(0, factory.CreateCalls);
        await scheduler.ReleaseAsync(staleLease);
        var replacement = await scheduler.AcquireAsync(seed.ProviderConnectionId, null,
            "note-asr-batch:stale-recovery-capacity", "native-note-asr-batch",
            AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2), holdUntilReleased: true);
        Assert.Equal(seed.ProviderConnectionId, replacement.ConnectionId);
        await scheduler.ReleaseAsync(replacement);
        await using (var capacity = NewDb(seed.Owner))
            Assert.Equal(0, await capacity.AiProviderDispatchLeases.CountAsync(
                x => x.ConnectionId == seed.ProviderConnectionId && x.Kind == AiProviderDispatchKinds.Batch &&
                     x.Status == "running"));
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Background_job_retries_terminal_missing_files_and_respects_backoff()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var (jobId, _) = await SeedPendingJobAsync(seed);
        await using (var db = NewDb(seed.Owner))
        {
            var job = await db.NoteAsrBatchJobs.SingleAsync(x => x.Id == jobId);
            job.BatchId = "batch-terminal";
            job.Status = "Completed";
            job.StatusRaw = "completed";
            job.CompletedItems = seed.ExpectedSegments;
            await db.SaveChangesAsync();
        }
        var polls = 0;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-terminal")
            {
                Interlocked.Increment(ref polls);
                return Task.FromResult(BatchOk("batch-terminal", "completed", "file-out", null, 2, 2));
            }
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-out/content")
                return Task.FromResult(FileContent(SuccessJsonl("seg-0", "seg-1")));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        var settings = new NoteAsrBatchPollOptions
        {
            PageSize = 10, PollBackoff = TimeSpan.FromSeconds(30)
        };
        await using (var db = NewDb(seed.Owner))
        {
            var pollJob = NewPollJob(NewService(db, seed.Owner, factory), db, settings);
            Assert.Equal(1, await pollJob.RunPageAsync(DateTimeOffset.UtcNow, settings, CancellationToken.None));
        }
        Assert.Equal(1, polls);
        await using (var db = NewDb(seed.Owner))
        {
            var row = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            Assert.NotNull(row.OutputImportedAt);
            Assert.Equal(2, await db.NoteAsrSegmentEvidence.CountAsync(x =>
                x.OwnerId == seed.Owner && x.AttemptId == seed.AttemptId));
        }
        await using (var db = NewDb(seed.Owner))
        {
            var pollJob = NewPollJob(NewService(db, seed.Owner, factory), db, settings);
            Assert.Equal(0, await pollJob.RunPageAsync(DateTimeOffset.UtcNow, settings, CancellationToken.None));
        }
        Assert.Equal(1, polls);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Parallel_polls_with_revision_token_never_regress_terminal_state()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var (jobId, _) = await SeedPendingJobAsync(seed);
        var providerId = "batch-race-" + seed.Owner.ToString("N");
        await using (var db = NewDb(seed.Owner))
        {
            var job = await db.NoteAsrBatchJobs.SingleAsync(x => x.Id == jobId);
            job.BatchId = providerId;
            job.StatusRaw = "in_progress";
            job.Status = "InProgress";
            await db.SaveChangesAsync();
        }
        var arrivals = 0;
        var responses = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SyntheticFactory(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/" + providerId)
            {
                if (Interlocked.Increment(ref arrivals) == 2) gate.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return Interlocked.Increment(ref responses) == 1
                    ? BatchOk(providerId, "completed", "file-out", null, 2, 2, 0)
                    : BatchOk(providerId, "in_progress", null, null, 2, 0, 0);
            }
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-out/content")
                return FileContent(SuccessJsonl("seg-0", "seg-1"));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });

        NoteAsrBatchJobDto[] results;
        await using (var left = NewDb(seed.Owner))
        await using (var right = NewDb(seed.Owner))
        {
            var leftPoll = NewService(left, seed.Owner, factory).PollAsync(jobId, CancellationToken.None);
            var rightPoll = NewService(right, seed.Owner, factory).PollAsync(jobId, CancellationToken.None);
            results = await Task.WhenAll(leftPoll, rightPoll);
        }
        Assert.Contains(results, x => x.Status == "Completed");
        Assert.DoesNotContain(results, x => x.Status == "Unknown");
        await using (var db = NewDb(seed.Owner))
        {
            var row = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            Assert.Equal("Completed", row.Status);
            Assert.Equal("completed", row.StatusRaw);
            Assert.NotNull(row.OutputImportedAt);
            Assert.Equal(2, await db.NoteAsrSegmentEvidence.CountAsync(x =>
                x.OwnerId == seed.Owner && x.AttemptId == seed.AttemptId));
            Assert.Equal("Succeeded", await db.NoteAsrAttempts.Where(x => x.Id == seed.AttemptId)
                .Select(x => x.State).SingleAsync());
        }
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Route_consent_change_while_waiting_for_batch_capacity_prevents_upload()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var connectionId = await ConfigureDispatchAsync(seed);
        var scheduler = NewScheduler(seed.Owner);
        var occupied = await scheduler.AcquireAsync(connectionId, null, "route-drift-capacity-holder",
            "other-batch", AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2),
            holdUntilReleased: true);
        var factory = new SyntheticFactory((_, _) =>
            throw new InvalidOperationException("provider must not be reached after route consent changes"));
        var preparationReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continuePreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid? jobId = null;
        try
        {
            await using (var db = NewDb(seed.Owner))
            {
                var service = NewService(db, seed.Owner, factory, dispatchScheduler: scheduler);
                service.BeforeProviderAudioForTests = async token =>
                {
                    jobId = await db.NoteAsrBatchJobs.AsNoTracking()
                        .Where(x => x.OwnerId == seed.Owner && x.AttemptId == seed.AttemptId)
                        .Select(x => x.Id).SingleAsync(token);
                    preparationReached.TrySetResult();
                    await continuePreparation.Task.WaitAsync(token);
                };
                var start = StartAsync(service, seed);
                await preparationReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                continuePreparation.TrySetResult();
                var frozenJobId = jobId ?? throw new InvalidOperationException("Batch placeholder was not frozen");
                await WaitForQueuedBatchLeaseAsync(seed.Owner, frozenJobId);

                await AddRouteConfigAsync(seed.Owner, seed.ProfileId, "consent-changed-while-queued");
                await scheduler.ReleaseAsync(occupied);
                var failed = await start;
                Assert.Equal("Failed", failed.Status);
                Assert.Equal("batch_route_consent_drift", failed.LastErrorCode);
                Assert.Null(failed.InputFileId);
                Assert.Null(failed.BatchId);
            }

            Assert.Empty(factory.Requests);
            await AssertBatchAttemptRevokedAsync(seed, expectUpload: false);
        }
        finally
        {
            continuePreparation.TrySetResult();
            await scheduler.ReleaseAsync(occupied);
            await CleanupAsync(seed.Owner);
        }
    }

    [SkippableFact]
    public async Task Background_job_leases_attempts_so_failures_and_inactive_owners_do_not_starve_later_pages()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var inactiveOwner = Guid.NewGuid();
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-30);
        await using (var db = NewDb(inactiveOwner))
        {
            var suffix = inactiveOwner.ToString("N")[..8];
            db.Users.Add(new UserEntity
            {
                Id = inactiveOwner, Username = "inactive-" + suffix, Email = suffix + "@example.invalid",
                PasswordHash = "synthetic", IsActive = false
            });
            db.NoteAsrBatchJobs.Add(NewBatchJobRow(inactiveOwner, "batch-inactive", "InProgress", "in_progress",
                baseTime));
            await db.SaveChangesAsync();
        }
        await using (var db = NewDb(seed.Owner))
        {
            db.NoteAsrBatchJobs.Add(NewBatchJobRow(seed.Owner, "batch-fail", "InProgress", "in_progress",
                baseTime.AddMinutes(1)));
            db.NoteAsrBatchJobs.Add(NewBatchJobRow(seed.Owner, "batch-ok", "InProgress", "in_progress",
                baseTime.AddMinutes(2)));
            await db.SaveChangesAsync();
        }
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-fail")
                throw new HttpRequestException("synthetic network failure");
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-ok")
                return Task.FromResult(BatchOk("batch-ok", "in_progress", total: 2, completed: 0));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        var settings = new NoteAsrBatchPollOptions
        {
            PageSize = 1, MaxPagesPerRun = 3, PollBackoff = TimeSpan.FromSeconds(1)
        };
        NoteAsrBatchPollJob pollJob;
        await using (var db = NewDb(seed.Owner))
        {
            pollJob = NewPollJob(NewService(db, seed.Owner, factory), db, settings);
            await pollJob.RunAsync(CancellationToken.None);
            // Same run boundary again: leases must keep all three rows out of the next page.
            Assert.Equal(0, await pollJob.RunPageAsync(DateTimeOffset.UtcNow, settings, CancellationToken.None));
        }
        Assert.DoesNotContain(factory.Requests, x => x.Path.Contains("batch-inactive", StringComparison.Ordinal));
        Assert.Contains(factory.Requests, x => x.Path == "/v1/batches/batch-fail");
        Assert.Contains(factory.Requests, x => x.Path == "/v1/batches/batch-ok");
        await using (var db = NewDb(seed.Owner))
        {
            Assert.All(await db.NoteAsrBatchJobs.AsNoTracking().Where(x => x.OwnerId == seed.Owner).ToListAsync(),
                row => Assert.NotNull(row.LastPolledAt));
        }
        await using (var db = NewDb(inactiveOwner))
        {
            var inactive = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.BatchId == "batch-inactive");
            Assert.NotNull(inactive.LastPolledAt);
        }
        await CleanupAsync(seed.Owner);
        await CleanupAsync(inactiveOwner);
    }

    [SkippableFact]
    public async Task Concurrent_background_runs_claim_each_known_job_only_once()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var (jobId, _) = await SeedPendingJobAsync(seed);
        var providerId = "batch-poll-claim-" + seed.Owner.ToString("N");
        await using (var db = NewDb(seed.Owner))
        {
            var job = await db.NoteAsrBatchJobs.SingleAsync(x => x.Id == jobId);
            job.BatchId = providerId;
            job.Status = "InProgress";
            job.StatusRaw = "in_progress";
            await db.SaveChangesAsync();
        }
        var gets = 0;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/" + providerId)
            {
                Interlocked.Increment(ref gets);
                return Task.FromResult(BatchOk(providerId, "in_progress", total: 2, completed: 0));
            }
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        var settings = new NoteAsrBatchPollOptions
        {
            PageSize = 10, MaxPagesPerRun = 1, PollBackoff = TimeSpan.FromSeconds(30)
        };
        await using (var left = NewDb(seed.Owner))
        await using (var right = NewDb(seed.Owner))
        {
            var leftJob = NewPollJob(NewService(left, seed.Owner, factory), left, settings);
            var rightJob = NewPollJob(NewService(right, seed.Owner, factory), right, settings);
            await Task.WhenAll(leftJob.RunAsync(CancellationToken.None),
                rightJob.RunAsync(CancellationToken.None));
        }
        Assert.Equal(1, gets);
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Concurrent_cancel_and_poll_stay_terminal_and_delete_never_resurrects()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var (jobId, _) = await SeedPendingJobAsync(seed);
        await using (var db = NewDb(seed.Owner))
        {
            var job = await db.NoteAsrBatchJobs.SingleAsync(x => x.Id == jobId);
            job.BatchId = "batch-cancel-race";
            job.StatusRaw = "in_progress";
            job.Status = "InProgress";
            await db.SaveChangesAsync();
        }
        var arrivals = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SyntheticFactory(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post && request.Path == "/v1/batches/batch-cancel-race/cancel")
            {
                if (Interlocked.Increment(ref arrivals) == 2) gate.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return BatchOk("batch-cancel-race", "cancelled", "file-out", null, 2, 2, 0);
            }
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-cancel-race")
            {
                if (Interlocked.Increment(ref arrivals) == 2) gate.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return BatchOk("batch-cancel-race", "completed", "file-out", null, 2, 2, 0);
            }
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-out/content")
                return FileContent(SuccessJsonl("seg-0", "seg-1"));
            if (request.Method == HttpMethod.Delete && request.Path == "/v1/batches/batch-cancel-race")
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        await using (var left = NewDb(seed.Owner))
        await using (var right = NewDb(seed.Owner))
        {
            var cancel = NewService(left, seed.Owner, factory).CancelAsync(jobId, CancellationToken.None);
            var poll = NewService(right, seed.Owner, factory).PollAsync(jobId, CancellationToken.None);
            var results = await Task.WhenAll(cancel, poll);
            Assert.All(results, x => Assert.Contains(x.Status, new[] { "Completed", "Cancelled", "Cancelling" }));
        }
        await using (var db = NewDb(seed.Owner))
        {
            var row = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            Assert.Contains(row.Status, new[] { "Completed", "Cancelled" });
            Assert.Equal(2, await db.NoteAsrSegmentEvidence.CountAsync(x =>
                x.OwnerId == seed.Owner && x.AttemptId == seed.AttemptId));
            var service = NewService(db, seed.Owner, factory);
            await service.DeleteTerminalAsync(jobId, CancellationToken.None);
            var deleted = await service.GetAsync(jobId, CancellationToken.None);
            Assert.Equal("Deleted", deleted.Status);
            var getsBefore = factory.Requests.Count(x =>
                x.Method == HttpMethod.Get && x.Path == "/v1/batches/batch-cancel-race");
            var polled = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Deleted", polled.Status);
            Assert.Equal(getsBefore, factory.Requests.Count(x =>
                x.Method == HttpMethod.Get && x.Path == "/v1/batches/batch-cancel-race"));
        }
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Concurrent_delete_and_stale_poll_never_resurrects_the_job()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var (jobId, _) = await SeedPendingJobAsync(seed);
        var providerId = "batch-delete-race-" + seed.Owner.ToString("N");
        await using (var db = NewDb(seed.Owner))
        {
            var job = await db.NoteAsrBatchJobs.SingleAsync(x => x.Id == jobId);
            job.BatchId = providerId;
            job.Status = "Completed";
            job.StatusRaw = "completed";
            job.CompletedItems = seed.ExpectedSegments;
            job.OutputFileId = "file-out";
            job.OutputImportedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        var arrivals = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SyntheticFactory(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/" + providerId)
            {
                if (Interlocked.Increment(ref arrivals) == 2) gate.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return BatchOk(providerId, "in_progress", total: 2, completed: 0);
            }
            if (request.Method == HttpMethod.Delete && request.Path == "/v1/batches/" + providerId)
            {
                if (Interlocked.Increment(ref arrivals) == 2) gate.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-out/content")
                return FileContent(SuccessJsonl("seg-0", "seg-1"));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        await using (var left = NewDb(seed.Owner))
        await using (var right = NewDb(seed.Owner))
        {
            var poll = NewService(left, seed.Owner, factory).PollAsync(jobId, CancellationToken.None);
            var delete = NewService(right, seed.Owner, factory).DeleteTerminalAsync(jobId, CancellationToken.None);
            await Task.WhenAll(poll, delete);
        }
        await using (var db = NewDb(seed.Owner))
        {
            var row = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            Assert.Equal("Deleted", row.Status);
            Assert.Null(row.StatusRaw);
            var service = NewService(db, seed.Owner, factory);
            var replay = await service.PollAsync(jobId, CancellationToken.None);
            Assert.Equal("Deleted", replay.Status);
        }
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Concurrent_terminal_polls_import_evidence_once()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var (jobId, _) = await SeedPendingJobAsync(seed);
        await using (var db = NewDb(seed.Owner))
        {
            var job = await db.NoteAsrBatchJobs.SingleAsync(x => x.Id == jobId);
            job.BatchId = "batch-import-race";
            job.StatusRaw = "completed";
            job.Status = "Completed";
            job.CompletedItems = seed.ExpectedSegments;
            job.OutputFileId = "file-out";
            await db.SaveChangesAsync();
        }
        var arrivals = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SyntheticFactory(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-import-race")
            {
                if (Interlocked.Increment(ref arrivals) == 2) gate.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return BatchOk("batch-import-race", "completed", "file-out", null, 2, 2, 0);
            }
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-out/content")
                return FileContent(SuccessJsonl("seg-0", "seg-1"));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        await using (var left = NewDb(seed.Owner))
        await using (var right = NewDb(seed.Owner))
        {
            var first = NewService(left, seed.Owner, factory).PollAsync(jobId, CancellationToken.None);
            var second = NewService(right, seed.Owner, factory).PollAsync(jobId, CancellationToken.None);
            var results = await Task.WhenAll(first, second);
            Assert.All(results, x => Assert.Equal("Completed", x.Status));
        }
        await using (var db = NewDb(seed.Owner))
        {
            Assert.Equal(2, await db.NoteAsrSegmentEvidence.CountAsync(x =>
                x.OwnerId == seed.Owner && x.AttemptId == seed.AttemptId));
            var row = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            Assert.Equal("Completed", row.Status);
            Assert.NotNull(row.OutputImportedAt);
        }
        await CleanupAsync(seed.Owner);
    }

    [SkippableFact]
    public async Task Real_start_from_task_generates_a_full_batch_for_long_audio()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        // Two one-minute recordings exercise separate logical slices while each read stays within
        // the material store's per-read boundary.
        var (material, _) = await SeedMaterialAsync(owner, NoteAsrPlan.SampleRate * 60);
        await using var db = NewDb(owner);
        await db.Database.EnsureCreatedAsync();
        await db.NoteAsrBatchJobs.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        await db.NoteAsrSegmentEvidence.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        await db.NoteAsrAttempts.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        var suffix = owner.ToString("N")[..8];
        var now = DateTimeOffset.UtcNow;
        await db.Users.AddAsync(new UserEntity
        {
            Id = owner, Username = "real-" + suffix, Email = suffix + "@example.invalid",
            PasswordHash = "synthetic", IsActive = true
        });
        var profile = new AiModelProfileEntity
        {
            Id = Guid.NewGuid(), Revision = Guid.NewGuid(), Name = "Batch Real " + suffix,
            NormalizedName = "batch-real-" + suffix, BaseUrl = "https://api.example.invalid/v1/",
            Model = "mimo-v2.6-pro", Enabled = true, Capabilities = AiModelCapabilityFlags.Transcription,
            AsrPresetId = MimoMultimodalPreset.PresetId, AsrBatchBaseUrl = Origin.AbsoluteUri,
            ApiKeySecret = "synthetic-key", CreatedAt = now, UpdatedAt = now
        };
        var providerConnection = new AiProviderConnectionEntity
        {
            Id = Guid.NewGuid(), Name = "Batch Real " + suffix + " dispatch",
            NormalizedName = "batch-real-" + suffix + "-dispatch",
            StandardConcurrencyLimit = 4, BatchConcurrencyLimit = 1
        };
        profile.ProviderConnectionId = providerConnection.Id;
        await db.AiModelProfiles.AddAsync(profile);
        await db.AiProviderConnections.AddAsync(providerConnection);
        var runtime = await db.AiModelRuntime.SingleOrDefaultAsync(x => x.Id == AiModelRuntimeEntity.SingletonId);
        if (runtime is null)
            await db.AiModelRuntime.AddAsync(new AiModelRuntimeEntity
            {
                Id = AiModelRuntimeEntity.SingletonId, Revision = Guid.NewGuid(), Enabled = true,
                TranscriptionModelId = profile.Id
            });
        else
        {
            runtime.Enabled = true;
            runtime.TranscriptionModelId = profile.Id;
            runtime.Revision = Guid.NewGuid();
        }
        await db.SaveChangesAsync();

        var (source, routeConfig) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
        Assert.True(source.TotalSegments > 1, "the 120s source must produce more than one multimodal slice");
        var sourceState = await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None);
        Assert.Equal(NoteAsrPlan.SamplesPerCall, sourceState.SamplesPerCall);
        Assert.All(sourceState.Steps, step => Assert.Equal(NoteAsrPlan.SamplesPerCall, step.Samples));

        // A distinct full reprocess is only valid from a finished source, so close this synthetic
        // source before submitting the child.
        await Tasks(owner).UpdateAsync(owner, source.TaskId, current =>
        {
            foreach (var step in current.Steps) step.Current.Status = "Succeeded";
            current.CompletionAcknowledged = true;
        }, CancellationToken.None);
        var terminal = NoteAsrTaskStore.Describe(await Tasks(owner)
            .ReadAsync(owner, source.TaskId, CancellationToken.None));
        Assert.Equal("Succeeded", terminal.Phase);

        var factory = new SyntheticFactory((request, _) => Task.FromResult(
            request.Method == HttpMethod.Post && request.Path == "/v1/files"
                ? UploadOk()
                : request.Method == HttpMethod.Post && request.Path == "/v1/batches"
                    ? BatchOk("batch-real", total: source.TotalSegments)
                    : throw new InvalidOperationException("unexpected " + request.Path)));
        var consent = Consent(profile);
        await using (var serviceDb = NewDb(owner))
        {
            var service = NewService(serviceDb, owner, factory, noteAsr: RealNoteAsr(serviceDb, owner));
            var result = await service.StartFromTaskAsync(new StartNoteAsrBatchFromTaskRequest(
                Guid.NewGuid(), source.TaskId, terminal.Revision, owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                    routeConfig.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-real", true, true),
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "synthetic full batch")),
                CancellationToken.None);
            Assert.Equal(source.TaskId, result.SourceTaskId);
            Assert.Equal(source.TotalSegments, result.Job.TotalItems);
            Assert.Equal(source.TotalSegments, result.Task.TotalSegments);
            Assert.NotEqual(source.TaskId, result.Task.TaskId);
        }
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(1, factory.CreateCalls);
        await CleanupAsync(owner);
    }

    [SkippableTheory]
    [InlineData("none")]
    [InlineData("before-upload")]
    [InlineData("after-claim")]
    [InlineData("before-create")]
    public async Task Segment_batch_retranscription_sends_only_the_selected_audio_and_honors_disposition(
        string dispositionBoundary)
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate, "segment-batch");
        var (source, route) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
        var parent = await Tasks(owner).UpdateAsync(owner, source.TaskId, current =>
        {
            foreach (var step in current.Steps)
            {
                step.Current.Status = "Succeeded";
                step.AdoptTranscript($"original {step.Index}");
            }
            current.CompletionAcknowledged = true;
        }, CancellationToken.None);
        var selected = parent.Steps[1];
        var expectedAudio = await Materials(owner).ReadAudioRangeAsync(owner, material.Upload.VersionId,
            NoteAsrPlan.SourcesOrLegacy(selected), 0, selected.Samples, CancellationToken.None);
        var factory = new SyntheticFactory((request, _) => Task.FromResult((request.Method.Method, request.Path) switch
        {
            ("POST", "/v1/files") => UploadOk(),
            ("POST", "/v1/batches") => BatchOk("batch-segment-retry", total: 1),
            ("GET", "/v1/batches/batch-segment-retry") => BatchOk("batch-segment-retry", "completed",
                "file-segment-out", total: 1, completed: 1),
            ("GET", "/v1/files/file-segment-out/content") => FileContent(SuccessJsonl("seg-0")),
            _ => throw new InvalidOperationException("Unexpected Batch request " + request.Path)
        })) { CaptureUploads = true };
        try
        {
            await using var db = NewDb(owner);
            var asr = RealNoteAsr(db, owner);
            var batches = NewService(db, owner, factory, noteAsr: asr);
            var retry = new RetryNoteAsrRequest(Guid.NewGuid(), owner, parent.Revision, [1], Consent(profile),
                true, new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal, route.Revision, route.ConsentVersion,
                    true, NoteAsrExecutionMode.Batch, true));
            var child = await asr.RetranscribeSegmentAsync(source.TaskId, 1, retry, CancellationToken.None);
            Assert.Equal(1, child.SourceSegmentIndex);
            Assert.Equal(1, child.TotalSegments);
            var state = await Tasks(owner).ReadAsync(owner, child.TaskId, CancellationToken.None);
            DomainException? dispositionError = null;
            async Task TryMarkNoContent(CancellationToken ct)
            {
                var current = await Tasks(owner).ReadAsync(owner, source.TaskId, ct);
                try
                {
                    await asr.MarkNoContentAsync(source.TaskId, 1,
                        new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, current.Revision), ct);
                }
                catch (DomainException error)
                {
                    dispositionError = error;
                }
            }
            if (dispositionBoundary == "before-upload")
                batches.BeforeUploadForTests = TryMarkNoContent;
            else if (dispositionBoundary == "after-claim")
                batches.AfterDispatchClaimForTests = TryMarkNoContent;
            else if (dispositionBoundary == "before-create")
                batches.BeforeCreateForTests = TryMarkNoContent;

            await batches.DispatchSegmentRetryAsync(owner, state, CancellationToken.None);
            var job = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.TaskId == child.TaskId);
            Assert.Null(dispositionError);
            var current = await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None);
            Assert.Equal(dispositionBoundary != "none", current.Steps[1].NoContentMarked);
            if (dispositionBoundary == "before-upload")
            {
                Assert.Equal("batch_segment_superseded", job.LastErrorCode);
                Assert.Empty(factory.Requests);
                return;
            }
            if (dispositionBoundary == "after-claim")
            {
                Assert.Equal("batch_segment_superseded", job.LastErrorCode);
                Assert.Empty(factory.Requests);
                return;
            }
            if (dispositionBoundary == "before-create")
            {
                Assert.Equal("batch_segment_superseded", job.LastErrorCode);
                Assert.Equal(1, factory.UploadCalls);
                Assert.Equal(0, factory.CreateCalls);
                return;
            }

            Assert.Equal(1, factory.CreateCalls);
            var jsonl = Assert.Single(factory.Requests.Where(x => x.Path == "/v1/files")).Jsonl;
            using var line = JsonDocument.Parse(Assert.Single(jsonl!.Split('\n', StringSplitOptions.RemoveEmptyEntries)));
            Assert.Equal("seg-0", line.RootElement.GetProperty("custom_id").GetString());
            var audio = line.RootElement.GetProperty("body").GetProperty("messages")[0]
                .GetProperty("content")[0].GetProperty("input_audio").GetProperty("data").GetString();
            Assert.Equal(MimoAudioFormats.DataUrl("wav", expectedAudio), audio);

            await batches.PollAsync(job.Id, CancellationToken.None);
            var segments = await asr.SegmentsAsync(source.TaskId, 0, 20, CancellationToken.None);
            Assert.Equal("original 0", segments.Items[0].Transcript);
            Assert.Equal("Succeeded", segments.Items[1].RetranscriptionStatus);
            Assert.NotEqual("original 1", segments.Items[1].Transcript);
            Assert.False(string.IsNullOrWhiteSpace(segments.Items[1].Transcript));
            await batches.DispatchSegmentRetryAsync(owner, state, CancellationToken.None);
            Assert.Equal(1, factory.UploadCalls);
            Assert.Equal(1, factory.CreateCalls);
        }
        finally { await CleanupAsync(owner); }
    }

    [SkippableFact]
    public async Task No_content_disposition_cancels_a_batch_before_provider_upload()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "no-content-while-batch-creating");
        try
        {
            var (source, route) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var factory = new SyntheticFactory((request, _) => Task.FromResult((request.Method.Method, request.Path) switch
            {
                ("POST", "/v1/files") => UploadOk(),
                ("POST", "/v1/batches") => BatchOk("batch-creating-fence", total: source.TotalSegments),
                _ => throw new InvalidOperationException("Unexpected Batch request " + request.Path)
            }));
            var placeholderReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePlaceholder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var batchDb = NewDb(owner);
            var asr = RealNoteAsr(batchDb, owner);
            var batch = NewService(batchDb, owner, factory, noteAsr: asr);
            batch.BeforeProviderAudioForTests = async token =>
            {
                placeholderReached.TrySetResult();
                await releasePlaceholder.Task.WaitAsync(token);
            };
            var current = await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None);
            var submit = batch.StartFromTaskAsync(new StartNoteAsrBatchFromTaskRequest(
                source.TaskId, source.TaskId, current.Revision, owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, route.Revision,
                    route.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-creating-fence", true, true),
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "guard in-flight submission")),
                CancellationToken.None);

            NoteAsrTaskDto? marked = null;
            try
            {
                await placeholderReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await using var dispositionDb = NewDb(owner);
                var dispositionAsr = RealNoteAsr(dispositionDb, owner);
                var currentTask = await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None);
                marked = await dispositionAsr.MarkNoContentAsync(source.TaskId, 0,
                    new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, currentTask.Revision),
                    CancellationToken.None);
            }
            finally
            {
                releasePlaceholder.TrySetResult();
            }

            Assert.NotNull(marked);
            var result = await submit;
            Assert.Equal(source.TaskId, result.Task.TaskId);
            Assert.Equal(0, factory.UploadCalls);
            Assert.Equal(0, factory.CreateCalls);
            var after = await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None);
            Assert.True(after.Steps[0].NoContentMarked);
            var child = await Tasks(owner).ReadAsync(owner, result.Task.TaskId, CancellationToken.None);
            Assert.True(child.Steps[0].NoContentMarked);
        }
        finally { await CleanupAsync(owner); }
    }

    [SkippableFact]
    public async Task Parent_no_content_cancels_an_active_full_reprocess_child_before_upload()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "parent-no-content-submit");
        try
        {
            var (source, route) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var store = Tasks(owner);
            var completed = await store.UpdateAsync(owner, source.TaskId, state =>
            {
                foreach (var step in state.Steps)
                {
                    step.Current.Status = "Succeeded";
                    step.AdoptTranscript($"existing transcript {step.Index}");
                }
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);
            var factory = new SyntheticFactory((_, _) =>
                throw new InvalidOperationException("No provider request may follow an ancestor disposition"));
            var childReachedUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var db = NewDb(owner);
            var asr = RealNoteAsr(db, owner);
            var batch = NewService(db, owner, factory, noteAsr: asr);
            batch.BeforeUploadForTests = async token =>
            {
                childReachedUpload.TrySetResult();
                await releaseUpload.Task.WaitAsync(token);
            };

            var childTaskId = Guid.NewGuid();
            var submit = batch.StartFromTaskAsync(new StartNoteAsrBatchFromTaskRequest(
                childTaskId, source.TaskId, completed.Revision, owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, route.Revision,
                    route.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-full-reprocess-disposition", true, true),
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "full child scope fence")),
                CancellationToken.None);

            NoteAsrTaskDto? marked = null;
            try
            {
                await childReachedUpload.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var current = await store.ReadAsync(owner, source.TaskId, CancellationToken.None);
                marked = await asr.MarkNoContentAsync(source.TaskId, 0,
                    new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, current.Revision),
                    CancellationToken.None);
            }
            finally
            {
                releaseUpload.TrySetResult();
            }

            Assert.NotNull(marked);
            var result = await submit;
            Assert.Equal(childTaskId, result.Task.TaskId);
            Assert.Equal("Failed", result.Job.Status);
            Assert.Equal("batch_segment_superseded", result.Job.LastErrorCode);
            Assert.Equal(0, factory.UploadCalls);
            Assert.Equal(0, factory.CreateCalls);
            var child = await store.ReadAsync(owner, childTaskId, CancellationToken.None);
            Assert.True(child.Steps[0].NoContentMarked);
            Assert.Equal(source.TaskId, child.Steps[0].NoContentOriginTaskId);
        }
        finally { await CleanupAsync(owner); }
    }

    [SkippableFact]
    public async Task No_content_disposition_succeeds_while_provider_upload_is_pending_and_blocks_create()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "no-content-during-provider-upload");
        try
        {
            var (source, route) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var ready = await Tasks(owner).UpdateAsync(owner, source.TaskId, state =>
            {
                foreach (var step in state.Steps)
                {
                    step.Current.Status = "Succeeded";
                    step.AdoptTranscript($"existing transcript {step.Index}");
                }
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);
            var uploadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var factory = new SyntheticFactory(async (request, token) =>
            {
                if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                {
                    uploadStarted.TrySetResult();
                    await releaseUpload.Task.WaitAsync(token);
                    return UploadOk();
                }
                throw new InvalidOperationException("No Batch create is allowed after NoContent");
            });
            await using var submitDb = NewDb(owner);
            var asr = RealNoteAsr(submitDb, owner);
            var batch = NewService(submitDb, owner, factory, noteAsr: asr);
            var childTaskId = Guid.NewGuid();
            var submit = batch.StartFromTaskAsync(new StartNoteAsrBatchFromTaskRequest(
                childTaskId, source.TaskId, ready.Revision, owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, route.Revision,
                    route.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-upload-race", true, true),
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "no-content during upload")),
                CancellationToken.None);
            await uploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await using var dispositionDb = NewDb(owner);
            var dispositionService = RealNoteAsr(dispositionDb, owner);
            var current = await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None);
            var marked = await dispositionService.MarkNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, current.Revision),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True((await Tasks(owner).ReadAsync(owner, marked.TaskId, CancellationToken.None)).Steps[0].NoContentMarked);

            releaseUpload.TrySetResult();
            var result = await submit;
            var persisted = await dbJobAsync(owner, result.Job.Id);
            Assert.Equal("Failed", persisted.Status);
            Assert.Equal("batch_segment_superseded", persisted.LastErrorCode);
            Assert.NotNull(persisted.InputFileId);
            Assert.Equal(1, factory.UploadCalls);
            Assert.Equal(0, factory.CreateCalls);
        }
        finally { await CleanupAsync(owner); }

        static async Task<NoteAsrBatchJobEntity> dbJobAsync(Guid userId, Guid jobId)
        {
            await using var db = NewDb(userId);
            return await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
        }
    }

    [SkippableFact]
    public async Task No_content_disposition_succeeds_while_provider_create_is_pending_and_keeps_result_evidence()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "no-content-during-provider-create");
        try
        {
            var (source, route) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var ready = await Tasks(owner).UpdateAsync(owner, source.TaskId, state =>
            {
                foreach (var step in state.Steps)
                {
                    step.Current.Status = "Succeeded";
                    step.AdoptTranscript($"existing transcript {step.Index}");
                }
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);
            var createStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var factory = new SyntheticFactory(async (request, token) =>
            {
                if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/files", StringComparison.Ordinal))
                    return UploadOk();
                if (request.Method == HttpMethod.Post && request.Path.EndsWith("/v1/batches", StringComparison.Ordinal))
                {
                    createStarted.TrySetResult();
                    await releaseCreate.Task.WaitAsync(token);
                    return BatchOk("batch-no-content-inflight", total: source.TotalSegments);
                }
                if (request.Method == HttpMethod.Get && request.Path.EndsWith(
                        "/v1/batches/batch-no-content-inflight", StringComparison.Ordinal))
                    return BatchOk("batch-no-content-inflight", "completed", "file-no-content-inflight-out",
                        total: source.TotalSegments, completed: source.TotalSegments);
                if (request.Method == HttpMethod.Get && request.Path.EndsWith(
                        "/v1/files/file-no-content-inflight-out/content", StringComparison.Ordinal))
                    return FileContent(SuccessJsonl("seg-0"));
                throw new InvalidOperationException("Unexpected provider request " + request.Path);
            });
            await using var submitDb = NewDb(owner);
            var asr = RealNoteAsr(submitDb, owner);
            var batch = NewService(submitDb, owner, factory, noteAsr: asr);
            var childTaskId = Guid.NewGuid();
            var submit = batch.StartFromTaskAsync(new StartNoteAsrBatchFromTaskRequest(
                childTaskId, source.TaskId, ready.Revision, owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, route.Revision,
                    route.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-create-race", true, true),
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "no-content during create")),
                CancellationToken.None);
            await createStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await using var dispositionDb = NewDb(owner);
            var dispositionService = RealNoteAsr(dispositionDb, owner);
            var current = await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None);
            var marked = await dispositionService.MarkNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, current.Revision),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True((await Tasks(owner).ReadAsync(owner, marked.TaskId, CancellationToken.None)).Steps[0].NoContentMarked);

            releaseCreate.TrySetResult();
            var result = await submit;
            Assert.Equal("batch-no-content-inflight", result.Job.BatchId);
            await batch.PollAsync(result.Job.Id, CancellationToken.None);
            var child = await Tasks(owner).ReadAsync(owner, childTaskId, CancellationToken.None);
            Assert.True(child.Steps[0].NoContentMarked);
            Assert.Equal("NoContent", child.Steps[0].Current.Status);
            await using var verifyDb = NewDb(owner);
            Assert.True(await verifyDb.NoteAsrSegmentEvidence.AsNoTracking()
                .AnyAsync(x => x.AttemptId == child.AttemptId));
            Assert.Equal(1, factory.CreateCalls);
        }
        finally { await CleanupAsync(owner); }
    }

    [SkippableFact]
    public async Task No_content_mark_before_full_reprocess_is_inherited_and_not_submitted()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "full-reprocess-inherits-no-content");
        try
        {
            var (source, route) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var store = Tasks(owner);
            var current = await store.ReadAsync(owner, source.TaskId, CancellationToken.None);
            await using var db = NewDb(owner);
            var asr = RealNoteAsr(db, owner);
            var marked = await asr.MarkNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, current.Revision),
                CancellationToken.None);
            Assert.True((await store.ReadAsync(owner, marked.TaskId, CancellationToken.None)).Steps[0].NoContentMarked);
            var ready = await store.UpdateAsync(owner, source.TaskId, state =>
            {
                state.Steps[1].Current.Status = "Succeeded";
                state.Steps[1].AdoptTranscript("existing transcript");
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);

            var factory = new SyntheticFactory((request, _) => Task.FromResult(
                (request.Method.Method, request.Path) switch
                {
                    ("POST", "/v1/files") => UploadOk(),
                    ("POST", "/v1/batches") => BatchOk("batch-inherited-no-content", total: 1),
                    _ => throw new InvalidOperationException("Unexpected Batch request " + request.Path)
                })) { CaptureUploads = true };
            var batch = NewService(db, owner, factory, noteAsr: asr);
            var result = await batch.StartFromTaskAsync(new StartNoteAsrBatchFromTaskRequest(
                Guid.NewGuid(), source.TaskId, ready.Revision, owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, route.Revision,
                    route.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-inherited-no-content", true, true),
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "preserve empty segment")),
                CancellationToken.None);

            var child = await store.ReadAsync(owner, result.Task.TaskId, CancellationToken.None);
            Assert.True(child.Steps[0].NoContentMarked);
            Assert.Equal("NoContent", child.Steps[0].Current.Status);
            Assert.False(child.Steps[1].NoContentMarked);
            Assert.Equal(1, factory.UploadCalls);
            Assert.Equal(1, factory.CreateCalls);
            using var line = JsonDocument.Parse(Assert.Single(factory.Requests.Single(x => x.Path == "/v1/files")
                .Jsonl!.Split('\n', StringSplitOptions.RemoveEmptyEntries)));
            Assert.Equal("seg-1", line.RootElement.GetProperty("custom_id").GetString());
        }
        finally { await CleanupAsync(owner); }
    }

    [SkippableFact]
    public async Task Initial_batch_submission_excludes_segments_marked_no_content()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "initial-no-content-batch");
        try
        {
            var (source, route) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var firstAudio = await Materials(owner).ReadAudioRangeAsync(owner, material.Upload.VersionId,
                NoteAsrPlan.SourcesOrLegacy((await Tasks(owner).ReadAsync(owner, source.TaskId,
                    CancellationToken.None)).Steps[0]), 0, NoteAsrPlan.SampleRate, CancellationToken.None);
            var current = await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None);
            await using var db = NewDb(owner);
            var asr = RealNoteAsr(db, owner);
            var marked = await asr.MarkNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, current.Revision), CancellationToken.None);
            var factory = new SyntheticFactory((request, _) => Task.FromResult((request.Method.Method, request.Path) switch
            {
                ("POST", "/v1/files") => UploadOk(),
                ("POST", "/v1/batches") => BatchOk("batch-initial-no-content", total: 1),
                _ => throw new InvalidOperationException("Unexpected Batch request " + request.Path)
            })) { CaptureUploads = true };
            var batch = NewService(db, owner, factory, noteAsr: asr);
            var result = await batch.StartFromTaskAsync(new StartNoteAsrBatchFromTaskRequest(
                source.TaskId, source.TaskId, marked.Revision, owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, route.Revision,
                    route.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-initial-no-content", true, true),
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "skip confirmed empty")),
                CancellationToken.None);
            Assert.Equal(1, result.Job.TotalItems);
            var line = JsonDocument.Parse(Assert.Single(factory.Requests.Single(x => x.Path == "/v1/files")
                .Jsonl!.Split('\n', StringSplitOptions.RemoveEmptyEntries)));
            using (line)
            {
                Assert.Equal("seg-1", line.RootElement.GetProperty("custom_id").GetString());
                var audio = line.RootElement.GetProperty("body").GetProperty("messages")[0]
                    .GetProperty("content")[0].GetProperty("input_audio").GetProperty("data").GetString();
                Assert.NotEqual(MimoAudioFormats.DataUrl("wav", firstAudio), audio);
            }
        }
        finally { await CleanupAsync(owner); }
    }

    [SkippableFact]
    public async Task No_content_mark_keeps_running_batch_result_in_evidence_without_replacing_disposition()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "full-reprocess-no-content-batch");
        try
        {
            var (source, route) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var current = await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None);
            await using var db = NewDb(owner);
            var asr = RealNoteAsr(db, owner);
            await asr.MarkNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, current.Revision), CancellationToken.None);
            var finished = await Tasks(owner).UpdateAsync(owner, source.TaskId, state =>
            {
                state.Steps[1].Current.Status = "Succeeded";
                state.Steps[1].AdoptTranscript("existing transcript");
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);
            var factory = new SyntheticFactory((request, _) => Task.FromResult((request.Method.Method, request.Path) switch
            {
                ("POST", "/v1/files") => UploadOk(),
                ("POST", "/v1/batches") => BatchOk("batch-full-no-content", total: 1),
                ("GET", "/v1/batches/batch-full-no-content") => BatchOk("batch-full-no-content", "completed",
                    "file-full-no-content-out", total: 1, completed: 1),
                ("GET", "/v1/files/file-full-no-content-out/content") => FileContent(SuccessJsonl("seg-1")),
                _ => throw new InvalidOperationException("Unexpected Batch request " + request.Path)
            })) { CaptureUploads = true };
            var batch = NewService(db, owner, factory, noteAsr: asr);
            var result = await batch.StartFromTaskAsync(new StartNoteAsrBatchFromTaskRequest(
                Guid.NewGuid(), source.TaskId, finished.Revision, owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, route.Revision,
                    route.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-full-no-content", true, true),
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "reprocess remaining content")),
                CancellationToken.None);
            Assert.Equal(1, factory.UploadCalls);
            Assert.Equal(1, factory.CreateCalls);
            var currentParent = await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None);
            var marked = await asr.MarkNoContentAsync(source.TaskId, 1,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, currentParent.Revision),
                CancellationToken.None);
            var markedState = await Tasks(owner).ReadAsync(owner, marked.TaskId, CancellationToken.None);
            Assert.True(markedState.Steps.Single(x => x.Index == 1).NoContentMarked);

            await batch.PollAsync(result.Job.Id, CancellationToken.None);
            Assert.Equal("Completed", (await batch.GetAsync(result.Job.Id, CancellationToken.None)).Status);
            var child = await Tasks(owner).ReadAsync(owner, result.Task.TaskId, CancellationToken.None);
            Assert.True(child.Steps[0].NoContentMarked);
            Assert.Equal("NoContent", child.Steps[0].Current.Status);
            Assert.True(child.Steps[1].NoContentMarked);
            Assert.Equal("NoContent", child.Steps[1].Current.Status);
            Assert.Equal("existing transcript", child.Steps[1].NoContentPreviousTranscript);
            var segments = await asr.SegmentsAsync(source.TaskId, 0, 20, CancellationToken.None);
            Assert.True(segments.Items.Single(x => x.Index == 1).NoContentMarked);
            Assert.Null(segments.Items.Single(x => x.Index == 1).Transcript);
            Assert.Equal(1, factory.UploadCalls);
            Assert.Equal(1, factory.CreateCalls);
        }
        finally { await CleanupAsync(owner); }
    }

    [SkippableFact]
    public async Task Late_batch_receipt_after_no_content_restore_stays_in_history_without_replacing_restored_text()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "batch-restore-epoch");
        try
        {
            var (source, route) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var ready = await Tasks(owner).UpdateAsync(owner, source.TaskId, state =>
            {
                foreach (var step in state.Steps)
                {
                    step.Current.Status = "Succeeded";
                    step.AdoptTranscript($"restored transcript {step.Index}");
                }
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);
            await using var db = NewDb(owner);
            var asr = RealNoteAsr(db, owner);
            var factory = new SyntheticFactory((request, _) => Task.FromResult((request.Method.Method, request.Path) switch
            {
                ("POST", "/v1/files") => UploadOk(),
                ("POST", "/v1/batches") => BatchOk("batch-restore-epoch", total: 2),
                ("GET", "/v1/batches/batch-restore-epoch") => BatchOk("batch-restore-epoch", "completed",
                    "file-restore-epoch-out", total: 2, completed: 2),
                ("GET", "/v1/files/file-restore-epoch-out/content") =>
                    FileContent(SuccessJsonl("seg-0", "seg-1")),
                _ => throw new InvalidOperationException("Unexpected Batch request " + request.Path)
            })) { CaptureUploads = true };
            var batch = NewService(db, owner, factory, noteAsr: asr);
            var result = await batch.StartFromTaskAsync(new StartNoteAsrBatchFromTaskRequest(
                Guid.NewGuid(), source.TaskId, ready.Revision, owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, route.Revision,
                    route.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-batch-restore-epoch", true, true),
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "verify stale batch result")),
                CancellationToken.None);

            var childId = result.Task.TaskId;
            var withReadableText = await Tasks(owner).UpdateAsync(owner, childId, state =>
            {
                state.Steps[0].Current.Status = "Succeeded";
                state.Steps[0].AdoptTranscript("keep this text");
            }, CancellationToken.None);
            var marked = await asr.MarkNoContentAsync(childId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, withReadableText.Revision),
                CancellationToken.None);
            await asr.RestoreNoContentAsync(childId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, marked.Revision),
                CancellationToken.None);
            var restoredState = await Tasks(owner).ReadAsync(owner, childId, CancellationToken.None);
            var restoredEvidenceId = restoredState.Steps[0].Current.EvidenceId;
            var restoredEpoch = restoredState.Steps[0].ExecutionEpoch;

            await batch.PollAsync(result.Job.Id, CancellationToken.None);
            var finalState = await Tasks(owner).ReadAsync(owner, childId, CancellationToken.None);
            var segment = (await asr.SegmentsAsync(childId, 0, 20, CancellationToken.None)).Items[0];
            Assert.False(segment.NoContentMarked);
            Assert.Equal("keep this text", segment.Transcript);
            Assert.Equal("Succeeded", segment.Status);
            Assert.Equal(restoredEvidenceId, finalState.Steps[0].Current.EvidenceId);
            Assert.Equal(restoredEpoch, finalState.Steps[0].ExecutionEpoch);

            var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.Id == finalState.AttemptId);
            var lateEvidence = await db.NoteAsrSegmentEvidence.AsNoTracking().SingleAsync(x =>
                x.OwnerId == owner && x.AttemptId == attempt.Id && x.SegmentIndex == 0 && x.ReceiptKind == "batch");
            Assert.False(NoteAsrAcceptedEvidence.MatchesStep(lateEvidence, finalState.Steps[0]));
        }
        finally { await CleanupAsync(owner); }
    }

    [SkippableFact]
    public async Task No_content_disposition_propagates_and_restores_nested_full_reprocess_descendants()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "nested-reprocess-no-content");
        try
        {
            var (source, _) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var store = Tasks(owner);
            var completedSource = await store.UpdateAsync(owner, source.TaskId, state =>
            {
                foreach (var step in state.Steps)
                {
                    step.Current.Status = "Succeeded";
                    step.AdoptTranscript("existing transcript");
                }
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);

            var childTaskId = Guid.NewGuid();
            var childRequest = completedSource.Request with
            {
                TaskId = childTaskId,
                ParentTaskId = source.TaskId,
                ReprocessReason = "nested no-content fencing"
            };
            var version = await Materials(owner).GetAsync(owner, completedSource.Request.VersionId,
                CancellationToken.None);
            var child = await store.CreateAsync(owner, childRequest, version, CloneSteps(completedSource.Steps),
                completedSource.Request.Route, NoteAsrExecutionMode.Batch, completedSource.SamplesPerCall,
                CancellationToken.None);
            var completedChild = await store.UpdateAsync(owner, childTaskId, state =>
            {
                foreach (var step in state.Steps)
                {
                    step.Current.Status = "Succeeded";
                    step.AdoptTranscript("child transcript");
                }
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);

            var grandchildTaskId = Guid.NewGuid();
            var grandchildRequest = completedChild.Request with
            {
                TaskId = grandchildTaskId,
                ParentTaskId = childTaskId,
                ReprocessReason = "nested no-content fencing"
            };
            await store.CreateAsync(owner, grandchildRequest, version, CloneSteps(completedChild.Steps),
                completedChild.Request.Route, NoteAsrExecutionMode.Batch, completedChild.SamplesPerCall,
                CancellationToken.None);

            await using var db = NewDb(owner);
            var current = await store.ReadAsync(owner, source.TaskId, CancellationToken.None);
            var asr = RealNoteAsr(db, owner, store);
            var operationId = Guid.NewGuid();
            var injected = 0;
            store.CheckpointWriteFailureForTests = state => state.Request.TaskId == childTaskId &&
                Interlocked.Exchange(ref injected, 1) == 0
                    ? new IOException("synthetic descendant checkpoint failure")
                    : null;
            await Assert.ThrowsAsync<IOException>(() => asr.MarkNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(operationId, owner, current.Revision),
                CancellationToken.None));
            store.CheckpointWriteFailureForTests = null;
            var marked = await asr.MarkNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(operationId, owner, current.Revision),
                CancellationToken.None);
            Assert.True((await store.ReadAsync(owner, marked.TaskId, CancellationToken.None)).Steps[0].NoContentMarked);
            var markedChild = await store.ReadAsync(owner, childTaskId, CancellationToken.None);
            var markedGrandchild = await store.ReadAsync(owner, grandchildTaskId, CancellationToken.None);
            Assert.True(markedChild.Steps[0].NoContentMarked);
            Assert.True(markedGrandchild.Steps[0].NoContentMarked);

            var restored = await asr.RestoreNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, marked.Revision),
                CancellationToken.None);
            Assert.False((await store.ReadAsync(owner, restored.TaskId, CancellationToken.None)).Steps[0].NoContentMarked);
            markedChild = await store.ReadAsync(owner, childTaskId, CancellationToken.None);
            markedGrandchild = await store.ReadAsync(owner, grandchildTaskId, CancellationToken.None);
            Assert.False(markedChild.Steps[0].NoContentMarked);
            Assert.False(markedGrandchild.Steps[0].NoContentMarked);
            Assert.Equal("existing transcript", markedChild.Steps[0].DisplayedTranscript);
            Assert.Equal(source.TaskId, child.Request.ParentTaskId);
            Assert.Equal(childTaskId, grandchildRequest.ParentTaskId);
        }
        finally { await CleanupAsync(owner); }

        static List<NoteAsrStep> CloneSteps(List<NoteAsrStep> steps) =>
            JsonSerializer.Deserialize<List<NoteAsrStep>>(JsonSerializer.Serialize(steps))
            ?? throw new InvalidDataException("Could not clone ASR task steps for the test");
    }

    [SkippableFact]
    public async Task Ancestor_no_content_blocks_segment_batch_retry_when_descendant_propagation_failed()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "segment-retry-ancestor-no-content");
        try
        {
            var (source, _) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var store = Tasks(owner);
            var completedSource = await store.UpdateAsync(owner, source.TaskId, state =>
            {
                foreach (var step in state.Steps)
                {
                    step.Current.Status = "Succeeded";
                    step.AdoptTranscript("root transcript");
                }
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);
            var factory = new SyntheticFactory((_, _) =>
                throw new InvalidOperationException("Ancestor NoContent must prevent provider upload"));

            await using var db = NewDb(owner);
            var asr = RealNoteAsr(db, owner, store);
            var childTaskId = Guid.NewGuid();
            var childRequest = new StartNoteAsrRequest(childTaskId, owner,
                completedSource.Request.VersionId, completedSource.Request.Consent,
                completedSource.Request.Language, completedSource.Request.Route,
                source.TaskId, "nested reprocess before disposition");
            _ = await asr.StartChainedForOwnerAsync(owner, childRequest, CancellationToken.None);
            var completedChild = await store.UpdateAsync(owner, childTaskId, state =>
            {
                foreach (var step in state.Steps)
                {
                    step.Current.Status = "Succeeded";
                    step.AdoptTranscript("child transcript");
                }
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);
            var segmentRetry = await asr.RetranscribeSegmentAsync(childTaskId, 0,
                new RetryNoteAsrRequest(Guid.NewGuid(), owner, completedChild.Revision, [0],
                    completedSource.Request.Consent, true, completedSource.Request.Route),
                CancellationToken.None);
            var segmentState = await store.ReadAsync(owner, segmentRetry.TaskId, CancellationToken.None);

            var injectionCount = 0;
            store.CheckpointWriteFailureForTests = state => state.Request.TaskId == childTaskId &&
                Interlocked.Exchange(ref injectionCount, 1) == 0
                    ? new IOException("synthetic full-child propagation failure") : null;
            var root = await store.ReadAsync(owner, source.TaskId, CancellationToken.None);
            await Assert.ThrowsAsync<IOException>(() => asr.MarkNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, root.Revision),
                CancellationToken.None));
            store.CheckpointWriteFailureForTests = null;

            var markedRoot = await store.ReadAsync(owner, source.TaskId, CancellationToken.None);
            var staleChild = await store.ReadAsync(owner, childTaskId, CancellationToken.None);
            var staleSegment = await store.ReadAsync(owner, segmentRetry.TaskId, CancellationToken.None);
            Assert.True(markedRoot.Steps[0].NoContentMarked);
            Assert.False(staleChild.Steps[0].NoContentMarked);
            Assert.False(staleSegment.Steps[0].NoContentMarked);

            var batch = NewService(db, owner, factory, noteAsr: asr);
            await batch.DispatchSegmentRetryAsync(owner, segmentState, CancellationToken.None);
            var failedJob = await db.NoteAsrBatchJobs.AsNoTracking()
                .SingleAsync(x => x.OwnerId == owner && x.TaskId == segmentRetry.TaskId);
            Assert.Equal("Failed", failedJob.Status);
            Assert.Equal("batch_segment_superseded", failedJob.LastErrorCode);
            Assert.Equal(0, factory.UploadCalls);
            Assert.Equal(0, factory.CreateCalls);
        }
        finally { await CleanupAsync(owner); }
    }

    [SkippableFact]
    public async Task Ancestor_restore_keeps_a_descendant_marked_with_a_reused_operation_id()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "nested-no-content-operation-scope");
        try
        {
            var (source, _) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
            var store = Tasks(owner);
            var completedSource = await store.UpdateAsync(owner, source.TaskId, state =>
            {
                foreach (var step in state.Steps)
                {
                    step.Current.Status = "Succeeded";
                    step.AdoptTranscript("existing transcript");
                    step.DisplayedReceiptKind = "batch-item";
                    step.DisplayedProviderHandle = "provider-handle";
                    step.DisplayedCoverageJson = "{\"segmentIndex\":0}";
                }
                state.CompletionAcknowledged = true;
            }, CancellationToken.None);

            await using var db = NewDb(owner);
            var asr = RealNoteAsr(db, owner);
            var sharedOperationId = Guid.NewGuid();
            var markedParent = await asr.MarkNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(sharedOperationId, owner, completedSource.Revision),
                CancellationToken.None);

            var childTaskId = Guid.NewGuid();
            var childRequest = completedSource.Request with
            {
                TaskId = childTaskId,
                ParentTaskId = source.TaskId,
                ReprocessReason = "operation ids are task-scoped"
            };
            var childSteps = JsonSerializer.Deserialize<List<NoteAsrStep>>(JsonSerializer.Serialize(completedSource.Steps))
                ?? throw new InvalidDataException("Could not clone ASR task steps for the test");
            childSteps[0].DisplayedReceiptKind = null;
            childSteps[0].DisplayedProviderHandle = null;
            childSteps[0].DisplayedCoverageJson = null;
            var version = await Materials(owner).GetAsync(owner, completedSource.Request.VersionId,
                CancellationToken.None);
            await store.CreateAsync(owner, childRequest, version, childSteps, completedSource.Request.Route,
                NoteAsrExecutionMode.Batch, completedSource.SamplesPerCall, CancellationToken.None);

            var inheritedChild = await store.ReadAsync(owner, childTaskId, CancellationToken.None);
            Assert.True(inheritedChild.Steps[0].NoContentMarked);
            Assert.Equal(source.TaskId, inheritedChild.Steps[0].NoContentOriginTaskId);
            Assert.Equal(sharedOperationId, inheritedChild.Steps[0].NoContentOriginOperationId);
            Assert.Equal("batch-item", inheritedChild.Steps[0].DisplayedReceiptKind);
            Assert.Equal("provider-handle", inheritedChild.Steps[0].DisplayedProviderHandle);
            Assert.Equal("{\"segmentIndex\":0}", inheritedChild.Steps[0].DisplayedCoverageJson);

            var restoredChild = await asr.RestoreNoContentAsync(childTaskId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, inheritedChild.Revision),
                CancellationToken.None);
            await asr.MarkNoContentAsync(childTaskId, 0,
                new NoteAsrSegmentDispositionRequest(sharedOperationId, owner, restoredChild.Revision),
                CancellationToken.None);
            var markedChild = await store.ReadAsync(owner, childTaskId, CancellationToken.None);
            Assert.True(markedChild.Steps[0].NoContentMarked);
            Assert.Equal(childTaskId, markedChild.Steps[0].NoContentOriginTaskId);
            await store.UpdateAsync(owner, childTaskId, state =>
            {
                state.Steps[0].NoContentOriginTaskId = null;
                state.Steps[0].NoContentOriginOperationId = null;
            }, CancellationToken.None);

            await asr.RestoreNoContentAsync(source.TaskId, 0,
                new NoteAsrSegmentDispositionRequest(Guid.NewGuid(), owner, markedParent.Revision),
                CancellationToken.None);
            var finalChild = await store.ReadAsync(owner, childTaskId, CancellationToken.None);
            Assert.True(finalChild.Steps[0].NoContentMarked);
            Assert.Null(finalChild.Steps[0].NoContentOriginTaskId);
            Assert.Null(finalChild.Steps[0].NoContentOriginOperationId);
            Assert.Contains(sharedOperationId, finalChild.SegmentOperations.Keys);
            Assert.Equal("batch-item", finalChild.Steps[0].DisplayedReceiptKind);
            Assert.Equal("provider-handle", finalChild.Steps[0].DisplayedProviderHandle);
            Assert.Equal("{\"segmentIndex\":0}", finalChild.Steps[0].DisplayedCoverageJson);

            var factory = new SyntheticFactory((_, _) =>
                throw new InvalidOperationException("Batch synchronization must not call the provider"));
            var batch = NewService(db, owner, factory, noteAsr: asr);
            await batch.SynchronizeNoContentDispositionsAsync(owner, finalChild, CancellationToken.None);
            finalChild = await store.ReadAsync(owner, childTaskId, CancellationToken.None);
            Assert.True(finalChild.Steps[0].NoContentMarked);
            Assert.Null(finalChild.Steps[0].NoContentOriginTaskId);
        }
        finally { await CleanupAsync(owner); }
    }

    [SkippableFact]
    public async Task Missing_ffmpeg_during_service_generation_uses_original_ogg_without_batch_decoder()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate,
            "ffmpeg-missing", opus: true);
        var (source, routeConfig) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
        await Tasks(owner).UpdateAsync(owner, source.TaskId, current =>
        {
            foreach (var step in current.Steps) step.Current.Status = "Succeeded";
            current.CompletionAcknowledged = true;
        }, CancellationToken.None);
        var terminal = NoteAsrTaskStore.Describe(await Tasks(owner)
            .ReadAsync(owner, source.TaskId, CancellationToken.None));
        Assert.Equal("Succeeded", terminal.Phase);

        var childTaskId = Guid.NewGuid();
        var factory = new SyntheticFactory((request, _) => Task.FromResult(
            (request.Method.Method, request.Path) switch
            {
                ("POST", "/v1/files") => UploadOk(),
                ("POST", "/v1/batches") => BatchOk("batch-ogg", total: source.TotalSegments),
                _ => throw new InvalidOperationException("Unexpected Batch request " + request.Path)
            })) { CaptureUploads = true };
        var options = new NoteMaterialUploadOptions
        {
            StorageRoot = StorageRoot(owner),
            MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024,
            FfmpegPath = Path.Combine(StorageRoot(owner), "missing-ffmpeg")
        };
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner, factory, noteAsr: RealNoteAsr(db, owner),
                materialsOptions: options);
            var result = await service.StartFromTaskAsync(
                ChildBatchRequest(owner, source.TaskId, terminal.Revision, childTaskId, routeConfig,
                    profile, "consent-missing-ffmpeg"), CancellationToken.None);
            Assert.Equal(source.TotalSegments, result.Job.TotalItems);
        }
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(1, factory.CreateCalls);
        var jsonl = Assert.Single(factory.Requests.Where(x => x.Path == "/v1/files")).Jsonl;
        Assert.NotNull(jsonl);
        foreach (var line in jsonl!.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var document = JsonDocument.Parse(line);
            var audio = document.RootElement.GetProperty("body").GetProperty("messages")[0]
                .GetProperty("content")[0].GetProperty("input_audio");
            Assert.Equal("ogg", audio.GetProperty("format").GetString());
            Assert.StartsWith("data:audio/ogg;base64,", audio.GetProperty("data").GetString(),
                StringComparison.Ordinal);
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Decode_failure_during_service_generation_keeps_child_queued_without_batch_or_provider()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        Skip.IfNot(FfmpegAvailable(),
            "CI waiver: GitHub-hosted ubuntu-latest in this workflow does not install FFmpeg; " +
            "service-level failure handling is covered by the missing-decoder test instead");
        var samples = NoteAsrPlan.SampleRate;
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(samples, "decode-failure",
            opus: true, opusAudio: UndecodableOpus(samples));
        var (source, routeConfig) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
        await Tasks(owner).UpdateAsync(owner, source.TaskId, current =>
        {
            foreach (var step in current.Steps) step.Current.Status = "Succeeded";
            current.CompletionAcknowledged = true;
        }, CancellationToken.None);
        var terminal = NoteAsrTaskStore.Describe(await Tasks(owner)
            .ReadAsync(owner, source.TaskId, CancellationToken.None));
        Assert.Equal("Succeeded", terminal.Phase);

        var childTaskId = Guid.NewGuid();
        var factory = new SyntheticFactory((_, _) =>
            throw new InvalidOperationException("decode failure must not call the provider"));
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner, factory, noteAsr: RealNoteAsr(db, owner));
            var error = await Assert.ThrowsAsync<DomainException>(() => service.StartFromTaskAsync(
                ChildBatchRequest(owner, source.TaskId, terminal.Revision, childTaskId, routeConfig,
                    profile, "consent-decode-failure"), CancellationToken.None));
            Assert.Equal(40001, error.ErrorCode);
            Assert.DoesNotContain(StorageRoot(owner), error.Message);
        }
        Assert.Empty(factory.Requests);
        await AssertChildQueuedWithoutBatchAsync(owner, childTaskId);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Distinct_full_child_is_rejected_for_queued_or_running_source()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate, "clone-guard");
        var (source, routeConfig) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
        Assert.Equal("Queued", source.Phase);
        var factory = new SyntheticFactory((_, _) => throw new InvalidOperationException("must not send"));
        var request = new StartNoteAsrBatchFromTaskRequest(Guid.NewGuid(), source.TaskId, source.Revision,
            owner, new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                routeConfig.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
            new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-guard", true, true),
            new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "queued clone"));

        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner, factory, noteAsr: RealNoteAsr(db, owner));
            var queued = await Assert.ThrowsAsync<DomainException>(() =>
                service.StartFromTaskAsync(request, CancellationToken.None));
            Assert.Equal(40901, queued.ErrorCode);
        }
        Assert.Empty(factory.Requests);
        await using (var db = NewDb(owner))
        {
            Assert.Equal(0, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == owner));
            Assert.Equal(1, await db.NoteAsrAttempts.CountAsync(x => x.OwnerId == owner));
            Assert.Equal(1, Tasks(owner).Enumerate(owner).Count());
        }

        // A running source is equally ineligible once the child id is new.
        await Tasks(owner).UpdateAsync(owner, source.TaskId, current =>
            current.Steps[0].Current.Status = "Running", CancellationToken.None);
        await using (var db = NewDb(owner))
        {
            var revision = (await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None)).Revision;
            var service = NewService(db, owner, factory, noteAsr: RealNoteAsr(db, owner));
            var running = await Assert.ThrowsAsync<DomainException>(() => service.StartFromTaskAsync(
                request with { ClientTaskId = Guid.NewGuid(), ExpectedSourceRevision = revision },
                CancellationToken.None));
            Assert.Equal(40901, running.ErrorCode);
        }
        Assert.Empty(factory.Requests);
        await using (var db = NewDb(owner))
        {
            Assert.Equal(0, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == owner));
            Assert.Equal(1, await db.NoteAsrAttempts.CountAsync(x => x.OwnerId == owner));
            Assert.Equal(1, Tasks(owner).Enumerate(owner).Count());
        }
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Initial_batch_submission_uses_the_prepared_task_without_cloning_or_recreating()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        var (material, _) = await SeedMaterialAsync(owner, NoteAsrPlan.SampleRate * 60);
        await using var seedDb = NewDb(owner);
        await seedDb.Database.EnsureCreatedAsync();
        await seedDb.NoteAsrBatchJobs.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        await seedDb.NoteAsrSegmentEvidence.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        await seedDb.NoteAsrAttempts.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        var suffix = owner.ToString("N")[..8];
        var now = DateTimeOffset.UtcNow;
        await seedDb.Users.AddAsync(new UserEntity
        {
            Id = owner, Username = "initial-" + suffix, Email = suffix + "@example.invalid",
            PasswordHash = "synthetic", IsActive = true
        });
        var profile = new AiModelProfileEntity
        {
            Id = Guid.NewGuid(), Revision = Guid.NewGuid(), Name = "Batch Initial " + suffix,
            NormalizedName = "batch-initial-" + suffix, BaseUrl = "https://api.example.invalid/v1/",
            Model = "mimo-v2.6-pro", Enabled = true, Capabilities = AiModelCapabilityFlags.Transcription,
            AsrPresetId = MimoMultimodalPreset.PresetId, AsrBatchBaseUrl = Origin.AbsoluteUri,
            ApiKeySecret = "synthetic-key", CreatedAt = now, UpdatedAt = now
        };
        var providerConnection = new AiProviderConnectionEntity
        {
            Id = Guid.NewGuid(), Name = "Batch Initial " + suffix + " dispatch",
            NormalizedName = "batch-initial-" + suffix + "-dispatch",
            StandardConcurrencyLimit = 4, BatchConcurrencyLimit = 1
        };
        profile.ProviderConnectionId = providerConnection.Id;
        await seedDb.AiModelProfiles.AddAsync(profile);
        await seedDb.AiProviderConnections.AddAsync(providerConnection);
        var runtime = await seedDb.AiModelRuntime.SingleOrDefaultAsync(x => x.Id == AiModelRuntimeEntity.SingletonId);
        if (runtime is null)
            await seedDb.AiModelRuntime.AddAsync(new AiModelRuntimeEntity
            {
                Id = AiModelRuntimeEntity.SingletonId, Revision = Guid.NewGuid(), Enabled = true,
                TranscriptionModelId = profile.Id
            });
        else
        {
            runtime.Enabled = true;
            runtime.TranscriptionModelId = profile.Id;
            runtime.Revision = Guid.NewGuid();
        }
        await seedDb.SaveChangesAsync();

        var (source, routeConfig) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
        Assert.Equal("Queued", source.Phase);
        Assert.Equal(NoteAsrExecutionMode.Batch, source.ExecutionMode);
        Assert.Equal("Queued", await seedDb.NoteAsrAttempts.Where(x => x.OwnerId == owner)
            .Select(x => x.State).SingleAsync());

        var factory = new SyntheticFactory((request, _) => Task.FromResult(
            request.Method == HttpMethod.Post && request.Path == "/v1/files"
                ? UploadOk()
                : request.Method == HttpMethod.Post && request.Path == "/v1/batches"
                    ? BatchOk("batch-initial", total: source.TotalSegments)
                    : throw new InvalidOperationException("unexpected " + request.Path)));
        var request0 = new StartNoteAsrBatchFromTaskRequest(source.TaskId, source.TaskId, source.Revision,
            owner, new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                routeConfig.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
            new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-initial", true, true),
            new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "initial trusted batch"));

        Guid jobId;
        await using (var probe = NewDb(owner))
        {
            var stateValue = await probe.NoteAsrAttempts.Where(x => x.OwnerId == owner)
                .Select(x => x.State).SingleAsync();
            Assert.Equal("Queued", stateValue);
        }
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner, factory, noteAsr: RealNoteAsr(db, owner));
            var result = await service.StartFromTaskAsync(request0, CancellationToken.None);
            Assert.Equal(source.TaskId, result.Task.TaskId);
            Assert.Equal(source.TaskId, result.SourceTaskId);
            Assert.Equal(source.TotalSegments, result.Job.TotalItems);
            jobId = result.Job.Id;
        }
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(1, factory.CreateCalls);
        await using (var db = NewDb(owner))
        {
            Assert.Equal(1, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == owner));
            Assert.Equal(1, await db.NoteAsrAttempts.CountAsync(x => x.OwnerId == owner));
            Assert.Equal(1, Tasks(owner).Enumerate(owner).Count());
        }

        await using (var db = NewDb(owner))
        {
            var revision = (await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None)).Revision;
            var service = NewService(db, owner, factory, noteAsr: RealNoteAsr(db, owner));
            var replay = await service.StartFromTaskAsync(request0 with { ExpectedSourceRevision = revision },
                CancellationToken.None);
            Assert.Equal(jobId, replay.Job.Id);
            Assert.Equal(source.TaskId, replay.Task.TaskId);
        }
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(1, factory.CreateCalls);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Initial_batch_replay_and_unfrozen_target_disagreement_never_resubmit()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var (owner, material, profile) = await SeedRealBatchOwnerAsync(NoteAsrPlan.SampleRate * 60, "replay");
        var (source, routeConfig) = await StartViaRealServiceAsync(owner, material, Guid.NewGuid(), profile);
        var factory = new SyntheticFactory((request, _) => Task.FromResult(
            request.Method == HttpMethod.Post && request.Path == "/v1/files"
                ? UploadOk()
                : request.Method == HttpMethod.Post && request.Path == "/v1/batches"
                    ? BatchOk("batch-replay", total: source.TotalSegments)
                    : throw new InvalidOperationException("unexpected " + request.Path)));
        var target = new NoteAsrBatchTarget(profile.Id, profile.Revision, "consent-replay", true, true);
        StartNoteAsrBatchFromTaskRequest Build(NoteAsrBatchTarget value, Guid configRevision, Guid revision) =>
            new(source.TaskId, source.TaskId, revision, owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, configRevision,
                    routeConfig.ConsentVersion, NoteAsrExecutionMode.Batch, true, true), value,
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, "replay scope"));

        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner, factory, noteAsr: RealNoteAsr(db, owner));
            var modelMismatch = await Assert.ThrowsAsync<DomainException>(() => service.StartFromTaskAsync(
                Build(target with { ModelRevision = Guid.NewGuid() }, routeConfig.Revision, source.Revision),
                CancellationToken.None));
            Assert.Equal(40901, modelMismatch.ErrorCode);
            var routeMismatch = await Assert.ThrowsAsync<DomainException>(() => service.StartFromTaskAsync(
                Build(target, Guid.NewGuid(), source.Revision), CancellationToken.None));
            Assert.Equal(40901, routeMismatch.ErrorCode);
            var consentMismatch = await Assert.ThrowsAsync<DomainException>(() => service.StartFromTaskAsync(
                Build(target with { ModelId = Guid.NewGuid() }, routeConfig.Revision, source.Revision),
                CancellationToken.None));
            Assert.Equal(40901, consentMismatch.ErrorCode);
        }
        Assert.Empty(factory.Requests);
        await using (var db = NewDb(owner))
        {
            Assert.Equal(0, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == owner));
            var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x => x.OwnerId == owner);
            Assert.Equal("Queued", attempt.State);
            Assert.Equal(profile.Revision, attempt.ModelRevision);
            Assert.Equal(profile.Id, attempt.ModelId);
            Assert.Equal(routeConfig.Revision, attempt.ConfigRevision);
        }

        Guid jobId;
        await using (var db = NewDb(owner))
        {
            var service = NewService(db, owner, factory, noteAsr: RealNoteAsr(db, owner));
            jobId = (await service.StartFromTaskAsync(
                Build(target, routeConfig.Revision, source.Revision), CancellationToken.None)).Job.Id;
        }
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(1, factory.CreateCalls);

        // Configuration drift and a terminal attempt must not turn an identity replay into a resubmit.
        await AddRouteConfigAsync(owner, profile.Id, "route-consent-drifted");
        await using (var db = NewDb(owner))
        {
            await db.NoteAsrAttempts.Where(x => x.OwnerId == owner)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, "Succeeded"));
        }
        await using (var db = NewDb(owner))
        {
            var revision = (await Tasks(owner).ReadAsync(owner, source.TaskId, CancellationToken.None)).Revision;
            var service = NewService(db, owner, factory, noteAsr: RealNoteAsr(db, owner));
            var replay = await service.StartFromTaskAsync(
                Build(target, routeConfig.Revision, revision), CancellationToken.None);
            Assert.Equal(jobId, replay.Job.Id);
            Assert.Equal(source.TaskId, replay.Task.TaskId);
        }
        Assert.Equal(1, factory.UploadCalls);
        Assert.Equal(1, factory.CreateCalls);
        await CleanupAsync(owner);
    }

    [SkippableFact]
    public async Task Retry_failed_items_creates_a_failed_only_child_and_completes_after_inheritance()
    {
        Skip.If(string.IsNullOrWhiteSpace(ConnectionString), "PIM_ASR516_PG is not configured");
        var seed = await SeedAsync();
        var parentPolls = 0;
        var firstChildPolls = 0;
        var secondChildPolls = 0;
        var creates = 0;
        var factory = new SyntheticFactory((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.Path == "/v1/files")
                return Task.FromResult(UploadOk());
            if (request.Method == HttpMethod.Post && request.Path == "/v1/batches")
            {
                return Task.FromResult(Interlocked.Increment(ref creates) switch
                {
                    1 => BatchOk("batch-parent-1", total: 2),
                    2 => BatchOk("batch-child-1", total: 1),
                    _ => BatchOk("batch-child-2", total: 1)
                });
            }
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-parent-1")
                return Task.FromResult(Interlocked.Increment(ref parentPolls) == 1
                    ? BatchOk("batch-parent-1", "in_progress", total: 2, completed: 0, failed: 0)
                    : BatchOk("batch-parent-1", "completed", "file-out", "file-err", 2, 1, 1));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-child-1")
                return Task.FromResult(Interlocked.Increment(ref firstChildPolls) == 1
                    ? BatchOk("batch-child-1", "completed", null, "file-child-1-err", 1, 0, 1)
                    : BatchOk("batch-child-1", "completed", null, "file-child-1-err", 1, 0, 1));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/batches/batch-child-2")
                return Task.FromResult(Interlocked.Increment(ref secondChildPolls) is 1 or 2
                    ? BatchOk("batch-child-2", "completed", "file-child-2-out", null, 1, 1, 0)
                    : BatchOk("batch-child-2", "completed", "file-child-2-out", null, 1, 1, 0));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-out/content")
                return Task.FromResult(FileContent(SuccessJsonl("seg-0")));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-err/content")
                return Task.FromResult(FileContent(ErrorJsonl()));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-child-1-err/content")
                return Task.FromResult(FileContent(ErrorJsonl()));
            if (request.Method == HttpMethod.Get && request.Path == "/v1/files/file-child-2-out/content")
                return Task.FromResult(FileContent(SuccessJsonl("seg-1")));
            throw new InvalidOperationException("unexpected synthetic request " + request.Path);
        });
        Guid firstChildTaskId;
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, noteAsr: RealNoteAsr(db, seed.Owner));
            var parent = await StartAsync(service, seed);
            await service.PollAsync(parent.Id, CancellationToken.None);
            await service.PollAsync(parent.Id, CancellationToken.None);
            await service.PollAsync(parent.Id, CancellationToken.None);
        }
        // The retry route consent is frozen after the parent job already ran. Rotating the account
        // route before Start would be a real consent drift, which the batch guard now rejects.
        var routeConfig = await AddRouteConfigAsync(seed.Owner, seed.ProfileId, "route-consent-1");
        await using (var db = NewDb(seed.Owner))
        {
            var parent = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.OwnerId == seed.Owner);
            Assert.Equal("Completed", parent.Status);
            Assert.Equal(1, parent.FailedItems);
            var service = NewService(db, seed.Owner, factory, noteAsr: RealNoteAsr(db, seed.Owner));
            var result = await service.RetryFailedItemsAsync(new RetryFailedNoteAsrBatchRequest(
                Guid.NewGuid(), parent.Id, seed.Owner,
                new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                    routeConfig.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                new NoteAsrBatchTarget(seed.ProfileId, seed.ProfileRevision, "consent-1", true, true),
                new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Quality, "retry failed slice v2")),
                CancellationToken.None);
            firstChildTaskId = result.Task.TaskId;
            Assert.Equal(seed.TaskId, result.SourceTaskId);
            Assert.NotEqual(seed.TaskId, firstChildTaskId);
            Assert.Equal(1, result.Job.TotalItems);
            var firstJob = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == result.Job.Id);
            Assert.Equal(new[] { "seg-1" }, JsonSerializer.Deserialize<string[]>(firstJob.ExpectedCustomIdsJson) ?? []);
            var child = await Tasks(seed.Owner).ReadAsync(seed.Owner, firstChildTaskId, CancellationToken.None);
            Assert.Equal(seed.TaskId, child.ParentTaskId);
            Assert.Equal("Succeeded", child.Steps[0].Current.Status);
            Assert.True(child.Steps[1].Current.Status == "Running",
                $"Batch status {result.Job.Status}, error {result.Job.LastErrorCode}: {result.Job.LastErrorMessage}");
            var attempts = await db.NoteAsrAttempts.AsNoTracking()
                .Where(x => x.OwnerId == seed.Owner && x.TaskId == firstChildTaskId).ToListAsync();
            Assert.Single(attempts);
            Assert.NotEqual(seed.AttemptId, attempts[0].Id);
            var inherited = await db.NoteAsrSegmentEvidence.AsNoTracking().SingleAsync(x =>
                x.AttemptId == attempts[0].Id && x.SegmentIndex == 0);
            Assert.Equal("inherited", inherited.ReceiptKind);
            using var coverage = JsonDocument.Parse(inherited.CoverageJson!);
            Assert.Equal(seed.AttemptId, coverage.RootElement.GetProperty("parentAttemptId").GetGuid());
            Assert.True(NoteAsrSourceAudit.MatchesSourceSpans(coverage.RootElement.GetProperty("sourceSpans"),
                NoteAsrPlan.ToSourceSpans(child.Steps[0])));
        }
        Assert.Equal(2, factory.UploadCalls);
        Assert.Equal(2, factory.CreateCalls);

        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, noteAsr: RealNoteAsr(db, seed.Owner));
            var childJob = await db.NoteAsrBatchJobs.AsNoTracking()
                .SingleAsync(x => x.OwnerId == seed.Owner && x.TaskId == firstChildTaskId);
            await service.PollAsync(childJob.Id, CancellationToken.None);
            await service.PollAsync(childJob.Id, CancellationToken.None);
            await service.PollAsync(childJob.Id, CancellationToken.None);
        }
        await using (var db = NewDb(seed.Owner))
        {
            var childJob = await db.NoteAsrBatchJobs.AsNoTracking()
                .SingleAsync(x => x.OwnerId == seed.Owner && x.TaskId == firstChildTaskId);
            Assert.Equal("Completed", childJob.Status);
            Assert.Equal(1, childJob.FailedItems);
            var partialState = await Tasks(seed.Owner).ReadAsync(seed.Owner, firstChildTaskId, CancellationToken.None);
            var partial = NoteAsrTaskStore.Describe(partialState);
            Assert.NotEqual("Succeeded", partial.Phase);
            Assert.Equal("Succeeded", partialState.Steps[0].Current.Status);
            Assert.NotEqual("Succeeded", partialState.Steps[1].Current.Status);
        }

        Guid secondChildTaskId;
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, noteAsr: RealNoteAsr(db, seed.Owner));
            var partialJob = await db.NoteAsrBatchJobs.AsNoTracking()
                .SingleAsync(x => x.OwnerId == seed.Owner && x.TaskId == firstChildTaskId);
            var result = await service.RetryFailedItemsAsync(new RetryFailedNoteAsrBatchRequest(
                Guid.NewGuid(), partialJob.Id, seed.Owner,
                    new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                        routeConfig.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                    new NoteAsrBatchTarget(seed.ProfileId, seed.ProfileRevision, "consent-1", true, true),
                    new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Quality, "retry failed slice v3")),
                CancellationToken.None);
            secondChildTaskId = result.Task.TaskId;
            Assert.Equal(firstChildTaskId, result.SourceTaskId);
            Assert.Equal(1, result.Job.TotalItems);
            var secondJob = await db.NoteAsrBatchJobs.AsNoTracking().SingleAsync(x => x.Id == result.Job.Id);
            Assert.Equal(new[] { "seg-1" }, JsonSerializer.Deserialize<string[]>(secondJob.ExpectedCustomIdsJson) ?? []);
        }
        Assert.Equal(3, factory.UploadCalls);
        Assert.Equal(3, factory.CreateCalls);
        await using (var db = NewDb(seed.Owner))
        {
            var service = NewService(db, seed.Owner, factory, noteAsr: RealNoteAsr(db, seed.Owner));
            var secondJob = await db.NoteAsrBatchJobs.AsNoTracking()
                .SingleAsync(x => x.OwnerId == seed.Owner && x.TaskId == secondChildTaskId);
            await service.PollAsync(secondJob.Id, CancellationToken.None);
            await service.PollAsync(secondJob.Id, CancellationToken.None);
            await service.PollAsync(secondJob.Id, CancellationToken.None);
        }
        await using (var db = NewDb(seed.Owner))
        {
            var secondJob = await db.NoteAsrBatchJobs.AsNoTracking()
                .SingleAsync(x => x.OwnerId == seed.Owner && x.TaskId == secondChildTaskId);
            Assert.Equal("Completed", secondJob.Status);
            Assert.Equal(0, secondJob.FailedItems);
            var childState = await Tasks(seed.Owner).ReadAsync(seed.Owner, secondChildTaskId, CancellationToken.None);
            var child = NoteAsrTaskStore.Describe(childState);
            Assert.Equal("Succeeded", child.Phase);
            Assert.True(childState.CompletionAcknowledged);
            Assert.All(childState.Steps, step => Assert.Equal("Succeeded", step.Current.Status));
            var service = NewService(db, seed.Owner, factory, noteAsr: RealNoteAsr(db, seed.Owner));
            var replay = await Assert.ThrowsAsync<DomainException>(() => service.RetryFailedItemsAsync(
                new RetryFailedNoteAsrBatchRequest(Guid.NewGuid(), secondJob.Id, seed.Owner,
                    new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                        routeConfig.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
                    new NoteAsrBatchTarget(seed.ProfileId, seed.ProfileRevision, "consent-1", true, true),
                    new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Quality, "should not resend")),
                CancellationToken.None));
            Assert.Equal(40901, replay.ErrorCode);
        }
        Assert.Equal(3, factory.UploadCalls);
        Assert.Equal(3, factory.CreateCalls);
        await CleanupAsync(seed.Owner);
    }

    private static NoteAsrBatchJobEntity NewBatchJobRow(Guid owner, string? batchId, string status,
        string? statusRaw, DateTimeOffset updatedAt) => new()
    {
        OwnerId = owner, TaskId = Guid.NewGuid(), BatchId = batchId, Status = status, StatusRaw = statusRaw,
        Model = "mimo-v2.6-pro", BaseUrl = Origin.AbsoluteUri, CredentialSecret = "synthetic-key",
        ConsentRef = "consent-1", TotalItems = 2, InputFileId = "file-in-1",
        CreatedAt = updatedAt, UpdatedAt = updatedAt
    };

    private static NoteAsrBatchPollJob NewPollJob(NoteAsrBatchService service, PimDbContext db,
        NoteAsrBatchPollOptions settings) =>
        new(service, db, Options.Create(settings), NullLogger<NoteAsrBatchPollJob>.Instance);

    private static AiAsrDestinationConsent Consent(AiModelProfileEntity profile) =>
        new(profile.Id, profile.Revision, "https://api.example.invalid/v1/chat/completions",
            MimoMultimodalPreset.PresetId, "1", true);

    private static async Task<NoteAsrRouteConfigDto> AddRouteConfigAsync(Guid owner, Guid profileId,
        string consentVersion)
    {
        await using var db = NewDb(owner);
        var routing = new NoteAsrRoutingService(db, new FixedUser(owner), Materials(owner),
            new AiAsrPresetRegistry([new MimoMultimodalPreset(_ => new HttpClient())]), Tasks(owner),
            new NoteAsrEvidenceService(db, Tasks(owner), new FixedUser(owner)), new PassthroughSecrets(),
            Options.Create(new NoteAsrRoutingOptions()));
        var current = await db.NoteAsrRouteConfigs.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OwnerId == owner);
        return await routing.UpdateConfigAsync(new UpdateNoteAsrRouteConfigRequest(current?.Revision ?? Guid.Empty,
            NoteAsrRoute.CloudMultimodal, null, null, profileId, consentVersion), CancellationToken.None);
    }

    private static NoteAsrService RealNoteAsr(PimDbContext db, Guid owner, NoteAsrTaskStore? taskStore = null)
    {
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = StorageRoot(owner) });
        var materials = new NoteMaterialUploadStore(options);
        var tasks = taskStore ?? new NoteAsrTaskStore(options);
        var user = new FixedUser(owner);
        var presets = new AiAsrPresetRegistry([new MimoMultimodalPreset(_ => new HttpClient())]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DisableHangfire"] = "true",
            ["NativeNotes:Batch:AllowUnverifiedAudioBatch"] = "true"
        }).Build();
        var routing = new NoteAsrRoutingService(db, user, materials, presets, tasks,
            new NoteAsrEvidenceService(db, tasks, user), new PassthroughSecrets(),
            Options.Create(new NoteAsrRoutingOptions()));
        return new NoteAsrService(tasks, materials, db, user, presets, configuration,
            new PassthroughSecrets(), routing);
    }

    private static async Task<(Guid Owner, NoteMaterialVersionDto Version, AiModelProfileEntity Profile)>
        SeedRealBatchOwnerAsync(int samplesPerChunk, string tag, bool opus = false, byte[]? opusAudio = null)
    {
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        var (material, _) = await SeedMaterialAsync(owner, samplesPerChunk, opus, opusAudio);
        await using var db = NewDb(owner);
        await db.Database.EnsureCreatedAsync();
        await db.NoteAsrBatchJobs.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        await db.NoteAsrSegmentEvidence.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        await db.NoteAsrAttempts.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        var suffix = owner.ToString("N")[..8];
        var now = DateTimeOffset.UtcNow;
        await db.Users.AddAsync(new UserEntity
        {
            Id = owner, Username = tag + "-" + suffix, Email = suffix + "@example.invalid",
            PasswordHash = "synthetic", IsActive = true
        });
        var profile = new AiModelProfileEntity
        {
            Id = Guid.NewGuid(), Revision = Guid.NewGuid(), Name = "Batch " + tag + " " + suffix,
            NormalizedName = "batch-" + tag + "-" + suffix, BaseUrl = "https://api.example.invalid/v1/",
            Model = "mimo-v2.6-pro", Enabled = true, Capabilities = AiModelCapabilityFlags.Transcription,
            AsrPresetId = MimoMultimodalPreset.PresetId, AsrBatchBaseUrl = Origin.AbsoluteUri,
            ApiKeySecret = "synthetic-key", CreatedAt = now, UpdatedAt = now
        };
        var providerConnection = new AiProviderConnectionEntity
        {
            Id = Guid.NewGuid(), Name = "Batch " + tag + " " + suffix + " dispatch",
            NormalizedName = "batch-" + tag + "-" + suffix + "-dispatch",
            StandardConcurrencyLimit = 4, BatchConcurrencyLimit = 1
        };
        profile.ProviderConnectionId = providerConnection.Id;
        await db.AiModelProfiles.AddAsync(profile);
        await db.AiProviderConnections.AddAsync(providerConnection);
        var runtime = await db.AiModelRuntime.SingleOrDefaultAsync(x => x.Id == AiModelRuntimeEntity.SingletonId);
        if (runtime is null)
            await db.AiModelRuntime.AddAsync(new AiModelRuntimeEntity
            {
                Id = AiModelRuntimeEntity.SingletonId, Revision = Guid.NewGuid(), Enabled = true,
                TranscriptionModelId = profile.Id
            });
        else
        {
            runtime.Enabled = true;
            runtime.TranscriptionModelId = profile.Id;
            runtime.Revision = Guid.NewGuid();
        }
        await db.SaveChangesAsync();
        return (owner, material, profile);
    }

    private static StartNoteAsrBatchFromTaskRequest ChildBatchRequest(Guid owner, Guid sourceTaskId,
        Guid sourceRevision, Guid childTaskId, NoteAsrRouteConfigDto routeConfig,
        AiModelProfileEntity profile, string consentRef) =>
        new(childTaskId, sourceTaskId, sourceRevision, owner,
            new NoteAsrReprocessRoute(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
                routeConfig.ConsentVersion, NoteAsrExecutionMode.Batch, true, true),
            new NoteAsrBatchTarget(profile.Id, profile.Revision, consentRef, true, true),
            new NoteAsrReprocessReason(NoteAsrReprocessReasonKind.Manual, consentRef));

    private static async Task AssertChildQueuedWithoutBatchAsync(Guid owner, Guid childTaskId)
    {
        await using (var db = NewDb(owner))
        {
            Assert.Equal(0, await db.NoteAsrBatchJobs.CountAsync(x => x.OwnerId == owner));
            var attempt = await db.NoteAsrAttempts.AsNoTracking().SingleAsync(x =>
                x.OwnerId == owner && x.TaskId == childTaskId);
            Assert.Equal("Queued", attempt.State);
        }
        var state = await Tasks(owner).ReadAsync(owner, childTaskId, CancellationToken.None);
        Assert.Equal("Queued", NoteAsrTaskStore.Describe(state).Phase);
        Assert.All(state.Steps, step => Assert.Equal("Queued", step.Current.Status));
    }

    private static byte[] UndecodableOpus(int samples)
    {
        const uint serial = 0x12345678;
        return OggOpusTestData.Concat([
            OggOpusTestData.Page(0x02, serial, 0, 0, OggOpusTestData.OpusHead()),
            OggOpusTestData.Page(0, serial, 1, 0, OggOpusTestData.OpusTags()),
            OggOpusTestData.PageWithLacing(0x04, serial, 2,
                312UL + (ulong)samples * 3, [1], [0xFF])
        ]);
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

    private static async Task<(NoteAsrTaskDto Task, NoteAsrRouteConfigDto Route)> StartViaRealServiceAsync(Guid owner,
        NoteMaterialVersionDto version, Guid taskId,
        AiModelProfileEntity profile)
    {
        await using var db = NewDb(owner);
        var service = RealNoteAsr(db, owner);
        var routeConfig = await AddRouteConfigAsync(owner, profile.Id, "route-real-consent");
        var consent = Consent(profile);
        var route = new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal, routeConfig.Revision,
            routeConfig.ConsentVersion, true, NoteAsrExecutionMode.Batch, true);
        return (await service.StartAsync(new StartNoteAsrRequest(taskId, owner,
            version.Upload.VersionId, consent, "zh", route), CancellationToken.None), routeConfig);
    }

    private sealed record Seeded(Guid Owner, Guid ProfileId, Guid ProfileRevision, Guid ProviderConnectionId,
        Guid TaskId, Guid AttemptId, Guid VersionId, int ExpectedSegments, string PromptRendered,
        IReadOnlyList<byte[]> AudioSlices, int MaxOutputTokens);

    private static byte[] JsonlBytes(Seeded seed, params string[] customIds) => Encoding.UTF8.GetBytes(
        string.Join('\n', customIds.Select(id => BatchLine(id, seed))) + "\n");

    private static string BatchLine(string id, Seeded seed, string model = "mimo-v2.6-pro",
        bool includeAudio = true, byte[]? audioOverride = null, string? promptOverride = null,
        string? formatOverride = null, string? dataUrlOverride = null, int? maxCompletionTokens = null)
    {
        var segment = int.TryParse(id.AsSpan("seg-".Length), out var parsed) && parsed >= 0 &&
                      parsed < seed.AudioSlices.Count ? parsed : 0;
        var audioBytes = audioOverride ?? seed.AudioSlices[segment];
        var audioFormat = formatOverride ?? "wav";
        var dataUrl = dataUrlOverride ?? MimoAudioFormats.DataUrl("wav", audioBytes);
        var prompt = promptOverride ?? seed.PromptRendered;
        object[] content = includeAudio
            ? [new { type = "input_audio", input_audio = new { data = dataUrl, format = audioFormat } },
                new { type = "text", text = prompt }]
            : [new { type = "text", text = prompt }];
        return JsonSerializer.Serialize(new
        {
            custom_id = id,
            method = "POST",
            url = "/v1/chat/completions",
            body = new
            {
                model,
                messages = new[] { new { role = "user", content } },
                max_completion_tokens = maxCompletionTokens ?? seed.MaxOutputTokens,
                stream = false
            }
        });
    }

    private static async Task<NoteAsrBatchJobDto> StartAsync(NoteAsrBatchService service, Seeded seed,
        byte[]? input = null, long? declaredLength = null, Guid? taskId = null, string consentRef = "consent-1",
        bool batchScopeConfirmed = true, CancellationToken ct = default)
    {
        input ??= JsonlBytes(seed, Enumerable.Range(0, seed.ExpectedSegments).Select(i => $"seg-{i}").ToArray());
        await using var stream = new MemoryStream(input, writable: false);
        return await service.StartAsync(new StartNoteAsrBatchRequest(
            taskId ?? seed.TaskId, seed.AttemptId, seed.ProfileId, consentRef, batchScopeConfirmed), stream,
            declaredLength ?? input.Length, "input.jsonl", ct);
    }

    private static async Task<Seeded> SeedAsync(int maxOutputTokens = 8192)
    {
        var owner = Guid.NewGuid();
        await CleanupAsync(owner);
        var material = await SeedMaterialAsync(owner);
        await using var db = NewDb(owner);
        await db.Database.EnsureCreatedAsync();
        // The synthetic PG database is shared by this serial collection only. Remove rows left by
        // earlier failed runs so global background scans and unique provider ids stay deterministic.
        await db.NoteAsrBatchJobs.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        await db.NoteAsrSegmentEvidence.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        await db.NoteAsrAttempts.Where(x => x.OwnerId != owner).ExecuteDeleteAsync();
        var now = DateTimeOffset.UtcNow;
        var suffix = owner.ToString("N")[..8];
        await db.Users.AddAsync(new UserEntity
        {
            Id = owner, Username = "synthetic-" + suffix, Email = suffix + "@example.invalid",
            PasswordHash = "synthetic", IsActive = true
        });
        var profile = new AiModelProfileEntity
        {
            Id = Guid.NewGuid(), Revision = Guid.NewGuid(), Name = "Batch " + suffix,
            NormalizedName = "batch-" + suffix, BaseUrl = "https://api.example.invalid/v1/",
            Model = "mimo-v2.6-pro", Enabled = true,
            Capabilities = AiModelCapabilityFlags.Transcription, AsrPresetId = MimoMultimodalPreset.PresetId,
            AsrBatchBaseUrl = Origin.AbsoluteUri, ApiKeySecret = "synthetic-key", CreatedAt = now, UpdatedAt = now,
            MaxOutputTokens = maxOutputTokens
        };
        var providerConnection = new AiProviderConnectionEntity
        {
            Id = Guid.NewGuid(), Name = "Batch " + suffix + " dispatch",
            NormalizedName = "batch-" + suffix + "-dispatch",
            StandardConcurrencyLimit = 4, BatchConcurrencyLimit = 1
        };
        profile.ProviderConnectionId = providerConnection.Id;
        await db.AiModelProfiles.AddAsync(profile);
        await db.AiProviderConnections.AddAsync(providerConnection);
        var runtime = await db.AiModelRuntime.SingleOrDefaultAsync(x => x.Id == AiModelRuntimeEntity.SingletonId);
        if (runtime is null)
        {
            runtime = new AiModelRuntimeEntity
            {
                Id = AiModelRuntimeEntity.SingletonId, Revision = Guid.NewGuid(), Enabled = true,
                TranscriptionModelId = profile.Id
            };
            await db.AiModelRuntime.AddAsync(runtime);
        }
        else
        {
            runtime.Enabled = true;
            runtime.TranscriptionModelId = profile.Id;
            runtime.Revision = Guid.NewGuid();
        }

        var taskId = Guid.NewGuid();
        var routeConfigRevision = Guid.NewGuid();
        var promptTemplate = AiAsrPromptTemplate.Normalize();
        var prompt = promptTemplate.Snapshot("zh");
        var attempt = new NoteAsrAttemptEntity
        {
            Id = Guid.NewGuid(), OwnerId = owner, TaskId = taskId, NoteId = material.Version.Upload.NoteId,
            VersionId = material.Version.Upload.VersionId,
            InputSha256 = NoteMaterialManifestValidator.Hash(material.Version.InputJson),
            Route = NoteAsrRoute.CloudMultimodal, State = "Queued",
            ConfigRevision = routeConfigRevision,
            ConsentVersion = "consent-1", ModelId = profile.Id, ModelRevision = profile.Revision,
            PresetId = MimoMultimodalPreset.PresetId, PresetVersion = "1", Model = profile.Model,
            Endpoint = "https://api.example.invalid/v1/chat/completions", ExecutionMode = "batch",
            PromptTemplate = promptTemplate.Text, PromptTemplateSha256 = promptTemplate.Sha256,
            PromptTemplateRevision = promptTemplate.Revision, PromptRendered = prompt.Text,
            PromptSha256 = prompt.Sha256, PromptRevision = prompt.Revision,
            FencingToken = 7, ExpectedSegments = 2, Language = "zh"
        };
        await db.NoteAsrAttempts.AddAsync(attempt);
        await db.NoteAsrRouteConfigs.AddAsync(new NoteAsrRouteConfigEntity
        {
            OwnerId = owner,
            Revision = routeConfigRevision,
            DefaultRoute = NoteAsrRoute.CloudMultimodal,
            CloudModelId = profile.Id,
            ConsentVersion = "consent-1",
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
        var consent = new AiAsrDestinationConsent(profile.Id, profile.Revision,
            "https://api.example.invalid/v1/chat/completions", MimoMultimodalPreset.PresetId, "1", true);
        var route = new NoteAsrRouteConsent(NoteAsrRoute.CloudMultimodal, attempt.ConfigRevision,
            attempt.ConsentVersion, true, NoteAsrExecutionMode.Batch, true);
        var request = new StartNoteAsrRequest(taskId, owner, attempt.VersionId, consent, "zh", route);
        var tasks = Tasks(owner);
        var state = await tasks.CreateAsync(owner, request, material.Version,
            NoteAsrPlan.Build(material.Version, NoteAsrPlan.SamplesPerCall), route, "batch",
            NoteAsrPlan.SamplesPerCall, CancellationToken.None);
        await tasks.UpdateAsync(owner, taskId, current =>
        {
            current.AttemptId = attempt.Id;
            current.ExecutionMode = "batch";
        }, CancellationToken.None);
        var audioSlices = new List<byte[]>();
        foreach (var step in state.Steps)
        {
            audioSlices.Add(await Materials(owner).ReadAudioRangeAsync(owner, attempt.VersionId,
                NoteAsrPlan.SourcesOrLegacy(step), 0, step.Samples, CancellationToken.None,
                NoteAsrPlan.BudgetOrDefault(state.SamplesPerCall)));
        }
        await tasks.UpdateAsync(owner, taskId, current =>
        {
            foreach (var step in current.Steps)
            {
                var audio = audioSlices[step.Index];
                step.ProviderAudioSha256 = Convert.ToHexString(SHA256.HashData(audio)).ToLowerInvariant();
                step.ProviderAudioFormat = NoteAsrPlan.ProviderAudioFormat;
                step.DecoderVersion = NoteAsrPlan.DecoderVersionFor(NoteAsrPlan.ToSourceSpans(step));
                step.Current.ProviderAudioFormat = step.ProviderAudioFormat;
                step.Current.ProviderAudioSha256 = step.ProviderAudioSha256;
                step.Current.DecoderVersion = step.DecoderVersion;
            }
        }, CancellationToken.None);
        return new Seeded(owner, profile.Id, profile.Revision, providerConnection.Id, taskId, attempt.Id, attempt.VersionId,
            attempt.ExpectedSegments, prompt.Text, audioSlices, profile.MaxOutputTokens);
    }

    private static async Task<(NoteMaterialVersionDto Version, List<byte[]> Content)> SeedMaterialAsync(
        Guid owner, int samplesPerChunk = 160, bool opus = false, byte[]? opusAudio = null)
    {
        var versionId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var recordingId = Guid.NewGuid();
        var secondRecordingId = Guid.NewGuid();
        const string text = "合成 Batch 安全测试材料";
        var noteJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, id = noteId.ToString("D"), title = "Batch 合成材料", revision = 1,
            createdAtMillis = 1,
            blocks = new[] { new { id = Guid.NewGuid().ToString("D"), kind = "markdown", text } }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        object[] chunks = opus
            ? [new { segment = 1, index = 1, samples = samplesPerChunk, format = "opus", mimeType = "audio/ogg" },
                new { segment = 1, index = 2, samples = samplesPerChunk, format = "opus", mimeType = "audio/ogg" }]
            : [new { segment = 1, index = 1, samples = samplesPerChunk },
                new { segment = 1, index = 2, samples = samplesPerChunk }];
        var recordingJson = JsonSerializer.Serialize(new
        {
            id = recordingId.ToString("D"), schemaVersion = 1, createdAtMillis = 1,
            noteId = noteId.ToString("D"), phase = "Completed", currentSegment = 1, problem = (string?)null,
            chunks = new[] { chunks[0] }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var secondRecordingJson = JsonSerializer.Serialize(new
        {
            id = secondRecordingId.ToString("D"), schemaVersion = 1, createdAtMillis = 1,
            noteId = noteId.ToString("D"), phase = "Completed", currentSegment = 1, problem = (string?)null,
            // Each synthetic recording owns a single c000001 chunk. Keeping the
            // second recording's chunk index at 2 makes the strict manifest
            // validator reject this fixture before the ASR behavior is reached.
            chunks = new[] { chunks[0] }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var noteDoc = JsonDocument.Parse(noteJson);
        using var recordingDoc = JsonDocument.Parse(recordingJson);
        using var secondRecordingDoc = JsonDocument.Parse(secondRecordingJson);
        var inputJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, id = versionId.ToString("D"), createdAtMillis = 1,
            note = noteDoc.RootElement.Clone(), recordings = new[]
            { recordingDoc.RootElement.Clone(), secondRecordingDoc.RootElement.Clone() }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var audioChunks = new[]
        {
            opus ? opusAudio ?? OggOpusTestData.Valid(samplesPerChunk) : SyntheticWav(samplesPerChunk, 2_000),
            opus ? opusAudio ?? OggOpusTestData.Valid(samplesPerChunk) : SyntheticWav(samplesPerChunk, 8_000)
        };
        var content = new List<byte[]>
        {
            Encoding.UTF8.GetBytes(noteJson), Encoding.UTF8.GetBytes(text),
            Encoding.UTF8.GetBytes(recordingJson), audioChunks[0],
            Encoding.UTF8.GetBytes(secondRecordingJson), audioChunks[1]
        };
        var extension = opus ? "opus" : "wav";
        var paths = new[]
        {
            "note.json", "document.md", $"recordings/{recordingId:D}/manifest.json",
            $"recordings/{recordingId:D}/s0001-c000001.{extension}",
            $"recordings/{secondRecordingId:D}/manifest.json",
            $"recordings/{secondRecordingId:D}/s0001-c000001.{extension}"
        };
        var kinds = new[] { "Document", "Markdown", "RecordingManifest", "AudioChunk", "RecordingManifest", "AudioChunk" };
        var files = paths.Select((path, index) => new
        {
            path, kind = kinds[index], sha256 = Hash(content[index]), sizeBytes = content[index].Length,
            blockId = (string?)null, recordingId = index is >= 2 and <= 3
                ? recordingId.ToString("D") : index >= 4 ? secondRecordingId.ToString("D") : null,
            segment = index is 3 or 5 ? (int?)1 : null,
            chunkIndex = index is 3 or 5 ? (int?)1 : null,
            samples = index is 3 or 5 ? (long?)samplesPerChunk : null
        }).ToArray();
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, versionId = versionId.ToString("D"), noteId = noteId.ToString("D"),
            revision = 1, inputSha256 = NoteMaterialManifestValidator.Hash(inputJson), files
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var request = new BeginNoteMaterialUploadRequest(versionId, noteId, Guid.NewGuid(), inputJson,
            manifestJson, true);
        var store = Materials(owner);
        await store.BeginAsync(owner, request);
        for (var file = 0; file < content.Count; file++)
        {
            for (var part = 0; part < (content[file].Length + NoteMaterialUploadOptions.PartSizeBytes - 1) /
                 NoteMaterialUploadOptions.PartSizeBytes; part++)
            {
                var start = part * NoteMaterialUploadOptions.PartSizeBytes;
                var bytes = content[file].AsSpan(start,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, content[file].Length - start)).ToArray();
                await store.UploadPartAsync(owner, versionId, file, part, Hash(bytes), new MemoryStream(bytes));
            }
        }
        await store.CompleteAsync(owner, versionId);
        return (await store.GetAsync(owner, versionId), content);
    }

    private static byte[] SyntheticWav(int samples, short seed)
    {
        var bytes = new byte[44 + samples * 2];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), checked((uint)(bytes.Length - 8)));
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), 16_000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 32_000);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), checked((uint)(samples * 2)));
        for (var index = 0; index < samples; index++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(44 + index * 2), unchecked((short)(seed + index)));
        return bytes;
    }

    private static async Task<(Guid JobId, MimoBatchIntent Intent)> SeedPendingJobAsync(Seeded seed,
        Guid? taskIdOverride = null)
    {
        await using var db = NewDb(seed.Owner);
        var taskId = taskIdOverride ?? seed.TaskId;
        var job = new NoteAsrBatchJobEntity
        {
            OwnerId = seed.Owner, TaskId = taskId, AttemptId = seed.AttemptId,
            Model = "mimo-v2.6-pro", BaseUrl = Origin.AbsoluteUri, ProfileRevision = seed.ProfileRevision,
            CredentialSecret = "synthetic-key", ConsentRef = "consent-1", CompletionWindow = "24h",
            ExpectedCustomIdsJson = JsonSerializer.Serialize(new[] { "seg-0", "seg-1" }),
            TotalItems = seed.ExpectedSegments, InputFileId = "file-in-1", Status = "Creating"
        };
        var intent = new MimoBatchIntent(seed.Owner, seed.VersionId.ToString("D"),
            taskId.ToString("D"), 7, job.Id.ToString("D"), seed.ProfileId.ToString("D"),
            seed.ProfileRevision.ToString("D"), Origin.AbsoluteUri, "mimo-v2.6-pro", "24h", "consent-1",
            seed.ProviderConnectionId);
        job.IntentJson = JsonSerializer.Serialize(intent);
        db.NoteAsrBatchJobs.Add(job);
        await db.SaveChangesAsync();
        return (job.Id, intent);
    }

    private static async Task UpdateProfileAsync(Seeded seed, Action<AiModelProfileEntity> mutate)
    {
        await using var db = NewDb(seed.Owner);
        var profile = await db.AiModelProfiles.SingleAsync(x => x.Id == seed.ProfileId);
        mutate(profile);
        profile.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    private static Task ResetProfileAsync(Seeded seed) => UpdateProfileAsync(seed, profile =>
    {
        profile.Revision = seed.ProfileRevision;
        profile.Enabled = true;
        profile.Capabilities = AiModelCapabilityFlags.Transcription;
        profile.AsrPresetId = MimoMultimodalPreset.PresetId;
        profile.Model = "mimo-v2.6-pro";
        profile.AsrBatchBaseUrl = Origin.AbsoluteUri;
        profile.ApiKeySecret = "synthetic-key";
    });

    private static async Task UpdateRuntimeAsync(bool enabled)
    {
        await using var db = NewDb(Guid.NewGuid());
        var runtime = await db.AiModelRuntime.SingleAsync(x => x.Id == AiModelRuntimeEntity.SingletonId);
        runtime.Enabled = enabled;
        runtime.Revision = Guid.NewGuid();
        await db.SaveChangesAsync();
    }

    private static async Task UpdateAttemptAsync(Seeded seed, Action<NoteAsrAttemptEntity> mutate)
    {
        await using var db = NewDb(seed.Owner);
        var attempt = await db.NoteAsrAttempts.SingleAsync(x => x.Id == seed.AttemptId);
        mutate(attempt);
        attempt.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    private static Task RestorePromptAsync(Seeded seed)
    {
        var template = AiAsrPromptTemplate.Normalize();
        var prompt = template.Snapshot("zh");
        return UpdateAttemptAsync(seed, attempt =>
        {
            attempt.PromptTemplate = template.Text;
            attempt.PromptTemplateSha256 = template.Sha256;
            attempt.PromptTemplateRevision = template.Revision;
            attempt.PromptRendered = prompt.Text;
            attempt.PromptSha256 = prompt.Sha256;
            attempt.PromptRevision = prompt.Revision;
        });
    }

    private static PimDbContext NewDb(Guid owner) => new(
        new DbContextOptionsBuilder<PimDbContext>().UseNpgsql(ConnectionString!).Options, new FixedUser(owner));

    private static AiProviderDispatchScheduler NewScheduler(Guid owner) => new(
        new DbContextOptionsBuilder<PimDbContext>().UseNpgsql(ConnectionString!).Options,
        new FixedUser(owner));

    private static async Task WaitForQueuedBatchLeaseAsync(Guid owner, Guid jobId)
    {
        var requestKey = $"note-asr-batch:{jobId:N}";
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var db = NewDb(owner);
            if (await db.AiProviderDispatchLeases.AsNoTracking().AnyAsync(x =>
                    x.RequestKey == requestKey && x.Kind == AiProviderDispatchKinds.Batch &&
                    x.Status == "queued"))
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }

        throw new TimeoutException("Batch dispatch lease did not enter the queued state");
    }

    private static async Task<Guid> ConfigureDispatchAsync(Seeded seed)
    {
        await using var db = NewDb(seed.Owner);
        var normalizedName = "batch-" + seed.Owner.ToString("N")[..8] + "-dispatch";
        var connection = await db.AiProviderConnections.SingleOrDefaultAsync(
            x => x.NormalizedName == normalizedName);
        if (connection is null)
        {
            connection = new AiProviderConnectionEntity
            {
                Id = Guid.NewGuid(), Name = "Batch " + seed.Owner.ToString("N")[..8] + " dispatch",
                NormalizedName = normalizedName, StandardConcurrencyLimit = 4, BatchConcurrencyLimit = 1
            };
            db.AiProviderConnections.Add(connection);
        }
        var profile = await db.AiModelProfiles.SingleAsync(x => x.Id == seed.ProfileId);
        profile.ProviderConnectionId = connection.Id;
        await db.SaveChangesAsync();
        return connection.Id;
    }

    private static string StorageRoot(Guid owner) =>
        Path.Combine(Path.GetTempPath(), "pim-asr516-batch-tests", owner.ToString("D"));

    private static NoteMaterialUploadStore Materials(Guid owner,
        NoteMaterialUploadOptions? options = null) => new(Options.Create(
        options ?? new NoteMaterialUploadOptions
        {
            StorageRoot = StorageRoot(owner), MaxVersionBytes = 32 * 1024 * 1024,
            MaxUserReservedBytes = 64 * 1024 * 1024
        }));

    private static NoteAsrTaskStore Tasks(Guid owner) => new(Options.Create(
        new NoteMaterialUploadOptions { StorageRoot = StorageRoot(owner) }));

    private static NoteAsrBatchService NewService(PimDbContext db, Guid owner,
        IMimoBatchClientFactory factory, IMimoBatchHandleSink? sink = null,
        INoteAsrEvidenceSink? evidence = null, NoteAsrService? noteAsr = null,
        AiAsrPresetRegistry? presets = null, bool allowBatch = true,
        NoteMaterialUploadOptions? materialsOptions = null,
        AiProviderDispatchScheduler? dispatchScheduler = null, bool disableDispatch = false,
        NoteAsrTaskStore? taskStore = null)
    {
        var taskStoreForService = taskStore ?? Tasks(owner);
        return new(db, new FixedUser(owner), taskStoreForService, Materials(owner, materialsOptions),
            evidence ?? new NoteAsrEvidenceService(db, taskStoreForService, new FixedUser(owner)),
            sink ?? new EfMimoBatchHandleSink(db), factory,
            new PassthroughSecrets(),
            Options.Create(new NoteAsrBatchOptions
            {
                AllowUnverifiedAudioBatch = allowBatch,
                MaxJsonlBytes = checked((int)MimoBatchDefaults.MaxJsonlBytes)
            }), noteAsr, presets ?? new AiAsrPresetRegistry([new MimoMultimodalPreset(_ => new HttpClient())]),
            dispatchScheduler: dispatchScheduler ?? (disableDispatch ? null : NewScheduler(owner)));
    }

    private static async Task CleanupAsync(Guid owner)
    {
        if (string.IsNullOrWhiteSpace(ConnectionString)) return;
        var root = StorageRoot(owner);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        var suffix = owner.ToString("N")[..8];
        var nameSuffix = " " + suffix;
        await using var db = NewDb(owner);
        try
        {
            var profileIds = await db.AiModelProfiles.Where(x => x.Name.EndsWith(nameSuffix))
                .Select(x => x.Id).ToListAsync();
            var runtime = await db.AiModelRuntime.SingleOrDefaultAsync(x => x.Id == AiModelRuntimeEntity.SingletonId);
            if (runtime is not null && (runtime.TextModelId is { } text && profileIds.Contains(text) ||
                                        runtime.VisionModelId is { } vision && profileIds.Contains(vision) ||
                                        runtime.TranscriptionModelId is { } transcription &&
                                        profileIds.Contains(transcription)))
            {
                if (runtime.TextModelId is { } textId && profileIds.Contains(textId)) runtime.TextModelId = null;
                if (runtime.VisionModelId is { } visionId && profileIds.Contains(visionId)) runtime.VisionModelId = null;
                if (runtime.TranscriptionModelId is { } transcriptionId &&
                    profileIds.Contains(transcriptionId)) runtime.TranscriptionModelId = null;
                runtime.Revision = Guid.NewGuid();
                await db.SaveChangesAsync();
            }
            await db.NoteAsrBatchJobs.Where(x => x.OwnerId == owner).ExecuteDeleteAsync();
            await db.NoteAsrAttempts.Where(x => x.OwnerId == owner).ExecuteDeleteAsync();
            await db.AiRequestLogs.Where(x => x.UserId == owner && x.SourceObjectType == AiBatchUsage.SourceType)
                .ExecuteDeleteAsync();
            var connectionIds = await db.AiProviderConnections
                .Where(x => x.Name.EndsWith(nameSuffix + " dispatch"))
                .Select(x => x.Id).ToListAsync();
            await db.AiProviderDispatchLeases.Where(x => connectionIds.Contains(x.ConnectionId)).ExecuteDeleteAsync();
            await db.AiProviderConnections.Where(x => connectionIds.Contains(x.Id)).ExecuteDeleteAsync();
            await db.AiModelProfiles.Where(x => x.Name.EndsWith(nameSuffix)).ExecuteDeleteAsync();
            await db.Users.Where(x => x.Id == owner).ExecuteDeleteAsync();
        }
        catch (Exception error) when (error is Npgsql.PostgresException { SqlState: "42P01" }) { }
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class FixedUser(Guid id) : ICurrentUserService
    {
        public Guid? UserId => id;
        public string? Role => "user";
    }

    private sealed class PassthroughSecrets : ISecretProtector
    {
        public string Protect(string value) => value;
        public string Unprotect(string protectedValue) => protectedValue;
    }

    private sealed record SyntheticRequest(HttpMethod Method, string Path, string ApiKey, string? Jsonl);

    private sealed class SyntheticFactory(
        Func<SyntheticRequest, CancellationToken, Task<HttpResponseMessage>> responder) : IMimoBatchClientFactory
    {
        private readonly object _gate = new();
        private readonly Func<SyntheticRequest, CancellationToken, Task<HttpResponseMessage>> _responder = responder;
        private readonly List<SyntheticRequest> _requests = [];
        private readonly List<Uri> _origins = [];
        private readonly List<string> _keys = [];

        public TimeSpan CreateTimeout { get; init; } = TimeSpan.FromSeconds(2);
        public bool CaptureUploads { get; init; }
        public IReadOnlyList<SyntheticRequest> Requests
        {
            get { lock (_gate) return _requests.ToArray(); }
        }
        public IReadOnlyList<Uri> Origins
        {
            get { lock (_gate) return _origins.ToArray(); }
        }
        public IReadOnlyList<string> ApiKeys
        {
            get { lock (_gate) return _keys.ToArray(); }
        }
        public int UploadCalls => Requests.Count(x =>
            x.Method == HttpMethod.Post && x.Path.EndsWith("/v1/files", StringComparison.Ordinal));
        public int CreateCalls => Requests.Count(x =>
            x.Method == HttpMethod.Post && x.Path.EndsWith("/v1/batches", StringComparison.Ordinal));
        public int ContentCalls => Requests.Count(x => x.Path.EndsWith("/content", StringComparison.Ordinal));

        public IMimoBatchClientLease Create(Uri baseAddress, string apiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new ArgumentException("API key required", nameof(apiKey));
            lock (_gate)
            {
                _origins.Add(baseAddress);
                _keys.Add(apiKey);
            }
            var http = new HttpClient(new Handler(this), disposeHandler: true)
            {
                BaseAddress = baseAddress,
                Timeout = Timeout.InfiniteTimeSpan
            };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            return new Lease(http, new MimoBatchClient(http,
                new MimoBatchClientOptions(baseAddress, CreateTimeout, AudioBatchEnabled: true)));
        }

        private sealed class Lease(HttpClient http, MimoBatchClient client) : IMimoBatchClientLease
        {
            public HttpClient Http { get; } = http;
            public MimoBatchClient Client { get; } = client;
            public void Dispose() => Http.Dispose();
        }

        private sealed class Handler(SyntheticFactory owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                var jsonl = owner.CaptureUploads && request.Content is MultipartFormDataContent form
                    ? await form.Single(part => part.Headers.ContentType?.MediaType == "application/jsonl")
                        .ReadAsStringAsync(cancellationToken)
                    : null;
                var synthetic = new SyntheticRequest(request.Method,
                    request.RequestUri?.AbsolutePath ?? "",
                    request.Headers.Authorization?.Parameter ?? "", jsonl);
                lock (owner._gate) owner._requests.Add(synthetic);
                return await owner._responder(synthetic, cancellationToken);
            }
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object? body = null) =>
        new(status)
        {
            Content = new StringContent(body is null ? "" : JsonSerializer.Serialize(body),
                Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage UploadOk() => JsonResponse(HttpStatusCode.OK, new
    {
        id = "file-in-1", purpose = "batch", filename = "input.jsonl", expire_at = 1780000000L
    });

    private static HttpResponseMessage BatchOk(string id, string status = "validating",
        string? outputFileId = null, string? errorFileId = null, int total = 2, int completed = 0,
        int failed = 0) => JsonResponse(HttpStatusCode.OK, new
    {
        id, status, expires_at = 1780009000L, output_file_id = outputFileId, error_file_id = errorFileId,
        request_counts = new { total, completed, failed }
    });

    private static HttpResponseMessage FileContent(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/jsonl")
    };

    private static string OutputJsonl() =>
        "{\"id\":\"r1\",\"custom_id\":\"seg-0\",\"response\":{\"status_code\":200,\"body\":{\"choices\":[{\"message\":{\"content\":\"0-1 | A: hello\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"total_tokens\":12,\"prompt_tokens_details\":{\"audio_tokens\":5}}}},\"error\":null}\n";

    private static string SuccessJsonl(params string[] customIds) => string.Join('\n',
        customIds.Select((id, index) =>
            $"{{\"id\":\"success-{index}\",\"custom_id\":{JsonSerializer.Serialize(id)},\"response\":" +
            "{\"status_code\":200,\"body\":{\"choices\":[{\"message\":{\"content\":\"0-1 | A: synthetic\"}," +
            "\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2," +
            "\"total_tokens\":12,\"prompt_tokens_details\":{\"audio_tokens\":5}}}},\"error\":null}")) + "\n";

    private static string ErrorJsonl() =>
        "{\"id\":\"r2\",\"custom_id\":\"seg-1\",\"response\":null,\"error\":{\"code\":\"inference_failed\",\"message\":\"synthetic\"}}\n";

    private static string AllErrorsJsonl() =>
        "{\"id\":\"r1\",\"custom_id\":\"seg-0\",\"response\":null,\"error\":{\"code\":\"inference_failed\",\"message\":\"synthetic\"}}\n" +
        "{\"id\":\"r2\",\"custom_id\":\"seg-1\",\"response\":null,\"error\":{\"code\":\"inference_failed\",\"message\":\"synthetic\"}}\n";
}

[CollectionDefinition("NoteAsrBatchSyntheticPg", DisableParallelization = true)]
public sealed class NoteAsrBatchSyntheticPgCollection;
