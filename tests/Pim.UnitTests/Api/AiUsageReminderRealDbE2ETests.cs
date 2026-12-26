using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// J09 focused evidence against the real Test host assembly, real HTTP pipeline, real JWT
/// and a disposable PostgreSQL database. The provider transport is a deterministic synthetic
/// HTTP handler: this proves product/host behaviour, not real third-party usage or billing.
/// </summary>
[Trait("DataSource", "RealDb")]
public sealed class AiUsageReminderRealDbE2ETests
{
    [SkippableFact]
    public async Task SyntheticUsageAndCost_CreateReminder_AndDoNotBlockTheNextProviderCall()
    {
        RealDbTestConnection.SkipIfUnavailable();
        var now = DateTimeOffset.UtcNow;
        await using var database = await TempMigrationDatabase.CreateAsync("test_j09_usage_reminder");
        await database.MigrateAsync();

        var provider = new SyntheticProvider();
        using var factory = CreateFactory(database.ConnectionString, now, provider);
        var adminId = await AuthRegistrationTestHost.SeedUserAsync(factory,
            "j09-admin-" + Guid.NewGuid().ToString("N"), "admin");
        var ordinaryId = await AuthRegistrationTestHost.SeedUserAsync(factory,
            "j09-user-" + Guid.NewGuid().ToString("N"), "user");
        var jwt = factory.Services.GetRequiredService<JwtService>();
        using var admin = Authed(factory, jwt.GenerateAccessToken(adminId, "j09-admin", "admin"));
        using var ordinary = Authed(factory, jwt.GenerateAccessToken(ordinaryId, "j09-user", "user"));

        var connection = await Data<AiProviderConnectionDto>(await admin.PostAsJsonAsync(
            "/api/v1/ai/connections", new SaveAiProviderConnectionRequest("J09 合成连接")));
        Assert.False(connection.Limit.Enabled);
        Assert.Equal(AiUsageCostBases.Default, connection.Limit.CostBasis);
        var rule = await Data<AiUsageLimitRuleDto>(await admin.PutAsJsonAsync(
            $"/api/v1/ai/connections/{connection.Id}/usage-limit",
            new SaveAiUsageLimitRuleRequest(connection.Limit.Revision, true, AiUsageLimitPeriods.Month,
                80, 100, 8m, "CNY", "Asia/Shanghai", AiUsageCostBases.ProviderActual)));
        Assert.Equal(AiUsageCostBases.ProviderActual, rule.CostBasis);

        await SeedSyntheticUsageAsync(factory, connection.Id, adminId, now);

        var usage = await Data<AiUsageLimitUsageDto>(await admin.GetAsync(
            $"/api/v1/ai/connections/{connection.Id}/usage?period=month"));
        Assert.Equal(AiUsageCostBases.ProviderActual, usage.CostBasis);
        Assert.Equal(150, usage.TotalTokens);
        Assert.Equal(1, usage.TokenUnknownRequestCount);
        Assert.Equal(6.5m, usage.EstimatedCost);
        Assert.Equal(1, usage.CostUnknownRequestCount);
        Assert.Equal(1, usage.CostExcludedRequestCount);
        Assert.Equal(AiUsageLimitStatuses.Reached, usage.TokenStatus);
        Assert.Equal(AiUsageLimitStatuses.Warning, usage.CostStatus);
        Assert.Equal(AiUsageLimitStatuses.Reached, usage.Status);

        var reminders = await Data<List<AiUsageReminderDto>>(await admin.GetAsync(
            $"/api/v1/ai/usage-reminders?connectionId={connection.Id}&limit=50"));
        var reminder = Assert.Single(reminders);
        Assert.Equal(AiUsageLimitLevels.Reached, reminder.Level);
        Assert.Contains("tokens", reminder.Metrics);
        Assert.DoesNotContain("cost-CNY", reminder.Metrics); // A warning is not a reached metric.
        Assert.False(reminder.Read);
        Assert.True(await Data<bool>(await admin.PostAsJsonAsync(
            $"/api/v1/ai/usage-reminders/{reminder.Id}/read", new { })));
        var readBack = Assert.Single(await Data<List<AiUsageReminderDto>>(await admin.GetAsync(
            $"/api/v1/ai/usage-reminders?connectionId={connection.Id}&limit=50")));
        Assert.True(readBack.Read);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await ordinary.GetAsync($"/api/v1/ai/connections/{connection.Id}/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await ordinary.GetAsync($"/api/v1/ai/usage-reminders?connectionId={connection.Id}")).StatusCode);

        var model = await Data<AiModelDto>(await admin.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("J09 合成模型", "https://synthetic.j09/v1", "synthetic-model",
                true, [AiModelCapability.Text], 30, 64, "synthetic-api-key",
                ProviderConnectionId: connection.Id)));
        var pricingPath = $"/api/v1/ai/models/{model.Id}/pricing";
        var empty = await Data<AiModelPricingDto>(await admin.GetAsync(pricingPath));
        Assert.Null(empty.Standard);
        Assert.Null(empty.Batch);
        var rate = new AiPriceRateDto("cny", AiPricingUnits.Tokens, 2m, 6m, true, .5m);
        var save = new SaveAiModelPricingRequest(empty.Revision, model.Revision, rate, null);
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.GetAsync(pricingPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.PutAsJsonAsync(pricingPath, save)).StatusCode);
        var pricing = await Data<AiModelPricingDto>(await admin.PutAsJsonAsync(pricingPath, save));
        Assert.Equal("CNY", pricing.Standard!.Currency);
        Assert.Equal(pricing, await Data<AiModelPricingDto>(await admin.GetAsync(pricingPath)));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync(pricingPath, save)).StatusCode);
        var settings = await Data<AiModelSettingsDto>(await admin.GetAsync("/api/v1/ai/model-settings"));
        await Data<AiModelSettingsDto>(await admin.PutAsJsonAsync("/api/v1/ai/model-settings",
            new SaveAiModelSettingsRequest(settings.Revision, true, model.Id, null, null)));

        // The rule is already at the reached threshold. The next provider-backed task
        // must still execute and complete.
        var request = new AiTextCallRequest(Guid.NewGuid(), adminId, "J09 合成输入");
        var first = await Data<AiTextCallResultDto>(await admin.PostAsJsonAsync(
            "/api/v1/ai/text-calls", request));
        Assert.Equal(AiRequestStatus.Succeeded, first.Status);
        Assert.Equal("J09 合成回执", first.ResponseText);
        Assert.Equal(1, provider.Calls);
        var updated = await Data<AiModelPricingDto>(await admin.PutAsJsonAsync(pricingPath,
            save with { ExpectedRevision = pricing.Revision, Standard = rate with { InputPerMillion = 4m } }));
        Assert.NotEqual(pricing.Revision, updated.Revision);
        var models = await Data<AiModelDto[]>(await admin.GetAsync("/api/v1/ai/models"));
        Assert.Equal(model.Revision, Assert.Single(models, x => x.Id == model.Id).Revision);

        var replay = await Data<AiTextCallResultDto>(await admin.PostAsJsonAsync(
            "/api/v1/ai/text-calls", request));
        Assert.True(replay.Replayed);
        Assert.Equal(first.LogId, replay.LogId);
        Assert.Equal(1, provider.Calls);

        var next = await Data<AiTextCallResultDto>(await admin.PostAsJsonAsync(
            "/api/v1/ai/text-calls", new AiTextCallRequest(Guid.NewGuid(), adminId, "J09 下一条合成输入")));
        Assert.Equal(AiRequestStatus.Succeeded, next.Status);
        Assert.Equal(2, provider.Calls);

        var after = Assert.Single(await Data<List<AiUsageReminderDto>>(await admin.GetAsync(
            $"/api/v1/ai/usage-reminders?connectionId={connection.Id}&limit=50")));
        Assert.True(after.Read);
        Assert.Equal(164, after.Snapshot.TotalTokens);
        Assert.Contains("cost-CNY", after.Metrics);

        // The notification link resolves a persisted event even after the current rule changes.
        await Data<AiUsageLimitRuleDto>(await admin.PutAsJsonAsync(
            $"/api/v1/ai/connections/{connection.Id}/usage-limit",
            new SaveAiUsageLimitRuleRequest(rule.Revision, false, "day", 90, null, 10m, "USD", "UTC")));
        var scope = $"period={reminder.Period}&cycleKey={reminder.CycleKey}&reminderId={reminder.Id}";
        var usagePath = $"/api/v1/ai/connections/{connection.Id}/usage";
        var original = await Data<AiUsageLimitUsageDto>(await admin.GetAsync($"{usagePath}?{scope}"));
        Assert.Equal("Asia/Shanghai", original.TimeZoneId);
        Assert.Equal("month", original.Period);
        Assert.Equal(9m, original.EstimatedCost);
        Assert.Equal(AiUsageCostBases.ProviderActual, original.CostBasis);
        Assert.Contains(original.CostTotals, x => x is { Basis: "provider_estimate", Currency: "USD", Amount: 4m });
        Assert.Contains(original.CostTotals, x => x is { Basis: "configured_estimate", Currency: "CNY", Amount: .000067m });
        var detailPath = $"{usagePath}-requests?{scope}";
        var page = await Data<AiUsageRequestPageDto>(await admin.GetAsync(detailPath));
        var oldPrice = Assert.Single(page.Items, x => x.LogId == first.LogId);
        var newPrice = Assert.Single(page.Items, x => x.LogId == next.LogId);
        Assert.Equal(pricing.Revision, oldPrice.PricingRevision);
        Assert.Equal(.0000325m, oldPrice.ConfiguredEstimate!.Amount);
        Assert.Equal(.0000345m, newPrice.ConfiguredEstimate!.Amount);
        Assert.Equal(1.25m, oldPrice.ProviderActual!.Amount);
        Assert.Equal(2m, oldPrice.ProviderEstimate!.Amount);
        Assert.Equal(7, page.TotalCount);
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.GetAsync(detailPath)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(
            $"{usagePath}-requests?period=day&cycleKey=2026-11-24&reminderId={reminder.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(
            $"{usagePath}?reminderId={Guid.NewGuid()}")).StatusCode);
        var other = await Data<AiProviderConnectionDto>(await admin.PostAsJsonAsync(
            "/api/v1/ai/connections", new SaveAiProviderConnectionRequest("J09 另一连接")));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(
            $"/api/v1/ai/connections/{other.Id}/usage-requests?{scope}")).StatusCode);
    }

    private static WebApplicationFactory<Program> CreateFactory(string connectionString,
        DateTimeOffset now, SyntheticProvider provider)
    {
        var root = Path.Combine(Path.GetTempPath(), "pim-j09-e2e", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("DisableHangfire", "true");
            builder.UseSetting("Database:Migrations:FailFast", "false");
            builder.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            builder.UseSetting("ConnectionStrings:DefaultConnection", connectionString);
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(root, "keys"));
            builder.UseSetting("ManagedStorage:Root", Path.Combine(root, "storage"));
            builder.UseSetting("NativeNotes:StorageRoot", Path.Combine(root, "native-notes"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(now));
                services.AddHttpClient(AiProfileChatClientFactory.ClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => provider);
            });
        });
    }

    private static HttpClient Authed(WebApplicationFactory<Program> factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task SeedSyntheticUsageAsync(WebApplicationFactory<Program> factory,
        Guid connectionId, Guid adminId, DateTimeOffset now)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var at = now;
        db.AiRequestLogs.AddRange(
            Log(connectionId, adminId, at, 100, 6.5m, "CNY", true, 6.5m),
            Log(connectionId, adminId, at, 20, 0m, "CNY", true, 0m),
            Log(connectionId, adminId, at, null, null, null, true),
            Log(connectionId, adminId, at, 30, 9m, "USD", true, 9m),
            Log(connectionId, adminId, at, 7, 100m, "CNY", false, 100m));
        await db.SaveChangesAsync();
    }

    private static AiRequestLogEntity Log(Guid connectionId, Guid userId, DateTimeOffset at,
        int? tokens, decimal? cost, string? currency, bool providerAttempted, decimal? actual = null)
    {
        var metadata = new Dictionary<string, object?>
        {
            ["providerAttempted"] = providerAttempted
        };
        if (actual is { } amount)
            metadata["costActual"] = new
            {
                amount,
                currency = currency ?? "CNY",
                source = AiUsageCostBases.ProviderActual
            };
        return new AiRequestLogEntity
        {
            UserId = userId,
            Module = "system",
            Purpose = "ai.text-call",
            SourceObjectType = "ai-model",
            SourceObjectId = "j09-synthetic",
            Provider = "openai-compatible",
            Model = "synthetic-model",
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = "succeeded",
            StartedAt = at,
            InitiatedAt = at,
            FinishedAt = at.AddSeconds(1),
            TotalTokens = tokens,
            EstimatedCost = cost,
            Currency = cost is null ? null : currency,
            ProviderConnectionId = connectionId,
            MetadataJson = JsonSerializer.Serialize(metadata)
        };
    }

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var envelope = await response.Content.ReadFromJsonAsync<ApiResponse<T>>();
        Assert.NotNull(envelope);
        return envelope!.Data!;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class SyntheticProvider : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            var body = JsonSerializer.Serialize(new
            {
                id = "chatcmpl-j09-synthetic",
                @object = "chat.completion",
                created = 1790000000,
                model = "synthetic-model",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        finish_reason = "stop",
                        message = new { role = "assistant", content = "J09 合成回执" }
                    }
                },
                usage = new
                {
                    prompt_tokens = 2, completion_tokens = 5, total_tokens = 7,
                    prompt_tokens_details = new { cached_tokens = 1 },
                    actual_cost = new { amount = 1.25m, currency = "CNY" },
                    estimated_cost = new { amount = 2m, currency = "USD" }
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
