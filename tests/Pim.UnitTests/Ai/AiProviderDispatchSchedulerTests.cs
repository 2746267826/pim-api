using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Xunit;

namespace Pim.UnitTests.Ai;

public sealed class AiProviderDispatchSchedulerTests
{
    [Fact]
    public void NewProviderConnectionUsesTheConfirmedG06Defaults()
    {
        var connection = new AiProviderConnectionEntity();

        Assert.Equal(4, connection.StandardConcurrencyLimit);
        Assert.Equal(1, connection.BatchConcurrencyLimit);
        Assert.NotEqual(Guid.Empty, connection.SchedulingRevision);
    }

    [Fact]
    public async Task AFullStandardPoolKeepsTheSecondRequestQueuedUntilTheFirstReleases()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var connectionId = Guid.NewGuid();
        await using (var seed = new PimDbContext(options))
        {
            seed.AiProviderConnections.Add(new AiProviderConnectionEntity
            {
                Id = connectionId, Name = "主连接", NormalizedName = "主连接",
                StandardConcurrencyLimit = 1, BatchConcurrencyLimit = 1
            });
            await seed.SaveChangesAsync();
        }

        var scheduler = new AiProviderDispatchScheduler(options, new SystemUser());
        var first = await scheduler.AcquireAsync(connectionId, null, "first", "task-a",
            AiProviderDispatchKinds.Standard, TimeSpan.FromMinutes(1));
        using var secondCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var secondTask = scheduler.AcquireAsync(connectionId, null, "second", "task-b",
            AiProviderDispatchKinds.Standard, TimeSpan.FromMinutes(1), secondCancellation.Token);

        await Task.Delay(40);
        Assert.False(secondTask.IsCompleted);

        await scheduler.ReleaseAsync(first);
        var second = await secondTask;

        Assert.NotEqual(first.Id, second.Id);
        await using var read = new PimDbContext(options);
        var rows = await read.AiProviderDispatchLeases.OrderBy(x => x.RequestKey).ToListAsync();
        Assert.Equal(new[] { "released", "running" }, rows.Select(x => x.Status).ToArray());
    }

    [Fact]
    public async Task BatchAndStandardPoolsAreIndependent()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var connectionId = Guid.NewGuid();
        await using (var seed = new PimDbContext(options))
        {
            seed.AiProviderConnections.Add(new AiProviderConnectionEntity
            {
                Id = connectionId, Name = "主连接", NormalizedName = "主连接",
                StandardConcurrencyLimit = 1, BatchConcurrencyLimit = 1
            });
            await seed.SaveChangesAsync();
        }

        var scheduler = new AiProviderDispatchScheduler(options, new SystemUser());
        var standard = await scheduler.AcquireAsync(connectionId, null, "standard", "task-a",
            AiProviderDispatchKinds.Standard, TimeSpan.FromMinutes(1));
        var batch = await scheduler.AcquireAsync(connectionId, null, "batch", "task-b",
            AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(1));

        await scheduler.ReleaseAsync(standard);
        await scheduler.ReleaseAsync(batch);

        await using var read = new PimDbContext(options);
        Assert.Equal(new[] { "released", "released" },
            (await read.AiProviderDispatchLeases.OrderBy(x => x.RequestKey).Select(x => x.Status).ToListAsync()).ToArray());
    }

    [Theory]
    [InlineData(AiProviderDispatchKinds.Standard, AiProviderDispatchKinds.Batch)]
    [InlineData(AiProviderDispatchKinds.Batch, AiProviderDispatchKinds.Standard)]
    public async Task ClaimExpiresOnlyLeasesFromTheRequestedPool(string expiredKind, string requestedKind)
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var connectionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var expiredLeaseId = Guid.NewGuid();
        await using (var seed = new PimDbContext(options))
        {
            var connection = new AiProviderConnectionEntity
            {
                Id = connectionId, Name = "主连接", NormalizedName = "主连接",
                StandardConcurrencyLimit = 1, BatchConcurrencyLimit = 1
            };
            seed.AiProviderConnections.Add(connection);
            seed.AiProviderDispatchLeases.Add(new AiProviderDispatchLeaseEntity
            {
                Id = expiredLeaseId, ConnectionId = connectionId, RequestKey = "expired-request",
                DispatchGroup = "expired-group", Kind = expiredKind, Status = "running",
                SchedulingRevision = connection.SchedulingRevision, LeaseDurationSeconds = 60,
                StartedAt = now.AddMinutes(-2), LeaseExpiresAt = now.AddMinutes(-1)
            });
            await seed.SaveChangesAsync();
        }

        var scheduler = new AiProviderDispatchScheduler(options, new SystemUser());
        var requestedPoolLease = await scheduler.AcquireAsync(connectionId, null, "requested-pool", "requested-group",
            requestedKind, TimeSpan.FromMinutes(1));
        Assert.Equal(requestedKind, requestedPoolLease.Kind);

        await using var read = new PimDbContext(options);
        Assert.Equal("running", await read.AiProviderDispatchLeases
            .Where(x => x.Id == expiredLeaseId).Select(x => x.Status).SingleAsync());
        Assert.Equal("running", await read.AiProviderDispatchLeases
            .Where(x => x.RequestKey == "requested-pool").Select(x => x.Status).SingleAsync());
    }

    [Fact]
    public async Task UnknownBatchLeaseRetainsCapacityUntilExplicitReleaseAndCannotBeReused()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var connectionId = Guid.NewGuid();
        await using (var seed = new PimDbContext(options))
        {
            seed.AiProviderConnections.Add(new AiProviderConnectionEntity
            {
                Id = connectionId, Name = "主连接", NormalizedName = "主连接",
                StandardConcurrencyLimit = 4, BatchConcurrencyLimit = 1
            });
            await seed.SaveChangesAsync();
        }

        var scheduler = new AiProviderDispatchScheduler(options, new SystemUser());
        var lease = await scheduler.AcquireAsync(connectionId, null, "batch-parent", "note-batch",
            AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2), holdUntilReleased: true);

        await using (var read = new PimDbContext(options))
        {
            var row = await read.AiProviderDispatchLeases.SingleAsync();
            Assert.Equal("running", row.Status);
            Assert.Null(row.LeaseExpiresAt);
            Assert.Equal(connectionId, lease.ConnectionId);
        }

        await scheduler.MarkUnknownAsync(connectionId, "batch-parent", AiProviderDispatchKinds.Batch);
        await scheduler.MarkUnknownAsync(connectionId, "batch-parent", AiProviderDispatchKinds.Batch);

        await using (var read = new PimDbContext(options))
        {
            var row = await read.AiProviderDispatchLeases.SingleAsync();
            Assert.Equal("unknown", row.Status);
            Assert.NotNull(row.ReleasedAt);
            Assert.Null(row.LeaseExpiresAt);
        }

        using var waitForCapacity = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduler.AcquireAsync(
            connectionId, null, "another-batch", "note-batch", AiProviderDispatchKinds.Batch,
            TimeSpan.FromMinutes(2), waitForCapacity.Token, holdUntilReleased: true));

        await scheduler.ReleaseAsync(connectionId, "batch-parent", AiProviderDispatchKinds.Batch);
        var replacement = await scheduler.AcquireAsync(connectionId, null, "replacement-batch", "note-batch",
            AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2), holdUntilReleased: true);
        await scheduler.ReleaseAsync(replacement);

        await Assert.ThrowsAsync<Pim.Core.Exceptions.DomainException>(() => scheduler.AcquireAsync(
            connectionId, null, "batch-parent", "note-batch", AiProviderDispatchKinds.Batch,
            TimeSpan.FromMinutes(2), CancellationToken.None, holdUntilReleased: true));
    }

    [Fact]
    public async Task DurableBatchLeaseReleaseByRequestKeyIsIdempotent()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var connectionId = Guid.NewGuid();
        await using (var seed = new PimDbContext(options))
        {
            seed.AiProviderConnections.Add(new AiProviderConnectionEntity
            {
                Id = connectionId, Name = "主连接", NormalizedName = "主连接",
                StandardConcurrencyLimit = 4, BatchConcurrencyLimit = 1
            });
            await seed.SaveChangesAsync();
        }

        var scheduler = new AiProviderDispatchScheduler(options, new SystemUser());
        await scheduler.AcquireAsync(connectionId, null, "batch-terminal", "note-batch",
            AiProviderDispatchKinds.Batch, TimeSpan.FromMinutes(2), holdUntilReleased: true);

        await scheduler.ReleaseAsync(connectionId, "batch-terminal", AiProviderDispatchKinds.Batch);
        await scheduler.ReleaseAsync(connectionId, "batch-terminal", AiProviderDispatchKinds.Batch);

        await using var read = new PimDbContext(options);
        var row = await read.AiProviderDispatchLeases.SingleAsync();
        Assert.Equal("released", row.Status);
        Assert.NotNull(row.ReleasedAt);
    }

    private sealed class SystemUser : ICurrentUserService
    {
        public Guid? UserId => null;
        public string? Role => null;
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialTime) : TimeProvider
    {
        private DateTimeOffset currentTime = initialTime;

        public override DateTimeOffset GetUtcNow() => currentTime;

        public void Advance(TimeSpan duration) => currentTime += duration;
    }
}
