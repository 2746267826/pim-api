using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Ai;

public sealed class J09UsageReminderFixture : IAsyncLifetime
{
    private const string Api = "/api/v1/ai";
    private readonly AiAsrEndpointFixture _host = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ManualDispatcher _dispatcher = new();
    private readonly DateTimeOffset _asOf = DateTimeOffset.UtcNow;
    private HttpClient _client = null!;
    private Guid _owner;

    public J09UsageReminderFixture()
    {
        _factory = _host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(new FixedClock(_asOf));
            services.AddSingleton<IAsrJobDispatcher>(_dispatcher);
            services.AddHttpClient(AiProfileChatClientFactory.ClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new SyntheticAsrProvider());
        }));
    }

    public async Task InitializeAsync()
    {
        var admin = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "j09-admin", "admin");
        _owner = admin.UserId;
        _client = AuthRegistrationTestHost.Authed(_factory, admin.AccessToken);
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        await _factory.DisposeAsync();
        _host.Dispose();
    }

    public async Task<AiUsageLimitRuleDto> CreateRuleAsync()
    {
        var connection = await Read<AiProviderConnectionDto>(_client.PostAsJsonAsync(
            $"{Api}/connections", new SaveAiProviderConnectionRequest($"J09-{Guid.NewGuid():N}")));
        return await SaveRuleAsync(connection.Limit, "CNY");
    }

    public Task<AiUsageLimitRuleDto> SaveRuleAsync(AiUsageLimitRuleDto rule, string currency) =>
        Read<AiUsageLimitRuleDto>(_client.PutAsJsonAsync($"{Api}/connections/{rule.ConnectionId}/usage-limit",
            new SaveAiUsageLimitRuleRequest(rule.Revision, true, AiUsageLimitPeriods.Month, 80,
                100, 10m, currency, "Asia/Shanghai")));

    // Synthetic accounting inputs. All evaluations, merges, read states and job outcomes
    // come from the services registered by the application.
    public async Task RecordAsync(Guid connectionId, int? tokens, decimal? estimate, string? currency = "CNY")
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        db.AiRequestLogs.Add(new AiRequestLogEntity
        {
            UserId = _owner, ProviderConnectionId = connectionId, InitiatedAt = _asOf,
            StartedAt = _asOf, FinishedAt = _asOf, CorrelationId = Guid.NewGuid().ToString("N"),
            Module = "system", Purpose = "ai.text-call", SourceObjectType = "ai-model",
            SourceObjectId = "j09-fixture", Provider = "synthetic", Model = "fixture",
            Status = "succeeded", AttemptNumber = 1, MaxAttempts = 1,
            MetadataJson = """{"providerAttempted":true}""",
            TotalTokens = tokens, EstimatedCost = estimate, Currency = currency
        });
        await db.SaveChangesAsync();
    }

    public Task<AiUsageLimitUsageDto> UsageAsync(Guid id) =>
        Read<AiUsageLimitUsageDto>(_client.GetAsync($"{Api}/connections/{id}/usage"));

    public Task<AiUsageReminderDto[]> RemindersAsync(Guid id, bool unreadOnly = false) =>
        Read<AiUsageReminderDto[]>(_client.GetAsync($"{Api}/usage-reminders?connectionId={id}&unreadOnly={unreadOnly}"));

    public Task<bool> MarkReadAsync(Guid eventId) =>
        Read<bool>(_client.PostAsync($"{Api}/usage-reminders/{eventId}/read", null));

    public async Task<AiAsrJobResultDto> QueueTranscriptionAsync(Guid connectionId)
    {
        var presets = await Read<AiAsrPresetDto[]>(_client.GetAsync($"{Api}/asr-presets"));
        var preset = Assert.Single(presets, p => p.Id == "mimo-asr");
        var model = await Read<AiModelDto>(_client.PostAsJsonAsync($"{Api}/models",
            new SaveAiModelRequest($"J09-ASR-{connectionId:N}", "https://j09.invalid/v1/",
                "mimo-v2.5-asr", true, [AiModelCapability.Transcription], ApiKey: "synthetic-j09",
                AsrPresetId: preset.Id, ProviderConnectionId: connectionId)));
        var runtime = await Read<AiModelSettingsDto>(_client.GetAsync($"{Api}/model-settings"));
        await Read<AiModelSettingsDto>(_client.PutAsJsonAsync($"{Api}/model-settings",
            new SaveAiModelSettingsRequest(runtime.Revision, true, null, null, model.Id)));
        var request = new AiAsrCallRequest(Guid.NewGuid(), _owner,
            new("j09.wav", "wav", Convert.ToBase64String(AiAsrPresetTests.Wave())),
            new(model.Id, model.Revision, AiAsrPresetRegistry.OperationEndpoint(model.BaseUrl, preset),
                preset.Id, preset.Version, true), "zh", model.Id);
        return await Read<AiAsrJobResultDto>(_client.PostAsJsonAsync($"{Api}/asr-jobs", request));
    }

    public async Task<AiAsrJobResultDto> ProcessQueuedAsync(Guid clientRequestId)
    {
        Assert.True(_dispatcher.Pending.Remove((_owner, clientRequestId)), "任务未进入合成调度队列");
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AiAsrJobService>()
            .ProcessAsync(_owner, clientRequestId, CancellationToken.None);
        return await Read<AiAsrJobResultDto>(_client.GetAsync($"{Api}/asr-jobs/{clientRequestId}"));
    }

    private static async Task<T> Read<T>(Task<HttpResponseMessage> pending)
    {
        using var response = await pending;
        response.EnsureSuccessStatusCode();
        var envelope = await response.Content.ReadFromJsonAsync<ApiResponse<T>>();
        Assert.NotNull(envelope);
        Assert.Equal(0, envelope.Code);
        Assert.NotNull(envelope.Data);
        return envelope.Data;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ManualDispatcher : IAsrJobDispatcher
    {
        public bool IsAvailable => true;
        public HashSet<(Guid Owner, Guid RequestId)> Pending { get; } = new();

        public string Enqueue(Guid owner, Guid clientRequestId)
        {
            Pending.Add((owner, clientRequestId));
            return clientRequestId.ToString("N");
        }
    }

    private sealed class SyntheticAsrProvider : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"id":"j09","object":"chat.completion","created":1780000000,"model":"mimo-v2.5-asr",
                     "choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"J09 合成转写"}}],
                     "usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5}}
                    """, Encoding.UTF8, "application/json")
            });
    }
}
