using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Ai;
using Pim.Core.Storage;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Secrets;
using Xunit;

namespace Pim.UnitTests.Ai.Asr.Mimo;

public sealed class AiAsrCallServiceMimoIntegrationTests
{
    private readonly PimDbContext _db = new(new DbContextOptionsBuilder<PimDbContext>()
        .UseInMemoryDatabase("mimo-call-" + Guid.NewGuid()).Options);
    private readonly Owner _owner = new();
    private readonly Files _files = new();
    private readonly ISecretProtector _secrets =
        new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());

    [Fact]
    public void Default_json_encoder_inflates_base64_by_escaped_plus_characters()
    {
        // Measurement only: the default STJ encoder escapes '+' as \u002B. This is the root cause
        // being fixed in MimoMultimodalPreset.BuildRequest (UnsafeRelaxedJsonEscaping).
        var payload = Enumerable.Repeat((byte)0xFB, 1024 * 1024).ToArray();
        var base64 = Convert.ToBase64String(payload);
        var defaultJson = JsonSerializer.Serialize(base64);
        var relaxedJson = JsonSerializer.Serialize(base64,
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var escapedPlus = CountOccurrences(defaultJson, "\\u002B");

        Assert.Contains('+', base64);
        Assert.True(escapedPlus > 0);
        Assert.DoesNotContain("\\u002B", relaxedJson);
        // \u002B is six bytes where '+' is one: exact inflation is 5 bytes per plus.
        Assert.Equal(defaultJson.Length - relaxedJson.Length, escapedPlus * 5);
    }

    [Fact]
    public void Mimo_multimodal_request_wire_json_does_not_escape_base64_plus_beyond_base64_budget()
    {
        var method = typeof(MimoMultimodalPreset).GetMethod("BuildRequest",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);
        var audioBytes = Enumerable.Repeat((byte)0xFB, 1024 * 1024).ToArray();
        var audio = new AiAsrInput("fixture.wav", "wav", audioBytes, "sha256");
        var prompt = AiAsrPromptTemplate.Normalize().Snapshot("auto");
        var json = (string)method!.Invoke(null, [MimoMultimodalPreset.FlashModel, 1024, audio, prompt])!;
        var base64 = Convert.ToBase64String(audioBytes);
        Assert.Contains('+', base64);
        Assert.DoesNotContain("\\u002B", json);
        Assert.Contains(base64, json, StringComparison.Ordinal);
    }

    [Fact]
    public void Mimo_url_request_audit_replaces_the_signed_url_with_an_audio_reference()
    {
        var preset = new MimoMultimodalPreset(_ => new HttpClient(new StubHandler(() => JsonResponse("{}"))));
        var source = "https://audio.example.test/private/take.wav?sig=XZ&opaque=Q7";
        var prompt = AiAsrPromptTemplate.Normalize().Snapshot("zh");
        var body = JsonSerializer.Serialize(new
        {
            model = MimoMultimodalPreset.FlashModel,
            max_completion_tokens = 8192,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "input_audio", input_audio = new { data = source, format = "wav" } },
                        new { type = "text", text = prompt.Text }
                    }
                }
            }
        });
        var audio = new AiAsrInput("take.wav", "wav", new byte[8], "synthetic-sha",
            source, "https://audio.example.test");
        var audioId = Guid.NewGuid();

        var audited = preset.AuditRequest(Encoding.UTF8.GetBytes(body),
            new AiModelConnection("https://api.synthetic.invalid/v1/",
                MimoMultimodalPreset.FlashModel, "synthetic-key", 5,
                MimoMultimodalPreset.DefaultMaxCompletionTokens),
            audio, audioId, "zh", prompt);

        Assert.DoesNotContain(source, audited, StringComparison.Ordinal);
        Assert.DoesNotContain("sig=XZ", audited, StringComparison.Ordinal);
        Assert.Contains($"pim-ai-audio:{audioId:D}", audited, StringComparison.Ordinal);
        Assert.Equal(50 * 1024 * 1024, preset.Descriptor.MaxAudioBytes);
    }

    [Fact]
    public async Task Named_client_pipeline_captures_actual_wire_request_and_keeps_parser_wrapper()
    {
        var handler = new StubHandler(() => JsonResponse("""
            {"choices":[{"message":{"content":"0-1 | 说话人: 你好"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":8,"completion_tokens":4,"total_tokens":12,
             "prompt_tokens_details":{"audio_tokens":5}}}
            """));
        await SeedAsync();
        using var provider = BuildProvider(handler);
        var registry = provider.GetRequiredService<AiAsrPresetRegistry>();
        var service = Service(registry);

        var result = await service.CallAsync(Request(registry), CancellationToken.None);

        Assert.Equal(AiRequestStatus.Succeeded, result.Status);
        Assert.Equal(1, handler.Calls);
        var row = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        using var request = JsonDocument.Parse(row.RequestPayloadJson);
        var requestRoot = request.RootElement;
        Assert.Equal(1024,
            requestRoot.GetProperty("max_completion_tokens").GetInt32());
        var content = requestRoot.GetProperty("messages")[0].GetProperty("content");
        Assert.Contains("逐字转写", content[1].GetProperty("text").GetString());
        Assert.StartsWith("pim-ai-audio:", content[0].GetProperty("input_audio").GetProperty("data").GetString());

        using var metadata = JsonDocument.Parse(row.MetadataJson);
        Assert.True(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());
        Assert.True(metadata.RootElement.GetProperty("requestBodyCaptured").GetBoolean());
        Assert.True(metadata.RootElement.GetProperty("responseBodyComplete").GetBoolean());

        using var response = JsonDocument.Parse(row.ResponseRawJson);
        Assert.Equal("asr-call-response-v1", response.RootElement.GetProperty("recordFormat").GetString());
        Assert.Equal("preset-parser",
            response.RootElement.GetProperty("sources").GetProperty("parsed").GetString());
        Assert.Equal("parsed.upstream",
            response.RootElement.GetProperty("sources").GetProperty("raw").GetString());
        var parsed = response.RootElement.GetProperty("parsed");
        Assert.Equal("mimo-multimodal-v1", parsed.GetProperty("recordFormat").GetString());
        Assert.Equal("content", parsed.GetProperty("contentSource").GetString());
        Assert.Equal(5, parsed.GetProperty("audioTokens").GetInt64());
        Assert.Equal("你好", parsed.GetProperty("transcript").GetProperty("segments")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Missing_audio_tokens_keeps_provider_reason_and_wire_body_visible()
    {
        var handler = new StubHandler(() => JsonResponse("""
            {"choices":[{"message":{"content":"unverified"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":8,"completion_tokens":1,"total_tokens":9}}
            """));
        await SeedAsync();
        using var provider = BuildProvider(handler);
        var registry = provider.GetRequiredService<AiAsrPresetRegistry>();
        var service = Service(registry);

        var result = await service.CallAsync(Request(registry), CancellationToken.None);

        Assert.Equal(AiRequestStatus.Failed, result.Status);
        var row = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal("provider_50202", row.ErrorCode);
        Assert.Contains("audio_tokens", row.ErrorMessage);
        using var metadata = JsonDocument.Parse(row.MetadataJson);
        Assert.True(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());
        using var response = JsonDocument.Parse(row.ResponseRawJson);
        Assert.Equal(JsonValueKind.Null, response.RootElement.GetProperty("parsed").ValueKind);
        Assert.Equal("http-wire",
            response.RootElement.GetProperty("sources").GetProperty("raw").GetString());
        Assert.Equal(9, response.RootElement.GetProperty("raw").GetProperty("usage")
            .GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public async Task Mimo_preset_allows_finite_request_larger_than_legacy_8MiB_capture()
    {
        var handler = new StubHandler(() => JsonResponse("""
            {"choices":[{"message":{"content":"long audio"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens_details":{"audio_tokens":4}}}
            """));
        await SeedAsync();
        using var provider = BuildProvider(handler);
        var registry = provider.GetRequiredService<AiAsrPresetRegistry>();
        var service = Service(registry);
        var request = Request(registry) with
        {
            Audio = new AiAsrAudioRequest("large.wav", "wav",
                Convert.ToBase64String(BuildWave(9 * 1024 * 1024)))
        };

        var result = await service.CallAsync(request, CancellationToken.None);

        Assert.Equal(AiRequestStatus.Succeeded, result.Status);
        Assert.True(handler.RequestBodyBytes > AiTextResponseLimitHandler.MaxRequestBodyBytes);
        Assert.Equal(1, handler.Calls);
        var row = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        using var metadata = JsonDocument.Parse(row.MetadataJson);
        Assert.True(metadata.RootElement.GetProperty("requestBodyCaptured").GetBoolean());
    }

    [Theory]
    [InlineData(429, AiRequestStatus.Failed, false, "upstream_http", 429, "upstream_http_429")]
    [InlineData(504, AiRequestStatus.TimedOut, false, "provider_timeout", 504,
        "provider_timeout_outcome_unknown")]
    [InlineData(400, AiRequestStatus.Failed, true, "upstream_http", 400, "upstream_http_400")]
    public async Task Legacy_sync_provider_http_failure_is_persisted_with_distinct_diagnostics(
        int statusCode, AiRequestStatus expectedStatus, bool expectedOutcomeKnown,
        string expectedAbortSource, int expectedUpstreamStatus, string expectedErrorCode)
    {
        var handler = new StubHandler(() =>
            new HttpResponseMessage((HttpStatusCode)statusCode));
        await SeedAsync();
        using var provider = BuildProvider(handler);
        var registry = provider.GetRequiredService<AiAsrPresetRegistry>();
        var service = Service(registry);

        var result = await service.CallAsync(Request(registry), CancellationToken.None);

        Assert.Equal(expectedStatus, result.Status);
        _db.ChangeTracker.Clear();
        var row = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal(expectedErrorCode, row.ErrorCode);
        using var metadata = JsonDocument.Parse(row.MetadataJson);
        Assert.Equal(expectedAbortSource,
            metadata.RootElement.GetProperty("abortSource").GetString());
        Assert.Equal(expectedOutcomeKnown,
            metadata.RootElement.GetProperty("outcomeKnown").GetBoolean());
        Assert.Equal(expectedUpstreamStatus,
            metadata.RootElement.GetProperty("upstreamStatus").GetInt32());
    }

    [Fact]
    public async Task Legacy_sync_browser_disconnect_is_not_reported_as_provider_timeout()
    {
        var handler = new BlockingHandler();
        await SeedAsync();
        using var provider = BuildProvider(handler);
        var registry = provider.GetRequiredService<AiAsrPresetRegistry>();
        var service = Service(registry);
        using var browser = new CancellationTokenSource();

        var running = service.CallAsync(Request(registry), browser.Token);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        browser.Cancel();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AiRequestStatus.Incomplete, result.Status);
        _db.ChangeTracker.Clear();
        var row = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal("caller_disconnect_outcome_unknown", row.ErrorCode);
        using var metadata = JsonDocument.Parse(row.MetadataJson);
        Assert.Equal("caller_disconnect",
            metadata.RootElement.GetProperty("abortSource").GetString());
        Assert.False(metadata.RootElement.GetProperty("outcomeKnown").GetBoolean());
        Assert.Equal(JsonValueKind.Null,
            metadata.RootElement.GetProperty("upstreamStatus").ValueKind);
    }

    private AiAsrCallService Service(AiAsrPresetRegistry registry) =>
        new(_db, _secrets, _owner, new AiTextCallGate(), registry,
            new AiAsrMaterialService(_db, _files, _owner, registry));

    private ServiceProvider BuildProvider(HttpMessageHandler handler)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTransient<AiTextResponseLimitHandler>();
        services.AddHttpClient(AiProfileChatClientFactory.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => handler)
            .AddHttpMessageHandler<AiTextResponseLimitHandler>();
        services.AddSingleton<IAiAsrPreset>(sp => new MimoMultimodalPreset(_ =>
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(AiProfileChatClientFactory.ClientName)));
        services.AddSingleton(sp => new AiAsrPresetRegistry(sp.GetServices<IAiAsrPreset>()));
        return services.BuildServiceProvider();
    }

    private async Task SeedAsync()
    {
        var profile = new AiModelProfileEntity
        {
            Name = "synthetic-mimo", NormalizedName = "synthetic-mimo",
            BaseUrl = "https://api.synthetic.invalid/v1/", Model = MimoMultimodalPreset.FlashModel,
            Enabled = true, Capabilities = AiModelCapabilityFlags.Transcription,
            AsrPresetId = MimoMultimodalPreset.PresetId,
            ApiKeySecret = _secrets.Protect("synthetic-key"), TimeoutSeconds = 30
        };
        _db.Users.Add(new UserEntity
        {
            Id = _owner.UserId!.Value, Username = "mimo-synthetic", Email = "mimo@example.invalid",
            PasswordHash = "synthetic", Role = "admin", IsActive = true
        });
        _db.AiModelProfiles.Add(profile);
        _db.AiModelRuntime.Add(new AiModelRuntimeEntity
        {
            Enabled = true, TranscriptionModelId = profile.Id
        });
        await _db.SaveChangesAsync();
    }

    private AiAsrCallRequest Request(AiAsrPresetRegistry registry)
    {
        var profile = _db.AiModelProfiles.AsNoTracking().Single();
        var preset = registry.Resolve(profile.AsrPresetId).Descriptor;
        return new(Guid.NewGuid(), _owner.UserId!.Value,
            new("fixture.wav", "wav", Convert.ToBase64String(BuildWave(3200))),
            new(profile.Id, profile.Revision,
                AiAsrPresetRegistry.OperationEndpoint(profile.BaseUrl, preset),
                preset.Id, preset.Version, true),
            "zh", profile.Id);
    }

    private static byte[] BuildWave(int dataBytes)
    {
        var size = Math.Max(1, dataBytes);
        var bytes = new byte[44 + size];
        "RIFF"u8.CopyTo(bytes);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), 36 + size);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BitConverter.TryWriteBytes(bytes.AsSpan(16), 16);
        BitConverter.TryWriteBytes(bytes.AsSpan(20), (short)1);
        BitConverter.TryWriteBytes(bytes.AsSpan(22), (short)1);
        BitConverter.TryWriteBytes(bytes.AsSpan(24), 16_000);
        BitConverter.TryWriteBytes(bytes.AsSpan(28), 32_000);
        BitConverter.TryWriteBytes(bytes.AsSpan(32), (short)2);
        BitConverter.TryWriteBytes(bytes.AsSpan(34), (short)16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BitConverter.TryWriteBytes(bytes.AsSpan(40), size);
        return bytes;
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static int CountOccurrences(string value, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private sealed class StubHandler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public long? RequestBodyBytes { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            RequestBodyBytes = request.Content is null
                ? 0
                : (await request.Content.ReadAsByteArrayAsync(ct)).LongLength;
            return response();
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class Owner : ICurrentUserService
    {
        public Guid? UserId { get; } = Guid.NewGuid();
        public string? Username => "mimo-synthetic";
        public string? Role => "admin";
    }

    private sealed class Files : IFileAttachmentStore
    {
        private readonly Dictionary<string, byte[]> _objects = [];
        public async Task<FileAttachmentRef> StoreAsync(Guid user, string key, Stream content, string mime,
            long size, CancellationToken ct = default)
        {
            using var memory = new MemoryStream();
            await content.CopyToAsync(memory, ct);
            _objects[key] = memory.ToArray();
            return new(key, "local", user);
        }
        public Task<Stream> OpenReadAsync(Guid user, FileAttachmentRef reference, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(_objects[reference.ObjectKey]));
        public Task<string?> GetDirectLinkAsync(Guid user, FileAttachmentRef reference, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
        public Task DeleteAsync(Guid user, FileAttachmentRef reference, CancellationToken ct = default) =>
            Task.CompletedTask;
    }
}
