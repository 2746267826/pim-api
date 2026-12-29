using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pim.Core.Notifications;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Notifications;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Services;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Notifications;

[Trait("DataSource", "RealDb")]
public sealed class NotificationDeliveryRealDbTests
{
    [SkippableFact]
    public async Task EventAndSubscription_AreIdempotent_AndCiphertextDoesNotLeakSecrets()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var databaseScope = temp;
        var endpoint = $"https://fcm.googleapis.com/wp/{Guid.NewGuid():N}";
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, endpoint, "device-idempotent");
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, endpoint, "device-idempotent");
        }

        var draft = NotificationEventDrafts.NoteDerivedCompleted(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var writer = NotificationTestSupport.NewWriter(db, clock);
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await writer.TryEnqueueAsync(user, draft, CancellationToken.None));
            Assert.Equal(
                NotificationEnqueueOutcome.Duplicate,
                await writer.TryEnqueueAsync(user, draft, CancellationToken.None));
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            Assert.Equal(1, await db.NotificationSubscriptions.IgnoreQueryFilters().CountAsync());
            Assert.Equal(1, await db.NotificationEvents.IgnoreQueryFilters().CountAsync());
            Assert.True(await db.NotificationEvents.IgnoreQueryFilters()
                .Select(e => e.Sequence).SingleAsync() > 0);

            var worker = NotificationTestSupport.NewWorker(db, fake, clock);
            await worker.FanoutOnceAsync(CancellationToken.None);
            await worker.FanoutOnceAsync(CancellationToken.None);
            Assert.Equal(1, await db.NotificationDeliveries.IgnoreQueryFilters().CountAsync());
        }

        await using var raw = new Npgsql.NpgsqlConnection(temp.ConnectionString);
        await raw.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT endpoint_ciphertext, p256dh_ciphertext, auth_ciphertext FROM notification_subscriptions",
            raw);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var combined = $"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetString(2)}";
        Assert.DoesNotContain(endpoint, combined, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", combined, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task RetryableFailure_BacksOff_ThenProviderAccepts()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        fake.Results.Enqueue(PushSendResult.Retryable("test_retry"));
        fake.Results.Enqueue(PushSendResult.Retryable("test_retry"));
        fake.Results.Enqueue(PushSendResult.Accepted("provider-message-42"));
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);

        await using var db = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var worker = NotificationTestSupport.NewWorker(
            db, fake, clock, maxAttempts: 3, baseDelaySeconds: 60);
        await worker.DeliverOnceAsync(CancellationToken.None);

        var first = await NotificationTestSupport.ReadDeliveryAsync(temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.Retrying, first.Status);
        Assert.True(first.NextAttemptAt >= clock.UtcNow.AddSeconds(50));

        clock.Advance(TimeSpan.FromMinutes(5));
        await worker.DeliverOnceAsync(CancellationToken.None);
        assertRetryingOrProviderAccepted(await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId));

        clock.Advance(TimeSpan.FromMinutes(5));
        await worker.DeliverOnceAsync(CancellationToken.None);
        var final = await NotificationTestSupport.ReadDeliveryAsync(temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.ProviderAccepted, final.Status);
        Assert.Equal("provider-message-42", final.ProviderMessageId);
        Assert.NotNull(final.ProviderAcceptedAt);
        Assert.Null(final.DeliveredAt);
        await using (var verificationDb = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            Assert.Empty(await verificationDb.NotificationEventDeviceStates
                .IgnoreQueryFilters()
                .Where(state => state.EventId == final.EventId &&
                                state.DeviceId == final.DeviceId &&
                                state.DeliveredAt != null)
                .ToListAsync());
        }
        Assert.Equal(3, final.AttemptCount);
        Assert.Equal(3, fake.Calls);

        static void assertRetryingOrProviderAccepted(NotificationDeliveryEntity delivery) =>
            Assert.True(delivery.Status is NotificationDeliveryStatuses.Retrying
                or NotificationDeliveryStatuses.ProviderAccepted);
    }

    [SkippableFact]
    public async Task ExhaustedRetries_DeadLetter_ManualRetryRecovers()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        fake.Results.Enqueue(PushSendResult.Retryable("test_retry"));
        fake.Results.Enqueue(PushSendResult.Retryable("test_retry"));
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var worker = NotificationTestSupport.NewWorker(db, fake, clock, maxAttempts: 2);
            await worker.DeliverOnceAsync(CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(1));
            await worker.DeliverOnceAsync(CancellationToken.None);
        }
        var dead = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.DeadLetter, dead.Status);
        Assert.Equal("retry_exhausted", dead.LastErrorCode);
        Assert.NotNull(dead.DeadLetteredAt);
        Assert.Equal("多次重试仍未送达，已进入死信", dead.LastErrorMessage);

        fake.Results.Enqueue(PushSendResult.Accepted());
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var query = new NotificationQueryService(
                db, new FixedCurrentUser(user), clock);
            var retried = await query.RetryDeliveryAsync(deliveryId, CancellationToken.None);
            Assert.Equal(NotificationDeliveryStatuses.Pending, retried.Status);
            Assert.Equal(0, retried.AttemptCount);
            Assert.Null(retried.LastErrorMessage);
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var worker = NotificationTestSupport.NewWorker(db, fake, clock, maxAttempts: 2);
            await worker.DeliverOnceAsync(CancellationToken.None);
        }
        var accepted = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.ProviderAccepted, accepted.Status);
        Assert.Equal(1, accepted.AttemptCount);
        Assert.Null(accepted.DeadLetteredAt);
        Assert.Equal(3, fake.Calls);
    }

    [SkippableFact]
    public async Task ConcurrentWorkers_ClaimDeliveryOnlyOnce()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);
        fake.Handler = async (_, _, ct) =>
        {
            await Task.Delay(250, ct);
            return PushSendResult.Accepted();
        };

        await using var firstDb = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        await using var secondDb = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var first = NotificationTestSupport.NewWorker(firstDb, fake, clock);
        var second = NotificationTestSupport.NewWorker(secondDb, fake, clock);
        await Task.WhenAll(
            first.DeliverOnceAsync(CancellationToken.None),
            second.DeliverOnceAsync(CancellationToken.None));

        Assert.Equal(1, fake.Calls);
        Assert.Equal(
            NotificationDeliveryStatuses.ProviderAccepted,
            (await NotificationTestSupport.ReadDeliveryAsync(
                temp.ConnectionString, deliveryId)).Status);
    }

    [SkippableFact]
    public async Task MarkAllRead_OnPostgres_SuppressesPendingAndRetryingDeliveries()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var databaseScope = temp;

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "device-read-all-a");
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "device-read-all-b");

            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedCompleted(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));
            await NotificationTestSupport.NewWorker(db, fake, clock)
                .FanoutOnceAsync(CancellationToken.None);

            var deliveryIds = await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .OrderBy(d => d.CreatedAt)
                .Select(d => d.Id)
                .ToListAsync();
            Assert.Equal(2, deliveryIds.Count);
            await db.NotificationDeliveries
                .Where(d => d.Id == deliveryIds[0])
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(d => d.Status, NotificationDeliveryStatuses.Retrying));
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var query = new NotificationQueryService(
                db, new FixedCurrentUser(user), clock);
            var result = await query.MarkAllReadAsync(CancellationToken.None);
            Assert.Equal(1, result.Updated);
        }

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var deliveries = await verify.NotificationDeliveries
            .IgnoreQueryFilters()
            .OrderBy(d => d.CreatedAt)
            .ToListAsync();
        Assert.Equal(2, deliveries.Count);
        Assert.All(deliveries, delivery =>
        {
            Assert.Equal(NotificationDeliveryStatuses.Suppressed, delivery.Status);
            Assert.Equal("account_read", delivery.LastErrorCode);
            Assert.Equal("账号已读，其他设备不再弹出", delivery.LastErrorMessage);
        });
    }

    [SkippableFact]
    public async Task MarkAllRead_BeforeFanout_PreventsLaterDeliveryInsertion()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "device-read-before-fanout");
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedCompleted(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var query = new NotificationQueryService(
                db, new FixedCurrentUser(user), clock);
            Assert.Equal(1, (await query.MarkAllReadAsync(CancellationToken.None)).Updated);
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            await NotificationTestSupport.NewWorker(db, fake, clock)
                .FanoutOnceAsync(CancellationToken.None);
            Assert.Empty(await db.NotificationDeliveries.IgnoreQueryFilters().ToListAsync());
        }
    }

    [SkippableFact]
    public async Task MarkAllRead_WaitsForInFlightDeliveryBeforeReturning()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);
        var sendStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Handler = async (_, _, ct) =>
        {
            sendStarted.TrySetResult(true);
            await releaseSend.Task.WaitAsync(ct);
            return PushSendResult.Accepted();
        };

        await using var workerDb = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var worker = NotificationTestSupport.NewWorker(workerDb, fake, clock);
        var deliverTask = worker.DeliverOnceAsync(CancellationToken.None);
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await using var readDb = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var query = new NotificationQueryService(readDb, new FixedCurrentUser(user), clock);
        var readTask = query.MarkAllReadAsync(CancellationToken.None);
        var early = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromMilliseconds(300)));

        releaseSend.TrySetResult(true);
        await deliverTask.WaitAsync(TimeSpan.FromSeconds(10));
        var result = await readTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotSame(readTask, early);
        Assert.Equal(1, result.Updated);
        Assert.Equal(1, fake.Calls);
        Assert.Equal(
            NotificationDeliveryStatuses.ProviderAccepted,
            (await NotificationTestSupport.ReadDeliveryAsync(
                temp.ConnectionString, deliveryId)).Status);
    }

    [SkippableFact]
    public async Task Revocation_SuppressesPendingDelivery_WithoutSending()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var subscriptions = new NotificationSubscriptionService(
                db,
                new FixedCurrentUser(user),
                NotificationTestSupport.Secrets,
                [fake],
                Microsoft.Extensions.Options.Options.Create(new WebPushOptions
                {
                    AllowedEndpointHosts = ["fcm.googleapis.com"]
                }),
                clock,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<NotificationSubscriptionService>.Instance);
            var list = await subscriptions.ListAsync(CancellationToken.None);
            var revoked = await subscriptions.RevokeAsync(list.Single().Id, CancellationToken.None);
            Assert.NotNull(revoked);
            Assert.Equal("Revoked", revoked!.Status);
            Assert.NotNull(await subscriptions.RevokeAsync(list.Single().Id, CancellationToken.None));
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var worker = NotificationTestSupport.NewWorker(db, fake, clock);
            await worker.DeliverOnceAsync(CancellationToken.None);
        }

        var delivery = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.Suppressed, delivery.Status);
        Assert.Equal("subscription_revoked", delivery.LastErrorCode);
        Assert.Equal(0, fake.Calls);
    }

    [SkippableFact]
    public async Task Revocation_WaitsForInFlightDelivery_AndDoesNotStartAnotherSend()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);
        var sendStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Handler = async (_, _, ct) =>
        {
            sendStarted.TrySetResult(true);
            await releaseSend.Task.WaitAsync(ct);
            return PushSendResult.Accepted();
        };

        await using var workerDb = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var worker = NotificationTestSupport.NewWorker(workerDb, fake, clock);
        var deliverTask = worker.DeliverOnceAsync(CancellationToken.None);
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await using var revokeDb = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var subscriptions = new NotificationSubscriptionService(
            revokeDb,
            new FixedCurrentUser(user),
            NotificationTestSupport.Secrets,
            [fake],
            Microsoft.Extensions.Options.Options.Create(new WebPushOptions
            {
                AllowedEndpointHosts = ["fcm.googleapis.com"]
            }),
            clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<NotificationSubscriptionService>.Instance);
        var revokeTask = subscriptions.RevokeCurrentAsync(
            new RevokeCurrentNotificationSubscriptionRequest("device-delivery", null),
            CancellationToken.None);

        var early = await Task.WhenAny(
            revokeTask,
            Task.Delay(TimeSpan.FromMilliseconds(300)));
        Assert.NotSame(revokeTask, early);

        releaseSend.TrySetResult(true);
        await deliverTask.WaitAsync(TimeSpan.FromSeconds(10));
        var revoked = await revokeTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, revoked.Revoked);
        Assert.Equal(1, fake.Calls);
        Assert.Equal(
            NotificationDeliveryStatuses.ProviderAccepted,
            (await NotificationTestSupport.ReadDeliveryAsync(
                temp.ConnectionString, deliveryId)).Status);
    }

    [SkippableFact]
    public async Task MissingProvider_SkipsPush_ButKeepsInAppNotification()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        fake.IsConfigured = false;
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var query = new NotificationQueryService(db, new FixedCurrentUser(user), clock);
            var inApp = await query.ListAsync(20, null, CancellationToken.None);
            Assert.Single(inApp.Items);
            Assert.Equal(1, inApp.UnreadCount);

            var worker = NotificationTestSupport.NewWorker(db, fake, clock);
            await worker.DeliverOnceAsync(CancellationToken.None);
        }

        var delivery = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.Skipped, delivery.Status);
        Assert.Equal("provider_not_configured", delivery.LastErrorCode);
        Assert.Equal(0, fake.Calls);
    }

    [SkippableFact]
    public async Task DevicePreference_SuppressesOnlyThatDevicesPush()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var databaseScope = temp;
        Guid deviceBSubscriptionId;

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "device-a");
            deviceBSubscriptionId = (await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "device-b")).Id;

            var preferences = new NotificationPreferenceService(
                db, new FixedCurrentUser(user), clock);
            var updated = await preferences.UpdateAsync(
                new UpdateNotificationPreferencesRequest(null, null, null, null, false, null),
                "device-a",
                CancellationToken.None);
            Assert.False(updated.NoteDerivedCompleted);
            Assert.True((await preferences.GetAsync("device-b", CancellationToken.None))
                .NoteDerivedCompleted);
            Assert.True((await preferences.GetAsync(null, CancellationToken.None))
                .NoteDerivedCompleted);
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedCompleted(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));

            // 事件创建时 A 已关闭；即使在 fanout 前重新打开，也不能补推关闭期间产生的旧事件。
            var preferences = new NotificationPreferenceService(
                db, new FixedCurrentUser(user), clock);
            _ = await preferences.UpdateAsync(
                new UpdateNotificationPreferencesRequest(null, null, true, null, null, null),
                "device-a",
                CancellationToken.None);

            await NotificationTestSupport.NewWorker(db, fake, clock)
                .FanoutOnceAsync(CancellationToken.None);
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var delivery = Assert.Single(await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .ToListAsync());
            Assert.Equal(deviceBSubscriptionId, delivery.SubscriptionId);
        }
        Assert.Equal(0, fake.Calls);
    }

    [SkippableFact]
    public async Task CalendarTaskCompleted_StaysInInbox_AndNeverFansOutToSystemPush()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var databaseScope = temp;
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "calendar-task-device");
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.TaskCompleted(
                        Guid.NewGuid(), clock.UtcNow, "范围外任务"),
                    CancellationToken.None));
            var notification = await db.NotificationEvents.IgnoreQueryFilters().SingleAsync();
            Assert.True(notification.InAppVisible);
            Assert.False(notification.PushEligible);
            Assert.Equal("Completed", notification.FanoutStatus);
            await NotificationTestSupport.NewWorker(db, fake, clock)
                .FanoutOnceAsync(CancellationToken.None);
            Assert.Empty(await db.NotificationDeliveries.IgnoreQueryFilters().ToListAsync());
        }

        Assert.Equal(0, fake.Calls);
    }

    [SkippableFact]
    public async Task CalendarTaskCompleted_PreviouslyQueuedDeliveryIsSuppressedBeforeSend()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var databaseScope = temp;
        var eventId = Guid.NewGuid();
        var deviceId = "legacy-calendar-task-device";
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var subscription = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: deviceId);
            _ = await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                user,
                NotificationEventDrafts.TaskCompleted(
                    eventId, clock.UtcNow, "历史待发任务"),
                CancellationToken.None);
            var notification = await db.NotificationEvents
                .IgnoreQueryFilters()
                .SingleAsync(item => item.UserId == user);
            db.NotificationDeliveries.Add(new NotificationDeliveryEntity
            {
                EventId = notification.Id,
                Event = notification,
                SubscriptionId = subscription.Id,
                UserId = user,
                Channel = NotificationChannels.WebPush,
                DeviceId = deviceId,
                Status = NotificationDeliveryStatuses.Pending,
                NextAttemptAt = clock.UtcNow,
                CreatedAt = clock.UtcNow,
                UpdatedAt = clock.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            await NotificationTestSupport.NewWorker(db, fake, clock)
                .DeliverOnceAsync(CancellationToken.None);
            var delivery = await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .SingleAsync();
            Assert.Equal(NotificationDeliveryStatuses.Suppressed, delivery.Status);
            Assert.Equal("event_type_out_of_scope", delivery.LastErrorCode);
            Assert.Null(delivery.DeliveredAt);
        }

        Assert.Equal(0, fake.Calls);
    }

    [SkippableFact]
    public async Task CategoryDisabledAtCreation_IsPersistedSuppressed_AndDoesNotReplay()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var databaseScope = temp;
        var draft = NotificationEventDrafts.TaskCompleted(
            Guid.NewGuid(), clock.UtcNow, "关闭期间完成的任务");

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var preferences = new NotificationPreferenceService(
                db, new FixedCurrentUser(user), clock);
            _ = await preferences.UpdateAsync(
                new UpdateNotificationPreferencesRequest(null, null, false, null, null, null),
                null,
                CancellationToken.None);
            Assert.Equal(
                NotificationEnqueueOutcome.Disabled,
                await NotificationTestSupport.NewWriter(db, clock)
                    .TryEnqueueAsync(user, draft, CancellationToken.None));
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var stored = Assert.Single(await db.NotificationEvents
                .IgnoreQueryFilters()
                .Where(e => e.UserId == user)
                .ToListAsync());
            Assert.False(stored.InAppVisible);
            Assert.False(stored.PushEligible);
            Assert.Equal("Completed", stored.FanoutStatus);

            var preferences = new NotificationPreferenceService(
                db, new FixedCurrentUser(user), clock);
            _ = await preferences.UpdateAsync(
                new UpdateNotificationPreferencesRequest(null, null, true, null, null, null),
                null,
                CancellationToken.None);
            Assert.Equal(
                NotificationEnqueueOutcome.Duplicate,
                await NotificationTestSupport.NewWriter(db, clock)
                    .TryEnqueueAsync(user, draft, CancellationToken.None));
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
            Assert.Equal(1, await db.NotificationEvents.IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, fake.Calls);
    }

    [SkippableFact]
    public async Task AttentionCategory_RespectsTheDevicesNoteToggle()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var databaseScope = temp;
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "device-attention");
            var preferences = new NotificationPreferenceService(
                db, new FixedCurrentUser(user), clock);
            _ = await preferences.UpdateAsync(
                new UpdateNotificationPreferencesRequest(null, null, null, null, false, null),
                "device-attention",
                CancellationToken.None);
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedAttention(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));
        }

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var notification = Assert.Single(await verify.NotificationEvents
            .IgnoreQueryFilters()
            .Where(e => e.UserId == user)
            .ToListAsync());
        Assert.Equal(NotificationEventTypes.NoteDerivedAttention, notification.EventType);
        Assert.True(notification.InAppVisible);
        Assert.False(notification.PushEligible);
        Assert.Equal("Completed", notification.FanoutStatus);
        Assert.Equal(
            NotificationCategoryKeys.NotesOrganizingReview,
            NotificationCategories.ForEventType(notification.EventType));
        Assert.False(await verify.NotificationDeliveries
            .IgnoreQueryFilters()
            .AnyAsync(d => d.EventId == notification.Id));

        var query = new NotificationQueryService(
            verify, new FixedCurrentUser(user), clock);
        var list = await query.ListAsync(20, null, CancellationToken.None, "device-attention");
        Assert.Empty(list.Items);
        Assert.Equal(0, list.UnreadCount);
        var stream = await query.ReadStreamBatchAsync(
            user, 0, 20, CancellationToken.None, "device-attention");
        Assert.Empty(stream);
    }

    [SkippableFact]
    public async Task PushPayload_CarriesThePreciseQ06CategoryKey()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var databaseScope = temp;
        string? categoryKey = null;
        string? eventType = null;
        fake.Handler = (_, message, _) =>
        {
            categoryKey = message.CategoryKey;
            eventType = message.EventType;
            return Task.FromResult(PushSendResult.Accepted());
        };
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "device-category");
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedCompleted(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));
            var worker = NotificationTestSupport.NewWorker(db, fake, clock);
            await worker.FanoutOnceAsync(CancellationToken.None);
            await worker.DeliverOnceAsync(CancellationToken.None);
        }

        Assert.Equal(NotificationEventTypes.NoteDerivedCompleted, eventType);
        Assert.Equal(NotificationCategoryKeys.NotesSummaryReady, categoryKey);
        Assert.Equal(1, fake.Calls);
    }

    [SkippableFact]
    public async Task HungProvider_IsBoundedAndRetriedInsteadOfBlockingTheWorker()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        fake.Handler = async (_, _, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return PushSendResult.Accepted();
        };
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var worker = NotificationTestSupport.NewWorker(
                db, fake, clock, maxAttempts: 3, providerTimeoutSeconds: 1);
            await worker.DeliverOnceAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
        }

        var delivery = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.Retrying, delivery.Status);
        Assert.Equal("push_transport_timeout", delivery.LastErrorCode);
        Assert.Null(delivery.LockedUntil);
        Assert.Null(delivery.LockedBy);
    }

    [SkippableFact]
    public async Task DeliveryClaimLease_CoversTheWorstCaseSerialProviderBatch()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);

        await using var db = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var worker = NotificationTestSupport.NewWorker(
            db,
            fake,
            clock,
            deliveryBatchSize: 20,
            providerTimeoutSeconds: 15,
            lockSeconds: 120);
        var claims = await worker.ClaimDeliveriesAsync(
            clock.UtcNow,
            "lease-test-worker",
            CancellationToken.None);
        var claim = Assert.Single(claims);
        Assert.Equal(deliveryId, claim.Id);

        var stored = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        var worstCase = TimeSpan.FromSeconds(20 * 15);
        Assert.True(
            stored.LockedUntil >= clock.UtcNow + worstCase,
            $"批量最坏耗时 {worstCase.TotalSeconds}s 必须落在租约内，实际到期 {stored.LockedUntil:O}");
        Assert.Equal("lease-test-worker", stored.LockedBy);
    }

    [SkippableFact]
    public async Task StaleWorker_CannotSendAfterAnotherWorkerReclaimsTheExpiredLease()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);

        await using var staleDb = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var staleWorker = NotificationTestSupport.NewWorker(
            staleDb,
            fake,
            clock,
            deliveryBatchSize: 20,
            providerTimeoutSeconds: 15,
            lockSeconds: 120);
        var staleClaim = Assert.Single(await staleWorker.ClaimDeliveriesAsync(
            clock.UtcNow,
            "stale-worker",
            CancellationToken.None));

        clock.Advance(TimeSpan.FromHours(1));
        await using var currentDb = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var currentWorker = NotificationTestSupport.NewWorker(
            currentDb,
            fake,
            clock,
            deliveryBatchSize: 20,
            providerTimeoutSeconds: 15,
            lockSeconds: 120);
        var currentClaim = Assert.Single(await currentWorker.ClaimDeliveriesAsync(
            clock.UtcNow,
            "current-worker",
            CancellationToken.None));
        Assert.NotEqual(staleClaim.Owner, currentClaim.Owner);

        await staleWorker.DeliverClaimedAsync([staleClaim], CancellationToken.None);
        Assert.Equal(0, fake.Calls);
        var stillOwned = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.Processing, stillOwned.Status);
        Assert.Equal("current-worker", stillOwned.LockedBy);

        await currentWorker.DeliverClaimedAsync([currentClaim], CancellationToken.None);
        Assert.Equal(1, fake.Calls);
        Assert.Equal(
            NotificationDeliveryStatuses.ProviderAccepted,
            (await NotificationTestSupport.ReadDeliveryAsync(
                temp.ConnectionString, deliveryId)).Status);
    }

    [SkippableFact]
    public async Task LastError_IsSafe_AndNeverPersistsProviderSecretText()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        fake.Handler = (_, _, _) => Task.FromResult(
            new PushSendResult(
                PushSendOutcome.PermanentFailure,
                "provider_rejected",
                "RAW-SECRET-SHOULD-NOT-PERSIST"));
        var deliveryId = await PrepareOneDeliveryAsync(temp, clock, user, fake);

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            await NotificationTestSupport.NewWorker(db, fake, clock)
                .DeliverOnceAsync(CancellationToken.None);
        }

        var delivery = await NotificationTestSupport.ReadDeliveryAsync(
            temp.ConnectionString, deliveryId);
        Assert.Equal(NotificationDeliveryStatuses.DeadLetter, delivery.Status);
        Assert.Equal("provider_rejected", delivery.LastErrorCode);
        Assert.DoesNotContain("RAW-SECRET", delivery.LastErrorMessage, StringComparison.Ordinal);
        Assert.Equal("推送服务拒绝了该条通知", delivery.LastErrorMessage);
    }

    [SkippableFact]
    public async Task DueReminder_EnqueuesOnce_AndMarksScheduledOccurrence()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        var reminder = new ReminderEntity
        {
            UserId = user,
            RelatedObjectType = "event",
            RelatedObjectId = Guid.NewGuid(),
            Title = "喝水",
            Body = "休息一下",
            TriggerReason = "scheduled",
            ScheduledAt = clock.UtcNow.AddMinutes(-1),
            Status = "Open"
        };
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            db.Set<ReminderEntity>().Add(reminder);
            await db.SaveChangesAsync();
        }

        var storage = Path.Combine(Path.GetTempPath(), $"pim-notification-notes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(storage);
        try
        {
            await using var db = NotificationTestSupport.NewDbContext(temp.ConnectionString);
            var scanner = new NotificationEventScanner(
                db,
                NotificationTestSupport.NewWriter(db, clock),
                new NoteAsrTaskStore(Options.Create(new NoteMaterialUploadOptions { StorageRoot = storage })),
                new NoteDerivedStore(
                    Options.Create(new NoteMaterialUploadOptions { StorageRoot = storage }),
                    clock),
                NotificationTestSupport.DerivedReceiptVerifier(),
                new NoteMaterialUploadStore(
                    Options.Create(new NoteMaterialUploadOptions { StorageRoot = storage })),
                Options.Create(new NoteMaterialUploadOptions { StorageRoot = storage }),
                clock,
                NullLogger<NotificationEventScanner>.Instance);

            await scanner.ScanDueRemindersAsync(CancellationToken.None);
            await scanner.ScanDueRemindersAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(storage, recursive: true);
        }

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var events = await db.NotificationEvents.IgnoreQueryFilters()
                .Where(e => e.UserId == user).ToListAsync();
            var notification = Assert.Single(events);
            Assert.Equal(NotificationEventTypes.CalendarReminderDue, notification.EventType);
            Assert.Equal("提醒：喝水", notification.Title);
            Assert.Equal<DateTimeOffset?>(
                reminder.ScheduledAt,
                (await db.Set<ReminderEntity>().IgnoreQueryFilters()
                    .SingleAsync(r => r.Id == reminder.Id)).NotifiedScheduledAt);
        }
    }

    [SkippableFact]
    public async Task CompletedTaskCreation_EnqueuesTaskCompletedNotification()
    {
        var (temp, clock, user, fake) = await NewDatabaseAsync();
        await using var _ = temp;
        await using var db = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var service = new CalendarService(
            db,
            new FixedCurrentUser(user),
            new RecurrenceService(NullLogger<RecurrenceService>.Instance),
            new EventAttachmentService(db),
            clock,
            null,
            NullLogger<CalendarService>.Instance,
            NotificationTestSupport.NewWriter(db, clock));

        await service.CreateTaskAsync(
            new CreateTaskRequest(
                null,
                "写周报",
                null,
                1,
                null,
                null,
                null,
                null,
                TaskStatuses.Completed),
            CancellationToken.None);

        var notification = Assert.Single(await db.NotificationEvents
            .IgnoreQueryFilters()
            .Where(e => e.UserId == user)
            .ToListAsync());
        Assert.Equal(NotificationEventTypes.TaskCompleted, notification.EventType);
        Assert.Equal("任务已完成：写周报", notification.Title);
        Assert.Equal("/tasks", notification.DetailUrl);
        Assert.True(notification.InAppVisible);
        Assert.False(notification.PushEligible);
        Assert.Equal(0, fake.Calls);
    }

    private async Task<(TempMigrationDatabase Temp, ManualTimeProvider Clock, Guid User, FakePushTransport Fake)>
        NewDatabaseAsync()
    {
        Pim.Infrastructure.Data.PimDbContext.RegisterModuleAssembly(
            typeof(Pim.Module.Calendar.Entities.ReminderEntity).Assembly);
        var temp = await TempMigrationDatabase.CreateAsync("test_notification_delivery");
        await temp.MigrateAsync();
        return (temp, new ManualTimeProvider(DateTimeOffset.Parse("2026-11-26T00:00:00Z")),
            Guid.NewGuid(), new FakePushTransport());
    }

    private static async Task<Guid> PrepareOneDeliveryAsync(
        TempMigrationDatabase temp,
        ManualTimeProvider clock,
        Guid user,
        FakePushTransport fake)
    {
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            _ = await NotificationTestSupport.SubscribeAsync(
                db, user, fake, clock, deviceId: "device-delivery");
            var writer = NotificationTestSupport.NewWriter(db, clock);
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await writer.TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedCompleted(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));
            await NotificationTestSupport.NewWorker(db, fake, clock)
                .FanoutOnceAsync(CancellationToken.None);
        }

        await using var read = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        return await read.NotificationDeliveries.IgnoreQueryFilters()
            .Select(d => d.Id).SingleAsync();
    }
}
