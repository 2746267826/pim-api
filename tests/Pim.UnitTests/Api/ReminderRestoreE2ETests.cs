using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Module.Calendar.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Api;

[Trait("DataSource", "RealDb")]
public sealed partial class ReminderRestoreE2ETests(ITestOutputHelper output)
{
    private const string Route = "/api/v1/calendar/reminders";
    private const string OwnerName = "l06-owner";

    [SkippableFact]
    public async Task DismissedLegacyReminderRestoresInPlaceAcrossLoginsAndAccounts()
    {
        PimDbContext.RegisterModuleAssembly(typeof(ReminderEntity).Assembly);
        await using var temp = await TempMigrationDatabase.CreateAsync("test_l06_restore");
        await temp.MigrateToAsync("20261202090000_AddFirstAdminBootstrapToken");
        var owner = new UserEntity
        {
            Username = OwnerName, Email = "l06-owner@example.invalid",
            PasswordHash = PasswordHasher.Hash(AuthRegistrationTestHost.DefaultPassword)
        };
        temp.Db.Users.Add(owner);
        await temp.Db.SaveChangesAsync();
        var id = Guid.NewGuid();
        var sibling = Guid.NewGuid();
        var scheduled = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddHours(-3);
        // These rows predate the restore migration, including its new delivery eligibility.
        foreach (var key in new[] { id, sibling })
        {
            await temp.Db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO reminders
                    (id, user_id, related_object_type, related_object_id, title, body, trigger_reason,
                     risk_level, scheduled_at, status, updated_at)
                VALUES ({key}, {owner.Id}, 'task', {Guid.NewGuid()}, 'L06', '', '', 'L1LowRiskAction',
                        {scheduled}, 'Dismissed', now())
                """);
        }

        using var host = Host(temp);
        using var first = await LoginAsync(host, OwnerName);
        using var second = await LoginAsync(host, OwnerName);
        var otherSession = await AuthRegistrationTestHost.SeedAndLoginAsync(host, "l06-other");
        using var other = AuthRegistrationTestHost.Authed(host, otherSession.AccessToken);
        var path = $"{Route}/{id}/restore";
        var before = await FindAsync(first, id);
        Assert.Equal("Dismissed", before.GetProperty("status").GetString());
        Assert.Equal(scheduled, before.GetProperty("scheduledAt").GetDateTimeOffset());
        var initialLog = await DeliveriesAsync(first, id);
        using var restore = await first.PostAsync(path, null);
        await ObserveAsync(new { name = "legacy-restore", account = owner.Id, id, scheduled,
            before = "Dismissed", http = (int)restore.StatusCode, initialLog = initialLog.Length });
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        AssertReminder(await DataAsync(restore), id, scheduled, "Open", true);

        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(path, null)).StatusCode);
        using var denied = await other.PostAsync($"{Route}/{sibling}/restore", null);
        using var nonexistent = await other.PostAsync($"{Route}/{Guid.NewGuid()}/restore", null);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Equal(nonexistent.StatusCode, denied.StatusCode);
        Assert.Equal((await AuthRegistrationTestHost.ReadErrorAsync(nonexistent)).Code,
            (await AuthRegistrationTestHost.ReadErrorAsync(denied)).Code);
        Assert.Empty((await DataAsync(await other.GetAsync(Route))).EnumerateArray());

        foreach (var repeated in await Task.WhenAll(first.PostAsync(path, null), second.PostAsync(path, null)))
        {
            AssertReminder(await DataAsync(repeated), id, scheduled, "Open", true);
            repeated.Dispose();
        }
        using var relogged = await LoginAsync(host, OwnerName);
        foreach (var client in new[] { first, second, relogged })
        {
            AssertReminder(await FindAsync(client, id), id, scheduled, "Open", true);
            AssertReminder(await FindAsync(client, sibling), sibling, scheduled, "Dismissed", false);
        }
        var stored = await temp.Db.Set<ReminderEntity>().AsNoTracking()
            .SingleAsync(x => x.UserId == owner.Id && x.Id == id);
        Assert.Equal(scheduled, stored.ScheduledAt);
        Assert.Equal("Open", stored.Status);
        Assert.Empty(await DeliveriesAsync(second, id));
        Assert.Empty(await temp.Db.Set<ReminderDeliveryEntity>()
            .Where(x => x.UserId == owner.Id && x.ReminderId == id).ToArrayAsync());
        await ObserveAsync(new { name = "legacy-readback", account = owner.Id, id, scheduled,
            sessions = 3, copiesPerList = 1, stored.Status, isMissed = true, deliveries = 0,
            sibling, siblingStatus = "Dismissed", foreignHttp = (int)denied.StatusCode });
    }

    private static WebApplicationFactory<Program> Host(TempMigrationDatabase temp,
        bool enableJobs = false, TimeProvider? clock = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("ConnectionStrings:DefaultConnection", temp.ConnectionString);
            builder.UseSetting("DisableHangfire", (!enableJobs).ToString());
            builder.UseSetting("Auth:Setup:LogBootstrapToken", "false");
            builder.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            var root = Path.Combine(Path.GetTempPath(), $"pim-l06-{Guid.NewGuid():N}");
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(root, "keys"));
            builder.UseSetting("NativeNotes:StorageRoot", Path.Combine(root, "notes"));
            builder.UseSetting("ManagedStorage:Root", Path.Combine(root, "storage"));
            if (clock is not null)
                builder.ConfigureServices(services => services.AddSingleton(clock));
        });

    private static async Task<HttpClient> LoginAsync(WebApplicationFactory<Program> host, string username)
    {
        var session = await AuthRegistrationTestHost.LoginOkAsync(host, username);
        return AuthRegistrationTestHost.Authed(host, session.AccessToken);
    }

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var root = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, root.GetProperty("code").GetInt32());
        return root.GetProperty("data");
    }

    private static async Task<JsonElement> FindAsync(HttpClient client, Guid id) =>
        Assert.Single((await DataAsync(await client.GetAsync(Route))).EnumerateArray(),
            x => x.GetProperty("id").GetGuid() == id);

    private static async Task<JsonElement[]> DeliveriesAsync(HttpClient client, Guid id) =>
        (await DataAsync(await client.GetAsync($"{Route}/delivery-log"))).EnumerateArray()
            .Where(x => x.GetProperty("reminderId").GetGuid() == id).ToArray();

    private static void AssertReminder(JsonElement row, Guid id, DateTimeOffset scheduled,
        string status, bool isMissed)
    {
        Assert.Equal(id, row.GetProperty("id").GetGuid());
        Assert.Equal(scheduled, row.GetProperty("scheduledAt").GetDateTimeOffset());
        Assert.Equal(status, row.GetProperty("status").GetString());
        Assert.Equal(isMissed, row.GetProperty("isMissed").GetBoolean());
    }

    private async Task ObserveAsync(object observation)
    {
        var line = JsonSerializer.Serialize(observation);
        output.WriteLine(line);
        if (Environment.GetEnvironmentVariable("PIM_L06_EVIDENCE") is { Length: > 0 } path)
            await File.AppendAllTextAsync(path, line + Environment.NewLine);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
            await File.AppendAllTextAsync(summary, $"\nL06 `{line}`\n");
    }
}
