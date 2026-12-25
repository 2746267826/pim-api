using Microsoft.EntityFrameworkCore;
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
}
