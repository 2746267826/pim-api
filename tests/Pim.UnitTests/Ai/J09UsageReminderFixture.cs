using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.UnitTests.Api;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Ai;

public sealed class J09UsageReminderFixture : IAsyncLifetime
{
    private const string Api = "/api/v1/ai";
    private static readonly SemaphoreSlim ReceiptWriter = new(1, 1);
    private readonly AiAsrEndpointFixture _host = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ManualDispatcher _dispatcher = new();
    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);
    private readonly SyntheticAsrProvider _provider = new();
    private HttpClient _client = null!;
    private Guid _owner;

    public J09UsageReminderFixture()
    {
        _factory = _host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IAsrJobDispatcher>(_dispatcher);
            services.AddScoped<AiAsrJobDispatchJob>();
            services.AddScoped<AiAsrJob>();
            services.AddHttpClient(AiProfileChatClientFactory.ClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _provider);
            services.Configure<HttpClientFactoryOptions>(AiProfileChatClientFactory.ClientName, options =>
                options.HttpMessageHandlerBuilderActions.Add(builder =>
                    builder.AdditionalHandlers.Insert(0, new TransportClock(_clock))));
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

    public async Task<AiUsageLimitRuleDto> CreateRuleAsync(decimal? costLimit = 10m)
    {
        _clock.Now = DateTimeOffset.UtcNow;
        _clock.NextTransportAt = null;
        var connection = await Read<AiProviderConnectionDto>(_client.PostAsJsonAsync(
            $"{Api}/connections", new SaveAiProviderConnectionRequest($"J09-{Guid.NewGuid():N}")));
        return await SaveRuleAsync(connection.Limit, "CNY", costLimit: costLimit);
    }

    public Task<AiUsageLimitRuleDto> SaveRuleAsync(AiUsageLimitRuleDto rule, string currency,
        long tokenLimit = 100, decimal? costLimit = 10m) =>
        Read<AiUsageLimitRuleDto>(_client.PutAsJsonAsync($"{Api}/connections/{rule.ConnectionId}/usage-limit",
            new SaveAiUsageLimitRuleRequest(rule.Revision, true, AiUsageLimitPeriods.Month, 80,
                tokenLimit, costLimit, costLimit.HasValue ? currency : null, "Asia/Shanghai")));

    // Synthetic accounting inputs. All evaluations, merges, read states and job outcomes
    // come from the services registered by the application.
    public async Task RecordAsync(Guid connectionId, int? tokens, decimal? estimate, string? currency = "CNY")
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        db.AiRequestLogs.Add(new AiRequestLogEntity
        {
            UserId = _owner, ProviderConnectionId = connectionId, InitiatedAt = _clock.Now,
            StartedAt = _clock.Now, FinishedAt = _clock.Now, CorrelationId = Guid.NewGuid().ToString("N"),
            Module = "system", Purpose = "ai.text-call", SourceObjectType = "ai-model",
            SourceObjectId = "j09-fixture", Provider = "synthetic", Model = "fixture",
            Status = "succeeded", AttemptNumber = 1, MaxAttempts = 1,
            MetadataJson = JsonSerializer.Serialize(new
            {
                providerAttempted = true,
                costEstimate = new { amount = estimate, currency, basis = AiUsageCostBases.ConfiguredEstimate }
            }),
            TotalTokens = tokens, EstimatedCost = estimate, Currency = currency
        });
        await db.SaveChangesAsync();
    }

    public Task<AiUsageLimitUsageDto> UsageAsync(Guid id, string? month = null) =>
        Read<AiUsageLimitUsageDto>(_client.GetAsync(month is null ? $"{Api}/connections/{id}/usage"
            : $"{Api}/connections/{id}/usage?period=month&cycleKey={month}"));

    public Task<AiRequestLogDetailDto> DetailAsync(Guid id) =>
        Read<AiRequestLogDetailDto>(_client.GetAsync($"{Api}/requests/{id}"));

    public Task<AiUsageReminderDto[]> RemindersAsync(Guid id, bool unreadOnly = false) =>
        Read<AiUsageReminderDto[]>(_client.GetAsync($"{Api}/usage-reminders?connectionId={id}&unreadOnly={unreadOnly}"));

    public Task<bool> MarkReadAsync(Guid eventId) =>
        Read<bool>(_client.PostAsync($"{Api}/usage-reminders/{eventId}/read", null));

    public async Task<AiAsrJobResultDto> QueueTranscriptionAsync(Guid connectionId, Guid? clientRequestId = null)
    {
        var presets = await Read<AiAsrPresetDto[]>(_client.GetAsync($"{Api}/asr-presets"));
        var preset = Assert.Single(presets, p => p.Id == "mimo-asr");
        var model = await Read<AiModelDto>(_client.PostAsJsonAsync($"{Api}/models",
            new SaveAiModelRequest($"J09-ASR-{Guid.NewGuid():N}", "https://j09.invalid/v1/",
                "mimo-v2.5-asr", true, [AiModelCapability.Transcription], ApiKey: "synthetic-j09",
                AsrPresetId: preset.Id, ProviderConnectionId: connectionId)));
        var runtime = await Read<AiModelSettingsDto>(_client.GetAsync($"{Api}/model-settings"));
        await Read<AiModelSettingsDto>(_client.PutAsJsonAsync($"{Api}/model-settings",
            new SaveAiModelSettingsRequest(runtime.Revision, true, null, null, model.Id)));
        var request = new AiAsrCallRequest(clientRequestId ?? Guid.NewGuid(), _owner,
            new("j09.wav", "wav", Convert.ToBase64String(AiAsrPresetTests.Wave())),
            new(model.Id, model.Revision, AiAsrPresetRegistry.OperationEndpoint(model.BaseUrl, preset),
                preset.Id, preset.Version, true), "zh", model.Id);
        var queued = await Read<AiAsrJobResultDto>(_client.PostAsJsonAsync($"{Api}/asr-jobs", request));
        Assert.Equal(request.ClientRequestId, queued.ClientRequestId);
        return queued;
    }

    public int ProviderCalls => _provider.Calls;
    public void SetTime(DateTimeOffset now) => _clock.Now = now;
    public void SetNextTransportTime(DateTimeOffset now) => _clock.NextTransportAt = now;
    public void FailNextProviderCall() => _provider.FailNext = true;

    public HeldProviderReply HoldNextReply(int totalTokens)
    {
        var reply = new HeldProviderReply(totalTokens);
        _provider.NextReply = reply;
        return reply;
    }

    public sealed class HeldProviderReply(int totalTokens)
    {
        private readonly TaskCompletionSource _sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitUntilSentAsync() => _sent.Task.WaitAsync(TimeSpan.FromSeconds(15));
        public void Release() => _release.TrySetResult();

        internal async Task<int> ReceiveAsync(CancellationToken ct)
        {
            _sent.TrySetResult();
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return totalTokens;
        }
    }

    public Task<AiAsrJobResultDto> GetJobAsync(Guid id) =>
        Read<AiAsrJobResultDto>(_client.GetAsync($"{Api}/asr-jobs/{id}"));

    public Task<AiAsrJobResultDto> CancelJobAsync(Guid id) =>
        Read<AiAsrJobResultDto>(_client.DeleteAsync($"{Api}/asr-jobs/{id}"));

    public async Task ScanAsync()
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AiAsrJobDispatchJob>().RunAsync(default);
    }

    // Deliver exactly the work emitted by SubmitAsync or the production recurring job.
    // Deliberately preserve duplicate deliveries and give each its own worker scope.
    public async Task<int> DeliverAsync()
    {
        var count = 0;
        while (_dispatcher.Pending.TryDequeue(out var item))
        {
            using var scope = _factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AiAsrJob>()
                .RunAsync(item.Owner, item.RequestId, default);
            count++;
        }
        return count;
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

    internal static async Task ReportAsync(ITestOutputHelper output, object observation, string? receiptName = null)
    {
        var row = JsonSerializer.Serialize(observation);
        output.WriteLine(row);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is not { Length: > 0 } summary) return;
        await ReceiptWriter.WaitAsync();
        try
        {
            await File.AppendAllTextAsync(summary, $"\nJ09 ASR readback\n\n```json\n{row}\n```\n");
            // The shard uses minimal VSTest logging. Its artifact step records the job
            // environment, which makes these named synthetic readbacks retrievable via gh.
            if (receiptName is not null && Environment.GetEnvironmentVariable("GITHUB_ENV") is { Length: > 0 } env)
                await File.AppendAllTextAsync(env, $"PIM_J09_READBACK_{receiptName}={row}\n");
        }
        finally
        {
            ReceiptWriter.Release();
        }
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public DateTimeOffset? NextTransportAt { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Simulate time spent preparing an SDK request after the worker has claimed it and
    // before dispatch. The production handler still validates, marks and forwards the send.
    private sealed class TransportClock(TestClock clock) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (clock.NextTransportAt is { } dispatchTime)
            {
                clock.NextTransportAt = null;
                clock.Now = dispatchTime;
            }
            return base.SendAsync(request, ct);
        }
    }

    private sealed class ManualDispatcher : IAsrJobDispatcher
    {
        public bool IsAvailable => true;
        public Queue<(Guid Owner, Guid RequestId)> Pending { get; } = new();

        public string Enqueue(Guid owner, Guid clientRequestId)
        {
            Pending.Enqueue((owner, clientRequestId));
            return clientRequestId.ToString("N");
        }
    }

    private sealed class SyntheticAsrProvider : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool FailNext { get; set; }
        public HeldProviderReply? NextReply { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (FailNext)
            {
                FailNext = false;
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"synthetic rejection"}}""",
                        Encoding.UTF8, "application/json")
                };
            }
            var reply = NextReply;
            NextReply = null;
            var tokens = reply is null ? 5 : await reply.ReceiveAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    id = "j09", @object = "chat.completion", created = 1780000000, model = "mimo-v2.5-asr",
                    choices = new[] { new { index = 0, finish_reason = "stop",
                        message = new { role = "assistant", content = "J09 合成转写" } } },
                    usage = new { prompt_tokens = 2, completion_tokens = tokens - 2, total_tokens = tokens }
                })
            };
        }
    }
}
