using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Pim.Core.Exceptions;
using Pim.Core.Notifications;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notifications;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Notifications;

[Trait("DataSource", "RealDb")]
public sealed class NotificationConcurrencyRegressionTests
{
    [SkippableFact]
    public async Task ManualRetry_DoesNotOverwriteProcessing_WhenWorkerClaimsBetweenReadAndWrite()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var deliveryId = await PrepareDeliveryAsync(temp, clock, user, fake);
        await SetDeadLetterAsync(temp.ConnectionString, deliveryId);

        var interceptor = new MutateAfterDeliveryReadInterceptor(
            temp.ConnectionString,
            $"""
             UPDATE notification_deliveries
             SET status = 'Processing',
                 locked_until = now() + interval '5 minutes',
                 locked_by = 'worker-race'
             WHERE id = '{deliveryId:D}'
             """);
        await using var db = NewDbContext(temp.ConnectionString, interceptor);
        var query = new NotificationQueryService(db, new FixedCurrentUser(user), clock);

        var result = await query.RetryDeliveryAsync(deliveryId, CancellationToken.None);

        Assert.Equal(NotificationDeliveryStatuses.Processing, result.Status);
        var stored = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.Processing, stored.Status);
        Assert.Equal(3, stored.AttemptCount);
        Assert.Equal("worker-race", stored.LockedBy);
        Assert.Equal(1, interceptor.Mutations);
    }

    [SkippableFact]
    public async Task ManualRetry_DoesNotOverwriteProviderAccepted_WhenProviderAcceptsBetweenReadAndWrite()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var deliveryId = await PrepareDeliveryAsync(temp, clock, user, fake);
        await SetDeadLetterAsync(temp.ConnectionString, deliveryId);

        var acceptedAt = clock.UtcNow.AddSeconds(1);
        var interceptor = new MutateAfterDeliveryReadInterceptor(
            temp.ConnectionString,
            $"""
             UPDATE notification_deliveries
             SET status = 'ProviderAccepted',
                 provider_accepted_at = '{acceptedAt:O}',
                 attempt_count = 1
             WHERE id = '{deliveryId:D}'
             """);
        await using var db = NewDbContext(temp.ConnectionString, interceptor);
        var query = new NotificationQueryService(db, new FixedCurrentUser(user), clock);

        var error = await Assert.ThrowsAsync<DomainException>(
            () => query.RetryDeliveryAsync(deliveryId, CancellationToken.None));

        Assert.Equal(40901, error.ErrorCode);
        var stored = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.ProviderAccepted, stored.Status);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Equal(acceptedAt, stored.ProviderAcceptedAt);
        Assert.Null(stored.DeliveredAt);
        Assert.Equal(1, interceptor.Mutations);
    }

    [SkippableFact]
    public async Task ManualRetry_RejectsResolvedEvent_WhenResolutionCommitsAfterInitialRead()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var deliveryId = await PrepareDeliveryAsync(temp, clock, user, fake);
        await SetDeadLetterAsync(temp.ConnectionString, deliveryId);

        var interceptor = new MutateAfterDeliveryReadInterceptor(
            temp.ConnectionString,
            $"""
             UPDATE notification_events
             SET resolved_at = now(), updated_at = now()
             WHERE id = (
                 SELECT event_id FROM notification_deliveries WHERE id = '{deliveryId:D}'
             )
             """);
        await using var db = NewDbContext(temp.ConnectionString, interceptor);
        var query = new NotificationQueryService(db, new FixedCurrentUser(user), clock);

        var error = await Assert.ThrowsAsync<DomainException>(
            () => query.RetryDeliveryAsync(deliveryId, CancellationToken.None));

        Assert.Equal(40901, error.ErrorCode);
        var stored = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.DeadLetter, stored.Status);
        Assert.Equal(1, interceptor.Mutations);
    }

    [SkippableFact]
    public async Task ManualFanoutRetry_LocksEventBeforeReopeningAndResolutionClosesFanout()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var tempLease = temp;
        Guid eventId;
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "event-retry-race");
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedAttention(
                        runId, noteId, versionId, Guid.NewGuid()),
                    CancellationToken.None));
            eventId = await db.NotificationEvents.IgnoreQueryFilters()
                .Select(item => item.Id)
                .SingleAsync();
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE notification_events SET fanout_status = 'DeadLetter' WHERE id = {eventId}"));
        }

        var interceptor = new RecordingCommandInterceptor();
        await using (var db = NewDbContext(temp.ConnectionString, interceptor))
        {
            var query = new NotificationQueryService(db, new FixedCurrentUser(user), clock);
            var retried = await query.RetryEventAsync(eventId, CancellationToken.None);
            Assert.Null(retried.ResolvedAt);
            Assert.Equal("Pending", await db.NotificationEvents.IgnoreQueryFilters()
                .Where(item => item.Id == eventId)
                .Select(item => item.FanoutStatus)
                .SingleAsync());
            Assert.Contains(interceptor.Commands, command =>
                command.Contains("FROM notification_events", StringComparison.Ordinal) &&
                command.Contains("FOR UPDATE", StringComparison.Ordinal));

            var writer = NotificationTestSupport.NewWriter(db, clock);
            await writer.ResolveDerivedAttentionAsync(
                user, noteId, versionId, runId, CancellationToken.None);
            await NotificationTestSupport.NewWorker(db, fake, clock)
                .FanoutOnceAsync(CancellationToken.None);
        }

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var storedEvent = await verify.NotificationEvents.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == eventId);
        Assert.NotNull(storedEvent.ResolvedAt);
        Assert.Equal("Completed", storedEvent.FanoutStatus);
        Assert.Empty(await verify.NotificationDeliveries.IgnoreQueryFilters().ToListAsync());
    }

    [SkippableFact]
    public async Task Fanout_DoesNotCreateDelivery_WhenEventResolvesAfterWorkerReload()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var tempLease = temp;
        Guid eventId;
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "fanout-resolution-race");
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedAttention(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));
            eventId = await db.NotificationEvents.IgnoreQueryFilters()
                .Select(item => item.Id)
                .SingleAsync();
        }

        var interceptor = new ResolveAfterFanoutReloadInterceptor(temp.ConnectionString, eventId);
        await using (var db = NewDbContext(temp.ConnectionString, interceptor))
            await NotificationTestSupport.NewWorker(db, fake, clock)
                .FanoutOnceAsync(CancellationToken.None);

        Assert.Equal(1, interceptor.Mutations);
        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var storedEvent = await verify.NotificationEvents.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == eventId);
        Assert.NotNull(storedEvent.ResolvedAt);
        Assert.Equal("Completed", storedEvent.FanoutStatus);
        Assert.Empty(await verify.NotificationDeliveries.IgnoreQueryFilters().ToListAsync());
    }

    [SkippableFact]
    public async Task DeviceRebind_LocksDuplicateSubscriptionsBeforeSuppressingTheirDeliveries()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var now = clock.UtcNow;
        var duplicateIds = new List<Guid>();
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            for (var index = 0; index < 2; index++)
            {
                var endpoint = $"https://fcm.googleapis.com/wp/rebind-{index}-{Guid.NewGuid():N}";
                var subscription = new NotificationSubscriptionEntity
                {
                    UserId = user,
                    DeviceId = "device-rebind",
                    Channel = NotificationChannels.WebPush,
                    EndpointCiphertext = "cipher",
                    EndpointHash = Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(endpoint))).ToLowerInvariant(),
                    EndpointHost = "fcm.googleapis.com",
                    P256DhCiphertext = "cipher",
                    AuthCiphertext = "cipher",
                    Status = "Active",
                    CreatedAt = now,
                    UpdatedAt = now
                };
                var notification = new NotificationEventEntity
                {
                    UserId = user,
                    EventType = NotificationEventTypes.TaskCompleted,
                    DedupeKey = $"rebind-{index}-{Guid.NewGuid():N}",
                    Title = "换绑回归",
                    Body = "body",
                    InAppVisible = true,
                    PushEligible = true,
                    FanoutStatus = "Completed",
                    NextFanoutAt = now,
                    CreatedAt = now,
                    FanoutCompletedAt = now
                };
                db.NotificationSubscriptions.Add(subscription);
                db.NotificationEvents.Add(notification);
                db.NotificationDeliveries.Add(new NotificationDeliveryEntity
                {
                    EventId = notification.Id,
                    Event = notification,
                    SubscriptionId = subscription.Id,
                    UserId = user,
                    Channel = NotificationChannels.WebPush,
                    DeviceId = subscription.DeviceId,
                    Status = NotificationDeliveryStatuses.Pending,
                    NextAttemptAt = now,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                duplicateIds.Add(subscription.Id);
            }
            await db.SaveChangesAsync();
        }

        var interceptor = new RecordingCommandInterceptor();
        await using (var db = NewDbContext(temp.ConnectionString, interceptor))
        {
            var service = new NotificationSubscriptionService(
                db,
                new FixedCurrentUser(user),
                NotificationTestSupport.Secrets,
                [fake],
                Options.Create(new WebPushOptions
                {
                    AllowedEndpointHosts = ["fcm.googleapis.com"]
                }),
                clock,
                NullLogger<NotificationSubscriptionService>.Instance);
            var (p256Dh, auth) = NotificationTestSupport.SubscriptionKeys();
            var result = await service.UpsertAsync(
                new CreateNotificationSubscriptionRequest(
                    "device-rebind",
                    NotificationChannels.WebPush,
                    $"https://fcm.googleapis.com/wp/new-{Guid.NewGuid():N}",
                    new NotificationSubscriptionKeysDto(p256Dh, auth)),
                CancellationToken.None);
            Assert.Equal("Active", result.Status);
        }

        var lockIndex = interceptor.Commands.FindIndex(command =>
            command.Contains("FROM notification_subscriptions", StringComparison.Ordinal) &&
            command.Contains("FOR UPDATE", StringComparison.Ordinal));
        var suppressIndex = interceptor.Commands.FindIndex(command =>
            command.Contains("UPDATE notification_deliveries", StringComparison.Ordinal));
        Assert.True(lockIndex >= 0, "换绑必须在抑制投递前显式锁定 duplicate subscription");
        Assert.True(suppressIndex >= 0, "换绑必须抑制 duplicate subscription 的未发送投递");
        Assert.True(
            lockIndex < suppressIndex,
            $"锁顺序必须是 subscription → delivery，实际 lock={lockIndex} suppress={suppressIndex}");

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var duplicates = await verify.NotificationSubscriptions
            .IgnoreQueryFilters()
            .Where(s => duplicateIds.Contains(s.Id))
            .ToListAsync();
        Assert.All(duplicates, subscription =>
            Assert.Equal("Revoked", subscription.Status));
        var deliveries = await verify.NotificationDeliveries
            .IgnoreQueryFilters()
            .Where(d => duplicateIds.Contains(d.SubscriptionId))
            .ToListAsync();
        Assert.All(deliveries, delivery =>
            Assert.Equal(NotificationDeliveryStatuses.Suppressed, delivery.Status));
    }

    private static PimDbContext NewDbContext(
        string connectionString,
        DbCommandInterceptor interceptor) =>
        new(new DbContextOptionsBuilder<PimDbContext>()
            .UseNpgsql(connectionString)
            .AddInterceptors(interceptor)
            .Options);

    private static async Task SetDeadLetterAsync(string connectionString, Guid deliveryId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            UPDATE notification_deliveries
            SET status = 'DeadLetter',
                attempt_count = 3,
                dead_lettered_at = now(),
                last_error_code = 'retry_exhausted',
                last_error_message = '多次重试仍未送达，已进入死信'
            WHERE id = @id
            """,
            connection);
        command.Parameters.AddWithValue("id", deliveryId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task<(TempMigrationDatabase Temp, ManualTimeProvider Clock, Guid User, FakePushTransport Fake)>
        NewDatabaseAsync()
    {
        PimDbContext.RegisterModuleAssembly(
            typeof(Pim.Module.Calendar.Entities.ReminderEntity).Assembly);
        var temp = await TempMigrationDatabase.CreateAsync("test_notification_concurrency");
        await temp.MigrateAsync();
        return (
            temp,
            new ManualTimeProvider(DateTimeOffset.Parse("2026-11-28T00:00:00Z")),
            Guid.NewGuid(),
            new FakePushTransport());
    }

    private static async Task<Guid> PrepareDeliveryAsync(
        TempMigrationDatabase temp,
        ManualTimeProvider clock,
        Guid user,
        FakePushTransport fake)
    {
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "device-retry-race");
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedCompleted(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));
            await NotificationTestSupport.NewWorker(db, fake, clock)
                .FanoutOnceAsync(CancellationToken.None);
        }

        await using var read = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        return await read.NotificationDeliveries.IgnoreQueryFilters()
            .Select(d => d.Id)
            .SingleAsync();
    }

    private sealed class MutateAfterDeliveryReadInterceptor(
        string connectionString,
        string mutationSql) : DbCommandInterceptor
    {
        private int _pending = 1;
        public int Mutations { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(
                    "FROM notification_deliveries",
                    StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _pending, 0) == 1)
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken);
                await using var update = new NpgsqlCommand(mutationSql, connection);
                Assert.Equal(1, await update.ExecuteNonQueryAsync(cancellationToken));
                Mutations++;
            }
            return result;
        }
    }

    private sealed class RecordingCommandInterceptor : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class ResolveAfterFanoutReloadInterceptor(
        string connectionString,
        Guid eventId) : DbCommandInterceptor
    {
        private int _pending = 1;
        public int Mutations { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM notification_events", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _pending, 0) == 1)
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken);
                await using var update = new NpgsqlCommand(
                    "UPDATE notification_events SET resolved_at = now(), fanout_status = 'Completed', fanout_completed_at = now() WHERE id = @id",
                    connection);
                update.Parameters.AddWithValue("id", eventId);
                Assert.Equal(1, await update.ExecuteNonQueryAsync(cancellationToken));
                Mutations++;
            }
            return result;
        }
    }
}
