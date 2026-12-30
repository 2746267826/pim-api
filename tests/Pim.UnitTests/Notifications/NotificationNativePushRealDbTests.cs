using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Core.Notifications;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notifications;
using Pim.Module.Calendar.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Notifications;

[Trait("DataSource", "RealDb")]
public sealed class NotificationNativePushRealDbTests
{
    [SkippableFact]
    public async Task NativeChannels_EncryptCredentialsAndDeliverTheSameEventPayload()
    {
        var (temp, clock, user) = await NewDatabaseAsync();
        await using var databaseScope = temp;
        var fcm = new FakePushTransport { Channel = NotificationChannels.Fcm };
        var wns = new FakePushTransport { Channel = NotificationChannels.Wns };
        const string fcmToken = "registration-token:unit-test-ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        const string wnsUri = "https://notify.windows.com/?token=unit-test-channel";
        var deviceIds = new Dictionary<string, string>
        {
            [NotificationChannels.Fcm] = "android-device",
            [NotificationChannels.Wns] = "windows-device"
        };

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var subscriptions = new NotificationSubscriptionService(
                db,
                new FixedCurrentUser(user),
                NotificationTestSupport.Secrets,
                [fcm, wns],
                Options.Create(new WebPushOptions()),
                clock,
                NullLogger<NotificationSubscriptionService>.Instance);
            _ = await subscriptions.UpsertAsync(
                new CreateNotificationSubscriptionRequest(
                    deviceIds[NotificationChannels.Fcm], NotificationChannels.Fcm, fcmToken),
                CancellationToken.None);
            _ = await subscriptions.UpsertAsync(
                new CreateNotificationSubscriptionRequest(
                    deviceIds[NotificationChannels.Wns], NotificationChannels.Wns, wnsUri),
                CancellationToken.None);

            Assert.True(subscriptions.GetCapabilities().SseEnabled);
        }

        Guid notificationId;
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var draft = NotificationEventDrafts.NoteDerivedCompleted(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock)
                    .TryEnqueueAsync(user, draft, CancellationToken.None));
            notificationId = await db.NotificationEvents
                .IgnoreQueryFilters()
                .Select(notification => notification.Id)
                .SingleAsync();
            var worker = NewWorker(db, [fcm, wns], clock);
            await worker.FanoutOnceAsync(CancellationToken.None);
            await worker.DeliverOnceAsync(CancellationToken.None);
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var subscriptions = await db.NotificationSubscriptions
                .IgnoreQueryFilters()
                .OrderBy(subscription => subscription.Channel)
                .ToListAsync();
            Assert.Equal(2, subscriptions.Count);
            var storedFcm = subscriptions.Single(subscription =>
                subscription.Channel == NotificationChannels.Fcm);
            var storedWns = subscriptions.Single(subscription =>
                subscription.Channel == NotificationChannels.Wns);
            Assert.DoesNotContain(fcmToken, storedFcm.EndpointCiphertext, StringComparison.Ordinal);
            Assert.DoesNotContain(wnsUri, storedWns.EndpointCiphertext, StringComparison.Ordinal);
            Assert.Equal(fcmToken, NotificationTestSupport.Secrets.Unprotect(storedFcm.EndpointCiphertext));
            Assert.Equal(wnsUri, NotificationTestSupport.Secrets.Unprotect(storedWns.EndpointCiphertext));

            var deliveries = await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .ToListAsync();
            Assert.Equal(2, deliveries.Count);
            Assert.All(deliveries, delivery =>
            {
                Assert.Equal(NotificationDeliveryStatuses.ProviderAccepted, delivery.Status);
                Assert.Equal(notificationId, delivery.EventId);
            });
        }

        var fcmMessage = Assert.Single(fcm.Messages);
        var wnsMessage = Assert.Single(wns.Messages);
        Assert.Equal(notificationId, fcmMessage.NotificationId);
        Assert.Equal(notificationId, wnsMessage.NotificationId);
        Assert.Equal("notes.summary_ready", fcmMessage.CategoryKey);
        Assert.Equal(fcmMessage.CategoryKey, wnsMessage.CategoryKey);
        Assert.Equal(fcmMessage.SourceRunId, wnsMessage.SourceRunId);
    }

    [SkippableFact]
    public async Task ResolvedAttention_SuppressesPendingDeliveriesAndRejectsManualRetries()
    {
        var (temp, clock, user) = await NewDatabaseAsync();
        await using var databaseScope = temp;
        var transport = new FakePushTransport();
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var transcriptionRunId = Guid.NewGuid();
        var derivedRunId = Guid.NewGuid();

        await using var db = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        _ = await NotificationTestSupport.SubscribeAsync(
            db, user, transport, clock, deviceId: "attention-device");
        var writer = NotificationTestSupport.NewWriter(db, clock);
        Assert.Equal(
            NotificationEnqueueOutcome.Enqueued,
            await writer.TryEnqueueAsync(
                user,
                NotificationEventDrafts.NoteTranscriptionAttention(
                    transcriptionRunId, noteId, versionId, Guid.NewGuid()),
                CancellationToken.None));
        Assert.Equal(
            NotificationEnqueueOutcome.Enqueued,
            await writer.TryEnqueueAsync(
                user,
                NotificationEventDrafts.NoteDerivedAttention(
                    derivedRunId, noteId, versionId, Guid.NewGuid()),
                CancellationToken.None));

        var worker = NewWorker(db, [transport], clock);
        await worker.FanoutOnceAsync(CancellationToken.None);
        var notificationIds = await db.NotificationEvents
            .IgnoreQueryFilters()
            .Select(notification => notification.Id)
            .ToArrayAsync();
        var deliveryIds = await db.NotificationDeliveries
            .IgnoreQueryFilters()
            .Select(delivery => delivery.Id)
            .ToArrayAsync();
        Assert.Equal(2, notificationIds.Length);
        Assert.Equal(2, deliveryIds.Length);

        await writer.ResolveTranscriptionAttentionAsync(
            user, noteId, versionId, CancellationToken.None);
        await writer.ResolveDerivedAttentionAsync(
            user, noteId, versionId, derivedRunId, CancellationToken.None);
        var deliveryStates = await db.NotificationDeliveries
            .IgnoreQueryFilters()
            .Select(delivery => delivery.Status)
            .ToArrayAsync();
        Assert.All(deliveryStates, status =>
            Assert.Equal(NotificationDeliveryStatuses.Suppressed, status));

        await db.NotificationDeliveries
            .IgnoreQueryFilters()
            .Where(delivery => delivery.Id == deliveryIds[0])
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(delivery => delivery.Status, NotificationDeliveryStatuses.Processing)
                .SetProperty(delivery => delivery.LockedUntil, clock.GetUtcNow().AddMinutes(1))
                .SetProperty(delivery => delivery.LockedBy, "resolved-worker"));
        await worker.DeliverClaimedAsync(
            [new NotificationDeliveryWorker.DeliveryClaim(deliveryIds[0], "resolved-worker")],
            CancellationToken.None);
        Assert.Equal(0, transport.Calls);
        Assert.Equal(
            NotificationDeliveryStatuses.Suppressed,
            await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .Where(delivery => delivery.Id == deliveryIds[0])
                .Select(delivery => delivery.Status)
                .SingleAsync());

        var query = new NotificationQueryService(db, new FixedCurrentUser(user), clock);
        foreach (var deliveryId in deliveryIds)
            await Assert.ThrowsAsync<DomainException>(async () =>
                await query.RetryDeliveryAsync(deliveryId, CancellationToken.None));
        foreach (var notificationId in notificationIds)
            await Assert.ThrowsAsync<DomainException>(async () =>
                await query.RetryEventAsync(notificationId, CancellationToken.None));
    }

    [SkippableFact]
    public async Task TranscriptionCompletion_UpdatesProviderAcceptedNotificationWithoutReopeningDismissedDevice()
    {
        var (temp, clock, user) = await NewDatabaseAsync();
        await using var databaseScope = temp;
        var fcm = new FakePushTransport { Channel = NotificationChannels.Fcm };
        var wns = new FakePushTransport { Channel = NotificationChannels.Wns };
        var noteId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var devices = new Dictionary<string, string>
        {
            [NotificationChannels.Fcm] = "android-summary",
            [NotificationChannels.Wns] = "windows-summary"
        };
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var subscriptions = new NotificationSubscriptionService(
                db,
                new FixedCurrentUser(user),
                NotificationTestSupport.Secrets,
                [fcm, wns],
                Options.Create(new WebPushOptions()),
                clock,
                NullLogger<NotificationSubscriptionService>.Instance);
            foreach (var channel in new[] { NotificationChannels.Fcm, NotificationChannels.Wns })
            {
                _ = await subscriptions.UpsertAsync(
                    new CreateNotificationSubscriptionRequest(
                        devices[channel],
                        channel,
                        channel == NotificationChannels.Fcm
                            ? "registration-token:summary-test-ABCDEFGHIJKLMNOPQRSTUVWXYZ"
                            : "https://notify.windows.com/?token=summary-test"),
                    CancellationToken.None);
            }

            var draft = NotificationEventDrafts.NoteDerivedCompleted(runId, noteId, versionId);
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock)
                    .TryEnqueueAsync(user, draft, CancellationToken.None));
            var worker = NewWorker(db, [fcm, wns], clock);
            await worker.FanoutOnceAsync(CancellationToken.None);
            await worker.DeliverOnceAsync(CancellationToken.None);
        }

        Guid notificationId;
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            notificationId = await db.NotificationEvents
                .IgnoreQueryFilters()
                .Select(notification => notification.Id)
                .SingleAsync();
            var query = new NotificationQueryService(db, new FixedCurrentUser(user), clock);
            _ = await query.DismissAsync(notificationId, devices[NotificationChannels.Wns], CancellationToken.None);
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            Assert.False(await NotificationTestSupport.NewWriter(db, clock)
                .UpdateSummaryAfterTranscriptionAsync(
                    user, noteId, versionId, Guid.NewGuid(), CancellationToken.None));
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            Assert.True(await NotificationTestSupport.NewWriter(db, clock)
                .UpdateSummaryAfterTranscriptionAsync(
                    user, noteId, versionId, runId, CancellationToken.None));
            var worker = NewWorker(db, [fcm, wns], clock);
            await worker.DeliverOnceAsync(CancellationToken.None);
        }

        Assert.Equal(2, fcm.Messages.Count);
        Assert.Single(wns.Messages);
        Assert.All(fcm.Messages, message =>
        {
            Assert.Equal(notificationId, message.NotificationId);
            Assert.Equal(runId, message.SourceRunId);
        });
        var updated = fcm.Messages.Last();
        Assert.Equal("笔记处理完成", updated.Title);
        Assert.Contains("均已完成", updated.Body, StringComparison.Ordinal);

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var deliveries = await verify.NotificationDeliveries
            .IgnoreQueryFilters()
            .ToListAsync();
        Assert.Equal(2, deliveries.Count);
        Assert.Equal(
            NotificationDeliveryStatuses.ProviderAccepted,
            deliveries.Single(delivery => delivery.DeviceId == devices[NotificationChannels.Fcm]).Status);
        Assert.Equal(
            NotificationDeliveryStatuses.ProviderAccepted,
            deliveries.Single(delivery => delivery.DeviceId == devices[NotificationChannels.Wns]).Status);
        Assert.Equal(2, fcm.Calls);
        Assert.Equal(1, wns.Calls);

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var query = new NotificationQueryService(db, new FixedCurrentUser(user), clock);
            _ = await query.MarkReadAsync(notificationId, CancellationToken.None);
            Assert.False(await NotificationTestSupport.NewWriter(db, clock)
                .UpdateSummaryAfterTranscriptionAsync(
                    user, noteId, versionId, runId, CancellationToken.None));
        }
        Assert.Equal(2, fcm.Calls);
        Assert.Equal(1, wns.Calls);
    }

    private static NotificationDeliveryWorker NewWorker(
        PimDbContext db,
        IEnumerable<INotificationPushTransport> transports,
        ManualTimeProvider clock) =>
        new(
            db,
            transports,
            NotificationTestSupport.Secrets,
            Options.Create(new NotificationDispatcherOptions()),
            clock,
            NullLogger<NotificationDeliveryWorker>.Instance);

    private static async Task<(TempMigrationDatabase Temp, ManualTimeProvider Clock, Guid User)>
        NewDatabaseAsync()
    {
        PimDbContext.RegisterModuleAssembly(typeof(ReminderEntity).Assembly);
        var temp = await TempMigrationDatabase.CreateAsync("test_notification_native_push");
        await temp.MigrateAsync();
        return (temp, new ManualTimeProvider(DateTimeOffset.UtcNow), Guid.NewGuid());
    }
}
