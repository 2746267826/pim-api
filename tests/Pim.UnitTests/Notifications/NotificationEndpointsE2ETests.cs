using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Notifications;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Notifications;
using Pim.Infrastructure.Secrets;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Notifications;

[Trait("DataSource", "RealDb")]
public sealed class NotificationEndpointsE2ETests
{
    [SkippableFact]
    public async Task ClickingSummaryNotificationDoesNotMarkItReadBeforeTheResultIsLoaded()
    {
        var (temp, factory) = await NewHostAsync();
        await using var temporaryDatabase = temp;
        using var applicationFactory = factory;
        var user = Guid.NewGuid();
        var deviceId = "android-summary-reader";
        var noteId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        Guid notificationId;

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, new ManualTimeProvider(DateTimeOffset.UtcNow))
                    .TryEnqueueAsync(
                        user,
                        NotificationEventDrafts.NoteDerivedCompleted(runId, noteId, versionId),
                        CancellationToken.None));
            notificationId = await db.NotificationEvents.IgnoreQueryFilters()
                .Select(notification => notification.Id)
                .SingleAsync();
        }

        var client = Authed(applicationFactory, user);
        using var clicked = await SendWithDeviceAsync(
            client,
            HttpMethod.Post,
            $"/api/v1/notifications/{notificationId:D}/clicked",
            deviceId,
            "{}");
        _ = await ReadDataAsync(clicked);
        using var beforeRead = await SendWithDeviceAsync(
            client, HttpMethod.Get, $"/api/v1/notifications/{notificationId:D}", deviceId);
        var pending = await ReadDataAsync(beforeRead);
        Assert.False(pending.GetProperty("isRead").GetBoolean());
        Assert.False(pending.GetProperty("isDeviceSuppressed").GetBoolean());
        Assert.Equal(noteId.ToString("D"), pending.GetProperty("sourceNoteId").GetString());
        Assert.Equal(runId.ToString("D"), pending.GetProperty("sourceRunId").GetString());

        await using (var verifyClick = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var notification = await verifyClick.NotificationEvents.IgnoreQueryFilters()
                .SingleAsync(item => item.Id == notificationId);
            var deviceState = await verifyClick.NotificationEventDeviceStates.IgnoreQueryFilters()
                .SingleAsync(item => item.EventId == notificationId && item.DeviceId == deviceId);
            Assert.Null(notification.ReadAt);
            Assert.NotNull(deviceState.ClickedAt);
        }

        using var read = await client.PostAsync(
            $"/api/v1/notifications/{notificationId:D}/read", Json("{}"));
        _ = await ReadDataAsync(read);
        using var afterRead = await SendWithDeviceAsync(
            client, HttpMethod.Get, $"/api/v1/notifications/{notificationId:D}", deviceId);
        Assert.True((await ReadDataAsync(afterRead)).GetProperty("isRead").GetBoolean());
        await using var verifyRead = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        Assert.NotNull(await verifyRead.NotificationEvents.IgnoreQueryFilters()
            .Where(item => item.Id == notificationId)
            .Select(item => item.ReadAt)
            .SingleAsync());
    }

    [SkippableFact]
    public async Task LocalPostAccepted_IsIdempotentPerDeviceAndMarksSummaryReadWhileSuppressingPendingDeliveries()
    {
        var (temp, factory) = await NewHostAsync();
        await using var temporaryDatabase = temp;
        using var applicationFactory = factory;
        var user = Guid.NewGuid();
        const string deviceA = "summary-browser-a";
        const string deviceB = "summary-browser-b";
        var notificationId = await EnqueueWithTwoDeviceDeliveriesAsync(
            temp,
            user,
            deviceA,
            deviceB,
            NotificationEventDrafts.NoteDerivedCompleted(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var retrying = await db.NotificationDeliveries.IgnoreQueryFilters()
                .Where(delivery => delivery.EventId == notificationId)
                .OrderBy(delivery => delivery.DeviceId)
                .FirstAsync();
            retrying.Status = NotificationDeliveryStatuses.Retrying;
            await db.SaveChangesAsync();
        }
        var client = Authed(applicationFactory, user);
        var path = $"/api/v1/notifications/{notificationId:D}/local-post-accepted";

        using var first = await SendWithDeviceAsync(client, HttpMethod.Post, path, deviceA, "{}");
        var firstReceipt = await ReadDataAsync(first);
        Assert.Equal(deviceA, firstReceipt.GetProperty("deviceId").GetString());
        var acceptedAt = firstReceipt.GetProperty("localPostAcceptedAt").GetString();
        Assert.False(string.IsNullOrWhiteSpace(acceptedAt));

        using var repeated = await SendWithDeviceAsync(client, HttpMethod.Post, path, deviceA, "{}");
        var repeatedReceipt = await ReadDataAsync(repeated);
        Assert.Equal(acceptedAt, repeatedReceipt.GetProperty("localPostAcceptedAt").GetString());
        using var secondDevice = await SendWithDeviceAsync(client, HttpMethod.Post, path, deviceB, "{}");
        var secondDeviceReceipt = await ReadDataAsync(secondDevice);
        Assert.Equal(deviceB, secondDeviceReceipt.GetProperty("deviceId").GetString());

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var notification = await verify.NotificationEvents.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == notificationId);
        Assert.NotNull(notification.ReadAt);
        var states = await verify.NotificationEventDeviceStates.IgnoreQueryFilters()
            .Where(state => state.EventId == notificationId)
            .ToListAsync();
        Assert.Equal(2, states.Count);
        var deviceAState = Assert.Single(states, item => item.DeviceId == deviceA);
        var deviceBState = Assert.Single(states, item => item.DeviceId == deviceB);
        Assert.Null(deviceAState.DeliveredAt);
        Assert.Equal(DateTimeOffset.Parse(acceptedAt!), deviceAState.LocalPostAcceptedAt);
        Assert.Equal(
            DateTimeOffset.Parse(secondDeviceReceipt.GetProperty("localPostAcceptedAt").GetString()!),
            deviceBState.LocalPostAcceptedAt);
        Assert.Null(deviceBState.DeliveredAt);
        var deliveries = await verify.NotificationDeliveries.IgnoreQueryFilters()
            .Where(delivery => delivery.EventId == notificationId)
            .ToListAsync();
        Assert.Equal(2, deliveries.Count);
        Assert.All(deliveries, delivery =>
            Assert.Equal(NotificationDeliveryStatuses.Suppressed, delivery.Status));
    }

    [SkippableFact]
    public async Task LocalPostAcceptedForAndroidSummary_RecordsReceiptWithoutReadingOrSuppressingDeliveries()
    {
        var (temp, factory) = await NewHostAsync();
        await using var temporaryDatabase = temp;
        using var applicationFactory = factory;
        var user = Guid.NewGuid();
        const string androidDeviceId = "summary-android-device";
        const string webDeviceId = "summary-web-device";
        var notificationId = await EnqueueWithTwoDeviceDeliveriesAsync(
            temp,
            user,
            androidDeviceId,
            webDeviceId,
            NotificationEventDrafts.NoteDerivedCompleted(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));
        var client = Authed(applicationFactory, user);
        _ = await ReadDataAsync(await client.PostAsync(
            "/api/v1/notifications/subscriptions",
            Json(JsonSerializer.Serialize(new
            {
                deviceId = androidDeviceId,
                channel = "FCM",
                endpoint = $"fcm-registration-token-{Guid.NewGuid():N}"
            }))));
        await using (var verifyPlatform = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            Assert.Equal("android", await verifyPlatform.NotificationDevicePreferences
                .IgnoreQueryFilters()
                .Where(item => item.UserId == user && item.DeviceId == androidDeviceId)
                .Select(item => item.Platform)
                .SingleAsync());
        }

        using var response = await SendWithDeviceAsync(
            client,
            HttpMethod.Post,
            $"/api/v1/notifications/{notificationId:D}/local-post-accepted",
            androidDeviceId,
            "{}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var receipt = await ReadDataAsync(response);
        Assert.Equal(androidDeviceId, receipt.GetProperty("deviceId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(
            receipt.GetProperty("localPostAcceptedAt").GetString()));

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var notification = await verify.NotificationEvents.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == notificationId);
        Assert.Null(notification.ReadAt);
        var state = await verify.NotificationEventDeviceStates.IgnoreQueryFilters()
            .SingleAsync(item => item.EventId == notificationId && item.DeviceId == androidDeviceId);
        Assert.NotNull(state.LocalPostAcceptedAt);
        Assert.Null(state.DeliveredAt);
        Assert.Null(state.ClickedAt);
        Assert.Null(state.DismissedAt);
        var deliveries = await verify.NotificationDeliveries.IgnoreQueryFilters()
            .Where(delivery => delivery.EventId == notificationId)
            .ToListAsync();
        Assert.Equal(2, deliveries.Count);
        Assert.All(deliveries, delivery =>
            Assert.Equal(NotificationDeliveryStatuses.Pending, delivery.Status));
    }

    [SkippableFact]
    public async Task LocalPostAcceptedForNonSummary_RecordsOnlyTheCallingDeviceWithoutReadOrDeliverySuppression()
    {
        var (temp, factory) = await NewHostAsync();
        await using var temporaryDatabase = temp;
        using var applicationFactory = factory;
        var user = Guid.NewGuid();
        const string deviceA = "test-browser-a";
        const string deviceB = "test-browser-b";
        var notificationId = await EnqueueWithTwoDeviceDeliveriesAsync(
            temp,
            user,
            deviceA,
            deviceB,
            new NotificationEventDraft(
                NotificationEventTypes.Test,
                $"notification-test:{Guid.NewGuid():D}",
                "测试通知",
                "普通类别通知",
                "/settings/notifications"));
        var client = Authed(applicationFactory, user);
        var path = $"/api/v1/notifications/{notificationId:D}/local-post-accepted";

        using var missingDevice = await client.PostAsync(path, Json("{}"));
        Assert.Equal(HttpStatusCode.BadRequest, missingDevice.StatusCode);
        using var accepted = await SendWithDeviceAsync(client, HttpMethod.Post, path, deviceA, "{}");
        var receipt = await ReadDataAsync(accepted);
        Assert.Equal(deviceA, receipt.GetProperty("deviceId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(
            receipt.GetProperty("localPostAcceptedAt").GetString()));

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var notification = await verify.NotificationEvents.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == notificationId);
        Assert.Null(notification.ReadAt);
        var states = await verify.NotificationEventDeviceStates.IgnoreQueryFilters()
            .Where(state => state.EventId == notificationId)
            .ToListAsync();
        var state = Assert.Single(states);
        Assert.Equal(deviceA, state.DeviceId);
        Assert.NotNull(state.LocalPostAcceptedAt);
        Assert.Null(state.DeliveredAt);
        var deliveries = await verify.NotificationDeliveries.IgnoreQueryFilters()
            .Where(delivery => delivery.EventId == notificationId)
            .ToListAsync();
        Assert.Equal(2, deliveries.Count);
        Assert.All(deliveries, delivery =>
            Assert.Equal(NotificationDeliveryStatuses.Pending, delivery.Status));
    }

    [SkippableFact]
    public async Task LocalPostAccepted_ConcurrentRequestsKeepOneStablePerDeviceReceipt()
    {
        var (temp, factory) = await NewHostAsync();
        await using var temporaryDatabase = temp;
        using var applicationFactory = factory;
        var user = Guid.NewGuid();
        const string deviceId = "concurrent-summary-browser";
        var notificationId = await EnqueueWithTwoDeviceDeliveriesAsync(
            temp,
            user,
            deviceId,
            "other-summary-browser",
            NotificationEventDrafts.NoteDerivedCompleted(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));
        var client = Authed(applicationFactory, user);
        var path = $"/api/v1/notifications/{notificationId:D}/local-post-accepted";

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var response = await SendWithDeviceAsync(
                client, HttpMethod.Post, path, deviceId, "{}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await ReadDataAsync(response);
        }));
        var timestamps = responses
            .Select(response => response.GetProperty("localPostAcceptedAt").GetString())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.Single(timestamps);

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var states = await verify.NotificationEventDeviceStates.IgnoreQueryFilters()
            .Where(state => state.EventId == notificationId && state.DeviceId == deviceId)
            .ToListAsync();
        var state = Assert.Single(states);
        Assert.Equal(DateTimeOffset.Parse(timestamps[0]!), state.LocalPostAcceptedAt);
        Assert.Null(state.DeliveredAt);
    }

    [SkippableFact]
    public async Task LocalPostAcceptedForAnotherAccount_ReturnsNotFoundWithoutSideEffects()
    {
        var (temp, factory) = await NewHostAsync();
        await using var temporaryDatabase = temp;
        using var applicationFactory = factory;
        var ownerId = Guid.NewGuid();
        var notificationId = await EnqueueWithTwoDeviceDeliveriesAsync(
            temp,
            ownerId,
            "owner-browser-a",
            "owner-browser-b",
            NotificationEventDrafts.NoteDerivedCompleted(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));
        var stranger = Authed(applicationFactory, Guid.NewGuid());

        using var response = await SendWithDeviceAsync(
            stranger,
            HttpMethod.Post,
            $"/api/v1/notifications/{notificationId:D}/local-post-accepted",
            "stranger-browser",
            "{}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var notification = await verify.NotificationEvents.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == notificationId);
        Assert.Null(notification.ReadAt);
        Assert.Empty(await verify.NotificationEventDeviceStates.IgnoreQueryFilters()
            .Where(state => state.EventId == notificationId)
            .ToListAsync());
        var deliveries = await verify.NotificationDeliveries.IgnoreQueryFilters()
            .Where(delivery => delivery.EventId == notificationId)
            .ToListAsync();
        Assert.Equal(2, deliveries.Count);
        Assert.All(deliveries, delivery =>
            Assert.Equal(NotificationDeliveryStatuses.Pending, delivery.Status));
    }

    [SkippableFact]
    public async Task Preferences_ArePersistedAndPartialUpdatesKeepOtherValues()
    {
        var (temp, factory) = await NewHostAsync();
        await using var temporaryDatabase = temp;
        using var applicationFactory = factory;
        var user = Guid.NewGuid();
        var client = Authed(applicationFactory, user);

        var defaults = await ReadDataAsync(await client.GetAsync("/api/v1/notifications/preferences"));
        Assert.True(defaults.GetProperty("inAppEnabled").GetBoolean());
        Assert.True(defaults.GetProperty("pushEnabled").GetBoolean());

        var updated = await ReadDataAsync(await client.PutAsync(
            "/api/v1/notifications/preferences",
            Json("""{"taskCompleted":false,"calendarReminder":false}""")));
        Assert.False(updated.GetProperty("taskCompleted").GetBoolean());
        Assert.False(updated.GetProperty("calendarReminder").GetBoolean());
        Assert.True(updated.GetProperty("pushEnabled").GetBoolean());

        var reread = await ReadDataAsync(await client.GetAsync("/api/v1/notifications/preferences"));
        Assert.False(reread.GetProperty("taskCompleted").GetBoolean());
        Assert.False(reread.GetProperty("calendarReminder").GetBoolean());
    }

    [SkippableFact]
    public async Task DevicePreferences_AreScopedToTheRequestingDevice()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var client = Authed(factory, Guid.NewGuid());

        var updated = await ReadDataAsync(await SendWithDeviceAsync(
            client,
            HttpMethod.Put,
            "/api/v1/notifications/preferences",
            "browser-a",
            """{"taskCompleted":false}"""));
        Assert.False(updated.GetProperty("taskCompleted").GetBoolean());
        Assert.True(updated.GetProperty("inAppEnabled").GetBoolean());

        var deviceA = await ReadDataAsync(await SendWithDeviceAsync(
            client,
            HttpMethod.Get,
            "/api/v1/notifications/preferences",
            "browser-a"));
        var deviceB = await ReadDataAsync(await SendWithDeviceAsync(
            client,
            HttpMethod.Get,
            "/api/v1/notifications/preferences",
            "browser-b"));
        var account = await ReadDataAsync(await client.GetAsync(
            "/api/v1/notifications/preferences"));

        Assert.False(deviceA.GetProperty("taskCompleted").GetBoolean());
        Assert.True(deviceB.GetProperty("taskCompleted").GetBoolean());
        Assert.True(account.GetProperty("taskCompleted").GetBoolean());
    }

    [SkippableFact]
    public async Task DisabledCategoryKeepsHistoryAndDoesNotReplayOldEventsAfterReenable()
    {
        var (temp, factory) = await NewHostAsync();
        await using var temporaryDatabase = temp;
        using var applicationFactory = factory;
        var user = Guid.NewGuid();
        const string deviceId = "android-category-preference";
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var transport = new FakePushTransport();
        Guid firstEventId;
        Guid eventWhileDisabledId;
        Guid newEventId;

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            await NotificationTestSupport.SubscribeAsync(
                db, user, transport, clock, deviceId: deviceId);
            var writer = NotificationTestSupport.NewWriter(db, clock);
            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await writer.TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedCompleted(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));
            firstEventId = await db.NotificationEvents.IgnoreQueryFilters()
                .OrderBy(item => item.Sequence)
                .Select(item => item.Id)
                .SingleAsync();

            var preferences = new NotificationPreferenceService(
                db, new FixedCurrentUser(user), clock);
            await preferences.UpdateAsync(
                new UpdateNotificationPreferencesRequest(
                    null, null, null, null, null, null,
                    Categories: new Dictionary<string, bool>
                    {
                        [NotificationCategoryKeys.NotesSummaryReady] = false
                    }),
                deviceId,
                CancellationToken.None);

            var query = new NotificationQueryService(db, new FixedCurrentUser(user), clock);
            var hidden = await query.ListAsync(50, null, CancellationToken.None, deviceId);
            Assert.Empty(hidden.Items);
            Assert.Equal(0, hidden.UnreadCount);

            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await writer.TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedCompleted(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));
            eventWhileDisabledId = await db.NotificationEvents.IgnoreQueryFilters()
                .OrderByDescending(item => item.Sequence)
                .Select(item => item.Id)
                .FirstAsync();

            await preferences.UpdateAsync(
                new UpdateNotificationPreferencesRequest(
                    null, null, null, null, null, null,
                    Categories: new Dictionary<string, bool>
                    {
                        [NotificationCategoryKeys.NotesSummaryReady] = true
                    }),
                deviceId,
                CancellationToken.None);

            var restoredHistory = await query.ListAsync(50, null, CancellationToken.None, deviceId);
            Assert.Equal(2, restoredHistory.Items.Count);
            Assert.Equal(2, restoredHistory.UnreadCount);
            Assert.Empty(await query.ReadStreamBatchAsync(
                user, 0, 50, CancellationToken.None, deviceId));

            var worker = NotificationTestSupport.NewWorker(db, transport, clock);
            await worker.FanoutOnceAsync(CancellationToken.None);
            Assert.Empty(await db.NotificationDeliveries.IgnoreQueryFilters().ToListAsync());

            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await writer.TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedCompleted(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));
            newEventId = await db.NotificationEvents.IgnoreQueryFilters()
                .OrderByDescending(item => item.Sequence)
                .Select(item => item.Id)
                .FirstAsync();
            await worker.FanoutOnceAsync(CancellationToken.None);
        }

        await using var verify = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var deliveries = await verify.NotificationDeliveries.IgnoreQueryFilters().ToListAsync();
        var delivery = Assert.Single(deliveries);
        Assert.Equal(newEventId, delivery.EventId);
        Assert.DoesNotContain(firstEventId, deliveries.Select(item => item.EventId));
        Assert.DoesNotContain(eventWhileDisabledId, deliveries.Select(item => item.EventId));
    }

    [SkippableFact]
    public async Task DisablingInAppHistoryDoesNotBlockPushOrReplayTheEventThroughStream()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var user = Guid.NewGuid();
        const string deviceId = "android-in-app-preference";
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var transport = new FakePushTransport();

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            await NotificationTestSupport.SubscribeAsync(
                db, user, transport, clock, deviceId: deviceId);
            var preferences = new NotificationPreferenceService(
                db, new FixedCurrentUser(user), clock);
            await preferences.UpdateAsync(
                new UpdateNotificationPreferencesRequest(
                    false, null, null, null, null, null),
                deviceId, CancellationToken.None);

            Assert.Equal(
                NotificationEnqueueOutcome.Enqueued,
                await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                    user,
                    NotificationEventDrafts.NoteDerivedCompleted(
                        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                    CancellationToken.None));

            var query = new NotificationQueryService(db, new FixedCurrentUser(user), clock);
            Assert.Empty((await query.ListAsync(50, null, CancellationToken.None, deviceId)).Items);
            Assert.Empty(await query.ReadStreamBatchAsync(
                user, 0, 50, CancellationToken.None, deviceId));

            var worker = NotificationTestSupport.NewWorker(db, transport, clock);
            await worker.FanoutOnceAsync(CancellationToken.None);
            await worker.DeliverOnceAsync(CancellationToken.None);
            Assert.Equal(1, transport.Calls);

            await preferences.UpdateAsync(
                new UpdateNotificationPreferencesRequest(
                    true, null, null, null, null, null),
                deviceId, CancellationToken.None);

            Assert.Single((await query.ListAsync(50, null, CancellationToken.None, deviceId)).Items);
            Assert.Empty(await query.ReadStreamBatchAsync(
                user, 0, 50, CancellationToken.None, deviceId));
            Assert.Equal(1, transport.Calls);
        }
    }

    [SkippableFact]
    public async Task Subscription_UpsertIsIdempotent_AndRevocationIsUserScoped()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var ownerId = Guid.NewGuid();
        var owner = Authed(factory, ownerId);
        var endpoint = $"https://fcm.googleapis.com/wp/{Guid.NewGuid():N}";
        var (p256Dh, auth) = NotificationTestSupport.SubscriptionKeys();
        var body = JsonSerializer.Serialize(new
        {
            deviceId = "browser-a",
            channel = "WebPush",
            endpoint,
            keys = new { p256dh = p256Dh, auth }
        });

        var first = await ReadDataAsync(await owner.PostAsync(
            "/api/v1/notifications/subscriptions", Json(body)));
        var second = await ReadDataAsync(await owner.PostAsync(
            "/api/v1/notifications/subscriptions", Json(body)));
        Assert.Equal(first.GetProperty("id").GetGuid(), second.GetProperty("id").GetGuid());
        var subscriptionId = first.GetProperty("id").GetGuid();
        Assert.Equal("fcm.googleapis.com", first.GetProperty("endpointHost").GetString());

        var subscriptions = await ReadDataAsync(
            await owner.GetAsync("/api/v1/notifications/subscriptions"));
        Assert.Equal(1, subscriptions.GetArrayLength());

        var stranger = Authed(factory, Guid.NewGuid());
        Assert.Empty((await ReadDataAsync(
            await stranger.GetAsync("/api/v1/notifications/subscriptions"))).EnumerateArray());
        var denied = await stranger.DeleteAsync(
            $"/api/v1/notifications/subscriptions/{subscriptionId}");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        var revoked = await ReadDataAsync(await owner.DeleteAsync(
            $"/api/v1/notifications/subscriptions/{subscriptionId}"));
        Assert.Equal("Revoked", revoked.GetProperty("status").GetString());
        var revokedAgain = await ReadDataAsync(await owner.DeleteAsync(
            $"/api/v1/notifications/subscriptions/{subscriptionId}"));
        Assert.Equal("Revoked", revokedAgain.GetProperty("status").GetString());

        Assert.Equal(1, await CountSubscriptionsAsync(temp));
    }

    [SkippableFact]
    public async Task FcmSubscriptionAfterDevicePreference_UpdatesExistingDevicePlatform()
    {
        var (temp, factory) = await NewHostAsync();
        await using var temporaryDatabase = temp;
        using var applicationFactory = factory;
        var user = Guid.NewGuid();
        const string deviceId = "android-preference-first";
        var client = Authed(applicationFactory, user);

        var preference = await SendWithDeviceAsync(
            client,
            HttpMethod.Put,
            "/api/v1/notifications/preferences",
            deviceId,
            "{\"inAppEnabled\":true}");
        _ = await ReadDataAsync(preference);
        var subscription = await client.PostAsync(
            "/api/v1/notifications/subscriptions",
            Json(JsonSerializer.Serialize(new
            {
                deviceId,
                channel = "FCM",
                endpoint = $"fcm-registration-token-{Guid.NewGuid():N}"
            })));
        _ = await ReadDataAsync(subscription);

        await using var db = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var stored = await db.NotificationDevicePreferences.IgnoreQueryFilters()
            .SingleAsync(item => item.UserId == user && item.DeviceId == deviceId);
        Assert.Equal("android", stored.Platform);
    }

    [SkippableFact]
    public async Task CrossAccountEndpointConflict_Returns409_AndPreservesOwnerSubscriptionAndDeliveries()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var ownerId = Guid.NewGuid();
        var owner = Authed(factory, ownerId);
        var endpoint = $"https://fcm.googleapis.com/wp/{Guid.NewGuid():N}";
        var (ownerP256Dh, ownerAuth) = NotificationTestSupport.SubscriptionKeys();
        var ownerBody = JsonSerializer.Serialize(new
        {
            deviceId = "owner-browser",
            channel = "WebPush",
            endpoint,
            keys = new { p256dh = ownerP256Dh, auth = ownerAuth }
        });
        var created = await ReadDataAsync(await owner.PostAsync(
            "/api/v1/notifications/subscriptions", Json(ownerBody)));
        var subscriptionId = created.GetProperty("id").GetGuid();

        for (var index = 0; index < 3; index++)
        {
            await ReadDataAsync(await owner.PostAsync(
                "/api/v1/notifications/test", Json("{}")));
        }
        using (var scope = factory.Services.CreateScope())
        {
            var worker = scope.ServiceProvider.GetRequiredService<NotificationDeliveryWorker>();
            await worker.FanoutOnceAsync(CancellationToken.None);
        }

        var now = DateTimeOffset.UtcNow;
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var deliveries = await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .Where(d => d.SubscriptionId == subscriptionId)
                .OrderBy(d => d.Id)
                .ToListAsync();
            Assert.Equal(3, deliveries.Count);
            deliveries[0].Status = NotificationDeliveryStatuses.Pending;
            deliveries[0].NextAttemptAt = now.AddMinutes(-2);
            deliveries[1].Status = NotificationDeliveryStatuses.Retrying;
            deliveries[1].NextAttemptAt = now.AddMinutes(-1);
            deliveries[2].Status = NotificationDeliveryStatuses.Processing;
            deliveries[2].LockedUntil = now.AddMinutes(-1);
            deliveries[2].LockedBy = "ownership-regression";
            await db.SaveChangesAsync();
        }

        NotificationSubscriptionEntity before;
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            before = await db.NotificationSubscriptions
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleAsync(s => s.Id == subscriptionId);
        }

        var strangerId = Guid.NewGuid();
        var stranger = Authed(factory, strangerId);
        var (strangerP256Dh, strangerAuth) = NotificationTestSupport.SubscriptionKeys();
        var conflictBody = JsonSerializer.Serialize(new
        {
            deviceId = "stranger-browser",
            channel = "WebPush",
            endpoint,
            keys = new { p256dh = strangerP256Dh, auth = strangerAuth }
        });
        var conflict = await stranger.PostAsync(
            "/api/v1/notifications/subscriptions", Json(conflictBody));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var raw = await conflict.Content.ReadAsStringAsync();
        using (var document = JsonDocument.Parse(raw))
        {
            Assert.Equal(40906, document.RootElement.GetProperty("code").GetInt32());
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("data").ValueKind);
            Assert.Equal(
                "该推送地址已归属其他账号，本版本仅允许原账号继续使用，不支持跨账号换绑",
                document.RootElement.GetProperty("message").GetString());
        }
        Assert.DoesNotContain(endpoint, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(ownerP256Dh, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(ownerAuth, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(strangerP256Dh, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(strangerAuth, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(ownerId.ToString("D"), raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(strangerId.ToString("D"), raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("owner-browser", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("fcm.googleapis.com", raw, StringComparison.OrdinalIgnoreCase);

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var after = await db.NotificationSubscriptions
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleAsync(s => s.Id == subscriptionId);
            Assert.Equal(ownerId, after.UserId);
            Assert.Equal(before.DeviceId, after.DeviceId);
            Assert.Equal(before.EndpointCiphertext, after.EndpointCiphertext);
            Assert.Equal(before.EndpointHash, after.EndpointHash);
            Assert.Equal(before.EndpointHost, after.EndpointHost);
            Assert.Equal(before.P256DhCiphertext, after.P256DhCiphertext);
            Assert.Equal(before.AuthCiphertext, after.AuthCiphertext);
            Assert.Equal(before.Status, after.Status);
            Assert.Equal(before.Version, after.Version);
            Assert.Equal(before.CreatedAt, after.CreatedAt);
            Assert.Equal(before.UpdatedAt, after.UpdatedAt);
            Assert.Equal(1, await db.NotificationSubscriptions
                .IgnoreQueryFilters()
                .CountAsync());

            var statuses = await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .Where(d => d.SubscriptionId == subscriptionId)
                .Select(d => d.Status)
                .ToListAsync();
            Assert.Equal(3, statuses.Count);
            Assert.DoesNotContain(NotificationDeliveryStatuses.Suppressed, statuses);
            Assert.Contains(NotificationDeliveryStatuses.Pending, statuses);
            Assert.Contains(NotificationDeliveryStatuses.Retrying, statuses);
            Assert.Contains(NotificationDeliveryStatuses.Processing, statuses);
        }

        var fake = new FakePushTransport();
        var clock = new ManualTimeProvider(now.AddMinutes(1));
        var protector = factory.Services.GetRequiredService<ISecretProtector>();
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var worker = NotificationTestSupport.NewWorker(
                db, fake, clock, protector: protector);
            await worker.DeliverOnceAsync(CancellationToken.None);
        }

        Assert.Equal(3, fake.Calls);
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var statuses = await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .Where(d => d.SubscriptionId == subscriptionId)
                .Select(d => d.Status)
                .ToListAsync();
            Assert.All(statuses, status =>
                Assert.Equal(NotificationDeliveryStatuses.ProviderAccepted, status));
        }
    }

    [SkippableFact]
    public async Task LogoutRevoke_RevokesOnlyTheOwnersBrowserSubscription_AndSuppressesPendingDeliveries()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var ownerId = Guid.NewGuid();
        var owner = Authed(factory, ownerId);
        var endpoint = $"https://fcm.googleapis.com/wp/{Guid.NewGuid():N}";
        var (p256Dh, auth) = NotificationTestSupport.SubscriptionKeys();
        var created = await ReadDataAsync(await owner.PostAsync(
            "/api/v1/notifications/subscriptions",
            Json(JsonSerializer.Serialize(new
            {
                deviceId = "shared-browser",
                channel = "WebPush",
                endpoint,
                keys = new { p256dh = p256Dh, auth }
            }))));
        var subscriptionId = created.GetProperty("id").GetGuid();

        await ReadDataAsync(await owner.PostAsync(
            "/api/v1/notifications/test", Json("{}")));
        using (var scope = factory.Services.CreateScope())
        {
            var worker = scope.ServiceProvider.GetRequiredService<NotificationDeliveryWorker>();
            await worker.FanoutOnceAsync(CancellationToken.None);
        }

        var revokeBody = JsonSerializer.Serialize(new
        {
            deviceId = "shared-browser",
            endpoint
        });
        var revokeResponse = await owner.PostAsync(
            "/api/v1/notifications/subscriptions/revoke-current", Json(revokeBody));
        var raw = await revokeResponse.Content.ReadAsStringAsync();
        Assert.True(
            revokeResponse.IsSuccessStatusCode,
            $"{(int)revokeResponse.StatusCode} {raw}");
        using (var document = JsonDocument.Parse(raw))
        {
            Assert.Equal(1, document.RootElement.GetProperty("data").GetProperty("revoked").GetInt32());
        }
        Assert.DoesNotContain(endpoint, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(p256Dh, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(auth, raw, StringComparison.Ordinal);

        NotificationSubscriptionEntity revoked;
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            revoked = await db.NotificationSubscriptions
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleAsync(s => s.Id == subscriptionId);
            Assert.Equal("Revoked", revoked.Status);
            Assert.NotNull(revoked.RevokedAt);
            var deliveries = await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .Where(d => d.SubscriptionId == subscriptionId)
                .ToListAsync();
            Assert.Single(deliveries);
            Assert.Equal(NotificationDeliveryStatuses.Suppressed, deliveries[0].Status);
            Assert.Equal("logout_revoked", deliveries[0].LastErrorCode);
        }

        var secondRaw = await owner.PostAsync(
            "/api/v1/notifications/subscriptions/revoke-current", Json(revokeBody));
        Assert.True(secondRaw.IsSuccessStatusCode);
        Assert.Equal(
            revoked.Version,
            (await NotificationTestSupport.NewDbContext(temp.ConnectionString)
                .NotificationSubscriptions
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleAsync(s => s.Id == subscriptionId)).Version);

        var stranger = Authed(factory, Guid.NewGuid());
        var strangerRaw = await stranger.PostAsync(
            "/api/v1/notifications/subscriptions/revoke-current", Json(revokeBody));
        Assert.True(strangerRaw.IsSuccessStatusCode);
        using (var document = JsonDocument.Parse(await strangerRaw.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, document.RootElement.GetProperty("data").GetProperty("revoked").GetInt32());
        }
    }

    [SkippableFact]
    public async Task RevokeCurrent_DoesNotRevokeAnotherAccountsSubscription()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var ownerId = Guid.NewGuid();
        var owner = Authed(factory, ownerId);
        var endpoint = $"https://fcm.googleapis.com/wp/{Guid.NewGuid():N}";
        var (p256Dh, auth) = NotificationTestSupport.SubscriptionKeys();
        var created = await ReadDataAsync(await owner.PostAsync(
            "/api/v1/notifications/subscriptions",
            Json(JsonSerializer.Serialize(new
            {
                deviceId = "owner-shared-browser",
                channel = "WebPush",
                endpoint,
                keys = new { p256dh = p256Dh, auth }
            }))));
        var subscriptionId = created.GetProperty("id").GetGuid();

        var stranger = Authed(factory, Guid.NewGuid());
        var body = JsonSerializer.Serialize(new
        {
            deviceId = "owner-shared-browser",
            endpoint
        });
        var denied = await ReadDataAsync(await stranger.PostAsync(
            "/api/v1/notifications/subscriptions/revoke-current", Json(body)));
        Assert.Equal(0, denied.GetProperty("revoked").GetInt32());

        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var stillActive = await db.NotificationSubscriptions
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleAsync(s => s.Id == subscriptionId);
            Assert.Equal(ownerId, stillActive.UserId);
            Assert.Equal("Active", stillActive.Status);
        }

        var revoked = await ReadDataAsync(await owner.PostAsync(
            "/api/v1/notifications/subscriptions/revoke-current", Json(body)));
        Assert.Equal(1, revoked.GetProperty("revoked").GetInt32());
    }

    [SkippableFact]
    public async Task LogoutRevoke_PreventsAccountBFromReceivingAccountAPush()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var accountA = Guid.NewGuid();
        var clientA = Authed(factory, accountA);
        var endpoint = $"https://fcm.googleapis.com/wp/{Guid.NewGuid():N}";
        var (p256Dh, auth) = NotificationTestSupport.SubscriptionKeys();
        var subscription = await ReadDataAsync(await clientA.PostAsync(
            "/api/v1/notifications/subscriptions",
            Json(JsonSerializer.Serialize(new
            {
                deviceId = "shared-browser",
                channel = "WebPush",
                endpoint,
                keys = new { p256dh = p256Dh, auth }
            }))));
        var subscriptionId = subscription.GetProperty("id").GetGuid();

        await ReadDataAsync(await clientA.PostAsync(
            "/api/v1/notifications/test", Json("{}")));
        var revoke = await ReadDataAsync(await clientA.PostAsync(
            "/api/v1/notifications/subscriptions/revoke-current",
            Json(JsonSerializer.Serialize(new { deviceId = "shared-browser", endpoint }))));
        Assert.Equal(1, revoke.GetProperty("revoked").GetInt32());

        var accountB = Guid.NewGuid();
        var clientB = Authed(factory, accountB);
        Assert.Empty((await ReadDataAsync(
            await clientB.GetAsync("/api/v1/notifications/subscriptions"))).EnumerateArray());
        await ReadDataAsync(await clientB.PostAsync(
            "/api/v1/notifications/test", Json("{}")));

        var fake = new FakePushTransport();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var protector = factory.Services.GetRequiredService<ISecretProtector>();
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            var worker = NotificationTestSupport.NewWorker(
                db, fake, clock, protector: protector);
            await worker.RunOnceAsync(CancellationToken.None);
        }

        Assert.Equal(0, fake.Calls);
        await using (var db = NotificationTestSupport.NewDbContext(temp.ConnectionString))
        {
            Assert.Equal(
                "Revoked",
                (await db.NotificationSubscriptions
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .SingleAsync(s => s.Id == subscriptionId)).Status);
            Assert.False(await db.NotificationDeliveries
                .IgnoreQueryFilters()
                .AnyAsync(d => d.SubscriptionId == subscriptionId &&
                               d.Status == NotificationDeliveryStatuses.Pending));
        }
    }

    [SkippableFact]
    public async Task NewDeviceOverride_InheritsAccountLevelPushDisabled()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var client = Authed(factory, Guid.NewGuid());

        await ReadDataAsync(await client.PutAsync(
            "/api/v1/notifications/preferences",
            Json("""{"pushEnabled":false}""")));
        var inherited = await ReadDataAsync(await SendWithDeviceAsync(
            client,
            HttpMethod.Put,
            "/api/v1/notifications/preferences",
            "new-browser",
            """{"taskCompleted":false}"""));
        Assert.False(inherited.GetProperty("pushEnabled").GetBoolean());
        Assert.False(inherited.GetProperty("taskCompleted").GetBoolean());

        var optedIn = await ReadDataAsync(await SendWithDeviceAsync(
            client,
            HttpMethod.Put,
            "/api/v1/notifications/preferences",
            "new-browser",
            """{"pushEnabled":true}"""));
        Assert.True(optedIn.GetProperty("pushEnabled").GetBoolean());
    }

    [SkippableFact]
    public async Task ConcurrentPreferenceUpdates_KeepFirstWriteAndEveryDeviceOverride()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var client = Authed(factory, Guid.NewGuid());

        await ReadDataAsync(await client.PutAsync(
            "/api/v1/notifications/preferences",
            Json("""{"taskCompleted":false}""")));
        var initial = Enumerable.Range(0, 10).Select(index =>
            SendWithDeviceAsync(
                client,
                HttpMethod.Put,
                "/api/v1/notifications/preferences",
                $"browser-{index}",
                """{"calendarReminder":false}"""));
        var responses = await Task.WhenAll(initial);
        foreach (var response in responses)
        {
            var raw = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {raw}");
        }

        await using var db = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var preferences = await db.NotificationPreferences
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleAsync();
        Assert.False(preferences.TaskCompleted);
        using var document = JsonDocument.Parse(preferences.DeviceOverridesJson);
        for (var index = 0; index < 10; index++)
        {
            var name = $"browser-{index}";
            Assert.True(
                document.RootElement.TryGetProperty(name, out var device),
                $"device {name} override was lost");
            Assert.False(device.GetProperty("calendarReminder").GetBoolean());
        }
    }

    [SkippableFact]
    public async Task ConcurrentFirstPreferenceUpdates_CreateOneRowAndKeepEveryDeviceOverride()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var client = Authed(factory, Guid.NewGuid());

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 10).Select(index =>
                SendWithDeviceAsync(
                    client,
                    HttpMethod.Put,
                    "/api/v1/notifications/preferences",
                    $"first-browser-{index}",
                    """{"calendarReminder":false}""")));

        foreach (var response in responses)
        {
            var raw = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {raw}");
        }

        await using var db = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var preferences = await db.NotificationPreferences
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleAsync();
        using var document = JsonDocument.Parse(preferences.DeviceOverridesJson);
        for (var index = 0; index < 10; index++)
        {
            var deviceId = $"first-browser-{index}";
            Assert.True(
                document.RootElement.TryGetProperty(deviceId, out var device),
                $"device {deviceId} override was lost");
            Assert.False(device.GetProperty("calendarReminder").GetBoolean());
        }
    }

    [SkippableFact]
    public async Task InvalidSubscription_IsRejected_AndNotPersisted()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var client = Authed(factory, Guid.NewGuid());
        var (p256Dh, auth) = NotificationTestSupport.SubscriptionKeys();

        var invalid = await client.PostAsync(
            "/api/v1/notifications/subscriptions",
            Json(JsonSerializer.Serialize(new
            {
                deviceId = "browser-x",
                channel = "WebPush",
                endpoint = "https://127.0.0.1/push",
                keys = new { p256dh = p256Dh, auth }
            })));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(0, await CountSubscriptionsAsync(temp));
    }

    [SkippableFact]
    public async Task ConcurrentSubscriptionUpserts_ConvergeToOneRow()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var user = Guid.NewGuid();
        var first = Authed(factory, user);
        var second = Authed(factory, user);
        var endpoint = $"https://fcm.googleapis.com/wp/{Guid.NewGuid():N}";
        var (p256Dh, auth) = NotificationTestSupport.SubscriptionKeys();
        var body = JsonSerializer.Serialize(new
        {
            deviceId = "browser-concurrent",
            channel = "WebPush",
            endpoint,
            keys = new { p256dh = p256Dh, auth }
        });

        var responses = await Task.WhenAll(
            first.PostAsync("/api/v1/notifications/subscriptions", Json(body)),
            second.PostAsync("/api/v1/notifications/subscriptions", Json(body)));

        foreach (var response in responses)
        {
            var payload = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {payload}");
        }
        Assert.Equal(1, await CountSubscriptionsAsync(temp));
        var listed = await ReadDataAsync(
            await first.GetAsync("/api/v1/notifications/subscriptions"));
        Assert.Equal(1, listed.GetArrayLength());
    }

    [SkippableFact]
    public async Task ConcurrentCrossAccountSubscriptionUpserts_ReturnOneOwnerAndOne40906()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var ownerId = Guid.NewGuid();
        var strangerId = Guid.NewGuid();
        var owner = Authed(factory, ownerId);
        var stranger = Authed(factory, strangerId);
        var endpoint = $"https://fcm.googleapis.com/wp/{Guid.NewGuid():N}";
        var (ownerP256Dh, ownerAuth) = NotificationTestSupport.SubscriptionKeys();
        var (strangerP256Dh, strangerAuth) = NotificationTestSupport.SubscriptionKeys();
        var ownerBody = JsonSerializer.Serialize(new
        {
            deviceId = "owner-race-browser",
            channel = "WebPush",
            endpoint,
            keys = new { p256dh = ownerP256Dh, auth = ownerAuth }
        });
        var strangerBody = JsonSerializer.Serialize(new
        {
            deviceId = "stranger-race-browser",
            channel = "WebPush",
            endpoint,
            keys = new { p256dh = strangerP256Dh, auth = strangerAuth }
        });

        var responses = await Task.WhenAll(
            owner.PostAsync("/api/v1/notifications/subscriptions", Json(ownerBody)),
            stranger.PostAsync("/api/v1/notifications/subscriptions", Json(strangerBody)));
        var ownerResponse = responses[0];
        var strangerResponse = responses[1];
        Assert.NotEqual(ownerResponse.IsSuccessStatusCode, strangerResponse.IsSuccessStatusCode);

        var winnerId = ownerResponse.IsSuccessStatusCode ? ownerId : strangerId;
        var loserId = ownerResponse.IsSuccessStatusCode ? strangerId : ownerId;
        var loserResponse = ownerResponse.IsSuccessStatusCode ? strangerResponse : ownerResponse;
        Assert.Equal(HttpStatusCode.Conflict, loserResponse.StatusCode);
        var raw = await loserResponse.Content.ReadAsStringAsync();
        using (var document = JsonDocument.Parse(raw))
        {
            Assert.Equal(40906, document.RootElement.GetProperty("code").GetInt32());
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("data").ValueKind);
            Assert.DoesNotContain(
                "撤销后",
                document.RootElement.GetProperty("message").GetString(),
                StringComparison.Ordinal);
        }
        Assert.DoesNotContain(endpoint, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(ownerP256Dh, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(ownerAuth, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(strangerP256Dh, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(strangerAuth, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(ownerId.ToString("D"), raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(strangerId.ToString("D"), raw, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(1, await CountSubscriptionsAsync(temp));
        await using var db = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        var subscription = await db.NotificationSubscriptions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleAsync();
        Assert.Equal(winnerId, subscription.UserId);
        Assert.NotEqual(loserId, subscription.UserId);
        Assert.Equal("Active", subscription.Status);
    }

    [SkippableFact]
    public async Task RevokedEndpoint_RemainsOwned_AndOnlyOriginalAccountCanReactivate()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var ownerId = Guid.NewGuid();
        var owner = Authed(factory, ownerId);
        var endpoint = $"https://fcm.googleapis.com/wp/{Guid.NewGuid():N}";
        var (ownerP256Dh, ownerAuth) = NotificationTestSupport.SubscriptionKeys();
        var body = JsonSerializer.Serialize(new
        {
            deviceId = "revoked-owner-browser",
            channel = "WebPush",
            endpoint,
            keys = new { p256dh = ownerP256Dh, auth = ownerAuth }
        });
        var created = await ReadDataAsync(await owner.PostAsync(
            "/api/v1/notifications/subscriptions", Json(body)));
        var subscriptionId = created.GetProperty("id").GetGuid();
        var revoked = await ReadDataAsync(await owner.DeleteAsync(
            $"/api/v1/notifications/subscriptions/{subscriptionId}"));
        Assert.Equal("Revoked", revoked.GetProperty("status").GetString());

        var stranger = Authed(factory, Guid.NewGuid());
        var (strangerP256Dh, strangerAuth) = NotificationTestSupport.SubscriptionKeys();
        var conflict = await stranger.PostAsync(
            "/api/v1/notifications/subscriptions",
            Json(JsonSerializer.Serialize(new
            {
                deviceId = "revoked-stranger-browser",
                channel = "WebPush",
                endpoint,
                keys = new { p256dh = strangerP256Dh, auth = strangerAuth }
            })));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var raw = await conflict.Content.ReadAsStringAsync();
        using (var document = JsonDocument.Parse(raw))
        {
            Assert.Equal(40906, document.RootElement.GetProperty("code").GetInt32());
        }

        var reactivated = await ReadDataAsync(await owner.PostAsync(
            "/api/v1/notifications/subscriptions", Json(body)));
        Assert.Equal(subscriptionId, reactivated.GetProperty("id").GetGuid());
        Assert.Equal("Active", reactivated.GetProperty("status").GetString());
        Assert.Equal(1, await CountSubscriptionsAsync(temp));
    }

    [SkippableFact]
    public async Task TestNotification_AppearsInInAppList_CanBeRead_AndStreamsOverSse()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var client = Authed(factory, Guid.NewGuid());

        var test = await ReadDataAsync(await client.PostAsync(
            "/api/v1/notifications/test", Json("{}")));
        Assert.True(test.GetProperty("enqueued").GetBoolean());

        var list = await ReadDataAsync(await client.GetAsync("/api/v1/notifications"));
        Assert.Equal(1, list.GetProperty("unreadCount").GetInt32());
        var item = list.GetProperty("items")[0];
        Assert.Equal("notification.test", item.GetProperty("type").GetString());
        Assert.True(item.GetProperty("cursor").GetInt64() > 0);
        var id = item.GetProperty("id").GetGuid();

        await ReadDataAsync(await client.PostAsync(
            $"/api/v1/notifications/{id}/read", Json("{}")));
        list = await ReadDataAsync(await client.GetAsync("/api/v1/notifications"));
        Assert.Equal(0, list.GetProperty("unreadCount").GetInt32());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stream = await client.GetAsync(
            "/api/v1/notifications/stream?after=0",
            HttpCompletionOption.ResponseHeadersRead,
            cts.Token);
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
        Assert.StartsWith("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
        await using var body = await stream.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(body, Encoding.UTF8);
        var sawNotification = false;
        for (var line = 0; line < 40 && !sawNotification; line++)
        {
            var text = await reader.ReadLineAsync(cts.Token);
            if (text is null) break;
            if (text.Contains("\"type\":\"notification.test\"", StringComparison.Ordinal))
                sawNotification = true;
        }
        Assert.True(sawNotification, "SSE 未返回已入队的站内通知");
    }

    [SkippableFact]
    public async Task CompletedTaskThroughApi_EnqueuesInAppNotification()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var client = Authed(factory, Guid.NewGuid());

        var created = await client.PostAsync(
            "/api/v1/calendar/tasks",
            Json("""{"title":"API 完成任务","priority":1,"status":"COMPLETED"}"""));
        var raw = await created.Content.ReadAsStringAsync();
        Assert.True(created.IsSuccessStatusCode, $"{(int)created.StatusCode} {raw}");

        var list = await ReadDataAsync(await client.GetAsync("/api/v1/notifications"));
        Assert.Equal(1, list.GetProperty("unreadCount").GetInt32());
        var item = list.GetProperty("items")[0];
        Assert.Equal("calendar.task.completed", item.GetProperty("type").GetString());
        Assert.Equal("任务已完成：API 完成任务", item.GetProperty("title").GetString());
    }

    [SkippableFact]
    public async Task DispatcherServices_AreResolvableFromProductionRegistration()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        using var scope = factory.Services.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<NotificationEventScanner>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<NotificationDeliveryWorker>());
    }

    [SkippableFact]
    public async Task NotificationRoutes_RequireAuthentication()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var anonymous = factory.CreateClient();

        foreach (var path in new[]
                 {
                     "/api/v1/notifications",
                     "/api/v1/notifications/preferences",
                     "/api/v1/notifications/subscriptions",
                     "/api/v1/notifications/stream"
                 })
        {
            var response = await anonymous.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        var revoke = await anonymous.PostAsync(
            "/api/v1/notifications/subscriptions/revoke-current",
            Json("""{"deviceId":"browser-a"}"""));
        Assert.Equal(HttpStatusCode.Unauthorized, revoke.StatusCode);
        using var localPostAccepted = await anonymous.PostAsync(
            $"/api/v1/notifications/{Guid.NewGuid():D}/local-post-accepted", Json("{}"));
        Assert.Equal(HttpStatusCode.Unauthorized, localPostAccepted.StatusCode);
    }

    [SkippableFact]
    public async Task CrossUserReadAndDeliveryRetry_AreDeniedOrEmpty()
    {
        var (temp, factory) = await NewHostAsync();
        await using var _ = temp;
        using var __ = factory;
        var ownerId = Guid.NewGuid();
        var owner = Authed(factory, ownerId);
        var (ownerP256Dh, ownerAuth) = NotificationTestSupport.SubscriptionKeys();
        await ReadDataAsync(await owner.PostAsync(
            "/api/v1/notifications/subscriptions",
            Json(JsonSerializer.Serialize(new
            {
                deviceId = "browser-isolation",
                channel = "WebPush",
                endpoint = $"https://fcm.googleapis.com/wp/{Guid.NewGuid():N}",
                keys = new
                {
                    p256dh = ownerP256Dh,
                    auth = ownerAuth
                }
            }))));
        await ReadDataAsync(await owner.PostAsync("/api/v1/notifications/test", Json("{}")));

        using (var scope = factory.Services.CreateScope())
        {
            var worker = scope.ServiceProvider.GetRequiredService<NotificationDeliveryWorker>();
            await worker.FanoutOnceAsync(CancellationToken.None);
        }

        var ownerItems = await ReadDataAsync(await owner.GetAsync("/api/v1/notifications"));
        var notificationId = ownerItems.GetProperty("items")[0].GetProperty("id").GetGuid();
        var ownerDeliveries = await ReadDataAsync(
            await owner.GetAsync("/api/v1/notifications/deliveries"));
        var deliveryId = ownerDeliveries.GetProperty("items")[0].GetProperty("id").GetGuid();

        var stranger = Authed(factory, Guid.NewGuid());
        var strangerList = await ReadDataAsync(await stranger.GetAsync("/api/v1/notifications"));
        Assert.Equal(0, strangerList.GetProperty("items").GetArrayLength());
        Assert.Equal(0, strangerList.GetProperty("unreadCount").GetInt32());

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await stranger.PostAsync(
                $"/api/v1/notifications/{notificationId}/read", Json("{}"))).StatusCode);
        var strangerReadAll = await ReadDataAsync(
            await stranger.PostAsync("/api/v1/notifications/read-all", Json("{}")));
        Assert.Equal(0, strangerReadAll.GetProperty("updated").GetInt32());

        var strangerDeliveries = await ReadDataAsync(
            await stranger.GetAsync("/api/v1/notifications/deliveries"));
        Assert.Equal(0, strangerDeliveries.GetProperty("items").GetArrayLength());
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await stranger.PostAsync(
                $"/api/v1/notifications/deliveries/{deliveryId}/retry", Json("{}"))).StatusCode);
    }

    private static async Task<(TempMigrationDatabase Temp, WebApplicationFactory<Program> Factory)>
        NewHostAsync()
    {
        PimDbContext.RegisterModuleAssembly(
            typeof(Pim.Module.Calendar.Entities.ReminderEntity).Assembly);
        var temp = await TempMigrationDatabase.CreateAsync("test_notification_endpoints");
        await temp.MigrateAsync();
        var keys = TestVapidKeys();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("DisableHangfire", "true");
            builder.UseSetting("Database:Migrations:FailFast", "false");
            builder.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            builder.UseSetting("ConnectionStrings:DefaultConnection", temp.ConnectionString);
            builder.UseSetting(
                "DataProtection:KeysPath",
                Path.Combine(Path.GetTempPath(), $"pim-notification-dp-{Guid.NewGuid():N}"));
            builder.UseSetting("Notifications:Dispatcher:Enabled", "false");
            builder.UseSetting("Notifications:WebPush:PublicKey", keys.PublicKey);
            builder.UseSetting("Notifications:WebPush:PrivateKey", keys.PrivateKey);
            builder.UseSetting("Notifications:WebPush:Subject", "mailto:test@example.invalid");
            builder.UseSetting("Notifications:WebPush:AllowedEndpointHosts:0", "fcm.googleapis.com");
        });
        return (temp, factory);
    }

    private static async Task<Guid> EnqueueWithTwoDeviceDeliveriesAsync(
        TempMigrationDatabase temp,
        Guid userId,
        string firstDeviceId,
        string secondDeviceId,
        NotificationEventDraft draft)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var transport = new FakePushTransport();
        await using var db = NotificationTestSupport.NewDbContext(temp.ConnectionString);
        await NotificationTestSupport.SubscribeAsync(
            db, userId, transport, clock, deviceId: firstDeviceId);
        await NotificationTestSupport.SubscribeAsync(
            db, userId, transport, clock, deviceId: secondDeviceId);
        Assert.Equal(
            NotificationEnqueueOutcome.Enqueued,
            await NotificationTestSupport.NewWriter(db, clock).TryEnqueueAsync(
                userId, draft, CancellationToken.None));
        var notificationId = await db.NotificationEvents.IgnoreQueryFilters()
            .Where(item => item.UserId == userId)
            .OrderByDescending(item => item.Sequence)
            .Select(item => item.Id)
            .FirstAsync();
        await NotificationTestSupport.NewWorker(db, transport, clock)
            .FanoutOnceAsync(CancellationToken.None);
        Assert.Equal(2, await db.NotificationDeliveries.IgnoreQueryFilters()
            .CountAsync(delivery => delivery.EventId == notificationId));
        return notificationId;
    }

    private static HttpClient Authed(WebApplicationFactory<Program> factory, Guid userId)
    {
        var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<JwtService>()
            .GenerateAccessToken(userId, $"notify-{userId:N}"[..24], "user");
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string body) =>
        new(body, Encoding.UTF8, "application/json");

    private static async Task<HttpResponseMessage> SendWithDeviceAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string deviceId,
        string? json = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Pim-Device-Id", deviceId);
        if (json is not null) request.Content = Json(json);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {raw}");
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.GetProperty("data").Clone();
    }

    private static async Task<int> CountSubscriptionsAsync(TempMigrationDatabase temp)
    {
        await using var command = temp.Db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT count(*) FROM notification_subscriptions";
        if (command.Connection!.State != System.Data.ConnectionState.Open)
            await command.Connection.OpenAsync();
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static (string PublicKey, string PrivateKey) TestVapidKeys()
    {
        using var ecdsa = System.Security.Cryptography.ECDsa.Create(
            System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(true);
        var publicKey = new byte[65];
        publicKey[0] = 0x04;
        parameters.Q.X!.CopyTo(publicKey, 1);
        parameters.Q.Y!.CopyTo(publicKey, 33);
        return (NotificationTestSupport.Base64Url(publicKey),
            NotificationTestSupport.Base64Url(parameters.D!));
    }
}
