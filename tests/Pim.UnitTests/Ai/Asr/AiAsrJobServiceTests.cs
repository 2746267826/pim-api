using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Storage;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Secrets;
using Pim.UnitTests.Harness.RealDb;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Ai.Asr;

public sealed class AiAsrJobServiceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Repeated_fixtures_do_not_exhaust_EF_provider_cache_before_mobile_contexts()
    {
        for (var i = 0; i < 24; i++)
        {
            await using var fixture = await InMemoryFixture.CreateAsync("asr-job-provider-reuse");
            Assert.NotNull(fixture.Db.Model);
        }

        await using var mobile = await Pim.UnitTests.Mobile.DeviceScopeTestDb
            .CreateAsync(Guid.NewGuid());
        Assert.True(await mobile.Db.Database.CanConnectAsync());
    }

    [Fact]
    public async Task Submit_is_durable_replayable_owner_scoped_cancellable_and_token_preflighted()
    {
        await using var fixture = await InMemoryFixture.CreateAsync();
        var first = fixture.Service(fixture.Owner);
        var request = fixture.Request();

        var accepted = await first.SubmitAsync(request, CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Queued, accepted.Status);
        Assert.False(accepted.Replayed);
        Assert.Single(fixture.Dispatcher.Enqueued);

        var replay = await first.SubmitAsync(request, CancellationToken.None);
        Assert.Equal(accepted.ClientRequestId, replay.ClientRequestId);
        Assert.True(replay.Replayed);
        Assert.Single(fixture.Dispatcher.Enqueued);

        var conflict = request with
        {
            Audio = request.Audio with { Name = "different.wav" }
        };
        var rejected = await Assert.ThrowsAsync<DomainException>(() =>
            first.SubmitAsync(conflict, CancellationToken.None));
        Assert.Equal(40901, rejected.ErrorCode);

        var otherOwner = new Owner();
        await fixture.AddUserAsync(otherOwner.UserId!.Value);
        var other = fixture.Service(otherOwner);
        var second = await other.SubmitAsync(fixture.Request(otherOwner), CancellationToken.None);
        Assert.NotEqual(accepted.LogId, second.LogId);
        await Assert.ThrowsAsync<DomainException>(() => other.GetAsync(accepted.ClientRequestId,
            CancellationToken.None));

        var cancelled = await first.CancelAsync(accepted.ClientRequestId, CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Cancelled, cancelled.Status);
        Assert.Equal("user_cancelled_before_send", cancelled.ErrorCode);
        Assert.True(cancelled.Diagnostics.OutcomeKnown);

        fixture.Profile.MaxOutputTokens = 1;
        fixture.Db.Entry(fixture.Profile).State = EntityState.Modified;
        await fixture.Db.SaveChangesAsync();
        var beforePreflightEnqueues = fixture.Dispatcher.Enqueued.Count;
        var blocked = await first.SubmitAsync(fixture.Request(bytes: BuildWave(8_000)),
            CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Blocked, blocked.Status);
        Assert.Equal("output_limit_preflight", blocked.ErrorCode);
        Assert.True(blocked.Diagnostics.OutputLimitExceeded);
        Assert.Equal(1, blocked.Diagnostics.MaxOutputTokens);
        Assert.Equal(beforePreflightEnqueues, fixture.Dispatcher.Enqueued.Count);

        await using var restarted = await InMemoryFixture.OpenAsync(fixture);
        var reread = await restarted.Service(otherOwner)
            .GetAsync(second.ClientRequestId, CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Queued, reread.Status);
    }

    [Fact]
    public async Task Worker_uses_profile_token_limit_and_records_success_and_provider_timeout_separately()
    {
        await using var success = await InMemoryFixture.CreateAsync();
        var preset = new ScriptedPreset();
        var service = success.Service(success.Owner, preset);
        var accepted = await service.SubmitAsync(success.Request(), CancellationToken.None);

        await service.ProcessAsync(success.Owner.UserId!.Value, accepted.ClientRequestId,
            CancellationToken.None);

        var result = await service.GetAsync(accepted.ClientRequestId, CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Succeeded, result.Status);
        Assert.Equal("完整后台转写", result.ResponseText);
        Assert.Equal(1024, preset.LastConnection?.MaxOutputTokens);
        Assert.True(result.Diagnostics.ProviderAttempted);
        Assert.True(result.Diagnostics.ResponseBodyComplete);
        Assert.Equal("none", result.Diagnostics.AbortSource);
        Assert.Equal(1, preset.Calls);
        var requestLog = await success.Db.AiRequestLogs.AsNoTracking()
            .SingleAsync(x => x.Id == result.LogId);
        using (var payload = JsonDocument.Parse(requestLog.RequestPayloadJson))
        {
            Assert.Equal(ScriptedPreset.Model, payload.RootElement.GetProperty("model").GetString());
            Assert.Contains("pim-ai-audio:", payload.RootElement.GetRawText());
            Assert.Equal(preset.LastPromptText,
                payload.RootElement.GetProperty("messages")[0].GetProperty("content")[1]
                    .GetProperty("text").GetString());
        }
        using (var messages = JsonDocument.Parse(requestLog.RequestMessagesJson))
        {
            Assert.Equal("user", messages.RootElement[0].GetProperty("role").GetString());
            Assert.Equal(preset.LastPromptText,
                messages.RootElement[0].GetProperty("content")[1].GetProperty("text").GetString());
        }
        using (var metadata = JsonDocument.Parse(requestLog.MetadataJson))
        {
            Assert.True(metadata.RootElement.GetProperty("requestBodyCaptured").GetBoolean());
            Assert.True(metadata.RootElement.GetProperty("responseBodyComplete").GetBoolean());
        }
        Assert.DoesNotContain(success.Secrets.Unprotect(success.Profile.ApiKeySecret),
            JsonSerializer.Serialize(requestLog), StringComparison.Ordinal);

        await using var requestEcho = await InMemoryFixture.CreateAsync();
        var requestEchoPreset = new ScriptedPreset { EchoCredentialInRequest = true };
        var requestEchoService = requestEcho.Service(requestEcho.Owner, requestEchoPreset);
        var requestEchoJob = await requestEchoService.SubmitAsync(requestEcho.Request(), CancellationToken.None);
        await requestEchoService.ProcessAsync(requestEcho.Owner.UserId!.Value, requestEchoJob.ClientRequestId,
            CancellationToken.None);
        var requestEchoLog = await requestEcho.Db.AiRequestLogs.AsNoTracking()
            .SingleAsync(x => x.Id == requestEchoJob.LogId);
        Assert.True(requestEchoLog.ContentRedacted);
        Assert.DoesNotContain(requestEcho.Secrets.Unprotect(requestEcho.Profile.ApiKeySecret),
            JsonSerializer.Serialize(requestEchoLog), StringComparison.Ordinal);

        await using var echoedCredential = await InMemoryFixture.CreateAsync();
        var echoPreset = new ScriptedPreset { EchoCredentialInResponse = true };
        var echoService = echoedCredential.Service(echoedCredential.Owner, echoPreset);
        var echoJob = await echoService.SubmitAsync(echoedCredential.Request(), CancellationToken.None);
        await echoService.ProcessAsync(echoedCredential.Owner.UserId!.Value, echoJob.ClientRequestId,
            CancellationToken.None);
        var echoedLog = await echoedCredential.Db.AiRequestLogs.AsNoTracking()
            .SingleAsync(x => x.Id == echoJob.LogId);
        Assert.True(echoedLog.ContentRedacted);
        Assert.DoesNotContain(echoedCredential.Secrets.Unprotect(echoedCredential.Profile.ApiKeySecret),
            JsonSerializer.Serialize(echoedLog), StringComparison.Ordinal);

        await using var timeout = await InMemoryFixture.CreateAsync();
        var timedOutPreset = new ScriptedPreset
        {
            Failure = new DomainException(50401, "synthetic provider timeout")
        };
        var timeoutService = timeout.Service(timeout.Owner, timedOutPreset);
        var timeoutJob = await timeoutService.SubmitAsync(timeout.Request(), CancellationToken.None);
        await timeoutService.ProcessAsync(timeout.Owner.UserId!.Value, timeoutJob.ClientRequestId,
            CancellationToken.None);

        var timedOut = await timeoutService.GetAsync(timeoutJob.ClientRequestId,
            CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.TimedOut, timedOut.Status);
        Assert.Equal("provider_timeout", timedOut.Diagnostics.AbortSource);
        Assert.False(timedOut.Diagnostics.OutcomeKnown);
        Assert.Equal(504, timedOut.Diagnostics.UpstreamStatus);
        Assert.Equal(1, timedOutPreset.Calls);

        await using var upstream = await InMemoryFixture.CreateAsync();
        var httpPreset = new ScriptedPreset
        {
            Failure = new AiAsrProviderHttpException(429, "synthetic rate limit")
        };
        var httpService = upstream.Service(upstream.Owner, httpPreset);
        var httpJob = await httpService.SubmitAsync(upstream.Request(), CancellationToken.None);
        await httpService.ProcessAsync(upstream.Owner.UserId!.Value, httpJob.ClientRequestId,
            CancellationToken.None);

        var failed = await httpService.GetAsync(httpJob.ClientRequestId, CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Failed, failed.Status);
        Assert.Equal("upstream_http", failed.Diagnostics.AbortSource);
        Assert.Equal(429, failed.Diagnostics.UpstreamStatus);
        Assert.False(failed.Diagnostics.OutcomeKnown);

        await using var httpTimeout = await InMemoryFixture.CreateAsync();
        var timeoutStatusPreset = new ScriptedPreset
        {
            Failure = new AiAsrProviderHttpException(504, "synthetic gateway/provider timeout")
        };
        var timeoutStatusService = httpTimeout.Service(httpTimeout.Owner, timeoutStatusPreset);
        var timeoutStatusJob = await timeoutStatusService.SubmitAsync(httpTimeout.Request(),
            CancellationToken.None);
        await timeoutStatusService.ProcessAsync(httpTimeout.Owner.UserId!.Value,
            timeoutStatusJob.ClientRequestId, CancellationToken.None);

        var timeoutStatus = await timeoutStatusService.GetAsync(timeoutStatusJob.ClientRequestId,
            CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.TimedOut, timeoutStatus.Status);
        Assert.Equal("provider_timeout", timeoutStatus.Diagnostics.AbortSource);
        Assert.Equal(504, timeoutStatus.Diagnostics.UpstreamStatus);
        Assert.False(timeoutStatus.Diagnostics.OutcomeKnown);
    }

    [Fact]
    public async Task UsageLimitAllowsAsyncAsrWorkerAfterItsPersistedQueuePlaceholder()
    {
        await using var fixture = await InMemoryFixture.CreateAsync();
        var limits = new AiUsageLimitService(fixture.Db, fixture.Owner);
        var connection = await limits.CreateConnectionAsync("异步ASR限额连接", default);
        fixture.Profile.ProviderConnectionId = connection.Id;
        await fixture.Db.SaveChangesAsync();
        var rule = await limits.GetRuleAsync(connection.Id, default);
        await limits.SaveRuleAsync(connection.Id,
            new(rule.Revision, true, AiUsageLimitPeriods.Month, 80, 100, null, null,
                "Asia/Shanghai"), default);

        var preset = new ScriptedPreset();
        var service = fixture.Service(fixture.Owner, preset, limits);
        var accepted = await service.SubmitAsync(fixture.Request(), CancellationToken.None);
        var queuedLog = await fixture.Db.AiRequestLogs.AsNoTracking()
            .SingleAsync(x => x.Id == accepted.LogId);
        using (var metadata = JsonDocument.Parse(queuedLog.MetadataJson))
            Assert.False(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());

        fixture.Db.AiRequestLogs.Add(new AiRequestLogEntity
        {
            UserId = fixture.Owner.UserId,
            Purpose = "ai.asr-job",
            ProviderConnectionId = connection.Id,
            Status = "succeeded",
            StartedAt = DateTimeOffset.UtcNow,
            InitiatedAt = DateTimeOffset.UtcNow,
            CorrelationId = Guid.NewGuid().ToString("N"),
            MetadataJson = """{"providerAttempted":true}""",
            TotalTokens = 100
        });
        await fixture.Db.SaveChangesAsync();

        await service.ProcessAsync(fixture.Owner.UserId!.Value, accepted.ClientRequestId,
            CancellationToken.None);

        var result = await service.GetAsync(accepted.ClientRequestId, CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Succeeded, result.Status);
        Assert.Equal(1, preset.Calls);
        Assert.Equal(AiUsageLimitLevels.Reached,
            Assert.Single(await limits.ListRemindersAsync(connection.Id, false, 50, default)).Level);
    }

    [Fact]
    public async Task Running_user_cancel_is_not_reported_as_provider_timeout()
    {
        await using var fixture = await InMemoryFixture.CreateAsync();
        var preset = new ScriptedPreset
        {
            Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            BlockUntilCancelled = true
        };
        var service = fixture.Service(fixture.Owner, preset);
        var accepted = await service.SubmitAsync(fixture.Request(), CancellationToken.None);
        var running = service.ProcessAsync(fixture.Owner.UserId!.Value, accepted.ClientRequestId,
            CancellationToken.None);
        await preset.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var cancelService = fixture.Service(fixture.Owner, preset);
        var cancelling = await cancelService.CancelAsync(accepted.ClientRequestId,
            CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Cancelling, cancelling.Status);
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        var result = await service.GetAsync(accepted.ClientRequestId, CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Cancelled, result.Status);
        Assert.Equal("user_cancelled", result.Diagnostics.AbortSource);
        Assert.False(result.Diagnostics.OutcomeKnown);
        Assert.True(result.Diagnostics.ProviderAttempted);
        Assert.Equal(1, preset.Calls);
    }

    [Fact]
    public async Task Replay_uses_the_fixed_request_fingerprint_after_current_profile_changes()
    {
        await using var fixture = await InMemoryFixture.CreateAsync();
        var service = fixture.Service(fixture.Owner);
        var request = fixture.Request();
        var accepted = await service.SubmitAsync(request, CancellationToken.None);

        fixture.Profile.Enabled = false;
        fixture.Profile.Revision = Guid.NewGuid();
        fixture.Db.Entry(fixture.Profile).State = EntityState.Modified;
        var runtime = await fixture.Db.AiModelRuntime.SingleAsync();
        runtime.Enabled = false;
        await fixture.Db.SaveChangesAsync();

        var replay = await service.SubmitAsync(request, CancellationToken.None);
        Assert.True(replay.Replayed);
        Assert.Equal(accepted.ClientRequestId, replay.ClientRequestId);
        Assert.Equal(accepted.LogId, replay.LogId);
        Assert.Equal(AiAsrJobStatus.Queued, replay.Status);
        Assert.Single(fixture.Dispatcher.Enqueued);
    }

    [Fact]
    public async Task Dispatcher_outage_allows_existing_replay_but_rejects_new_job()
    {
        await using var fixture = await InMemoryFixture.CreateAsync();
        var service = fixture.Service(fixture.Owner);
        var request = fixture.Request();
        var accepted = await service.SubmitAsync(request, CancellationToken.None);

        fixture.Dispatcher.IsAvailable = false;

        var replay = await service.SubmitAsync(request, CancellationToken.None);
        Assert.True(replay.Replayed);
        Assert.Equal(accepted.ClientRequestId, replay.ClientRequestId);
        Assert.Equal(accepted.LogId, replay.LogId);
        Assert.Single(fixture.Db.AiAsrJobs);

        var rejected = await Assert.ThrowsAsync<DomainException>(() =>
            service.SubmitAsync(fixture.Request(), CancellationToken.None));
        Assert.Equal(50302, rejected.ErrorCode);
        Assert.Single(fixture.Db.AiAsrJobs);
    }

    [Fact]
    public async Task Duplicate_delivery_loser_does_not_release_the_winners_provider_lease()
    {
        await using var fixture = await InMemoryFixture.CreateAsync();
        var connection = new AiProviderConnectionEntity
        {
            Name = "G06 duplicate delivery",
            NormalizedName = "g06 duplicate delivery",
            StandardConcurrencyLimit = 1
        };
        fixture.Db.AiProviderConnections.Add(connection);
        fixture.Profile.ProviderConnectionId = connection.Id;
        await fixture.Db.SaveChangesAsync();

        var preset = new ScriptedPreset
        {
            Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var scheduler = fixture.ProviderScheduler();
        var accepted = await fixture.Service(fixture.Owner, preset, dispatchScheduler: scheduler)
            .SubmitAsync(fixture.Request(), CancellationToken.None);
        await using var firstFixture = await InMemoryFixture.OpenAsync(fixture);
        await using var secondFixture = await InMemoryFixture.OpenAsync(fixture);
        var firstService = firstFixture.Service(fixture.Owner, preset, dispatchScheduler: scheduler);
        var secondService = secondFixture.Service(fixture.Owner, preset, dispatchScheduler: scheduler);
        var bothBeforeClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        async Task WaitBeforeFirstClaim(CancellationToken ct)
        {
            if (Interlocked.Increment(ref arrived) == 2) bothBeforeClaim.TrySetResult();
            await releaseFirstClaim.Task.WaitAsync(ct);
        }
        async Task WaitBeforeSecondClaim(CancellationToken ct)
        {
            if (Interlocked.Increment(ref arrived) == 2) bothBeforeClaim.TrySetResult();
            await releaseSecondClaim.Task.WaitAsync(ct);
        }
        firstService.BeforeClaimForTests = WaitBeforeFirstClaim;
        secondService.BeforeClaimForTests = WaitBeforeSecondClaim;

        Task? first = null;
        Task? second = null;
        try
        {
            first = firstService.ProcessAsync(fixture.Owner.UserId!.Value, accepted.ClientRequestId,
                CancellationToken.None);
            second = secondService.ProcessAsync(fixture.Owner.UserId!.Value, accepted.ClientRequestId,
                CancellationToken.None);
            await bothBeforeClaim.Task.WaitAsync(TimeSpan.FromSeconds(10));
            releaseFirstClaim.SetResult();
            await preset.Entered!.Task.WaitAsync(TimeSpan.FromSeconds(10));
            releaseSecondClaim.SetResult();
            var completedDelivery = await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(10));
            await completedDelivery;
            Assert.Same(second, completedDelivery);
            Assert.False(first.IsCompleted);

            var lease = await fixture.Db.AiProviderDispatchLeases.AsNoTracking()
                .SingleAsync(x => x.RequestKey == accepted.ClientRequestId.ToString("N"));
            Assert.Equal(accepted.LogId, lease.RequestLogId);
            Assert.Equal("running", lease.Status);
            Assert.Equal(1, preset.Calls);

            preset.Release!.SetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
            lease = await fixture.Db.AiProviderDispatchLeases.AsNoTracking()
                .SingleAsync(x => x.RequestKey == accepted.ClientRequestId.ToString("N"));
            Assert.Equal("released", lease.Status);
            Assert.Equal(AiAsrJobStatus.Succeeded,
                (await fixture.Service(fixture.Owner, preset, dispatchScheduler: scheduler)
                    .GetAsync(accepted.ClientRequestId, CancellationToken.None)).Status);
        }
        finally
        {
            releaseFirstClaim.TrySetResult();
            releaseSecondClaim.TrySetResult();
            preset.Release!.TrySetResult();
            if (first is not null) await first;
            if (second is not null) await second;
        }
    }

    [Fact]
    public async Task Late_cancel_after_provider_success_preserves_result_with_explicit_evidence()
    {
        await using var fixture = await InMemoryFixture.CreateAsync();
        var preset = new ScriptedPreset
        {
            Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            IgnoreCancellation = true
        };
        var service = fixture.Service(fixture.Owner, preset);
        var accepted = await service.SubmitAsync(fixture.Request(), CancellationToken.None);
        var running = service.ProcessAsync(fixture.Owner.UserId!.Value, accepted.ClientRequestId,
            CancellationToken.None);
        await preset.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var cancelling = await fixture.Service(fixture.Owner, preset)
            .CancelAsync(accepted.ClientRequestId, CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Cancelling, cancelling.Status);

        preset.Release.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        var result = await service.GetAsync(accepted.ClientRequestId, CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Succeeded, result.Status);
        Assert.Equal("完整后台转写", result.ResponseText);
        Assert.Equal("user_cancel_late", result.Diagnostics.AbortSource);
        Assert.True(result.Diagnostics.OutcomeKnown);
        var log = await fixture.Db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal("succeeded", log.Status);
        Assert.Equal("完整后台转写", log.ResponseText);
    }

    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task Postgres_late_provider_success_after_cancel_keeps_job_and_log_consistent()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_ai_asr_job_cancel_complete");
        await database.MigrateAsync();
        var owner = new Owner();
        ISecretProtector secrets =
            new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var profile = await SeedPostgresAsync(database.Db, owner, secrets);
        var preset = new ScriptedPreset
        {
            Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            IgnoreCancellation = true
        };
        var dispatcher = new RecordingDispatcher();
        var files = new MemoryFiles();
        var registry = new AiAsrPresetRegistry([preset]);
        using var scopes = BuildPostgresScopes(database.ConnectionString);

        AiAsrJobResultDto accepted;
        await using (var submitScope = scopes.CreateAsyncScope())
        {
            accepted = await Service(submitScope.ServiceProvider.GetRequiredService<PimDbContext>(),
                    owner, files, secrets, registry, dispatcher,
                    scopes.GetRequiredService<IServiceScopeFactory>())
                .SubmitAsync(Request(owner, profile), CancellationToken.None);
        }

        await using var workerScope = scopes.CreateAsyncScope();
        var worker = Service(workerScope.ServiceProvider.GetRequiredService<PimDbContext>(), owner,
            files, secrets, registry, dispatcher,
            scopes.GetRequiredService<IServiceScopeFactory>());
        var running = worker.ProcessAsync(owner.UserId!.Value, accepted.ClientRequestId,
            CancellationToken.None);
        await preset.Entered!.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await using (var cancelScope = scopes.CreateAsyncScope())
        {
            var cancelling = await Service(
                    cancelScope.ServiceProvider.GetRequiredService<PimDbContext>(), owner,
                    files, secrets, registry, dispatcher,
                    scopes.GetRequiredService<IServiceScopeFactory>())
                .CancelAsync(accepted.ClientRequestId, CancellationToken.None);
            Assert.Equal(AiAsrJobStatus.Cancelling, cancelling.Status);
        }

        preset.Release.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(20));

        await using var check = new PimDbContext(PostgresOptions(database.ConnectionString));
        var job = await check.AiAsrJobs.AsNoTracking().SingleAsync();
        var log = await check.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal("succeeded", job.Status);
        Assert.Equal("user_cancel_late", job.AbortSource);
        Assert.Equal("完整后台转写", log.ResponseText);
        Assert.Equal(job.Status, log.Status);
    }

    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task Postgres_legacy_quota_wait_resumes_at_threshold_after_restart_and_duplicate_delivery()
    {
        await using var database = await TempMigrationDatabase.CreateAsync("test_asr_quota_resume");
        await database.MigrateAsync();
        var owner = new Owner();
        var secrets = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var db = database.Db;
        var options = PostgresOptions(database.ConnectionString);
        var limits = new AiUsageLimitService(db, owner, isolatedOptions: options);
        var connection = await limits.CreateConnectionAsync("排队额度", default);
        var rule = await limits.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            AiUsageLimitPeriods.Month, 80, 100, null, null, "Asia/Shanghai"), default);
        var profile = await SeedPostgresAsync(db, owner, secrets);
        profile.ProviderConnectionId = connection.Id;
        await db.SaveChangesAsync();

        using var scopes = BuildPostgresScopes(database.ConnectionString);
        var dispatcher = new RecordingDispatcher();
        var preset = new ScriptedPreset();
        var registry = new AiAsrPresetRegistry([preset]);
        var files = new MemoryFiles();
        AiAsrJobService Worker(PimDbContext context) => Service(context, owner, files, secrets,
            registry, dispatcher, scopes.GetRequiredService<IServiceScopeFactory>(),
            new AiUsageLimitService(context, owner, isolatedOptions: options));
        var queued = await Worker(db).SubmitAsync(Request(owner, profile), default);
        db.AiRequestLogs.Add(new AiRequestLogEntity
        {
            ProviderConnectionId = connection.Id, UserId = owner.UserId, Status = "succeeded",
            TotalTokens = 100, StartedAt = DateTimeOffset.UtcNow, CorrelationId = "quota-input"
        });
        await db.SaveChangesAsync();

        async Task Deliver((Guid Owner, Guid ClientRequestId) item)
        {
            await using var fresh = new PimDbContext(options);
            await new AiAsrJob(Worker(fresh)).RunAsync(item.Owner, item.ClientRequestId, default);
        }
        async Task Scan()
        {
            await using var fresh = new PimDbContext(options);
            await new AiAsrJobDispatchJob(fresh, dispatcher, NullLogger<AiAsrJobDispatchJob>.Instance,
                Worker(fresh)).RunAsync(default);
        }
        // Simulate a restart with an unfinished waiter written by the previous version.
        dispatcher.Enqueued.Clear();
        await db.AiAsrJobs.Where(x => x.LogId == queued.LogId).ExecuteUpdateAsync(update => update
            .SetProperty(x => x.Status, "waiting_for_quota")
            .SetProperty(x => x.ErrorCode, "usage_limit_reached"));
        await db.AiRequestLogs.Where(x => x.Id == queued.LogId).ExecuteUpdateAsync(update => update
            .SetProperty(x => x.Status, "blocked")
            .SetProperty(x => x.ErrorCode, "usage_limit_reached"));
        Assert.True(rule.Enabled);
        Assert.Equal(0, preset.Calls);
        await Scan();
        await Scan();
        Assert.Equal(2, dispatcher.Enqueued.Count);
        await Task.WhenAll(dispatcher.Enqueued.Select(Deliver));
        var result = await Worker(db).GetAsync(queued.ClientRequestId, default);
        Assert.Equal(queued.LogId, result.LogId);
        Assert.Equal(AiAsrJobStatus.Succeeded, result.Status);
        Assert.Equal("完整后台转写", result.ResponseText);
        Assert.True(result.Diagnostics.ProviderAttempted);
        Assert.Equal(1, preset.Calls);
        Assert.Equal(1, (await db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == result.LogId)).AttemptNumber);
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("DataSource", "RealDb")]
    public async Task Postgres_same_connection_does_not_gate_other_jobs_on_reached_or_unknown_usage(
        bool competingSendStarted, bool unrelatedUnknown)
    {
        await using var database = await TempMigrationDatabase.CreateAsync("test_j09_lease_race");
        await database.MigrateAsync();
        var owner = new Owner();
        var secrets = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var options = PostgresOptions(database.ConnectionString);
        var db = database.Db;
        var limits = new AiUsageLimitService(db, owner, isolatedOptions: options);
        var connection = await limits.CreateConnectionAsync("J09 双任务", default);
        var rule = await limits.SaveRuleAsync(connection.Id, new(connection.Limit.Revision, true,
            AiUsageLimitPeriods.Month, 80, 100, null, null, "Asia/Shanghai"), default);
        var profile = await SeedPostgresAsync(db, owner, secrets);
        profile.ProviderConnectionId = connection.Id;
        await db.SaveChangesAsync();

        using var scopes = BuildPostgresScopes(database.ConnectionString);
        var dispatcher = new RecordingDispatcher();
        var files = new MemoryFiles();
        var aProvider = new ScriptedPreset();
        var bProvider = new ScriptedPreset
        {
            Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        AiAsrJobService Worker(PimDbContext context, ScriptedPreset provider) =>
            Service(context, owner, files, secrets, new AiAsrPresetRegistry([provider]), dispatcher,
                scopes.GetRequiredService<IServiceScopeFactory>(), new AiUsageLimitService(context, owner,
                    isolatedOptions: options));

        async Task Deliver((Guid Owner, Guid ClientRequestId) item, ScriptedPreset provider)
        {
            await using var workerDb = new PimDbContext(options);
            await new AiAsrJob(Worker(workerDb, provider)).RunAsync(item.Owner, item.ClientRequestId, default);
        }
        async Task Scan()
        {
            await using var scanDb = new PimDbContext(options);
            await new AiAsrJobDispatchJob(scanDb, dispatcher, NullLogger<AiAsrJobDispatchJob>.Instance,
                Worker(scanDb, aProvider)).RunAsync(default);
        }

        var service = Worker(db, aProvider);
        var a = await service.SubmitAsync(Request(owner, profile) with
        { ClientRequestId = Guid.Parse("00000000-0000-4000-8000-000000000106") }, default);
        db.AiRequestLogs.Add(new AiRequestLogEntity
        {
            ProviderConnectionId = connection.Id, UserId = owner.UserId, Status = "succeeded",
            TotalTokens = 100, StartedAt = DateTimeOffset.UtcNow, CorrelationId = "prior-usage"
        });
        await db.SaveChangesAsync();
        var aDelivery = Assert.Single(dispatcher.Enqueued);
        Assert.True(rule.Enabled);
        var b = await service.SubmitAsync(Request(owner, profile) with
        { ClientRequestId = Guid.Parse("00000000-0000-4000-8000-000000000107") }, default);
        var bDelivery = Assert.Single(dispatcher.Enqueued, x => x.ClientRequestId == b.ClientRequestId);
        dispatcher.Enqueued.Clear();
        var bWork = competingSendStarted ? Deliver(bDelivery, bProvider) : null;
        try
        {
            if (competingSendStarted)
                await bProvider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var bRunning = await service.GetAsync(b.ClientRequestId, default);
            Assert.Equal((b.LogId, competingSendStarted ? AiAsrJobStatus.Running : AiAsrJobStatus.Queued,
                competingSendStarted), (bRunning.LogId, bRunning.Status, bRunning.Diagnostics.ProviderAttempted));
            if (unrelatedUnknown)
            {
                db.AiRequestLogs.Add(new AiRequestLogEntity
                {
                    ProviderConnectionId = connection.Id, UserId = owner.UserId, Status = "succeeded",
                    StartedAt = DateTimeOffset.UtcNow, CorrelationId = "unrelated-missing-usage"
                });
                await db.SaveChangesAsync();
            }
            await Deliver(aDelivery, aProvider);
            var first = await service.GetAsync(a.ClientRequestId, default);
            Assert.Equal((a.LogId, AiAsrJobStatus.Succeeded, true, 1),
                (first.LogId, first.Status, first.Diagnostics.ProviderAttempted, aProvider.Calls));
            Assert.Empty(await db.AiUsageLimitLeases.AsNoTracking().ToListAsync());
        }
        finally
        {
            bProvider.Release.TrySetResult();
            await (bWork ?? Deliver(bDelivery, bProvider)).WaitAsync(TimeSpan.FromSeconds(30));
        }
        var bResult = await service.GetAsync(b.ClientRequestId, default);
        Assert.Equal((b.LogId, AiAsrJobStatus.Succeeded, true, 1),
            (bResult.LogId, bResult.Status, bResult.Diagnostics.ProviderAttempted, bProvider.Calls));
        await Scan();
        Assert.Empty(dispatcher.Enqueued);
        var usage = await limits.GetUsageAsync(connection.Id, null, null, default);
        Assert.Equal(120L, usage.TotalTokens);
        Assert.Equal(unrelatedUnknown ? 1 : 0, usage.TokenUnknownRequestCount);
        Assert.Single(await limits.ListRemindersAsync(connection.Id, false, 50));
        await J09UsageReminderFixture.ReportAsync(output, new { scenario = "concurrent-reminders",
            competingSendStarted, unrelatedUnknown, aCalls = aProvider.Calls, bCalls = bProvider.Calls,
            usage.TotalTokens, usage.TokenUnknownRequestCount });
    }

    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task Postgres_migration_restart_and_concurrent_claim_allow_only_one_provider_call()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_ai_asr_job_claim");
        await database.MigrateAsync();
        Assert.True(await database.HasMigrationLikeAsync("AddAiAsrJobs"));
        Assert.True(await database.TableExistsAsync("ai_asr_jobs"));
        Assert.True(await database.IsUniqueIndexAsync(
            "IX_ai_asr_jobs_owner_id_client_request_id"));
        Assert.True(await database.IndexExistsAsync(
            "IX_ai_asr_jobs_status_execution_expires_at"));

        var owner = new Owner();
        var files = new MemoryFiles();
        ISecretProtector secrets =
            new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var profile = await SeedPostgresAsync(database.Db, owner, secrets);
        var preset = new ScriptedPreset
        {
            Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var registry = new AiAsrPresetRegistry([preset]);
        var dispatcher = new RecordingDispatcher();
        using var scopes = BuildPostgresScopes(database.ConnectionString);
        var request = Request(owner, profile, BuildWave(3_200));

        AiAsrJobResultDto accepted;
        await using (var submitScope = scopes.CreateAsyncScope())
        {
            var service = Service(submitScope.ServiceProvider.GetRequiredService<PimDbContext>(),
                owner, files, secrets, registry, dispatcher,
                scopes.GetRequiredService<IServiceScopeFactory>());
            accepted = await service.SubmitAsync(request, CancellationToken.None);
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(async () =>
        {
            await started.Task;
            await using var scope = scopes.CreateAsyncScope();
            var service = Service(scope.ServiceProvider.GetRequiredService<PimDbContext>(),
                owner, files, secrets, registry, dispatcher,
                scopes.GetRequiredService<IServiceScopeFactory>());
            await service.ProcessAsync(owner.UserId!.Value, accepted.ClientRequestId,
                CancellationToken.None);
        });
        var second = Task.Run(async () =>
        {
            await started.Task;
            await using var scope = scopes.CreateAsyncScope();
            var service = Service(scope.ServiceProvider.GetRequiredService<PimDbContext>(),
                owner, files, secrets, registry, dispatcher,
                scopes.GetRequiredService<IServiceScopeFactory>());
            await service.ProcessAsync(owner.UserId!.Value, accepted.ClientRequestId,
                CancellationToken.None);
        });
        started.SetResult();
        await preset.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        preset.Release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, preset.Calls);
        await using (var check = new PimDbContext(PostgresOptions(database.ConnectionString)))
        {
            var job = await check.AiAsrJobs.AsNoTracking().SingleAsync();
            Assert.Equal("succeeded", job.Status);
            Assert.Equal(1, job.AttemptNumber);
            Assert.Null(job.ExecutionExpiresAt);
            var audit = await check.AiRequestLogs.AsNoTracking().SingleAsync();
            using var requestPayload = JsonDocument.Parse(audit.RequestPayloadJson);
            Assert.Contains("pim-ai-audio:", requestPayload.RootElement.GetRawText());
            Assert.Equal(preset.LastPromptText, requestPayload.RootElement
                .GetProperty("messages")[0].GetProperty("content")[1]
                .GetProperty("text").GetString());
            using var metadata = JsonDocument.Parse(audit.MetadataJson);
            Assert.True(metadata.RootElement.GetProperty("requestBodyCaptured").GetBoolean());
            Assert.True(metadata.RootElement.GetProperty("responseBodyComplete").GetBoolean());
        }

        // A fresh context and service represent process restart: result is read from durable rows.
        await using (var restartScope = scopes.CreateAsyncScope())
        {
            var restarted = Service(restartScope.ServiceProvider.GetRequiredService<PimDbContext>(),
                owner, files, secrets, registry, dispatcher,
                scopes.GetRequiredService<IServiceScopeFactory>());
            var reread = await restarted.GetAsync(accepted.ClientRequestId, CancellationToken.None);
            Assert.Equal(AiAsrJobStatus.Succeeded, reread.Status);
            Assert.Equal("完整后台转写", reread.ResponseText);
        }
        Assert.Equal(1, preset.Calls);
    }

    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task Postgres_expired_running_lease_becomes_unknown_without_retry_or_late_overwrite()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_ai_asr_job_recovery");
        await database.MigrateAsync();
        var owner = new Owner();
        var files = new MemoryFiles();
        ISecretProtector secrets =
            new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var profile = await SeedPostgresAsync(database.Db, owner, secrets);
        var preset = new ScriptedPreset
        {
            Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var registry = new AiAsrPresetRegistry([preset]);
        var dispatcher = new RecordingDispatcher();
        using var scopes = BuildPostgresScopes(database.ConnectionString);
        var request = Request(owner, profile, BuildWave(3_200));

        AiAsrJobResultDto accepted;
        await using (var submitScope = scopes.CreateAsyncScope())
        {
            var submitDb = submitScope.ServiceProvider.GetRequiredService<PimDbContext>();
            accepted = await Service(submitDb, owner, files, secrets, registry, dispatcher,
                    scopes.GetRequiredService<IServiceScopeFactory>())
                .SubmitAsync(request, CancellationToken.None);
        }

        await using var workerScope = scopes.CreateAsyncScope();
        var workerDb = workerScope.ServiceProvider.GetRequiredService<PimDbContext>();
        var worker = Service(workerDb, owner, files, secrets, registry, dispatcher,
            scopes.GetRequiredService<IServiceScopeFactory>());
        var running = worker.ProcessAsync(owner.UserId!.Value, accepted.ClientRequestId,
            CancellationToken.None);
        await preset.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await using (var requestCheck = new PimDbContext(PostgresOptions(database.ConnectionString)))
        {
            var sentLog = await requestCheck.AiRequestLogs.AsNoTracking().SingleAsync();
            Assert.Contains("messages", sentLog.RequestPayloadJson, StringComparison.Ordinal);
            Assert.DoesNotContain("recordFormat", sentLog.RequestPayloadJson, StringComparison.Ordinal);
            using var messages = JsonDocument.Parse(sentLog.RequestMessagesJson);
            Assert.Equal(preset.LastPromptText, messages.RootElement[0].GetProperty("content")[1]
                .GetProperty("text").GetString());
            using var metadata = JsonDocument.Parse(sentLog.MetadataJson);
            Assert.True(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());
            Assert.True(metadata.RootElement.GetProperty("requestBodyCaptured").GetBoolean());
        }

        await using (var recoveryDb = new PimDbContext(PostgresOptions(database.ConnectionString)))
        {
            await recoveryDb.AiAsrJobs.Where(x => x.ClientRequestId == accepted.ClientRequestId)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.ExecutionExpiresAt,
                    DateTimeOffset.UtcNow.AddSeconds(-1)));
            await AiAsrJobRecovery.RecoverExpiredAsync(recoveryDb, CancellationToken.None);
        }
        preset.Release.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(20));

        await using (var check = new PimDbContext(PostgresOptions(database.ConnectionString)))
        {
            var job = await check.AiAsrJobs.AsNoTracking().SingleAsync();
            var log = await check.AiRequestLogs.AsNoTracking().SingleAsync();
            Assert.Equal("incomplete", job.Status);
            Assert.Equal("worker_lost", job.AbortSource);
            Assert.False(job.OutcomeKnown);
            Assert.Equal("incomplete", log.Status);
            Assert.Null(log.ResponseText);
        }

        var reread = await worker.GetAsync(accepted.ClientRequestId, CancellationToken.None);
        Assert.Equal(AiAsrJobStatus.Incomplete, reread.Status);
        await worker.ProcessAsync(owner.UserId!.Value, accepted.ClientRequestId,
            CancellationToken.None);
        Assert.Equal(1, preset.Calls);
    }

    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task Postgres_preparing_is_not_dispatched_and_recovery_marks_it_unpaid_and_known()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_ai_asr_job_preparing");
        await database.MigrateAsync();
        var owner = new Owner();
        ISecretProtector secrets =
            new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var profile = await SeedPostgresAsync(database.Db, owner, secrets);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var files = new MemoryFiles(entered, release);
        var preset = new ScriptedPreset();
        var dispatcher = new RecordingDispatcher();
        using var scopes = BuildPostgresScopes(database.ConnectionString);

        AiAsrJobResultDto accepted;
        await using (var submitScope = scopes.CreateAsyncScope())
        {
            var submit = Service(submitScope.ServiceProvider.GetRequiredService<PimDbContext>(),
                owner, files, secrets, new AiAsrPresetRegistry([preset]), dispatcher,
                scopes.GetRequiredService<IServiceScopeFactory>())
                .SubmitAsync(Request(owner, profile), CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await using var inspect = new PimDbContext(PostgresOptions(database.ConnectionString));
            var preparing = await inspect.AiAsrJobs.AsNoTracking().SingleAsync();
            var preparingLog = await inspect.AiRequestLogs.AsNoTracking().SingleAsync();
            Assert.Equal("preparing", preparing.Status);
            Assert.Equal("preparing", preparingLog.Status);

            await using var dispatchDb = new PimDbContext(PostgresOptions(database.ConnectionString));
            await new AiAsrJobDispatchJob(dispatchDb, dispatcher,
                NullLogger<AiAsrJobDispatchJob>.Instance,
                Service(dispatchDb, owner, files, secrets, new AiAsrPresetRegistry([preset]), dispatcher,
                    scopes.GetRequiredService<IServiceScopeFactory>(), new AiUsageLimitService(dispatchDb, owner)))
                .RunAsync(CancellationToken.None);
            Assert.Empty(dispatcher.Enqueued);

            await inspect.AiAsrJobs.ExecuteUpdateAsync(update => update
                .SetProperty(x => x.ExecutionExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
            await AiAsrJobRecovery.RecoverExpiredAsync(inspect, CancellationToken.None);
            release.SetResult();
            accepted = await submit.WaitAsync(TimeSpan.FromSeconds(20));
        }

        Assert.Equal(AiAsrJobStatus.Failed, accepted.Status);
        Assert.True(accepted.Diagnostics.OutcomeKnown);
        Assert.False(accepted.Diagnostics.ProviderAttempted);
        Assert.Equal("preparation_interrupted", accepted.Diagnostics.AbortSource);
        Assert.Empty(dispatcher.Enqueued);
        Assert.Equal(0, preset.Calls);
        await using var check = new PimDbContext(PostgresOptions(database.ConnectionString));
        Assert.Equal("failed", (await check.AiAsrJobs.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("failed", (await check.AiRequestLogs.AsNoTracking().SingleAsync()).Status);
    }

    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task Postgres_cancel_and_claim_races_never_split_job_and_audit_terminal_state()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_ai_asr_job_cancel_claim");
        await database.MigrateAsync();
        var owner = new Owner();
        ISecretProtector secrets =
            new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var profile = await SeedPostgresAsync(database.Db, owner, secrets);
        var preset = new ScriptedPreset();
        var dispatcher = new RecordingDispatcher();
        using var scopes = BuildPostgresScopes(database.ConnectionString);
        var accepted = new List<AiAsrJobResultDto>();
        for (var index = 0; index < 6; index++)
        {
            await using var scope = scopes.CreateAsyncScope();
            accepted.Add(await Service(scope.ServiceProvider.GetRequiredService<PimDbContext>(),
                    owner, new MemoryFiles(), secrets, new AiAsrPresetRegistry([preset]),
                    dispatcher, scopes.GetRequiredService<IServiceScopeFactory>())
                .SubmitAsync(Request(owner, profile), CancellationToken.None));
        }

        await using (var disable = new PimDbContext(PostgresOptions(database.ConnectionString)))
        {
            await disable.Users.Where(x => x.Id == owner.UserId).ExecuteUpdateAsync(update =>
                update.SetProperty(x => x.IsActive, false));
        }

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var races = new List<Task>();
        foreach (var job in accepted)
        {
            races.Add(Task.Run(async () =>
            {
                await start.Task;
                await using var scope = scopes.CreateAsyncScope();
                await Service(scope.ServiceProvider.GetRequiredService<PimDbContext>(), owner,
                    new MemoryFiles(), secrets, new AiAsrPresetRegistry([preset]), dispatcher,
                    scopes.GetRequiredService<IServiceScopeFactory>())
                    .CancelAsync(job.ClientRequestId, CancellationToken.None);
            }));
            races.Add(Task.Run(async () =>
            {
                await start.Task;
                await using var scope = scopes.CreateAsyncScope();
                await Service(scope.ServiceProvider.GetRequiredService<PimDbContext>(), owner,
                    new MemoryFiles(), secrets, new AiAsrPresetRegistry([preset]), dispatcher,
                    scopes.GetRequiredService<IServiceScopeFactory>())
                    .ProcessAsync(owner.UserId!.Value, job.ClientRequestId, CancellationToken.None);
            }));
        }
        start.SetResult();
        await Task.WhenAll(races).WaitAsync(TimeSpan.FromSeconds(30));

        await using var check = new PimDbContext(PostgresOptions(database.ConnectionString));
        var jobs = await check.AiAsrJobs.AsNoTracking().ToListAsync();
        var logs = await check.AiRequestLogs.AsNoTracking()
            .Where(x => x.Purpose == "ai.asr-job").ToDictionaryAsync(x => x.Id);
        Assert.Equal(accepted.Count, jobs.Count);
        foreach (var job in jobs)
        {
            Assert.True(job.Status is "cancelled" or "blocked", job.Status);
            Assert.True(logs.TryGetValue(job.LogId, out var log));
            Assert.Equal(job.Status, log!.Status);
        }
        Assert.Equal(0, preset.Calls);
    }

    [SkippableFact]
    [Trait("DataSource", "RealDb")]
    public async Task Postgres_recovery_and_late_completion_leave_one_consistent_terminal_state()
    {
        await using var database = await TempMigrationDatabase.CreateAsync(
            "test_ai_asr_job_recovery_race");
        await database.MigrateAsync();
        var owner = new Owner();
        ISecretProtector secrets =
            new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var profile = await SeedPostgresAsync(database.Db, owner, secrets);
        var preset = new ScriptedPreset
        {
            Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var dispatcher = new RecordingDispatcher();
        var files = new MemoryFiles();
        using var scopes = BuildPostgresScopes(database.ConnectionString);

        AiAsrJobResultDto accepted;
        await using (var submitScope = scopes.CreateAsyncScope())
        {
            accepted = await Service(submitScope.ServiceProvider.GetRequiredService<PimDbContext>(),
                    owner, files, secrets, new AiAsrPresetRegistry([preset]),
                    dispatcher, scopes.GetRequiredService<IServiceScopeFactory>())
                .SubmitAsync(Request(owner, profile), CancellationToken.None);
        }

        await using var workerScope = scopes.CreateAsyncScope();
        var worker = Service(workerScope.ServiceProvider.GetRequiredService<PimDbContext>(), owner,
            files, secrets,
            new AiAsrPresetRegistry([preset]), dispatcher,
            scopes.GetRequiredService<IServiceScopeFactory>());
        var running = worker.ProcessAsync(owner.UserId!.Value, accepted.ClientRequestId,
            CancellationToken.None);
        await preset.Entered!.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using (var observed = new PimDbContext(PostgresOptions(database.ConnectionString)))
        {
            var observedJob = await observed.AiAsrJobs.AsNoTracking().SingleAsync();
            var observedLog = await observed.AiRequestLogs.AsNoTracking().SingleAsync();
            Assert.True(observedJob.ProviderAttempted);
            using var metadata = JsonDocument.Parse(observedLog.MetadataJson);
            Assert.True(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());
        }
        await using (var expire = new PimDbContext(PostgresOptions(database.ConnectionString)))
        {
            await expire.AiAsrJobs.ExecuteUpdateAsync(update => update
                .SetProperty(x => x.ExecutionExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
        }

        var recovery = Task.Run(async () =>
        {
            await using var recoveryDb = new PimDbContext(PostgresOptions(database.ConnectionString));
            await AiAsrJobRecovery.RecoverExpiredAsync(recoveryDb, CancellationToken.None);
        });
        preset.Release!.SetResult();
        await Task.WhenAll(running, recovery).WaitAsync(TimeSpan.FromSeconds(20));

        await using var check = new PimDbContext(PostgresOptions(database.ConnectionString));
        var job = await check.AiAsrJobs.AsNoTracking().SingleAsync();
        var log = await check.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal(job.Status, log.Status);
        Assert.True(job.Status is "succeeded" or "incomplete", job.Status);
        Assert.True(job.ProviderAttempted);
        using (var metadata = JsonDocument.Parse(log.MetadataJson))
            Assert.True(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());
        Assert.Equal(1, preset.Calls);
    }

    private static AiAsrJobService Service(PimDbContext db, Owner owner, IFileAttachmentStore files,
        ISecretProtector secrets, AiAsrPresetRegistry registry, IAsrJobDispatcher dispatcher,
        IServiceScopeFactory scopes, AiUsageLimitService? usageLimits = null,
        AiProviderDispatchScheduler? dispatchScheduler = null) =>
        new(db, secrets, owner, new AiTextCallGate(), registry,
            new AiAsrMaterialService(db, files, owner, registry), dispatcher, scopes,
            NullLogger<AiAsrJobService>.Instance, usageLimits, dispatchScheduler: dispatchScheduler);

    private static ServiceProvider BuildPostgresScopes(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<PimDbContext>(options => options.UseNpgsql(connectionString));
        return services.BuildServiceProvider();
    }

    private static DbContextOptions<PimDbContext> PostgresOptions(string connectionString) =>
        new DbContextOptionsBuilder<PimDbContext>().UseNpgsql(connectionString).Options;

    private static async Task<AiModelProfileEntity> SeedPostgresAsync(PimDbContext db, Owner owner,
        ISecretProtector secrets)
    {
        db.Users.Add(User(owner));
        var profile = Profile(owner, secrets);
        db.AiModelProfiles.Add(profile);
        db.AiModelRuntime.Add(new AiModelRuntimeEntity
        {
            Id = AiModelRuntimeEntity.SingletonId,
            Enabled = true,
            Revision = Guid.NewGuid(),
            TranscriptionModelId = profile.Id
        });
        await db.SaveChangesAsync();
        return profile;
    }

    private static UserEntity User(Owner owner) => new()
    {
        Id = owner.UserId!.Value,
        Username = "asr-job-" + owner.UserId.Value.ToString("N")[..10],
        Email = "asr-job-synthetic@example.invalid",
        PasswordHash = "synthetic-not-a-login",
        Role = "admin",
        IsActive = true
    };

    private static AiModelProfileEntity Profile(Owner owner, ISecretProtector secrets) => new()
    {
        Name = "asr-job-synthetic-" + Guid.NewGuid().ToString("N")[..8],
        NormalizedName = "asr-job-synthetic-" + Guid.NewGuid().ToString("N"),
        BaseUrl = "https://api.synthetic.invalid/v1/",
        Model = ScriptedPreset.Model,
        Enabled = true,
        Capabilities = AiModelCapabilityFlags.Transcription,
        AsrPresetId = ScriptedPreset.PresetId,
        ApiKeySecret = secrets.Protect("synthetic-asr-job-key"),
        TimeoutSeconds = 10,
        MaxOutputTokens = 1024
    };

    private static AiAsrCallRequest Request(Owner owner, AiModelProfileEntity profile,
        byte[]? bytes = null)
    {
        bytes ??= BuildWave(3_200);
        return new(Guid.NewGuid(), owner.UserId!.Value,
            new AiAsrAudioRequest("synthetic.wav", "wav", Convert.ToBase64String(bytes)),
            new AiAsrDestinationConsent(profile.Id, profile.Revision,
                AiAsrPresetRegistry.OperationEndpoint(profile.BaseUrl, ScriptedPreset.Dto),
                ScriptedPreset.PresetId, ScriptedPreset.Dto.Version, true),
            "zh", profile.Id);
    }

    private static byte[] BuildWave(int dataBytes)
    {
        var size = Math.Max(44, dataBytes + 44);
        var bytes = new byte[size];
        "RIFF"u8.CopyTo(bytes);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), size - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BitConverter.TryWriteBytes(bytes.AsSpan(16), 16);
        BitConverter.TryWriteBytes(bytes.AsSpan(20), (short)1);
        BitConverter.TryWriteBytes(bytes.AsSpan(22), (short)1);
        BitConverter.TryWriteBytes(bytes.AsSpan(24), 16_000);
        BitConverter.TryWriteBytes(bytes.AsSpan(28), 32_000);
        BitConverter.TryWriteBytes(bytes.AsSpan(32), (short)2);
        BitConverter.TryWriteBytes(bytes.AsSpan(34), (short)16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BitConverter.TryWriteBytes(bytes.AsSpan(40), size - 44);
        return bytes;
    }

    private sealed class InMemoryFixture : IAsyncDisposable
    {
        private static readonly InMemoryDatabaseRoot SharedRoot = new();
        private readonly ServiceProvider _scopes;
        private readonly DbContextOptions<PimDbContext> _options;

        private InMemoryFixture(PimDbContext db, ServiceProvider scopes, Owner owner,
            MemoryFiles files, ISecretProtector secrets, AiModelProfileEntity profile,
            RecordingDispatcher dispatcher, DbContextOptions<PimDbContext> options)
        {
            Db = db;
            _scopes = scopes;
            Owner = owner;
            Files = files;
            Secrets = secrets;
            Profile = profile;
            Dispatcher = dispatcher;
            _options = options;
        }

        public PimDbContext Db { get; }
        public Owner Owner { get; }
        public MemoryFiles Files { get; }
        public ISecretProtector Secrets { get; }
        public AiModelProfileEntity Profile { get; }
        public RecordingDispatcher Dispatcher { get; }

        public static async Task<InMemoryFixture> CreateAsync(string? databaseName = null)
        {
            var name = databaseName ?? "asr-job-" + Guid.NewGuid().ToString("N");
            var options = new DbContextOptionsBuilder<PimDbContext>()
                .UseInMemoryDatabase(name, SharedRoot)
                .Options;
            var db = new PimDbContext(options);
            await db.Database.EnsureDeletedAsync();
            var owner = new Owner();
            var files = new MemoryFiles();
            ISecretProtector secrets =
                new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
            db.Users.Add(User(owner));
            var profile = Profile(owner, secrets);
            db.AiModelProfiles.Add(profile);
            db.AiModelRuntime.Add(new AiModelRuntimeEntity
            {
                Id = AiModelRuntimeEntity.SingletonId,
                Enabled = true,
                Revision = Guid.NewGuid(),
                TranscriptionModelId = profile.Id
            });
            await db.SaveChangesAsync();

            var services = new ServiceCollection();
            services.AddDbContext<PimDbContext>(builder =>
                builder.UseInMemoryDatabase(name, SharedRoot));
            return new InMemoryFixture(db, services.BuildServiceProvider(), owner, files, secrets,
                profile, new RecordingDispatcher(), options);
        }

        public static Task<InMemoryFixture> OpenAsync(InMemoryFixture source)
        {
            return Task.FromResult(new InMemoryFixture(new PimDbContext(source._options),
                source._scopes,
                source.Owner, source.Files, source.Secrets, source.Profile, source.Dispatcher,
                source._options));
        }

        public AiAsrJobService Service(Owner owner, ScriptedPreset? preset = null,
            AiUsageLimitService? usageLimits = null,
            AiProviderDispatchScheduler? dispatchScheduler = null) =>
            AiAsrJobServiceTests.Service(Db, owner, Files, Secrets,
                new AiAsrPresetRegistry([preset ?? new ScriptedPreset()]), Dispatcher,
                _scopes.GetRequiredService<IServiceScopeFactory>(), usageLimits, dispatchScheduler);

        public AiProviderDispatchScheduler ProviderScheduler() =>
            new(_options, Owner);

        public AiAsrCallRequest Request(Owner? owner = null, byte[]? bytes = null) =>
            AiAsrJobServiceTests.Request(owner ?? Owner, Profile, bytes);

        public async Task AddUserAsync(Guid id)
        {
            Db.Users.Add(new UserEntity
            {
                Id = id,
                Username = "other-" + id.ToString("N")[..10],
                Email = "other-synthetic@example.invalid",
                PasswordHash = "synthetic-not-a-login",
                Role = "user",
                IsActive = true
            });
            await Db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _scopes.DisposeAsync();
        }
    }

    private sealed class ScriptedPreset : IAiAsrPreset
    {
        public const string PresetId = MimoMultimodalPreset.PresetId;
        public const string Model = MimoMultimodalPreset.FlashModel;
        public static readonly AiAsrPresetDto Dto = new(PresetId, "1", "Synthetic durable ASR",
            "https://api.synthetic.invalid/v1/", "chat/completions", Model,
            Array.AsReadOnly(new[] { Model }), Array.AsReadOnly(new[] { "wav" }),
            Array.AsReadOnly(new[] { "auto", "zh", "en" }), 4 * 1024 * 1024, false);

        public AiAsrPresetDto Descriptor => Dto;
        public int Calls { get; private set; }
        public AiModelConnection? LastConnection { get; private set; }
        public string? LastPromptText { get; private set; }
        public Exception? Failure { get; init; }
        public TaskCompletionSource? Entered { get; init; }
        public TaskCompletionSource? Release { get; init; }
        public bool IgnoreCancellation { get; init; }
        public bool BlockUntilCancelled { get; init; }
        public bool EchoCredentialInRequest { get; init; }
        public bool EchoCredentialInResponse { get; init; }

        public string NormalizeEndpoint(string value) =>
            value.EndsWith('/') ? value : value + "/";

        public void ValidateModel(string model)
        {
            if (model != Model) throw new DomainException(40001, "synthetic model mismatch");
        }

        public string AuditRequest(byte[] sdkBody, AiModelConnection connection, AiAsrInput audio,
            Guid audioId, string language, AiAsrPromptSnapshot? prompt = null)
        {
            if (!EchoCredentialInRequest) return Encoding.UTF8.GetString(sdkBody);
            var request = JsonNode.Parse(sdkBody)!.AsObject();
            request["credential_echo"] = connection.ApiKey;
            return request.ToJsonString();
        }

        public async Task<AiAsrProviderResult> TranscribeAsync(AiModelConnection connection,
            AiAsrInput audio, string language, CancellationToken ct,
            AiAsrPromptSnapshot? prompt = null)
        {
            LastPromptText = prompt?.Text;
            if (AiTextWireCapture.Current is { } wire)
            {
                var requestBody = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    model = connection.Model,
                    language,
                    messages = new[]
                    {
                        new
                        {
                            role = "user",
                            content = new object[]
                            {
                                new { type = "input_audio", audio = $"pim-ai-audio:{audio.Sha256}" },
                                new { type = "text", text = prompt?.Text ?? "" }
                            }
                        }
                    }
                });
                wire.Request(requestBody);
                await wire.AttemptAsync();
            }
            Calls++;
            LastConnection = connection;
            Entered?.TrySetResult();
            if (Release is not null)
            {
                if (IgnoreCancellation) await Release.Task;
                else await Release.Task.WaitAsync(ct);
            }
            if (BlockUntilCancelled) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            if (Failure is not null) throw Failure;
            var raw = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new { content = "完整后台转写" },
                        finish_reason = "stop"
                    }
                },
                usage = new { prompt_tokens = 4, completion_tokens = 6, total_tokens = 10 },
                echoed_credential = EchoCredentialInResponse ? connection.ApiKey : null
            });
            AiTextWireCapture.Current?.Response(Encoding.UTF8.GetBytes(raw));
            return new("完整后台转写", "stop", 4, 6, 10, raw, true, 0.2);
        }
    }

    private sealed class RecordingDispatcher : IAsrJobDispatcher
    {
        public bool IsAvailable { get; set; } = true;
        public List<(Guid Owner, Guid ClientRequestId)> Enqueued { get; } = [];

        public string Enqueue(Guid owner, Guid clientRequestId)
        {
            Enqueued.Add((owner, clientRequestId));
            return Guid.NewGuid().ToString("N");
        }
    }

    private sealed class MemoryFiles(TaskCompletionSource? entered = null,
        TaskCompletionSource? release = null) : IFileAttachmentStore
    {
        private readonly Dictionary<(Guid Owner, string Key), byte[]> _objects = [];

        public async Task<FileAttachmentRef> StoreAsync(Guid userId, string key, Stream content,
            string mime, long size, CancellationToken ct = default)
        {
            entered?.TrySetResult();
            if (release is not null) await release.Task.WaitAsync(ct);
            using var memory = new MemoryStream();
            await content.CopyToAsync(memory, ct);
            _objects[(userId, key)] = memory.ToArray();
            return new(key, "synthetic", userId);
        }

        public Task<Stream> OpenReadAsync(Guid userId, FileAttachmentRef reference,
            CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(_objects[(userId, reference.ObjectKey)]));

        public Task<string?> GetDirectLinkAsync(Guid userId, FileAttachmentRef reference,
            CancellationToken ct = default) => Task.FromResult<string?>(null);

        public Task DeleteAsync(Guid userId, FileAttachmentRef reference,
            CancellationToken ct = default)
        {
            _objects.Remove((userId, reference.ObjectKey));
            return Task.CompletedTask;
        }
    }

    private sealed class Owner : ICurrentUserService
    {
        public Guid? UserId { get; } = Guid.NewGuid();
        public string? Username => "asr-job-synthetic";
        public string? Role => "admin";
    }
}
