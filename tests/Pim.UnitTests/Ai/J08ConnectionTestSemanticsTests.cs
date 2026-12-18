using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pim.Core.Ai;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Secrets;
using Xunit;

namespace Pim.UnitTests.Ai;

/// <summary>
/// J08 transport semantics: one SDK attempt per logical click, a process-local breaker after
/// three transient failures, a 30 second open window, and exactly one half-open probe.
/// </summary>
public sealed class J08ConnectionTestSemanticsTests
{
    private const string Key = "j08-semantics-synthetic-credential";

    [Fact]
    public async Task OneClickSendsExactlyOneSdkTransportAttemptEvenWhenTheProviderReturns429()
    {
        await using var provider = new J08SemanticsProvider(J08ProviderMode.RateLimited);
        await provider.StartAsync();
        await using var host = await ServiceHost.CreateAsync(provider);

        var result = await host.Service.TestAsync(host.Model.Id,
            new(Guid.NewGuid(), host.Model.Revision, AiModelCapability.Text), default);

        Assert.Equal(AiConnectionTestStatus.Failed, result.Status);
        Assert.Equal("rate_limited", result.ErrorCode);
        Assert.True(result.ProviderAttempted);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task ThreeTransientFailuresOpenThirtySecondsThenOnlyOneHalfOpenProbeRecovers()
    {
        await using var provider = new J08SemanticsProvider(J08ProviderMode.TransientThenProbe);
        await provider.StartAsync();
        var clock = new ManualTimeProvider();
        await using var host = await ServiceHost.CreateAsync(provider, clock);

        for (var index = 0; index < 3; index++)
        {
            var failed = await host.Service.TestAsync(host.Model.Id,
                new(Guid.NewGuid(), host.Model.Revision, AiModelCapability.Text), default);
            Assert.Equal(AiConnectionTestStatus.Failed, failed.Status);
            Assert.Equal("provider_unavailable", failed.ErrorCode);
            Assert.True(failed.ProviderAttempted);
        }
        Assert.Equal(3, provider.Calls);

        var blocked = await host.Service.TestAsync(host.Model.Id,
            new(Guid.NewGuid(), host.Model.Revision, AiModelCapability.Text), default);
        Assert.Equal(AiConnectionTestStatus.Blocked, blocked.Status);
        Assert.Equal("circuit_open", blocked.ErrorCode);
        Assert.False(blocked.ProviderAttempted);
        Assert.Contains("30", blocked.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(3, provider.Calls);

        clock.Advance(TimeSpan.FromSeconds(29));
        var stillBlocked = await host.Service.TestAsync(host.Model.Id,
            new(Guid.NewGuid(), host.Model.Revision, AiModelCapability.Text), default);
        Assert.Equal(AiConnectionTestStatus.Blocked, stillBlocked.Status);
        Assert.Equal("circuit_open", stillBlocked.ErrorCode);
        Assert.Equal(3, provider.Calls);

        clock.Advance(TimeSpan.FromSeconds(2));
        var probeTask = host.Service.TestAsync(host.Model.Id,
            new(Guid.NewGuid(), host.Model.Revision, AiModelCapability.Text), default);
        await provider.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondDuringProbe = await host.Service.TestAsync(host.Model.Id,
            new(Guid.NewGuid(), host.Model.Revision, AiModelCapability.Text), default);
        Assert.Equal(AiConnectionTestStatus.Blocked, secondDuringProbe.Status);
        Assert.Equal("circuit_open", secondDuringProbe.ErrorCode);
        Assert.False(secondDuringProbe.ProviderAttempted);
        Assert.Equal(4, provider.Calls);

        provider.ReleaseProbe();
        var probe = await probeTask;
        Assert.Equal(AiConnectionTestStatus.Succeeded, probe.Status);
        Assert.True(probe.ProviderAttempted);
        Assert.Equal(4, provider.Calls);

        var recovered = await host.Service.TestAsync(host.Model.Id,
            new(Guid.NewGuid(), host.Model.Revision, AiModelCapability.Text), default);
        Assert.Equal(AiConnectionTestStatus.Succeeded, recovered.Status);
        Assert.True(recovered.ProviderAttempted);
        Assert.Equal(5, provider.Calls);
    }

    private sealed class ServiceHost : IAsyncDisposable
    {
        private readonly PimDbContext _db;

        private ServiceHost(PimDbContext db, AiConnectionTestService service, AiModelDto model)
        {
            _db = db;
            Service = service;
            Model = model;
        }

        public AiConnectionTestService Service { get; }
        public AiModelDto Model { get; }

        public static async Task<ServiceHost> CreateAsync(J08SemanticsProvider provider,
            TimeProvider? clock = null)
        {
            var db = new PimDbContext(new DbContextOptionsBuilder<PimDbContext>()
                .UseInMemoryDatabase("j08-semantics-" + Guid.NewGuid().ToString("N")).Options);
            var secrets = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
            var settings = new AiModelSettingsService(db, secrets, new AiAsrPresetRegistry([]));
            var model = await settings.SaveAsync(null, new("J08 语义模型 " + Guid.NewGuid().ToString("N"),
                provider.Address + "/semantics/v1", "j08-semantics-model", true,
                [AiModelCapability.Text], 5, 64, Key), default);
            var current = await settings.GetSettingsAsync(default);
            await settings.SaveSettingsAsync(new(current.Revision, true, null, null, null), default);
            var breaker = new AiProviderCircuitBreaker(clock);
            var clients = new AiProfileChatClientFactory(new BreakerFactory(breaker));
            var service = new AiConnectionTestService(db, secrets, clients, new Owner(),
                new AiAsrPresetRegistry([]), new AiTextCallGate());
            return new ServiceHost(db, service, model);
        }

        public ValueTask DisposeAsync() => _db.DisposeAsync();
    }

    private sealed class Owner : ICurrentUserService
    {
        public Guid? UserId { get; } = Guid.NewGuid();
        public string Role => "admin";
    }

    private sealed class BreakerFactory(AiProviderCircuitBreaker breaker) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var pipeline = new AiProviderCircuitBreakerHandler(breaker)
            {
                InnerHandler = new AiTextResponseLimitHandler
                {
                    InnerHandler = new HttpClientHandler { AllowAutoRedirect = false }
                }
            };
            return new HttpClient(pipeline, false) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private enum J08ProviderMode
    {
        RateLimited,
        TransientThenProbe
    }

    private sealed class J08SemanticsProvider(J08ProviderMode mode) : IAsyncDisposable
    {
        private WebApplication? _app;
        private int _calls;
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Address { get; private set; } = "";
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource ProbeStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseProbe() => _release.TrySetResult();

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.MapPost("/semantics/v1/chat/completions",
                (Func<HttpContext, Task<IResult>>)HandleAsync);
            await app.StartAsync();
            _app = app;
            Address = app.Urls.Single();
        }

        private async Task<IResult> HandleAsync(HttpContext request)
        {
            var call = Interlocked.Increment(ref _calls);
            _ = await new StreamReader(request.Request.Body, Encoding.UTF8).ReadToEndAsync();
            if (mode == J08ProviderMode.RateLimited)
            {
                request.Response.Headers.RetryAfter = "0";
                return Results.Json(new { error = new { message = "synthetic busy" } }, statusCode: 429);
            }
            if (call <= 3)
                return Results.Json(new { error = new { message = "synthetic transient" } }, statusCode: 503);
            ProbeStarted.TrySetResult();
            await _release.Task.WaitAsync(request.RequestAborted);
            return Results.Json(new
            {
                id = "chatcmpl-j08-semantics",
                @object = "chat.completion",
                created = 1780000000,
                model = "j08-semantics-model",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        finish_reason = "stop",
                        message = new { role = "assistant", content = "OK" }
                    }
                },
                usage = new { prompt_tokens = 2, completion_tokens = 1, total_tokens = 3 }
            });
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null) await _app.DisposeAsync();
        }
    }
}
