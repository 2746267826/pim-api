using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Hangfire;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Api;

// Hangfire's host initialization also sets process-wide JobStorage.Current.
[CollectionDefinition("L06 reminder scheduler", DisableParallelization = true)]
public sealed class ReminderSchedulerCollection { }

[Collection("L06 reminder scheduler")]
public sealed partial class ReminderRestoreE2ETests
{
    private const string RecurringId = "calendar-restored-reminders";

    [SkippableFact]
    public async Task MissedRestoreNeverQueuesAndFutureSchedulesPublishOnce()
    {
        PimDbContext.RegisterModuleAssembly(typeof(ReminderEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("test_l06_delivery");
        await temp.MigrateAsync();
        var wallClock = Environment.GetEnvironmentVariable("PIM_L06_WALL_CLOCK") == "true";
        var manual = new BusinessClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var clock = wallClock ? TimeProvider.System : manual;
        using var host = Host(temp, enableJobs: true, clock);
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(host, OwnerName);
        using var first = AuthRegistrationTestHost.Authed(host, owner.AccessToken);
        using var second = await LoginAsync(host, OwnerName);
        var storage = host.Services.GetRequiredService<JobStorage>();
        var manager = Assert.IsAssignableFrom<IRecurringJobManagerV2>(
            host.Services.GetRequiredService<IRecurringJobManager>());
        using (var jobs = storage.GetConnection())
            Assert.Equal("* * * * *", Assert.Single(jobs.GetRecurringJobs(), x => x.Id == RecurringId).Cron);

        var original = WholeSecond(clock.GetUtcNow()).AddHours(-3);
        var id = await CreateDismissedAsync(first, original);
        var restored = await DataAsync(await first.PostAsync($"{Route}/{id}/restore", null));
        AssertReminder(restored, id, original, "Open", true);
        AssertReminder(await FindAsync(second, id), id, original, "Open", true);
        AssertReminder(await FindAsync(first, id), id, original, "Open", true);
        AssertReminder(await DataAsync(await second.PostAsync($"{Route}/{id}/restore", null)),
            id, original, "Open", true);
        Assert.Empty(await DeliveriesAsync(second, id));
        var start = clock.GetUtcNow();
        var wallStart = DateTimeOffset.UtcNow;
        var observation = Stopwatch.StartNew();
        var end = start.AddHours(3);
        var futureDue = WholeSecond(start).AddMinutes(2);
        var futureId = await CreateDismissedAsync(first, futureDue);
        AssertReminder(await DataAsync(await second.PostAsync($"{Route}/{futureId}/restore", null)),
            futureId, futureDue, "Open", false);
        Assert.Empty(await DeliveriesAsync(first, futureId));
        var dismissedId = await CreateDismissedAsync(first, futureDue);
        AssertReminder(await DataAsync(await first.PostAsync($"{Route}/{dismissedId}/restore", null)),
            dismissedId, futureDue, "Open", false);
        AssertReminder(await DataAsync(await second.PostAsync($"{Route}/{dismissedId}/dismiss", null)),
            dismissedId, futureDue, "Dismissed", false);
        var ordinaryId = await CreateAsync(first, original);
        var before = await ObserveMissedAsync(temp, owner.UserId, id, original);
        await ObserveAsync(new { name = "window-start", clock = wallClock ? "system-utc" : "controlled-utc",
            start, end, wallStart, account = owner.UserId, id, original, futureId, futureDue, dismissedId, ordinaryId, before });

        if (wallClock)
        {
            // Let Hangfire's own minutely timer and PostgreSQL workers run throughout.
            // A stalled scheduler must fail even if the delivery log is still empty.
            var lastProgress = Stopwatch.StartNew();
            var rounds = before.Rounds;
            while (clock.GetUtcNow() < end)
            {
                var remaining = end - clock.GetUtcNow();
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining < TimeSpan.FromMinutes(1) ? remaining : TimeSpan.FromMinutes(1));
                var sample = await ObserveMissedAsync(temp, owner.UserId, id, original);
                if (sample.Rounds > rounds) lastProgress.Restart();
                Assert.True(lastProgress.Elapsed < TimeSpan.FromMinutes(3), "No successful minutely dispatch for three minutes");
                rounds = sample.Rounds;
                await ObserveAsync(new { name = "minute", at = clock.GetUtcNow(), id, sample });
            }
        }
        else
        {
            // The actual registered job is enqueued, claimed and run by Hangfire at each
            // business-clock checkpoint. Hangfire's storage and worker keep their real clocks.
            foreach (var minute in new[] { 0, 1, 2, 3, 60, 120, 180 })
            {
                manual.Set(start.AddMinutes(minute));
                var job = await RunRoundAsync(storage, manager);
                var sample = await ObserveMissedAsync(temp, owner.UserId, id, original);
                var positive = await DeliveriesAsync(second, futureId);
                Assert.Equal(minute < 2 ? 0 : 1, positive.Length);
                await ObserveAsync(new { name = "clock-checkpoint", at = clock.GetUtcNow(), id, minute, job, sample });
            }
        }

        var after = await ObserveMissedAsync(temp, owner.UserId, id, original);
        Assert.True(after.Rounds > before.Rounds);
        // Only the pending future restore is due. The re-dismissed and ordinary rows stay ineligible.
        Assert.Equal(1, after.Processed - before.Processed);
        if (wallClock)
        {
            Assert.True(observation.Elapsed >= TimeSpan.FromHours(3));
            Assert.True(after.Rounds - before.Rounds >= 175, "Expected minutely processing throughout the window");
        }
        using var relogged = await LoginAsync(host, OwnerName);
        using var otherLogin = await LoginAsync(host, OwnerName);
        AssertReminder(await FindAsync(relogged, id), id, original, "Open", true);
        AssertReminder(await FindAsync(otherLogin, id), id, original, "Open", true);
        Assert.Empty(await DeliveriesAsync(relogged, id));
        AssertReminder(await FindAsync(relogged, dismissedId), dismissedId, futureDue, "Dismissed", false);
        AssertReminder(await FindAsync(relogged, ordinaryId), ordinaryId, original, "Open", false);
        Assert.Empty(await DeliveriesAsync(relogged, dismissedId));
        Assert.Empty(await DeliveriesAsync(relogged, ordinaryId));
        var futureDelivery = await AssertPublishedOnceAsync(temp, otherLogin, owner.UserId, futureId, futureDue);
        await ObserveAsync(new { name = "window-end", account = owner.UserId, id, original, start,
            end = clock.GetUtcNow(), wallStart, wallEnd = DateTimeOffset.UtcNow,
            elapsed = observation.Elapsed, rounds = after.Rounds - before.Rounds, after,
            futureId, futureDue, futureDelivery, dismissedId, ordinaryId });

        // The published snooze route still accepts a past time. That edit and a stale
        // restore request must preserve the missed flag on a Snoozed row.
        var adjustedPast = original.AddMinutes(15);
        AssertReminder(await SnoozeAsync(relogged, id, adjustedPast), id, adjustedPast, "Snoozed", true);
        AssertReminder(await FindAsync(otherLogin, id), id, adjustedPast, "Snoozed", true);
        AssertReminder(await DataAsync(await otherLogin.PostAsync($"{Route}/{id}/restore", null)),
            id, adjustedPast, "Snoozed", true);
        var newDue = WholeSecond(clock.GetUtcNow()).AddMinutes(1);
        AssertReminder(await SnoozeAsync(relogged, id, newDue), id, newDue, "Snoozed", false);
        AssertReminder(await FindAsync(otherLogin, id), id, newDue, "Snoozed", false);
        Assert.Empty(await DeliveriesAsync(otherLogin, id));
        if (wallClock)
        {
            var remaining = newDue - clock.GetUtcNow();
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
        }
        else manual.Set(newDue);
        // Competing workers plus a replay must publish only once for this schedule.
        var jobsAtDue = await Task.WhenAll(RunRoundAsync(storage, manager), RunRoundAsync(storage, manager));
        await RunRoundAsync(storage, manager);
        var delivery = await AssertPublishedOnceAsync(temp, relogged, owner.UserId, id, newDue);
        Assert.Equal(futureDelivery, await AssertPublishedOnceAsync(temp, relogged, owner.UserId, futureId, futureDue));
        await ObserveAsync(new { name = "rescheduled", account = owner.UserId, id, original, newDue, delivery,
            jobsAtDue, futureId, futureDelivery });
    }

    private static DateTimeOffset WholeSecond(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeSeconds(value.ToUnixTimeSeconds());

    private static async Task<Guid> CreateDismissedAsync(HttpClient client, DateTimeOffset scheduled)
    {
        var id = await CreateAsync(client, scheduled);
        AssertReminder(await DataAsync(await client.PostAsync($"{Route}/{id}/dismiss", null)),
            id, scheduled, "Dismissed", false);
        return id;
    }

    private static async Task<Guid> CreateAsync(HttpClient client, DateTimeOffset scheduled)
    {
        var row = await DataAsync(await client.PostAsJsonAsync(Route, new
        {
            relatedObjectType = "task", relatedObjectId = Guid.NewGuid(), title = "L06 delivery",
            scheduledAt = scheduled, channels = new[] { "AndroidNotification" }
        }));
        return row.GetProperty("id").GetGuid();
    }

    private static Task<JsonElement> SnoozeAsync(HttpClient client, Guid id, DateTimeOffset scheduled) =>
        ReadSnoozedAsync(client.PostAsync($"{Route}/{id}/snooze?scheduledAt={Uri.EscapeDataString(scheduled.ToString("O"))}", null));

    private static async Task<JsonElement> ReadSnoozedAsync(Task<HttpResponseMessage> response) =>
        await DataAsync(await response);

    private static async Task<string> RunRoundAsync(JobStorage storage, IRecurringJobManagerV2 manager)
    {
        var id = manager.TriggerJob(RecurringId);
        Assert.False(string.IsNullOrEmpty(id));
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromMinutes(2))
        {
            using var connection = storage.GetConnection();
            var state = connection.GetStateData(id)?.Name;
            if (state == "Succeeded") return id;
            Assert.NotEqual("Failed", state);
            await Task.Delay(150);
        }
        throw new TimeoutException($"Hangfire job {id} did not succeed");
    }

    private sealed record QueueSample(string State, long Deliveries, long ReminderJobs, long Rounds, long Processed);

    private static async Task<QueueSample> ObserveMissedAsync(TempMigrationDatabase temp, Guid owner,
        Guid id, DateTimeOffset original)
    {
        await using var connection = new NpgsqlConnection(temp.ConnectionString);
        await connection.OpenAsync();
        // Include the full job and delivery histories, independent of the HTTP last-100 window.
        await using var cmd = new NpgsqlCommand("""
            SELECT r.restore_delivery_state, r.status, r.scheduled_at,
                (SELECT count(*) FROM reminder_deliveries d WHERE d.reminder_id=r.id AND d.user_id=r.user_id),
                (SELECT count(*) FROM hangfire.job j WHERE strpos(j.arguments::text,r.id::text)>0),
                (SELECT count(*) FROM hangfire.job j WHERE j.statename='Succeeded'
                    AND j.invocationdata->>'Type' LIKE 'Pim.Module.Calendar.Services.RestoredReminderDeliveryJob,%'),
                (SELECT coalesce(sum((s.data->>'Result')::integer),0) FROM hangfire.job j
                    JOIN hangfire.state s ON j.stateid=s.id WHERE s.name='Succeeded'
                    AND j.invocationdata->>'Type' LIKE 'Pim.Module.Calendar.Services.RestoredReminderDeliveryJob,%')
            FROM reminders r WHERE r.id=@id AND r.user_id=@owner
            """, connection);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("owner", owner);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Open", reader.GetString(1));
        Assert.Equal(original.UtcDateTime, reader.GetDateTime(2));
        var sample = new QueueSample(reader.GetString(0), reader.GetInt64(3), reader.GetInt64(4),
            reader.GetInt64(5), reader.GetInt64(6));
        Assert.Equal("Missed", sample.State);
        Assert.Equal(0, sample.Deliveries);
        Assert.Equal(0, sample.ReminderJobs);
        Assert.False(await reader.ReadAsync());
        return sample;
    }

    private static async Task<Guid> AssertPublishedOnceAsync(TempMigrationDatabase temp, HttpClient client,
        Guid owner, Guid id, DateTimeOffset due)
    {
        var row = Assert.Single(await DeliveriesAsync(client, id));
        var receipt = row.GetProperty("id").GetGuid();
        Assert.Equal("Created", row.GetProperty("status").GetString());
        Assert.Equal("AndroidNotification", row.GetProperty("channel").GetString());
        Assert.True(row.GetProperty("createdAt").GetDateTimeOffset() >= due);
        using var payload = JsonDocument.Parse(row.GetProperty("payloadJson").GetString()!);
        Assert.Equal(id, payload.RootElement.GetProperty("reminderId").GetGuid());
        var stored = await temp.Db.Set<ReminderDeliveryEntity>().AsNoTracking()
            .SingleAsync(d => d.UserId == owner && d.ReminderId == id);
        Assert.Equal(receipt, stored.Id);
        return receipt;
    }

    private sealed class BusinessClock(DateTimeOffset start) : TimeProvider
    {
        private long _utcTicks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        public void Set(DateTimeOffset value) => Interlocked.Exchange(ref _utcTicks, value.UtcTicks);
    }
}
