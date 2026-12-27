using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Infrastructure.Ai;
using Pim.UnitTests.Harness.RealDb;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// J08 API acceptance against one throwaway PostgreSQL database and one synthetic loopback
/// Kestrel provider. Nothing here contacts a third-party model or writes to pim_prod/pim_test.
/// </summary>
public sealed class J08AiConnectionTestAcceptanceTests : IAsyncLifetime
{
    private const string SyntheticPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAKklEQVR42mO4o6FBU8QwasGoBaMWjFowasGoBaMWjFowasGoBaMWDBULAIahsD0l4r5QAAAAAElFTkSuQmCC";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _hostGate = new(1, 1);
    private J08AcceptanceHost? _host;

    public Task InitializeAsync() => Task.CompletedTask;

    [SkippableFact]
    public async Task AdminSavedRevisionReplaysOneAuditedProbeWithoutEchoingTheCredential()
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-replay-admin");
        var secret = "j08-synthetic-" + Guid.NewGuid().ToString("N");
        var model = await CreateModelAsync(admin, host.Provider, "text-main", secret);
        await EnableRuntimeAsync(admin);

        var modelList = await admin.GetAsync("/api/v1/ai/models");
        var modelListBody = await modelList.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, modelList.StatusCode);
        Assert.True(model.HasApiKey);
        Assert.DoesNotContain(secret, modelListBody, StringComparison.Ordinal);
        Assert.DoesNotContain("apiKeySecret", modelListBody, StringComparison.OrdinalIgnoreCase);

        var requestId = Guid.NewGuid();
        var first = await PostTestAsync(admin, model.Id, requestId, model.Revision, AiModelCapability.Text);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.NotNull(first.Result);
        Assert.Equal(AiConnectionTestStatus.Succeeded, first.Result!.Status);
        Assert.Equal("text-minimal", first.Result.Probe);
        Assert.True(first.Result.ProviderAttempted);
        Assert.False(first.Result.Replayed);
        Assert.Equal("OK", first.Result.ResponsePreview);
        Assert.Equal(1, host.Provider.Calls("text-main"));
        Assert.Equal("Bearer " + secret, host.Provider.Authorization("text-main"));
        Assert.DoesNotContain(secret, first.Body, StringComparison.Ordinal);

        var latest = await ReadDataAsync<AiConnectionTestResultDto>(await admin.GetAsync(
            $"/api/v1/ai/models/{model.Id}/connection-tests/latest?revision={model.Revision}&capability=Text"));
        var latestByRequest = await ReadDataAsync<AiConnectionTestResultDto>(await admin.GetAsync(
            $"/api/v1/ai/models/{model.Id}/connection-tests/latest?revision={model.Revision}&capability=Text&clientRequestId={requestId}"));
        Assert.Equal(first.Result.LogId, latest.LogId);
        Assert.Equal(first.Result.LogId, latestByRequest.LogId);

        var replay = await PostTestAsync(admin, model.Id, requestId, model.Revision, AiModelCapability.Text);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.NotNull(replay.Result);
        Assert.True(replay.Result!.Replayed);
        Assert.Equal(first.Result.LogId, replay.Result.LogId);
        Assert.Equal(1, host.Provider.Calls("text-main"));
        Assert.DoesNotContain(secret, replay.Body, StringComparison.Ordinal);

        var log = await admin.GetAsync($"/api/v1/ai/requests/{first.Result.LogId}");
        var logBody = await log.Content.ReadAsStringAsync();
        var detail = JsonSerializer.Deserialize<ApiResponse<AiRequestLogDetailDto>>(logBody, Json)!.Data!;
        Assert.Equal("ai.connection-test", detail.Purpose);
        Assert.Equal(AiRequestStatus.Succeeded, detail.Status);
        Assert.Equal(model.Id, detail.ModelProfileId);
        Assert.Equal(model.Revision, detail.ModelRevision);
        Assert.Equal("OK", detail.ResponseText);
        Assert.DoesNotContain(secret, logBody, StringComparison.Ordinal);

        var mismatchedIdentity = await admin.PostAsJsonAsync(
            $"/api/v1/ai/models/{model.Id}/connection-test",
            new AiConnectionTestRequest(requestId, model.Revision, AiModelCapability.Vision));
        Assert.Equal(HttpStatusCode.Conflict, mismatchedIdentity.StatusCode);
        Assert.Equal(1, host.Provider.Calls("text-main"));
    }

    [SkippableFact]
    public async Task SavingANewRevisionRejectsAStaleProbeAndOrdinaryAccountsBeforeAnyUpstreamCall()
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-rev-admin");
        var secret = "j08-rev-" + Guid.NewGuid().ToString("N");
        var model = await CreateModelAsync(admin, host.Provider, "revision", secret);
        await EnableRuntimeAsync(admin);

        var ordinary = await AuthRegistrationTestHost.SeedAndLoginAsync(host.Factory,
            "j08-ordinary-" + Guid.NewGuid().ToString("N"));
        using var ordinaryClient = AuthRegistrationTestHost.Authed(host.Factory, ordinary.AccessToken);
        var forbidden = await ordinaryClient.PostAsJsonAsync(
            $"/api/v1/ai/models/{model.Id}/connection-test",
            new AiConnectionTestRequest(Guid.NewGuid(), model.Revision, AiModelCapability.Text));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(0, host.Provider.Calls("revision"));

        var updateResponse = await admin.PutAsJsonAsync($"/api/v1/ai/models/{model.Id}",
            new SaveAiModelRequest(model.Name, model.BaseUrl, model.Model, true, model.Capabilities,
                model.TimeoutSeconds, model.MaxOutputTokens, ExpectedRevision: model.Revision));
        var updateBody = await updateResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = JsonSerializer.Deserialize<ApiResponse<AiModelDto>>(updateBody, Json)!.Data!;
        Assert.NotEqual(model.Revision, updated.Revision);
        Assert.True(updated.HasApiKey);
        Assert.DoesNotContain(secret, updateBody, StringComparison.Ordinal);

        var stale = await admin.PostAsJsonAsync($"/api/v1/ai/models/{model.Id}/connection-test",
            new AiConnectionTestRequest(Guid.NewGuid(), model.Revision, AiModelCapability.Text));
        var staleBody = await stale.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("40901", staleBody, StringComparison.Ordinal);
        Assert.Equal(0, host.Provider.Calls("revision"));

        var current = await PostTestAsync(admin, model.Id, Guid.NewGuid(), updated.Revision,
            AiModelCapability.Text);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Equal(AiConnectionTestStatus.Succeeded, current.Result!.Status);
        Assert.Equal(1, host.Provider.Calls("revision"));
    }

    [SkippableTheory]
    [InlineData(401, "auth_failed")]
    [InlineData(429, "rate_limited")]
    [InlineData(500, "provider_unavailable")]
    public async Task ProviderAuthRateLimitAndServerErrorsAreClassifiedWithOneAttempt(int status,
        string expectedCode)
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-http-" + status);
        var scenario = "http-" + status;
        var model = await CreateModelAsync(admin, host.Provider, scenario,
            "j08-http-secret-" + Guid.NewGuid().ToString("N"));
        await EnableRuntimeAsync(admin);

        var result = await PostTestAsync(admin, model.Id, Guid.NewGuid(), model.Revision,
            AiModelCapability.Text);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.NotNull(result.Result);
        Assert.Equal(AiConnectionTestStatus.Failed, result.Result!.Status);
        Assert.Equal(expectedCode, result.Result.ErrorCode);
        Assert.True(result.Result.ProviderAttempted);
        Assert.Equal(1, host.Provider.Calls(scenario));
        Assert.Contains("HTTP " + status, result.Result.ErrorMessage, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task TimeoutIsReportedAsTimedOutWithProviderAttemptAndNoRetry()
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-timeout-admin");
        var model = await CreateModelAsync(admin, host.Provider, "timeout",
            "j08-timeout-secret-" + Guid.NewGuid().ToString("N"), timeoutSeconds: 1);
        await EnableRuntimeAsync(admin);

        var stopwatch = Stopwatch.StartNew();
        var result = await PostTestAsync(admin, model.Id, Guid.NewGuid(), model.Revision,
            AiModelCapability.Text);
        stopwatch.Stop();

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.NotNull(result.Result);
        Assert.Equal(AiConnectionTestStatus.TimedOut, result.Result!.Status);
        Assert.Equal("timeout", result.Result.ErrorCode);
        Assert.True(result.Result.ProviderAttempted);
        Assert.Equal(1, host.Provider.Calls("timeout"));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), stopwatch.Elapsed.ToString());
    }

    [SkippableFact]
    public async Task HttpTwoHundredWithUnparseableBodyIsAFailureAndTheRawBodyIsAudited()
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-invalid-admin");
        var model = await CreateModelAsync(admin, host.Provider, "invalid",
            "j08-invalid-secret-" + Guid.NewGuid().ToString("N"));
        await EnableRuntimeAsync(admin);

        var result = await PostTestAsync(admin, model.Id, Guid.NewGuid(), model.Revision,
            AiModelCapability.Text);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.NotNull(result.Result);
        Assert.Equal(AiConnectionTestStatus.Failed, result.Result!.Status);
        Assert.Equal("invalid_response", result.Result.ErrorCode);
        Assert.True(result.Result.ProviderAttempted);
        Assert.Null(result.Result.ResponsePreview);
        Assert.Equal(1, host.Provider.Calls("invalid"));

        var log = await ReadDataAsync<AiRequestLogDetailDto>(
            await admin.GetAsync($"/api/v1/ai/requests/{result.Result.LogId}"));
        Assert.Equal(AiRequestStatus.Failed, log.Status);
        Assert.Contains("not-json-but-http-200", log.ResponseRawJson, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task TranscriptionSuccessRequiresTheBuiltInSampleAndMismatchesFail()
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-asr-admin");
        var mismatch = await CreateModelAsync(admin, host.Provider, "asr-mismatch",
            "j08-asr-secret-" + Guid.NewGuid().ToString("N"),
            capabilities: [AiModelCapability.Transcription], model: "mimo-v2.5-asr",
            asrPresetId: "mimo-asr");
        await EnableRuntimeAsync(admin);

        var mismatchResult = await PostTestAsync(admin, mismatch.Id, Guid.NewGuid(), mismatch.Revision,
            AiModelCapability.Transcription);

        Assert.Equal(HttpStatusCode.OK, mismatchResult.StatusCode);
        Assert.NotNull(mismatchResult.Result);
        Assert.Equal(AiConnectionTestStatus.Failed, mismatchResult.Result!.Status);
        await AssertProviderDispatchAsync(admin, host.Provider, "asr-mismatch", mismatchResult.Result);
        Assert.Equal("asr_probe_mismatch", mismatchResult.Result.ErrorCode);
        Assert.Equal("asr-speech-adaptive", mismatchResult.Result.Probe);
        Assert.Contains("input_audio", host.Provider.Body("asr-mismatch"), StringComparison.Ordinal);
        var mismatchLog = await ReadDataAsync<AiRequestLogDetailDto>(
            await admin.GetAsync($"/api/v1/ai/requests/{mismatchResult.Result!.LogId}"));
        AssertBuiltInAudioWireBody(host.Provider.Body("asr-mismatch"), mismatchLog.RequestMessagesJson,
            mismatchLog.MetadataJson);

        var matching = await CreateModelAsync(admin, host.Provider, "asr-match",
            "j08-asr-match-secret-" + Guid.NewGuid().ToString("N"),
            capabilities: [AiModelCapability.Transcription], model: "mimo-v2.5-asr",
            asrPresetId: "mimo-asr");
        var matchResult = await PostTestAsync(admin, matching.Id, Guid.NewGuid(), matching.Revision,
            AiModelCapability.Transcription);

        Assert.Equal(HttpStatusCode.OK, matchResult.StatusCode);
        Assert.Equal(AiConnectionTestStatus.Succeeded, matchResult.Result!.Status);
        Assert.Equal(1, host.Provider.Calls("asr-match"));

        var empty = await CreateModelAsync(admin, host.Provider, "asr-empty",
            "j08-asr-empty-secret-" + Guid.NewGuid().ToString("N"),
            capabilities: [AiModelCapability.Transcription], model: "mimo-v2.5-asr",
            asrPresetId: "mimo-asr");
        var emptyResult = await PostTestAsync(admin, empty.Id, Guid.NewGuid(), empty.Revision,
            AiModelCapability.Transcription);

        Assert.Equal(HttpStatusCode.OK, emptyResult.StatusCode);
        Assert.Equal(AiConnectionTestStatus.Failed, emptyResult.Result!.Status);
        Assert.Equal("asr_probe_mismatch", emptyResult.Result.ErrorCode);
        Assert.True(emptyResult.Result.ProviderAttempted);
        Assert.Equal(1, host.Provider.Calls("asr-empty"));
        var emptyLog = await ReadDataAsync<AiRequestLogDetailDto>(
            await admin.GetAsync($"/api/v1/ai/requests/{emptyResult.Result!.LogId}"));
        AssertBuiltInAudioWireBody(host.Provider.Body("asr-empty"), emptyLog.RequestMessagesJson,
            emptyLog.MetadataJson);
    }

    [SkippableFact]
    public async Task VisionProbeCarriesTheSyntheticThirtyTwoPixelPng()
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-vision-admin");
        var secret = "j08-vision-secret-" + Guid.NewGuid().ToString("N");
        var model = await CreateModelAsync(admin, host.Provider, "vision", secret,
            capabilities: [AiModelCapability.Vision]);
        await EnableRuntimeAsync(admin);

        var result = await PostTestAsync(admin, model.Id, Guid.NewGuid(), model.Revision,
            AiModelCapability.Vision);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.NotNull(result.Result);
        Assert.Equal(AiConnectionTestStatus.Succeeded, result.Result!.Status);
        Assert.Equal("vision-32x32-png", result.Result.Probe);
        Assert.True(result.Result.ProviderAttempted);
        Assert.Equal(1, host.Provider.Calls("vision"));
        Assert.Equal("Bearer " + secret, host.Provider.Authorization("vision"));
        Assert.Equal("A red square.", result.Result.ResponsePreview);

        using var body = JsonDocument.Parse(host.Provider.Body("vision"));
        var imageUrl = body.RootElement.GetProperty("messages").EnumerateArray()
            .SelectMany(message => message.GetProperty("content").EnumerateArray())
            .Where(part => part.TryGetProperty("type", out var type) && type.GetString() == "image_url")
            .Select(part => part.GetProperty("image_url").GetProperty("url").GetString())
            .Single();
        Assert.NotNull(imageUrl);
        Assert.StartsWith("data:image/png;base64,", imageUrl, StringComparison.Ordinal);
        var png = Convert.FromBase64String(imageUrl!["data:image/png;base64,".Length..]);
        var expected = Convert.FromBase64String(SyntheticPngBase64);
        Assert.Equal(expected, png);
        Assert.Equal(32u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(32u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)));
        var prompt = body.RootElement.GetProperty("messages")[0].GetProperty("content")
            .EnumerateArray().Single(part =>
                part.TryGetProperty("type", out var type) && type.GetString() == "text")
            .GetProperty("text").GetString();
        Assert.DoesNotContain("red", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("square", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secret, host.Provider.Body("vision"), StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task VisionProbeFailsWhenTheProviderIgnoresTheImage()
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-vision-ignored-admin");
        var model = await CreateModelAsync(admin, host.Provider, "vision-ignored",
            "j08-vision-ignored-secret-" + Guid.NewGuid().ToString("N"),
            capabilities: [AiModelCapability.Vision]);
        await EnableRuntimeAsync(admin);

        var result = await PostTestAsync(admin, model.Id, Guid.NewGuid(), model.Revision,
            AiModelCapability.Vision);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.NotNull(result.Result);
        Assert.Equal(AiConnectionTestStatus.Failed, result.Result!.Status);
        Assert.Equal("vision_probe_mismatch", result.Result.ErrorCode);
        Assert.True(result.Result.ProviderAttempted);
        Assert.Equal(1, host.Provider.Calls("vision-ignored"));
    }

    [SkippableFact]
    public async Task TextAndAudioProbesRejectNonNormalFinishReasons()
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-incomplete-admin");
        await EnableRuntimeAsync(admin);

        var truncated = await CreateModelAsync(admin, host.Provider, "text-truncated",
            "j08-text-truncated-secret-" + Guid.NewGuid().ToString("N"));
        var truncatedResult = await PostTestAsync(admin, truncated.Id, Guid.NewGuid(),
            truncated.Revision, AiModelCapability.Text);
        Assert.Equal(AiConnectionTestStatus.Failed, truncatedResult.Result!.Status);
        Assert.Equal("incomplete_response", truncatedResult.Result.ErrorCode);

        var filtered = await CreateModelAsync(admin, host.Provider, "text-filtered",
            "j08-text-filtered-secret-" + Guid.NewGuid().ToString("N"));
        var filteredResult = await PostTestAsync(admin, filtered.Id, Guid.NewGuid(),
            filtered.Revision, AiModelCapability.Text);
        Assert.Equal(AiConnectionTestStatus.Failed, filteredResult.Result!.Status);
        Assert.Equal("incomplete_response", filteredResult.Result.ErrorCode);

        var transcription = await CreateModelAsync(admin, host.Provider, "asr-truncated",
            "j08-asr-truncated-secret-" + Guid.NewGuid().ToString("N"),
            capabilities: [AiModelCapability.Transcription], model: "mimo-v2.5-asr",
            asrPresetId: "mimo-asr");
        var transcriptionResult = await PostTestAsync(admin, transcription.Id, Guid.NewGuid(),
            transcription.Revision, AiModelCapability.Transcription);
        Assert.Equal(AiConnectionTestStatus.Failed, transcriptionResult.Result!.Status);
        await AssertProviderDispatchAsync(admin, host.Provider, "asr-truncated", transcriptionResult.Result);
        Assert.Equal("incomplete_response", transcriptionResult.Result.ErrorCode);

        var audioUnderstanding = await CreateModelAsync(admin, host.Provider,
            "audio-understanding-truncated",
            "j08-audio-truncated-secret-" + Guid.NewGuid().ToString("N"),
            capabilities: [AiModelCapability.Text, AiModelCapability.AudioUnderstanding]);
        var audioResult = await PostTestAsync(admin, audioUnderstanding.Id, Guid.NewGuid(),
            audioUnderstanding.Revision, AiModelCapability.AudioUnderstanding);
        Assert.Equal(AiConnectionTestStatus.Failed, audioResult.Result!.Status);
        Assert.Equal("incomplete_response", audioResult.Result.ErrorCode);
    }

    [SkippableFact]
    public async Task AudioUnderstandingProbeSendsThreeSecondSpeechAndChecksItsMeaning()
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-audio-admin");
        var secret = "j08-audio-understanding-secret-" + Guid.NewGuid().ToString("N");
        var model = await CreateModelAsync(admin, host.Provider, "audio-understanding-match",
            secret,
            capabilities: [AiModelCapability.Text, AiModelCapability.AudioUnderstanding]);
        await EnableRuntimeAsync(admin);

        var result = await PostTestAsync(admin, model.Id, Guid.NewGuid(), model.Revision,
            AiModelCapability.AudioUnderstanding);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.NotNull(result.Result);
        Assert.Equal(AiConnectionTestStatus.Succeeded, result.Result!.Status);
        Assert.Equal("audio-understanding-ogg", result.Result.Probe);
        Assert.True(result.Result.ProviderAttempted);
        Assert.Equal(1, host.Provider.Calls("audio-understanding-match"));
        Assert.Equal("Bearer " + secret, host.Provider.Authorization("audio-understanding-match"));
        Assert.DoesNotContain(secret, result.Body, StringComparison.Ordinal);

        using var body = JsonDocument.Parse(host.Provider.Body("audio-understanding-match"));
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        var question = content.EnumerateArray()
            .Single(part => part.TryGetProperty("type", out var type) && type.GetString() == "text")
            .GetProperty("text").GetString();
        Assert.Contains("Which two objects", question, StringComparison.Ordinal);
        Assert.DoesNotContain("red", question, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("blue", question, StringComparison.OrdinalIgnoreCase);
        var audio = content.EnumerateArray()
            .Single(part => part.TryGetProperty("type", out var type) && type.GetString() == "input_audio")
            .GetProperty("input_audio");
        Assert.Equal("ogg", audio.GetProperty("format").GetString());
        var encoded = audio.GetProperty("data").GetString();
        Assert.StartsWith("data:audio/ogg;base64,", encoded, StringComparison.Ordinal);
        var bytes = Convert.FromBase64String(encoded!["data:audio/ogg;base64,".Length..]);
        Assert.Equal(AiConnectionTestService.ConnectionTestMedia.AudioUnderstanding, bytes);
        Assert.Equal(AiConnectionTestService.ConnectionTestMedia.AudioUnderstandingSha256,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        Assert.InRange(ReadOggOpusSeconds(bytes), 2.5, 4.0);

        var detail = await ReadDataAsync<AiRequestLogDetailDto>(
            await admin.GetAsync($"/api/v1/ai/requests/{result.Result.LogId}"));
        Assert.Contains("pim-ai-audio:00001", detail.RequestMessagesJson, StringComparison.Ordinal);
        Assert.DoesNotContain(encoded!["data:audio/ogg;base64,".Length..], detail.RequestMessagesJson,
            StringComparison.Ordinal);
        using var metadata = JsonDocument.Parse(detail.MetadataJson);
        Assert.True(metadata.RootElement.GetProperty("requestBodyCaptured").GetBoolean());
        Assert.True(metadata.RootElement.GetProperty("responseBodyComplete").GetBoolean());
    }

    [SkippableFact]
    public async Task AudioUnderstandingProbeFailsWhenResponseDoesNotDescribeTheSample()
    {
        var host = await HostAsync();
        var admin = await SeedAdminAsync(host, "j08-audio-mismatch-admin");
        var model = await CreateModelAsync(admin, host.Provider, "audio-understanding-mismatch",
            "j08-audio-understanding-mismatch-secret-" + Guid.NewGuid().ToString("N"),
            capabilities: [AiModelCapability.Text, AiModelCapability.AudioUnderstanding]);
        await EnableRuntimeAsync(admin);

        var result = await PostTestAsync(admin, model.Id, Guid.NewGuid(), model.Revision,
            AiModelCapability.AudioUnderstanding);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.NotNull(result.Result);
        Assert.Equal(AiConnectionTestStatus.Failed, result.Result!.Status);
        Assert.Equal("audio_understanding_probe_mismatch", result.Result.ErrorCode);
        Assert.True(result.Result.ProviderAttempted);
        Assert.Equal(1, host.Provider.Calls("audio-understanding-mismatch"));
    }

    private async Task<J08AcceptanceHost> HostAsync()
    {
        if (_host is not null) return _host;
        await _hostGate.WaitAsync();
        try
        {
            if (_host is not null) return _host;
            RealDbTestConnection.SkipIfUnavailable();
            _host = await J08AcceptanceHost.CreateAsync();
            return _host;
        }
        finally
        {
            _hostGate.Release();
        }
    }

    private static async Task<HttpClient> SeedAdminAsync(J08AcceptanceHost host, string prefix)
    {
        const int maximumUsernameLength = 50;
        var suffix = Guid.NewGuid().ToString("N");
        var prefixLength = Math.Min(prefix.Length, maximumUsernameLength - suffix.Length - 1);
        var safePrefix = prefix[..prefixLength];
        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(host.Factory,
            safePrefix + "-" + suffix, "admin");
        return AuthRegistrationTestHost.Authed(host.Factory, session.AccessToken);
    }

    private static void AssertBuiltInAudioWireBody(string body, string requestMessagesJson, string metadataJson)
    {
        using var document = JsonDocument.Parse(body);
        var data = document.RootElement.GetProperty("messages").EnumerateArray()
            .SelectMany(message => message.GetProperty("content").EnumerateArray())
            .Where(part => part.TryGetProperty("type", out var type) && type.GetString() == "input_audio")
            .Select(part => part.GetProperty("input_audio"))
            .Single();
        Assert.Equal("wav", data.GetProperty("format").GetString());
        var encoded = data.GetProperty("data").GetString();
        Assert.NotNull(encoded);
        var payload = encoded!.Contains(',')
            ? encoded[(encoded.IndexOf(',') + 1)..]
            : encoded;
        var bytes = Convert.FromBase64String(payload);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));

        using var request = JsonDocument.Parse(requestMessagesJson);
        var message = Assert.Single(request.RootElement.EnumerateArray().ToArray());
        var content = message.GetProperty("content").EnumerateArray().ToArray();
        var requestAudio = content
            .Single(part => part.TryGetProperty("type", out var type) && type.GetString() == "input_audio")
            .GetProperty("input_audio");
        Assert.Equal("wav", requestAudio.GetProperty("format").GetString());
        Assert.Contains("请逐字转写这段音频", content
            .Single(part => part.TryGetProperty("type", out var type) && type.GetString() == "text")
            .GetProperty("text").GetString(), StringComparison.Ordinal);

        using var metadata = JsonDocument.Parse(metadataJson);
        var root = metadata.RootElement.GetProperty("connectionTestAudio");
        var source = root.GetProperty("source");
        Assert.Equal("j08-connection-test-speech.ogg", source.GetProperty("name").GetString());
        Assert.Equal("ogg", source.GetProperty("format").GetString());
        Assert.Equal(AiConnectionTestService.ConnectionTestMedia.SpeechSampleSha256,
            source.GetProperty("sha256").GetString());
        Assert.Equal(AiConnectionTestService.ConnectionTestMedia.SpeechSample.Length,
            source.GetProperty("bytes").GetInt32());

        var provider = root.GetProperty("provider");
        Assert.Equal("wav", provider.GetProperty("format").GetString());
        Assert.Equal(bytes.LongLength, provider.GetProperty("bytes").GetInt64());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            provider.GetProperty("sha256").GetString());
        var audioId = provider.GetProperty("audioId").GetGuid();
        Assert.Equal($"pim-ai-audio:{audioId:D}", provider.GetProperty("data").GetString());
        Assert.Equal(provider.GetProperty("data").GetString(), requestAudio.GetProperty("data").GetString());
    }

    private static async Task AssertProviderDispatchAsync(HttpClient admin, J08LoopbackProvider provider,
        string scenario, AiConnectionTestResultDto result)
    {
        var detail = await ReadDataAsync<AiRequestLogDetailDto>(
            await admin.GetAsync($"/api/v1/ai/requests/{result.LogId}"));
        using var metadata = JsonDocument.Parse(detail.MetadataJson);
        var requestCaptured = metadata.RootElement.GetProperty("requestBodyCaptured").GetBoolean();
        Assert.True(result.ProviderAttempted,
            $"ASR probe did not reach dispatch: scenario={scenario}, calls={provider.Calls(scenario)}, " +
            $"errorCode={result.ErrorCode}, errorMessage={result.ErrorMessage}, requestCaptured={requestCaptured}");
        Assert.Equal(1, provider.Calls(scenario));
    }

    private static double ReadOggOpusSeconds(byte[] bytes)
    {
        Assert.True(bytes.Length >= 27);
        ushort? preSkip = null;
        ulong? finalGranule = null;
        var offset = 0;
        while (offset + 27 <= bytes.Length)
        {
            Assert.Equal("OggS", Encoding.ASCII.GetString(bytes, offset, 4));
            var flags = bytes[offset + 5];
            var granule = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset + 6, 8));
            var segmentCount = bytes[offset + 26];
            var segmentTableOffset = offset + 27;
            var bodyOffset = segmentTableOffset + segmentCount;
            Assert.True(bodyOffset <= bytes.Length);
            var bodyLength = 0;
            for (var index = 0; index < segmentCount; index++)
                bodyLength += bytes[segmentTableOffset + index];
            var pageEnd = bodyOffset + bodyLength;
            Assert.True(pageEnd <= bytes.Length);

            if (preSkip is null)
            {
                Assert.True(bodyLength >= 12);
                Assert.Equal("OpusHead", Encoding.ASCII.GetString(bytes, bodyOffset, 8));
                preSkip = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(bodyOffset + 10, 2));
            }
            if ((flags & 0x04) != 0) finalGranule = granule;
            offset = pageEnd;
        }

        Assert.Equal(bytes.Length, offset);
        Assert.NotNull(preSkip);
        Assert.NotNull(finalGranule);
        Assert.True(finalGranule.Value >= preSkip.Value);
        return (finalGranule.Value - preSkip.Value) / 48_000d;
    }

    private static async Task<AiModelDto> CreateModelAsync(HttpClient admin, J08LoopbackProvider provider,
        string scenario, string secret, AiModelCapability[]? capabilities = null,
        string model = "j08-loopback-model", int timeoutSeconds = 5, string? asrPresetId = null)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("J08 " + scenario + " " + Guid.NewGuid().ToString("N"),
                provider.Address + "/" + scenario + "/v1", model, true,
                capabilities ?? [AiModelCapability.Text], timeoutSeconds, 64, secret,
                AsrPresetId: asrPresetId));
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        return JsonSerializer.Deserialize<ApiResponse<AiModelDto>>(body, Json)!.Data!;
    }

    private static async Task EnableRuntimeAsync(HttpClient admin)
    {
        var settings = await ReadDataAsync<AiModelSettingsDto>(
            await admin.GetAsync("/api/v1/ai/model-settings"));
        await ReadDataAsync<AiModelSettingsDto>(await admin.PutAsJsonAsync("/api/v1/ai/model-settings",
            new SaveAiModelSettingsRequest(settings.Revision, true, null, null, null)));
    }

    private static async Task<(HttpStatusCode StatusCode, AiConnectionTestResultDto? Result, string Body)>
        PostTestAsync(HttpClient client, Guid modelId, Guid requestId, Guid revision,
            AiModelCapability capability)
    {
        var response = await client.PostAsJsonAsync($"/api/v1/ai/models/{modelId}/connection-test",
            new AiConnectionTestRequest(requestId, revision, capability));
        var body = await response.Content.ReadAsStringAsync();
        var result = response.StatusCode == HttpStatusCode.OK
            ? JsonSerializer.Deserialize<ApiResponse<AiConnectionTestResultDto>>(body, Json)?.Data
            : null;
        return (response.StatusCode, result, body);
    }

    private static async Task<T> ReadDataAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var envelope = JsonSerializer.Deserialize<ApiResponse<T>>(body, Json);
        Assert.NotNull(envelope);
        if (envelope.Data is null) throw new InvalidOperationException("API response contained no data.");
        return envelope.Data!;
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
        _hostGate.Dispose();
    }

    internal sealed class J08AcceptanceHost : IAsyncDisposable
    {
        private readonly string _root;

        private J08AcceptanceHost(TempMigrationDatabase database, J08LoopbackProvider provider,
            WebApplicationFactory<Program> factory, string root)
        {
            Database = database;
            Provider = provider;
            Factory = factory;
            _root = root;
        }

        public TempMigrationDatabase Database { get; }
        public J08LoopbackProvider Provider { get; }
        public WebApplicationFactory<Program> Factory { get; }

        public static async Task<J08AcceptanceHost> CreateAsync()
        {
            var database = await TempMigrationDatabase.CreateAsync("test_j08_acceptance");
            await database.MigrateAsync();
            var provider = new J08LoopbackProvider();
            await provider.StartAsync();
            var root = Path.Combine(Path.GetTempPath(), "pim-j08-acceptance",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            WebApplicationFactory<Program>? factory = null;
            try
            {
                factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
                    builder.UseEnvironment("Test")
                        .UseSetting("DisableHangfire", "true")
                        .UseSetting("Database:Migrations:FailFast", "false")
                        .UseSetting("ConnectionStrings:DefaultConnection", database.ConnectionString)
                        .UseSetting("DataProtection:KeysPath", Path.Combine(root, "keys"))
                        .UseSetting("NativeNotes:StorageRoot", Path.Combine(root, "native-notes"))
                        .UseSetting("ManagedStorage:Root", Path.Combine(root, "managed-storage"))
                        .UseSetting("Logging:LogDir", Path.Combine(root, "logs"))
                        .UseSetting("PIM_OPS_KEY", "j08-temporary-ops-key")
                        .UseSetting("PIM_OPS_RO_CONNECTION", database.ConnectionString)
                        .UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz")
                        .UseSetting("Auth:Setup:LogBootstrapToken", "false"));
                using (var warm = factory.CreateClient())
                {
                    Assert.NotNull(warm);
                }
                return new J08AcceptanceHost(database, provider, factory, root);
            }
            catch
            {
                factory?.Dispose();
                await provider.DisposeAsync();
                await database.DisposeAsync();
                if (Directory.Exists(root)) Directory.Delete(root, true);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Factory.Dispose();
            await Provider.DisposeAsync();
            await Database.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    internal sealed class J08LoopbackProvider : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _authorizations = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _bodies = new(StringComparer.Ordinal);
        private WebApplication? _app;

        public string Address { get; private set; } = "";

        public int Calls(string scenario) => _calls.TryGetValue(scenario, out var value) ? value : 0;

        public string Authorization(string scenario) =>
            _authorizations.TryGetValue(scenario, out var value) ? value : "";

        public string Body(string scenario) =>
            _bodies.TryGetValue(scenario, out var value) ? value : "";

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.MapPost("/{scenario}/v1/chat/completions", HandleAsync);
            await app.StartAsync();
            _app = app;
            Address = app.Urls.Single();
        }

        private async Task<IResult> HandleAsync(string scenario, HttpContext request)
        {
            var body = await new StreamReader(request.Request.Body, Encoding.UTF8).ReadToEndAsync();
            var call = _calls.AddOrUpdate(scenario, 1, static (_, value) => value + 1);
            _authorizations[scenario] = request.Request.Headers.Authorization.ToString();
            _bodies[scenario] = body;

            switch (scenario)
            {
                case "http-401":
                    return Results.Json(new { error = new { message = "synthetic unauthorized" } },
                        statusCode: 401);
                case "http-429":
                    request.Response.Headers["Retry-After"] = "0";
                    return Results.Json(new { error = new { message = "synthetic rate limit" } },
                        statusCode: 429);
                case "http-500":
                    return Results.Json(new { error = new { message = "synthetic server error" } },
                        statusCode: 500);
                case "invalid":
                    return Results.Text("not-json-but-http-200", "application/json");
                case "timeout":
                    await Task.Delay(TimeSpan.FromSeconds(30), request.RequestAborted);
                    return Results.StatusCode(200);
                case "asr-mismatch":
                    return Results.Json(Completion("OK"));
                case "asr-match":
                    return Results.Json(Completion("Connection test."));
                case "asr-empty":
                    return Results.Json(Completion(""));
                case "asr-truncated":
                    return Results.Json(Completion("Connection test.", "length"));
                case "text-truncated":
                    return Results.Json(Completion("OK", "length"));
                case "text-filtered":
                    return Results.Json(Completion("OK", "content_filter"));
                case "audio-understanding-match":
                    return Results.Json(Completion("A red kite is beside a blue cup."));
                case "audio-understanding-truncated":
                    return Results.Json(Completion("A red kite is beside a blue cup.", "length"));
                case "audio-understanding-mismatch":
                    return Results.Json(Completion("The audio has been received."));
                case "revision":
                case "text-main":
                    return Results.Json(Completion("OK"));
                case "vision":
                    return Results.Json(Completion("A red square."));
                case "vision-ignored":
                    return Results.Json(Completion("OK"));
                default:
                    return Results.Json(Completion("OK"));
            }
        }

        private static object Completion(string text, string finishReason = "stop") => new
        {
            id = "chatcmpl-j08-" + Guid.NewGuid().ToString("N"),
            @object = "chat.completion",
            created = 1780000000,
            model = "j08-loopback-model",
            choices = new[]
            {
                new
                {
                    index = 0,
                    finish_reason = finishReason,
                    message = new { role = "assistant", content = text }
                }
            },
            usage = new { prompt_tokens = 2, completion_tokens = 1, total_tokens = 3 }
        };

        public async ValueTask DisposeAsync()
        {
            if (_app is not null) await _app.DisposeAsync();
        }
    }
}
