using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenAI;
using OpenAI.Chat;
using Pim.Core.Ai;
using Pim.Core.Exceptions;

namespace Pim.Infrastructure.Ai.Asr.Mimo;

/// <summary>
/// Synchronous MiMo multimodal transcription. It is a separate preset from the existing
/// <c>mimo-asr</c> preset; registering it is the integration owner's responsibility.
/// </summary>
public sealed class MimoMultimodalPreset(Func<HttpMessageHandler?, HttpClient> invoker) : IAiAsrPreset
{
    public const string PresetId = "mimo-multimodal";
    public const string FlashModel = "mimo-v2.6-flash";
    public const string ProModel = "mimo-v2.6-pro";
    public const int DefaultMaxCompletionTokens = 8192;
    // Base64 uses '+'. The default STJ encoder escapes it as \u002B, inflating large audio
    // requests by five bytes per plus even though the JSON value is unchanged. Keep the wire
    // representation at the finite Base64 budget while still emitting valid JSON.
    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public AiAsrPresetDto Descriptor { get; } = new(PresetId, "1", "MiMo 多模态",
        "https://api.xiaomimimo.com/v1/", "chat/completions", FlashModel,
        Array.AsReadOnly(new[] { FlashModel, ProModel }),
        MimoAudioFormats.Supported,
        Array.AsReadOnly(new[] { "auto", "zh", "en" }), MimoAudioFormats.MaxDecodedBytes, false);

    /// <summary>Flash is the product default; Pro is available but not recommended for long audio.</summary>
    public static bool IsRecommendedForLongAudio(string model) =>
        string.Equals(model, FlashModel, StringComparison.Ordinal);

    public string NormalizeEndpoint(string value)
    {
        var endpoint = AiModelSettingsService.Endpoint(value);
        var uri = new Uri(endpoint);
        var suffix = "/" + Descriptor.OperationPath + "/";
        return uri.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal)
            ? new UriBuilder(uri) { Path = uri.AbsolutePath[..^suffix.Length] + "/" }.Uri.AbsoluteUri
            : endpoint;
    }

    public void ValidateModel(string model)
    {
        if (!Descriptor.Models.Contains(model, StringComparer.Ordinal))
            throw new DomainException(40001, "MiMo多模态预设只允许其已声明的小写模型");
    }

    public string AuditRequest(byte[] sdkBody, AiModelConnection connection, AiAsrInput audio, Guid audioId,
        string language, AiAsrPromptSnapshot? prompt = null)
    {
        var root = JsonNode.Parse(sdkBody)!.AsObject();
        var messages = root["messages"]?.AsArray();
        if (root["model"]?.GetValue<string>() != connection.Model || messages?.Count != 1 ||
            messages[0]?["role"]?.GetValue<string>() != "user")
            throw Mismatch();
        var content = messages[0]?["content"]?.AsArray();
        var audioPart = content?.FirstOrDefault(part => part?["type"]?.GetValue<string>() == "input_audio");
        var textPart = content?.FirstOrDefault(part => part?["type"]?.GetValue<string>() == "text");
        if (audioPart is null || textPart is null) throw Mismatch();
        var input = audioPart["input_audio"]!;
        var data = input["data"]?.GetValue<string>();
        if (audio.RemoteUrl is { } remoteUrl)
        {
            if (!string.Equals(data, remoteUrl, StringComparison.Ordinal)) throw Mismatch();
        }
        else if (!MimoAudioFormats.MatchesDataUrl(audio.Format, data, audio.Bytes)) throw Mismatch();
        if (input["format"]?.GetValue<string>() != audio.Format ||
            root["stream"] is not null && root["stream"]!.GetValue<bool>() is not false)
            throw Mismatch();
        if (!root.TryGetPropertyValue("max_completion_tokens", out var maxTokens) ||
            maxTokens?.GetValue<int>() != connection.MaxOutputTokens) throw Mismatch();
        if (textPart["text"] is not JsonValue textValue ||
            !textValue.TryGetValue<string>(out var text) ||
            prompt is not null && text != prompt.Text ||
            prompt is null && !text.Contains($"language={language}", StringComparison.Ordinal))
            throw Mismatch();
        input["data"] = $"pim-ai-audio:{audioId:D}";
        return root.ToJsonString();
    }

    public async Task<AiAsrProviderResult> TranscribeAsync(AiModelConnection connection, AiAsrInput audio,
        string language, CancellationToken ct, AiAsrPromptSnapshot? prompt = null)
    {
        ValidateModel(connection.Model);
        var maxBytes = audio.IsRemote ? RemoteAudioFetchLimits.HardMaxBytes : Descriptor.MaxAudioBytes;
        if (!Descriptor.Formats.Contains(audio.Format) || !Descriptor.Languages.Contains(language) ||
            audio.Bytes.Length > maxBytes)
            throw new DomainException(40001, "音频格式、语言或大小不符合MiMo多模态预设");

        var payload = BuildRequest(connection.Model, connection.MaxOutputTokens, audio,
            prompt ?? AiAsrPromptTemplate.Normalize().Snapshot(language));
        using var http = invoker(null);
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(connection.Endpoint),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0),
            NetworkTimeout = TimeSpan.FromSeconds(connection.TimeoutSeconds)
        };
        var client = new ChatClient(connection.Model, new ApiKeyCredential(connection.ApiKey), options);
        using var callerScope = AiProviderCircuitBreaker.EnterCallerScopeIfUnscoped(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(connection.TimeoutSeconds));
        var wire = AiTextWireCapture.Current;
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        try
        {
            wire?.Request(payloadBytes);
            if (wire is not null) await wire.AttemptAsync();
            using var content = BinaryContent.Create(BinaryData.FromString(payload));
            var requestOptions = new RequestOptions { CancellationToken = timeout.Token };
            var response = await client.CompleteChatAsync(content, requestOptions);
            var rawBytes = response.GetRawResponse().Content.ToMemory();
            wire?.Response(rawBytes.ToArray(), complete: true);
            var raw = Encoding.UTF8.GetString(rawBytes.Span);
            return MimoMultimodalResponseParser.Parse(raw, audio, connection.Model);
        }
        catch (ClientResultException error) when (error.Status is >= 300 and <= 399)
        {
            throw new MimoBatchException(50204, "MiMo多模态服务返回重定向，已拒绝跟随，避免凭据泄漏");
        }
        catch (ClientResultException error) when (error.Status is >= 100 and <= 599)
        {
            throw new AiAsrProviderHttpException(error.Status,
                $"MiMo多模态返回HTTP {error.Status}，本次未自动重试");
        }
        catch (ClientResultException error) when (error.InnerException is HttpRequestException)
        {
            throw new DomainException(50206, "MiMo多模态连接异常，结果未确认，本次未自动重试");
        }
        catch (OperationCanceledException error) when (error is not AiProviderSendRejectedException &&
            !ct.IsCancellationRequested)
        {
            throw new DomainException(50401, "MiMo多模态请求超时，结果未确认，本次未自动重试");
        }
        catch (AiProviderCircuitOpenException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            throw new DomainException(50206, "MiMo多模态连接异常，结果未确认，本次未自动重试");
        }
    }

    private static string BuildRequest(string model, int maxOutputTokens, AiAsrInput audio, AiAsrPromptSnapshot prompt)
    {
        var data = audio.RemoteUrl ?? MimoAudioFormats.DataUrl(audio.Format, audio.Bytes);
        return JsonSerializer.Serialize(new
        {
            model,
            max_completion_tokens = Math.Clamp(maxOutputTokens, 1, 131072),
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "input_audio", input_audio = new { data, format = audio.Format } },
                        new { type = "text", text = prompt.Text }
                    }
                }
            },
            stream = false
        }, WireJson);
    }

    private static InvalidDataException Mismatch() =>
        new("SDK音频、模型或语言与固定请求不一致，本次未发送");
}

public static class MimoAudioFormats
{
    public const int MaxDecodedBytes = 50 * 1024 * 1024;
    public static readonly IReadOnlyList<string> Supported =
        Array.AsReadOnly(new[] { "wav", "mp3", "flac", "m4a", "ogg" });

    public static string MimeType(string format) => format switch
    {
        "wav" => "audio/wav",
        "mp3" => "audio/mpeg",
        "flac" => "audio/flac",
        "m4a" => "audio/mp4",
        "ogg" => "audio/ogg",
        _ => throw new DomainException(40001, "不支持的MiMo音频格式")
    };

    public static string DataUrl(string format, byte[] bytes) =>
        $"data:{MimeType(format)};base64,{Convert.ToBase64String(bytes)}";

    public static bool MatchesDataUrl(string format, string? data, byte[] bytes)
    {
        var base64 = Convert.ToBase64String(bytes);
        return data == base64 || data == DataUrl(format, bytes) ||
               format == "mp3" && data == $"data:audio/mp3;base64,{base64}";
    }
}
