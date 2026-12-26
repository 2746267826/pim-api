using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Pim.Core.Ai;

namespace Pim.Infrastructure.Ai;

public sealed record AiModelConnection(string Endpoint, string Model, string ApiKey, int TimeoutSeconds,
    int MaxOutputTokens)
{
    public override string ToString() => $"AiModelConnection {{ Endpoint = {Endpoint}, Model = {Model}, ApiKey = [protected] }}";
}

public interface IAiProfileChatClientFactory
{
    AiProfileClientLease Create(AiModelConnection connection);
}

public sealed class AiProfileClientLease(IChatClient client, IDisposable? transportOwner = null, ChatClient? rawClient = null) : IDisposable
{
    public IChatClient Client => client;
    public ChatClient? RawClient => rawClient;
    public void Dispose() { client.Dispose(); transportOwner?.Dispose(); }
}

/// <summary>Per logical call, async-flow local capture. Never captures authentication headers.</summary>
public sealed record AiVisionAuditImage(Guid Id, string DataUrl)
{
    public override string ToString() => $"AiVisionAuditImage {{ Id = {Id}, Data = [image] }}";
}

public sealed class AiTextWireCapture : IDisposable
{
    private static readonly AsyncLocal<AiTextWireCapture?> Slot = new();
    private readonly AiTextWireCapture? _previous = Slot.Value;
    public static AiTextWireCapture? Current => Slot.Value;
    public string? RequestBody { get; private set; }
    public string? ResponseBody { get; private set; }
    public bool ResponseBodyComplete { get; private set; }
    public bool ResponseTooLarge { get; private set; }
    public bool RequestRejected { get; private set; }
    public bool ProviderAttempted { get; private set; }
    // A durable worker commits its send marker and starts HTTP dispatch under one owner lease.
    internal Func<Task>? BeforeFirstSend { private get; set; }
    internal Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
        BeforeProviderDispatch { private get; init; }
    private IReadOnlyList<AiVisionAuditImage>? _images;
    private readonly IReadOnlyList<AiAudioContextInput>? _audio;
    private Func<byte[], string>? _requestAudit;
    private long _requestLimitBytes = 8 * 1024 * 1024;
    public long MaxRequestBytes => _requestAudit is not null ? _requestLimitBytes
        : _audio is not null ? 16 * 1024 * 1024
        : _images is null ? 2 * 1024 * 1024 : 12 * 1024 * 1024;
    public AiTextWireCapture(IReadOnlyList<AiVisionAuditImage>? images = null,
        IReadOnlyList<AiAudioContextInput>? audio = null,
        Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
            beforeProviderDispatch = null)
    { _images = images; _audio = audio; BeforeProviderDispatch = beforeProviderDispatch; Slot.Value = this; }
    public void SetImages(IReadOnlyList<AiVisionAuditImage> images) => _images = images;
    internal void SetBeforeFirstSend(Func<Task> beforeFirstSend) => BeforeFirstSend = beforeFirstSend;
    public void SetAsrAudit(Func<byte[], string> audit, long maxRequestBytes = 8L * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRequestBytes);
        _requestAudit = audit;
        _requestLimitBytes = maxRequestBytes;
    }
    public void Request(byte[] bytes)
    {
        if (_requestAudit is not null)
        {
            try { RequestBody = _requestAudit(bytes); }
            catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
            { RequestRejected = true; throw new InvalidDataException("ASR请求与固定输入不一致，本次未发送", error); }
            return;
        }
        if (_audio is not null)
        {
            var audioBody = JsonNode.Parse(bytes)!;
            var audioParts = audioBody["messages"]!.AsArray().SelectMany(m => m?["content"] is JsonArray content
                ? content.OfType<JsonObject>() : Enumerable.Empty<JsonObject>())
                .Where(p => p["type"]?.GetValue<string>() == "input_audio").ToArray();
            if (audioParts.Length != _audio.Count) RejectAudio();
            for (var index = 0; index < audioParts.Length; index++)
            {
                var input = audioParts[index]["input_audio"] as JsonObject;
                var data = input?["data"]?.GetValue<string>();
                var expected = Convert.ToBase64String(_audio[index].Bytes);
                if (data != expected && data != $"data:{_audio[index].ContentType};base64,{expected}") RejectAudio();
                if (input?["format"] is JsonNode format && format.GetValue<string>() != "wav") RejectAudio();
                input!["data"] = $"pim-ai-audio:{index + 1:D5}";
            }
            RequestBody = audioBody.ToJsonString();
            return;
        }
        if (_images is null) { RequestBody = System.Text.Encoding.UTF8.GetString(bytes); return; }
        // Normalize only the SDK's binary image parts for audit storage. Sent bytes remain untouched.
        // All referenced bytes are separately stored and hashed; text is never summarized/replaced.
        var body = JsonNode.Parse(bytes)!;
        var parts = body["messages"]!.AsArray().SelectMany(m => m?["content"] is JsonArray content
            ? content.OfType<JsonObject>() : Enumerable.Empty<JsonObject>())
            .Where(p => p["type"]?.GetValue<string>() == "image_url").ToArray();
        if (parts.Length != _images.Count) Reject();
        for (var index = 0; index < parts.Length; index++)
        {
            if (parts[index]["image_url"]?["url"]?.GetValue<string>() != _images[index].DataUrl) Reject();
            parts[index]["image_url"]!["url"] = $"pim-ai-image:{_images[index].Id:D}";
        }
        RequestBody = body.ToJsonString();
    }
    private void Reject() { RequestRejected = true; throw new InvalidDataException("SDK图片清单与固定材料不一致，本次未发送模型"); }
    private void RejectAudio()
    {
        RequestRejected = true;
        throw new InvalidDataException("SDK音频清单与固定材料不一致，本次未发送模型");
    }
    public void Attempt() => ProviderAttempted = true;
    internal async Task<HttpResponseMessage> DispatchAsync(CancellationToken cancellationToken,
        Func<Task<HttpResponseMessage>> dispatch)
    {
        async Task<HttpResponseMessage> DispatchWithMarkerAsync()
        {
            if (!ProviderAttempted && BeforeFirstSend is not null) await BeforeFirstSend();
            Attempt();
            return await dispatch();
        }

        try
        {
            return BeforeProviderDispatch is null
                ? await DispatchWithMarkerAsync()
                : await BeforeProviderDispatch(cancellationToken, DispatchWithMarkerAsync);
        }
        catch (AiProviderSendRejectedException)
        {
            DiscardRequestBody();
            throw;
        }
    }

    // Non-HTTP ASR adapters use this to commit their durable marker before invoking the provider.
    internal async Task AttemptAsync()
    {
        if (!ProviderAttempted && BeforeFirstSend is not null) await BeforeFirstSend();
        Attempt();
    }
    internal void DiscardRequestBody() => RequestBody = null;
    public void Response(byte[] bytes, bool complete = true)
    {
        ResponseBody = System.Text.Encoding.UTF8.GetString(bytes);
        ResponseBodyComplete = complete;
    }
    public void TooLarge() => ResponseTooLarge = true;
    public void Dispose() => Slot.Value = _previous;
}

/// <summary>Only binds saved settings to the official SDK; protocol/JSON parsing remain in the SDK.</summary>
public sealed class AiProfileChatClientFactory(IHttpClientFactory http) : IAiProfileChatClientFactory
{
    public const string ClientName = "ai-profile-sdk";
    public AiProfileClientLease Create(AiModelConnection connection)
    {
        var transport = http.CreateClient(ClientName);
        try
        {
            var options = new OpenAIClientOptions
            {
                Endpoint = new Uri(connection.Endpoint),
                Transport = new HttpClientPipelineTransport(transport),
                // One click is one SDK transport attempt in this slice. No multiplied retry layers.
                RetryPolicy = new ClientRetryPolicy(0),
                NetworkTimeout = TimeSpan.FromSeconds(connection.TimeoutSeconds)
            };
            var rawClient = new ChatClient(connection.Model, new ApiKeyCredential(connection.ApiKey), options);
            var client = new CallerScopeChatClient(rawClient.AsIChatClient());
            return new(client, transport, rawClient);
        }
        catch { transport.Dispose(); throw; }
    }

    private sealed class CallerScopeChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
    {
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            using var callerScope = AiProviderCircuitBreaker.EnterCallerScopeIfUnscoped(cancellationToken);
            try
            {
                return await base.GetResponseAsync(messages, options, cancellationToken);
            }
            catch (Exception error) when (UnwrapTransport(error) is { } transport)
            {
                ExceptionDispatchInfo.Capture(transport).Throw();
                throw;
            }
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            using var callerScope = AiProviderCircuitBreaker.EnterCallerScopeIfUnscoped(cancellationToken);
            var stream = base.GetStreamingResponseAsync(messages, options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    ChatResponseUpdate update;
                    try
                    {
                        if (!await stream.MoveNextAsync()) yield break;
                        update = stream.Current;
                    }
                    catch (Exception error) when (UnwrapTransport(error) is { } transport)
                    {
                        ExceptionDispatchInfo.Capture(transport).Throw();
                        throw;
                    }
                    yield return update;
                }
            }
            finally
            {
                await stream.DisposeAsync();
            }
        }

        /// <summary>
        /// The OpenAI SDK wraps transport-level failures in <see cref="ClientResultException"/>.
        /// Callers classify the circuit-open and connection failures themselves, so restore the
        /// original exception instead of losing it inside a status-0 wrapper.
        /// </summary>
        private static Exception? UnwrapTransport(Exception error)
        {
            if (error is not ClientResultException { InnerException: { } inner }) return null;
            if (inner is AiProviderSendRejectedException) return inner;
            if (inner is AiProviderCircuitOpenException) return inner;
            return inner is HttpRequestException && error is ClientResultException { Status: <= 0 }
                ? inner
                : null;
        }
    }
}

/// <summary>Bounded non-streaming text responses. A future streaming path must use its own streaming limits.</summary>
public sealed class AiTextResponseLimitHandler : DelegatingHandler
{
    public const int MaxBytes = 4 * 1024 * 1024;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var capture = AiTextWireCapture.Current;
        if (request.Content is { } requestContent)
        {
            var bytes = await ReadAsync(requestContent, capture?.MaxRequestBytes ?? 2 * 1024 * 1024, ct);
            capture?.Request(bytes);
            var replacement = new ByteArrayContent(bytes);
            foreach (var header in requestContent.Headers) replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
            request.Content = replacement; requestContent.Dispose();
        }
        var response = capture is null
            ? await base.SendAsync(request, ct)
            : await capture.DispatchAsync(ct, () => base.SendAsync(request, ct));
        try
        {
            var original = response.Content;
            var bytes = await ReadResponseAsync(original, MaxBytes, capture, ct);
            var replacement = new ByteArrayContent(bytes);
            foreach (var header in original.Headers) replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Content = replacement; original.Dispose(); return response;
        }
        catch { response.Dispose(); throw; }
    }

    private static async Task<byte[]> ReadAsync(HttpContent content, long max, CancellationToken ct)
    {
        if (content.Headers.ContentLength > max) throw new InvalidDataException("AI请求或响应超过大小上限");
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream(); var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct); if (read == 0) break;
            if (memory.Length + read > max) throw new InvalidDataException("AI请求或响应超过大小上限");
            await memory.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return memory.ToArray();
    }

    private static async Task<byte[]> ReadResponseAsync(HttpContent content, long max,
        AiTextWireCapture? capture, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var remaining = max - memory.Length;
                var readLimit = (int)Math.Min(buffer.Length, remaining + 1);
                var read = await stream.ReadAsync(buffer.AsMemory(0, readLimit), ct);
                if (read == 0)
                {
                    var complete = memory.ToArray();
                    capture?.Response(complete, complete: true);
                    return complete;
                }

                if (read > remaining)
                {
                    if (remaining > 0) memory.Write(buffer, 0, (int)remaining);
                    var partial = memory.ToArray();
                    capture?.Response(partial, complete: false);
                    capture?.TooLarge();
                    throw new InvalidDataException("AI响应超过大小上限");
                }

                memory.Write(buffer, 0, read);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException)
        {
            capture?.Response(memory.ToArray(), complete: false);
            throw;
        }
    }
}
