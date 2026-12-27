using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Xunit;

namespace Pim.UnitTests.Ai;

public sealed class AiCallRecoveryTests
{
    [Theory]
    [InlineData("sdk-text-v1")]
    [InlineData("sdk-vision-v1")]
    public void QueuedRequestWithExplicitlyUnattemptedProviderIsResumableWithoutLease(string format)
    {
        var row = QueuedRow(format, false);

        Assert.Equal(AiCallRecovery.NormalRequestRecoveryDisposition.Resume,
            AiCallRecovery.ClassifyQueuedNormalRequest(row, null));
    }

    [Fact]
    public void QueuedStandardLeaseIsResumableAndCancelledLeaseIsClosedWithoutSend()
    {
        var row = QueuedRow("sdk-text-v1", false);

        Assert.Equal(AiCallRecovery.NormalRequestRecoveryDisposition.Resume,
            AiCallRecovery.ClassifyQueuedNormalRequest(row, Lease("queued")));
        Assert.Equal(AiCallRecovery.NormalRequestRecoveryDisposition.Cancel,
            AiCallRecovery.ClassifyQueuedNormalRequest(row, Lease("cancelled")));
    }

    [Theory]
    [InlineData("running")]
    [InlineData("released")]
    [InlineData("unknown")]
    public void RunningOrTerminalLeaseNeverBecomesAnAutomaticRetry(string status)
    {
        var row = QueuedRow("sdk-text-v1", false);

        Assert.Equal(AiCallRecovery.NormalRequestRecoveryDisposition.Unknown,
            AiCallRecovery.ClassifyQueuedNormalRequest(row, Lease(status)));
    }

    [Fact]
    public void MissingNullTrueOrInitiatedAttemptMarkerIsUnknown()
    {
        Assert.Equal(AiCallRecovery.NormalRequestRecoveryDisposition.Unknown,
            AiCallRecovery.ClassifyQueuedNormalRequest(QueuedRow("sdk-text-v1", null), null));
        Assert.Equal(AiCallRecovery.NormalRequestRecoveryDisposition.Unknown,
            AiCallRecovery.ClassifyQueuedNormalRequest(QueuedRow("sdk-text-v1", true), null));

        var initiated = QueuedRow("sdk-text-v1", false);
        initiated.InitiatedAt = DateTimeOffset.UtcNow;
        Assert.Equal(AiCallRecovery.NormalRequestRecoveryDisposition.Unknown,
            AiCallRecovery.ClassifyQueuedNormalRequest(initiated, null));
    }

    [Fact]
    public void BatchLeaseAndNonOrdinaryFormatsAreIgnoredByThisWorker()
    {
        var ordinary = QueuedRow("sdk-text-v1", false);
        var batch = Lease("queued");
        batch.Kind = AiProviderDispatchKinds.Batch;

        Assert.Equal(AiCallRecovery.NormalRequestRecoveryDisposition.Ignore,
            AiCallRecovery.ClassifyQueuedNormalRequest(ordinary, batch));
        Assert.Equal(AiCallRecovery.NormalRequestRecoveryDisposition.Ignore,
            AiCallRecovery.ClassifyQueuedNormalRequest(QueuedRow("sdk-audio-v1", false), null));
    }

    [Fact]
    public void OrdinaryQueuedWithoutProviderConnectionStillReachesGenericWorkerClassification()
    {
        var row = QueuedRow("sdk-text-v1", false);
        row.ProviderConnectionId = null;

        Assert.True(AiCallRecovery.IsNormalTextOrVision(row));
        Assert.False(AiCallRecovery.IsStandardTextOrVision(row));
    }

    [Fact]
    public async Task GenericQueueScanAdvancesPastUnrelatedFormatsAndStillClosesMalformedMetadata()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new PimDbContext(options);
        for (var index = 0; index < 200; index++)
        {
            var excluded = QueuedRow("sdk-audio-v1", false);
            excluded.SourceObjectType = AiCallRecovery.NativeNoteAsrSourceObjectType;
            excluded.Purpose = "ai.asr-call";
            db.AiRequestLogs.Add(excluded);
        }
        for (var index = 0; index < 200; index++)
        {
            var unrelatedFormat = QueuedRow("sdk-audio-v1", false);
            unrelatedFormat.SourceObjectType = "ai-model";
            unrelatedFormat.Purpose = "ai.text-call";
            db.AiRequestLogs.Add(unrelatedFormat);
        }
        var text = QueuedRow("sdk-text-v1", false);
        var malformed = QueuedRow("sdk-text-v1", false); malformed.MetadataJson = "[]";
        var malformedScalar = QueuedRow("sdk-text-v1", false); malformedScalar.MetadataJson = "7";
        db.AiRequestLogs.AddRange(text, malformed, malformedScalar);
        await db.SaveChangesAsync();

        var candidates = await AiCallRecovery.ReadQueuedGenericCandidatesAsync(db, 50, default);

        Assert.Contains(candidates, row => row.Id == text.Id);
        Assert.Contains(candidates, row => row.Id == malformed.Id);
        Assert.Contains(candidates, row => row.Id == malformedScalar.Id);
        Assert.True(AiCallRecovery.IsMalformedGenericQueued(malformed));
        Assert.True(AiCallRecovery.IsMalformedGenericQueued(malformedScalar));
    }

    [Fact]
    public async Task GenericQueueScanSkipsActiveLeasesAndContinuesToLaterRequests()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var laterId = Guid.NewGuid();
        await using (var seed = new PimDbContext(options))
        {
            for (var index = 0; index < 200; index++)
            {
                var row = QueuedRow("sdk-text-v1", false);
                row.StartedAt = now.AddMinutes(-2).AddTicks(index);
                seed.AiRequestLogs.Add(row);
                seed.AiProviderDispatchLeases.Add(new AiProviderDispatchLeaseEntity
                {
                    ConnectionId = row.ProviderConnectionId!.Value, RequestLogId = row.Id,
                    RequestKey = row.Id.ToString("N"), DispatchGroup = "ordinary",
                    Kind = AiProviderDispatchKinds.Standard, Status = "running",
                    SchedulingRevision = Guid.NewGuid(), LeaseDurationSeconds = 60,
                    LeaseExpiresAt = now.AddMinutes(1)
                });
            }
            var later = QueuedRow("sdk-text-v1", false);
            later.Id = laterId;
            later.StartedAt = now;
            seed.AiRequestLogs.Add(later);
            await seed.SaveChangesAsync();
        }

        await using var db = new PimDbContext(options);
        var candidates = await AiCallRecovery.ReadQueuedGenericCandidatesAsync(db, 1, default);

        var candidate = Assert.Single(candidates);
        Assert.Equal(laterId, candidate.Id);
        Assert.False(await db.AiProviderDispatchLeases.AnyAsync(x => x.RequestLogId == candidate.Id &&
            x.Status == "running" && x.LeaseExpiresAt > now));
    }

    [Fact]
    public async Task GenericQueueScanDefersAnActiveForegroundDispatchClaim()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var row = QueuedRow("sdk-text-v1", false);
        row.MetadataJson = AiCallRecovery.SetDispatchClaimMetadata(row.MetadataJson, "foreground-owner",
            "foreground", now.AddMinutes(1));
        await using var db = new PimDbContext(options);
        db.AiRequestLogs.Add(row);
        await db.SaveChangesAsync();

        var candidates = await AiCallRecovery.ReadQueuedGenericCandidatesAsync(db, 50, default);

        Assert.DoesNotContain(candidates, candidate => candidate.Id == row.Id);
    }

    [Fact]
    public async Task RecoveryWorkerReturnsWhenItsRequiredServicesAreMissing()
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var worker = new AiProviderRequestRecoveryWorker(
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<ILogger<AiProviderRequestRecoveryWorker>>());

        await worker.RecoverOnceAsync(default);
    }

    [Fact]
    public async Task ExpiredScanSkipsExcludedSourcesBeforeStandardPage()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var excludedRows = new List<AiRequestLogEntity>();
        for (var index = 0; index < 200; index++)
        {
            var excluded = QueuedRow("sdk-text-v1", true);
            excluded.Status = "running";
            excluded.SourceObjectType = AiCallRecovery.NativeNoteDerivedSourceObjectType;
            excluded.Purpose = "note.derived";
            excluded.ExecutionExpiresAt = now.AddMinutes(-1);
            excludedRows.Add(excluded);
        }
        var ordinary = QueuedRow("sdk-text-v1", true);
        ordinary.Status = "running";
        ordinary.ExecutionExpiresAt = now.AddMinutes(-1);

        await using (var seed = new PimDbContext(options))
        {
            seed.AiRequestLogs.AddRange(excludedRows);
            seed.AiRequestLogs.Add(ordinary);
            await seed.SaveChangesAsync();
        }

        await using (var db = new PimDbContext(options))
            Assert.Equal(1, await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(db, now, default));

        await using var read = new PimDbContext(options);
        Assert.Equal("incomplete", (await read.AiRequestLogs.SingleAsync(x => x.Id == ordinary.Id)).Status);
        Assert.All(await read.AiRequestLogs.Where(x => x.SourceObjectType == AiCallRecovery.NativeNoteDerivedSourceObjectType)
            .ToListAsync(), row => Assert.Equal("running", row.Status));
    }

    [Fact]
    public async Task ExpiredScanDefersAnActiveForegroundClaim()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var row = QueuedRow("sdk-text-v1", true);
        row.Status = "running";
        row.ExecutionExpiresAt = now.AddMinutes(-1);
        row.MetadataJson = AiCallRecovery.SetDispatchClaimMetadata(row.MetadataJson, "foreground-owner",
            "foreground", now.AddMinutes(1));
        await using var db = new PimDbContext(options);
        db.AiRequestLogs.Add(row);
        await db.SaveChangesAsync();

        Assert.Equal(0, await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(db, now, default));
        Assert.Equal("running", (await db.AiRequestLogs.SingleAsync()).Status);
    }

    [Fact]
    public async Task ExpiredPreparingWithoutAttemptIsInterruptedAndSpecializedSourcesRemainUntouched()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var preparing = QueuedRow("sdk-vision-v1", null);
        preparing.MetadataJson = "{\"recordFormat\":\"sdk-vision-v1\"}";
        preparing.Status = "preparing"; preparing.ExecutionExpiresAt = now.AddMinutes(-1);
        var preparingWithoutExpiry = QueuedRow("sdk-vision-v1", null);
        preparingWithoutExpiry.MetadataJson = "{\"recordFormat\":\"sdk-vision-v1\"}";
        preparingWithoutExpiry.Status = "preparing"; preparingWithoutExpiry.ExecutionExpiresAt = null;
        preparingWithoutExpiry.ProviderConnectionId = null;
        var derived = QueuedRow("sdk-text-v1", false);
        derived.Status = "running"; derived.SourceObjectType = AiCallRecovery.NativeNoteDerivedSourceObjectType;
        derived.ExecutionExpiresAt = now.AddMinutes(-1);
        var asr = QueuedRow("sdk-text-v1", false);
        asr.Status = "running"; asr.Purpose = "ai.asr-call"; asr.ExecutionExpiresAt = now.AddMinutes(-1);
        var batch = QueuedRow("sdk-text-v1", false);
        batch.Status = "running"; batch.SourceObjectType = AiCallRecovery.NoteAsrBatchSourceObjectType;
        batch.Purpose = "ai.asr-batch"; batch.ExecutionExpiresAt = now.AddMinutes(-1);

        await using (var db = new PimDbContext(options))
        {
            db.AiRequestLogs.AddRange(preparing, preparingWithoutExpiry, derived, asr, batch);
            await db.SaveChangesAsync();
            Assert.Equal(2, await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(db, now, default));
        }

        await using var read = new PimDbContext(options);
        var rows = await read.AiRequestLogs.ToListAsync();
        var interrupted = Assert.Single(rows, row => row.Id == preparing.Id);
        Assert.Equal("failed", interrupted.Status);
        Assert.Equal("preparing_interrupted", interrupted.ErrorCode);
        Assert.Contains("\"providerAttempted\":false", interrupted.MetadataJson);
        var interruptedWithoutExpiry = Assert.Single(rows, row => row.Id == preparingWithoutExpiry.Id);
        Assert.Equal("failed", interruptedWithoutExpiry.Status);
        Assert.Equal("preparing_interrupted", interruptedWithoutExpiry.ErrorCode);
        Assert.Equal("running", Assert.Single(rows, row => row.Id == derived.Id).Status);
        Assert.Equal("running", Assert.Single(rows, row => row.Id == asr.Id).Status);
        Assert.Equal("running", Assert.Single(rows, row => row.Id == batch.Id).Status);
    }

    [Fact]
    public async Task FreshPreparingHeartbeatDefersTheStaleSweeper()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var row = QueuedRow("sdk-vision-v1", false);
        row.Status = "preparing"; row.ExecutionExpiresAt = now.AddMinutes(-1);
        row.MetadataJson = AiCallRecovery.SetPreparationLeaseMetadata(row.MetadataJson, "active-owner", now.AddMinutes(-1));
        await using var db = new PimDbContext(options);
        db.AiRequestLogs.Add(row); await db.SaveChangesAsync();

        Assert.Equal(0, await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(db, now, default));
        Assert.Equal("preparing", (await db.AiRequestLogs.SingleAsync()).Status);
    }

    [Fact]
    public async Task PreparingLeaseRenewalRejectsAStaleOwnerToken()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var row = QueuedRow("sdk-vision-v1", false);
        row.UserId = owner;
        row.Status = "preparing";
        row.ExecutionExpiresAt = now.AddMinutes(1);
        row.MetadataJson = AiCallRecovery.SetPreparationLeaseMetadata(row.MetadataJson, "current-owner", now);
        await using var db = new PimDbContext(options);
        db.AiRequestLogs.Add(row);
        await db.SaveChangesAsync();

        var renewed = await AiCallRecovery.RenewPreparingLeaseAsync(db, owner, row.Id, "stale-owner", now, default);

        Assert.Null(renewed);
        var current = await db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.True(AiCallRecovery.TryGetPreparationOwnerToken(current, out var currentOwner));
        Assert.Equal("current-owner", currentOwner);
    }

    [Fact]
    public async Task PreparingLeaseRenewalExtendsTheCurrentOwnerHeartbeatWithCas()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var row = QueuedRow("sdk-vision-v1", false);
        row.UserId = owner;
        row.Status = "preparing";
        row.ExecutionExpiresAt = now.AddSeconds(20);
        row.MetadataJson = AiCallRecovery.SetPreparationLeaseMetadata(
            row.MetadataJson, "current-owner", now.AddMinutes(-4));
        await using var db = new PimDbContext(options);
        db.AiRequestLogs.Add(row);
        await db.SaveChangesAsync();

        var metadata = await AiCallRecovery.RenewPreparingLeaseAsync(
            db, owner, row.Id, "current-owner", now, default);

        Assert.NotNull(metadata);
        var current = await db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.True(current.ExecutionExpiresAt > now.AddMinutes(4));
        Assert.True(AiCallRecovery.IsPreparationHeartbeatFresh(current, now));
        Assert.True(AiCallRecovery.IsPreparationOwner(current, "current-owner"));
    }

    [Fact]
    public async Task SpecializedRecoveryDefersWhileItsStandardLeaseIsStillValid()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var connectionId = Guid.NewGuid();
        var row = QueuedRow("sdk-text-v1", true);
        row.ProviderConnectionId = connectionId; row.Purpose = "ai.connection-test";
        row.Status = "running"; row.ExecutionExpiresAt = now.AddMinutes(-1);
        var lease = new AiProviderDispatchLeaseEntity
        {
            ConnectionId = connectionId, RequestLogId = row.Id, RequestKey = row.Id.ToString("N"),
            DispatchGroup = "connection-test", Kind = AiProviderDispatchKinds.Standard, Status = "running",
            SchedulingRevision = Guid.NewGuid(), LeaseDurationSeconds = 60, LeaseExpiresAt = now.AddMinutes(1)
        };
        await using (var seed = new PimDbContext(options))
        {
            seed.AiRequestLogs.Add(row); seed.AiProviderDispatchLeases.Add(lease);
            await seed.SaveChangesAsync();
        }

        await using (var active = new PimDbContext(options))
        {
            await AiCallRecovery.RecoverExpiredAsync(active, default);
            Assert.Equal("running", (await active.AiRequestLogs.SingleAsync()).Status);
        }

        await using (var expire = new PimDbContext(options))
        {
            (await expire.AiProviderDispatchLeases.SingleAsync()).LeaseExpiresAt = now.AddMinutes(-1);
            await expire.SaveChangesAsync();
        }

        await using (var recovered = new PimDbContext(options))
        {
            await AiCallRecovery.RecoverExpiredAsync(recovered, default);
            Assert.Equal("incomplete", (await recovered.AiRequestLogs.SingleAsync()).Status);
            Assert.Equal("unknown", (await recovered.AiProviderDispatchLeases.SingleAsync()).Status);
        }
    }

    [Theory]
    [InlineData(AiCallRecovery.NativeNoteAsrSourceObjectType)]
    [InlineData("ai-model")]
    public async Task ExpiredAsrCallRecoveryIncludesTaskAndLegacyUnboundRows(string sourceObjectType)
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var row = QueuedRow("sdk-asr-v1", true);
        row.ProviderConnectionId = null;
        row.SourceObjectType = sourceObjectType;
        row.Purpose = "ai.asr-call";
        row.Status = "running";
        row.ExecutionExpiresAt = now.AddMinutes(-1);
        await using (var seed = new PimDbContext(options))
        {
            seed.AiRequestLogs.Add(row);
            await seed.SaveChangesAsync();
        }

        await using (var recovery = new PimDbContext(options))
            await AiCallRecovery.RecoverExpiredAsync(recovery, default);

        await using var read = new PimDbContext(options);
        var recovered = await read.AiRequestLogs.SingleAsync();
        Assert.Equal("incomplete", recovered.Status);
        Assert.Equal("outcome_unknown", recovered.ErrorCode);
        Assert.Contains("\"providerAttempted\":true", recovered.MetadataJson);
    }

    [Fact]
    public async Task VisionPreparationCleanupScanIncludesRetryableFailureWithPersistedObject()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var row = QueuedRow("sdk-vision-v1", false);
        row.UserId = Guid.NewGuid(); row.Status = "failed"; row.ErrorCode = "image_prepare_failed";
        var image = new AiCallImageEntity
        {
            LogId = row.Id, Index = 0, Name = "photo.png", ContentType = "image/png",
            SizeBytes = 4, Sha256 = new string('a', 64), ProviderId = row.UserId,
            ProviderKey = "local", ObjectKey = "ai-calls/partial.png"
        };
        await using var db = new PimDbContext(options);
        db.AiRequestLogs.Add(row); db.AiCallImages.Add(image); await db.SaveChangesAsync();

        var candidates = await AiCallRecovery.ReadVisionPreparationCleanupCandidatesAsync(db, 50, default);

        Assert.Contains(candidates, candidate => candidate.Id == row.Id);
    }

    [Fact]
    public async Task VisionPreparationCleanupScanRetriesCancelledRequestWithPersistedObject()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var row = QueuedRow("sdk-vision-v1", false);
        row.UserId = Guid.NewGuid(); row.Status = "cancelled"; row.ErrorCode = "cancelled";
        var image = new AiCallImageEntity
        {
            LogId = row.Id, Index = 0, Name = "photo.png", ContentType = "image/png",
            SizeBytes = 4, Sha256 = new string('a', 64), ProviderId = row.UserId,
            ProviderKey = "local", ObjectKey = "ai-calls/cancelled.png"
        };
        await using var db = new PimDbContext(options);
        db.AiRequestLogs.Add(row); db.AiCallImages.Add(image); await db.SaveChangesAsync();

        var candidates = await AiCallRecovery.ReadVisionPreparationCleanupCandidatesAsync(db, 50, default);

        Assert.Contains(candidates, candidate => candidate.Id == row.Id);
    }

    [Fact]
    public async Task VisionPreparationCleanupScanIncludesMalformedRequestAfterSafeClose()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var row = QueuedRow("sdk-vision-v1", false);
        row.UserId = Guid.NewGuid();
        row.Status = "failed";
        row.MetadataJson = AiCallRecovery.SetProviderAttemptedMetadata("[]", false);
        var image = new AiCallImageEntity
        {
            LogId = row.Id, Index = 0, Name = "photo.png", ContentType = "image/png",
            SizeBytes = 4, Sha256 = new string('a', 64), ProviderId = row.UserId,
            ProviderKey = "local", ObjectKey = "ai-calls/malformed.png"
        };
        await using var db = new PimDbContext(options);
        db.AiRequestLogs.Add(row);
        db.AiCallImages.Add(image);
        await db.SaveChangesAsync();

        var candidates = await AiCallRecovery.ReadVisionPreparationCleanupCandidatesAsync(db, 50, default);

        Assert.Contains(candidates, candidate => candidate.Id == row.Id);
    }

    [Fact]
    public async Task ExpiredRecoveryContinuesAfterOneCandidatePersistenceFailure()
    {
        var databaseName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;
        var now = DateTimeOffset.UtcNow;
        AiRequestLogEntity failing;
        AiRequestLogEntity following;
        await using (var seed = new PimDbContext(options))
        {
            failing = QueuedRow("sdk-text-v1", true);
            failing.Status = "running"; failing.ExecutionExpiresAt = now.AddMinutes(-1);
            failing.StartedAt = now.AddMinutes(-2);
            following = QueuedRow("sdk-text-v1", true);
            following.Status = "running"; following.ExecutionExpiresAt = now.AddMinutes(-1);
            following.StartedAt = now.AddMinutes(-1);
            seed.AiRequestLogs.AddRange(failing, following);
            await seed.SaveChangesAsync();
        }

        var failingOptions = new DbContextOptionsBuilder<PimDbContext>(options)
            .AddInterceptors(new FailRequestUpdateInterceptor(failing.Id))
            .Options;
        await using (var recover = new PimDbContext(failingOptions))
        {
            var closed = await AiCallRecovery.RecoverExpiredNormalProviderRequestsWithIdsAsync(
                recover, now, default, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.Equal(new[] { following.Id }, closed);
        }

        await using var read = new PimDbContext(options);
        Assert.Equal("running", (await read.AiRequestLogs.SingleAsync(x => x.Id == failing.Id)).Status);
        Assert.Equal("incomplete", (await read.AiRequestLogs.SingleAsync(x => x.Id == following.Id)).Status);
    }

    [Fact]
    public async Task ExpiredUnattemptedRunningVisionEntersBoundedCleanup()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var row = QueuedRow("sdk-vision-v1", false);
        row.UserId = Guid.NewGuid(); row.Status = "running";
        row.ExecutionExpiresAt = now.AddMinutes(-1);
        var image = new AiCallImageEntity
        {
            LogId = row.Id, Index = 0, Name = "partial.jpg", ContentType = "image/jpeg",
            SizeBytes = 4, Sha256 = new string('b', 64), ProviderId = row.UserId,
            ProviderKey = "local", ObjectKey = "ai-calls/partial.jpg"
        };
        await using (var seed = new PimDbContext(options))
        {
            seed.AiRequestLogs.Add(row); seed.AiCallImages.Add(image);
            await seed.SaveChangesAsync();
        }

        await using (var recover = new PimDbContext(options))
            Assert.Equal(1, await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(recover, now, default));

        await using var db = new PimDbContext(options);
        var failed = await db.AiRequestLogs.SingleAsync();
        Assert.Equal("failed", failed.Status);
        Assert.Equal("provider_not_started", failed.ErrorCode);
        var candidates = await AiCallRecovery.ReadVisionPreparationCleanupCandidatesAsync(db, 50, default);
        Assert.Contains(candidates, candidate => candidate.Id == row.Id);
    }

    [Fact]
    public void DispatchClaimKeepsOwnerKindForPromotionCas()
    {
        var row = QueuedRow("sdk-text-v1", false);
        row.MetadataJson = AiCallRecovery.SetDispatchClaimMetadata(row.MetadataJson, "owner", "recovery",
            DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.True(AiCallRecovery.TryGetDispatchClaim(row, out var token, out var kind, out _));
        Assert.Equal("owner", token);
        Assert.Equal("recovery", kind);
    }

    [Fact]
    public async Task ConcurrentRecoveryClosesOneRequestExactlyOnce()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        await using (var seed = new PimDbContext(options))
        {
            var row = QueuedRow("sdk-text-v1", true);
            row.Status = "running"; row.ExecutionExpiresAt = now.AddMinutes(-1);
            seed.AiRequestLogs.Add(row); await seed.SaveChangesAsync();
        }

        var first = Task.Run(async () =>
        {
            await using var db = new PimDbContext(options);
            return await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(db, now, default);
        });
        var second = Task.Run(async () =>
        {
            await using var db = new PimDbContext(options);
            return await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(db, now, default);
        });

        var closed = await Task.WhenAll(first, second);
        Assert.Equal(1, closed.Sum());
    }

    [Fact]
    public async Task ConcurrentRecoveryWithoutProviderConnectionClosesOneRequestExactlyOnce()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        await using (var seed = new PimDbContext(options))
        {
            var row = QueuedRow("sdk-text-v1", true);
            row.ProviderConnectionId = null; row.Status = "running";
            row.ExecutionExpiresAt = now.AddMinutes(-1);
            seed.AiRequestLogs.Add(row);
            await seed.SaveChangesAsync();
        }

        var first = Task.Run(async () =>
        {
            await using var db = new PimDbContext(options);
            return await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(db, now, default);
        });
        var second = Task.Run(async () =>
        {
            await using var db = new PimDbContext(options);
            return await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(db, now, default);
        });

        var closed = await Task.WhenAll(first, second);
        Assert.Equal(1, closed.Sum());
    }

    [Fact]
    public async Task ActiveRunningLeaseDefersRecoveryThenOnlyItsLeaseIsSettled()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var connectionId = Guid.NewGuid();
        var row = QueuedRow("sdk-text-v1", true);
        row.ProviderConnectionId = connectionId;
        row.Status = "running";
        row.ExecutionExpiresAt = now.AddMinutes(-1);
        var matchingLease = new AiProviderDispatchLeaseEntity
        {
            ConnectionId = connectionId, RequestLogId = row.Id, RequestKey = row.Id.ToString("N"),
            DispatchGroup = "ordinary", Kind = AiProviderDispatchKinds.Standard, Status = "running",
            SchedulingRevision = Guid.NewGuid(), LeaseDurationSeconds = 60,
            LeaseExpiresAt = now.AddMinutes(1)
        };
        var unrelatedLease = new AiProviderDispatchLeaseEntity
        {
            ConnectionId = connectionId, RequestLogId = Guid.NewGuid(), RequestKey = Guid.NewGuid().ToString("N"),
            DispatchGroup = "ordinary", Kind = AiProviderDispatchKinds.Standard, Status = "running",
            SchedulingRevision = Guid.NewGuid(), LeaseDurationSeconds = 60,
            LeaseExpiresAt = now.AddMinutes(-1)
        };
        await using (var seed = new PimDbContext(options))
        {
            seed.AiRequestLogs.Add(row);
            seed.AiProviderDispatchLeases.AddRange(matchingLease, unrelatedLease);
            await seed.SaveChangesAsync();
        }

        await using (var first = new PimDbContext(options))
            Assert.Equal(0, await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(first, now, default));
        await using (var deferred = new PimDbContext(options))
            Assert.Equal("running", (await deferred.AiRequestLogs.SingleAsync()).Status);

        await using (var expire = new PimDbContext(options))
        {
            var lease = await expire.AiProviderDispatchLeases.SingleAsync(x => x.Id == matchingLease.Id);
            lease.LeaseExpiresAt = now.AddMinutes(-1);
            await expire.SaveChangesAsync();
        }

        await using (var second = new PimDbContext(options))
            Assert.Equal(1, await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(second, now, default));
        await using var read = new PimDbContext(options);
        Assert.Equal("incomplete", (await read.AiRequestLogs.SingleAsync()).Status);
        Assert.Equal("unknown", (await read.AiProviderDispatchLeases.SingleAsync(x => x.Id == matchingLease.Id)).Status);
        Assert.Equal("running", (await read.AiProviderDispatchLeases.SingleAsync(x => x.Id == unrelatedLease.Id)).Status);
    }

    [Fact]
    public async Task ExpiredRecoveryClosesOnlyExpiredTextAndVisionRows()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        await using (var db = new PimDbContext(options))
        {
            var text = QueuedRow("sdk-text-v1", true);
            text.Status = "running"; text.ExecutionExpiresAt = now.AddMinutes(-1);
            var vision = QueuedRow("sdk-vision-v1", true);
            vision.Status = "running"; vision.ExecutionExpiresAt = null;
            var audio = QueuedRow("sdk-audio-v1", true);
            audio.Status = "running"; audio.ExecutionExpiresAt = now.AddMinutes(-1);
            var active = QueuedRow("sdk-text-v1", true);
            active.Status = "running"; active.ExecutionExpiresAt = now.AddMinutes(1);
            db.AiRequestLogs.AddRange(text, vision, audio, active);
            await db.SaveChangesAsync();

            Assert.Equal(2, await AiCallRecovery.RecoverExpiredNormalProviderRequestsAsync(db, now, default));
        }

        await using var read = new PimDbContext(options);
        var rows = await read.AiRequestLogs.ToListAsync();
        Assert.Equal(2, rows.Count(x => x.Status == "incomplete"));
        Assert.Contains(rows, x => x.Status == "incomplete" && x.ErrorCode == "worker_lost_outcome_unknown");
        Assert.Contains(rows, x => x.Status == "running" && x.MetadataJson.Contains("sdk-audio-v1"));
        Assert.Contains(rows, x => x.Status == "running" && x.ExecutionExpiresAt > now);
        Assert.All(rows.Where(x => x.Status == "incomplete"), row =>
            Assert.Contains("\"providerAttempted\":true", row.MetadataJson));
    }

    [Fact]
    public async Task UnpromotedDispatchReleaseRequiresTheCurrentLiveRequestClaim()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var now = DateTimeOffset.UtcNow;
        var connectionId = Guid.NewGuid();
        var request = QueuedRow("sdk-text-v1", false);
        request.ProviderConnectionId = connectionId;
        request.MetadataJson = AiCallRecovery.SetDispatchClaimMetadata(
            request.MetadataJson, "foreground-owner", "foreground", now.AddMinutes(1));
        var lease = new AiProviderDispatchLeaseEntity
        {
            ConnectionId = connectionId, RequestLogId = request.Id,
            RequestKey = request.Id.ToString("N"), DispatchGroup = "ordinary",
            Kind = AiProviderDispatchKinds.Standard, Status = "running",
            SchedulingRevision = Guid.NewGuid(), LeaseDurationSeconds = 60,
            LeaseExpiresAt = now.AddMinutes(1)
        };
        await using var db = new PimDbContext(options);
        db.AiRequestLogs.Add(request); db.AiProviderDispatchLeases.Add(lease);
        await db.SaveChangesAsync();

        var admission = new AiProviderDispatchLease(lease.Id, connectionId,
            AiProviderDispatchKinds.Standard, lease.SchedulingRevision);
        Assert.True(await AiCallRecovery.ReleaseUnpromotedDispatchAsync(
            db, request, admission, "foreground-owner", "foreground", now, default));
        Assert.Equal("cancelled", await db.AiProviderDispatchLeases
            .Where(x => x.Id == lease.Id).Select(x => x.Status).SingleAsync());

        var secondRequest = QueuedRow("sdk-text-v1", false);
        secondRequest.ProviderConnectionId = connectionId;
        secondRequest.MetadataJson = AiCallRecovery.SetDispatchClaimMetadata(
            secondRequest.MetadataJson, "new-owner", "recovery", now.AddMinutes(1));
        var secondLease = new AiProviderDispatchLeaseEntity
        {
            ConnectionId = connectionId, RequestLogId = secondRequest.Id,
            RequestKey = secondRequest.Id.ToString("N"), DispatchGroup = "ordinary",
            Kind = AiProviderDispatchKinds.Standard, Status = "running",
            SchedulingRevision = Guid.NewGuid(), LeaseDurationSeconds = 60,
            LeaseExpiresAt = now.AddMinutes(1)
        };
        db.AiRequestLogs.Add(secondRequest); db.AiProviderDispatchLeases.Add(secondLease);
        await db.SaveChangesAsync();
        var secondAdmission = new AiProviderDispatchLease(secondLease.Id, connectionId,
            AiProviderDispatchKinds.Standard, secondLease.SchedulingRevision);

        Assert.False(await AiCallRecovery.ReleaseUnpromotedDispatchAsync(
            db, secondRequest, secondAdmission, "stale-owner", "foreground", now, default));
        Assert.Equal("running", await db.AiProviderDispatchLeases
            .Where(x => x.Id == secondLease.Id).Select(x => x.Status).SingleAsync());
    }

    private static AiRequestLogEntity QueuedRow(string format, bool? providerAttempted) => new()
    {
        Id = Guid.NewGuid(), ProviderConnectionId = Guid.NewGuid(), Status = "queued",
        StartedAt = DateTimeOffset.UtcNow,
        MetadataJson = $"{{\"recordFormat\":\"{format}\",\"providerAttempted\":{AttemptedValue(providerAttempted)}}}"
    };

    private static string AttemptedValue(bool? value) => value switch
    {
        null => "null",
        true => "true",
        false => "false"
    };

    private static AiProviderDispatchLeaseEntity Lease(string status) => new()
    {
        Id = Guid.NewGuid(), ConnectionId = Guid.NewGuid(), RequestLogId = Guid.NewGuid(),
        RequestKey = "request", DispatchGroup = "task", Kind = AiProviderDispatchKinds.Standard,
        Status = status, SchedulingRevision = Guid.NewGuid(), LeaseDurationSeconds = 60
    };

    private sealed class FailRequestUpdateInterceptor(Guid requestId) : SaveChangesInterceptor
    {
        private void FailIfTargetRequestIsModified(DbContextEventData eventData)
        {
            if (eventData.Context?.ChangeTracker.Entries<AiRequestLogEntity>().Any(entry =>
                    entry.Entity.Id == requestId && entry.State == EntityState.Modified) == true)
                throw new InvalidOperationException("Injected request update failure");
        }

        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData, InterceptionResult<int> result)
        {
            FailIfTargetRequestIsModified(eventData);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            FailIfTargetRequestIsModified(eventData);
            return ValueTask.FromResult(result);
        }
    }
}
