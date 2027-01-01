using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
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
    public AiStoredResponseContent? StoredResponseContent { get; private set; }
    public bool ResponseContentRedacted { get; private set; }
    public bool ResponseStorageFailed { get; private set; }
    public string? ResponseStorageFailureKind { get; private set; }
    public long ResponseLimitBytes => CanStoreResponse
        ? AiTextResponseLimitHandler.HardMaxBytes
        : AiTextResponseLimitHandler.MaxBytes;
    public bool RequestRejected { get; private set; }
    public bool RequestBodyTooLarge { get; private set; }
    public string? RequestRejectionCode { get; private set; }
    public string? RequestRejectionMessage { get; private set; }
    public bool ProviderAttempted { get; private set; }
    public long? ProviderRequestBodyBytes { get; private set; }
    public string? ProviderRequestBodySha256 { get; private set; }
    public string? ImageMaterialManifestSha256 { get; private set; }
    // A durable worker commits its send marker and starts HTTP dispatch under one owner lease.
    internal Func<Task>? BeforeFirstSend { private get; set; }
    internal Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
        BeforeProviderDispatch { private get; init; }
    private IReadOnlyList<AiVisionAuditImage>? _images;
    private IReadOnlySet<string>? _acceptedImageMediaTypes;
    private long? _maxImageBase64PayloadBytes;
    private IReadOnlySet<string>? _acceptedAudioMediaTypes;
    private long? _maxAudioBase64PayloadBytes;
    private long? _providerRequestBodyLimitBytes;
    private string? _documentedOutputLimitParameter;
    private int? _documentedOutputLimitTokens;
    private IReadOnlyList<AiAudioContextInput>? _audio;
    private Func<byte[], string>? _requestAudit;
    private Func<Stream, CancellationToken, Task<AiStoredResponseContent>>? _storeResponse;
    private string? _responseCredential;
    private IReadOnlyList<AiResponseRedactionRule> _responseRedactions = [];
    private long _requestLimitBytes = 8 * 1024 * 1024;
    private readonly long? _configuredRequestLimitBytes;
    public bool UsesExplicitRequestBodyBudget { get; private set; }
    public long MaxRequestBytes => _requestAudit is not null
        ? Math.Min(_requestLimitBytes, AiTextResponseLimitHandler.AsrRequestBodyResourceLimitBytes)
        : Math.Min(_configuredRequestLimitBytes ?? (_audio is not null
            ? 16 * 1024 * 1024
            : _images is null ? 2 * 1024 * 1024 : AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes),
            AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes);
    public AiTextWireCapture(IReadOnlyList<AiVisionAuditImage>? images = null,
        IReadOnlyList<AiAudioContextInput>? audio = null,
        Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
            beforeProviderDispatch = null, long? maxRequestBytes = null,
        bool useExplicitRequestBodyBudget = false)
    {
        if (maxRequestBytes is <= 0) throw new ArgumentOutOfRangeException(nameof(maxRequestBytes));
        _images = images; _audio = audio; BeforeProviderDispatch = beforeProviderDispatch;
        _configuredRequestLimitBytes = maxRequestBytes;
        UsesExplicitRequestBodyBudget = useExplicitRequestBodyBudget;
        Slot.Value = this;
    }
    public void SetImages(IReadOnlyList<AiVisionAuditImage> images) => _images = images;
    public void SetImageInputCapabilities(IReadOnlyList<string> mediaTypes,
        long? maxBase64PayloadBytes)
    {
        _acceptedImageMediaTypes = mediaTypes.ToHashSet(StringComparer.Ordinal);
        _maxImageBase64PayloadBytes = maxBase64PayloadBytes;
    }
    public void SetProviderRequestBodyLimit(long? maxBytes)
    {
        if (maxBytes is <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _providerRequestBodyLimitBytes = maxBytes;
    }
    public void SetAudioInputCapabilities(IReadOnlyList<string> mediaTypes,
        long? maxBase64PayloadBytes)
    {
        _acceptedAudioMediaTypes = mediaTypes.ToHashSet(StringComparer.Ordinal);
        _maxAudioBase64PayloadBytes = maxBase64PayloadBytes;
    }
    public void SetDocumentedOutputLimitParameter(string parameter, int outputTokens)
    {
        if (string.IsNullOrWhiteSpace(parameter) || outputTokens <= 0)
            throw new ArgumentException("Documented output limit must name a parameter and use a positive token count");
        _documentedOutputLimitParameter = parameter;
        _documentedOutputLimitTokens = outputTokens;
    }
    public void SetImageMaterialManifestHash(string sha256)
    {
        if (!IsSha256(sha256)) throw new ArgumentException("Image manifest hash is invalid", nameof(sha256));
        ImageMaterialManifestSha256 = sha256;
    }
    public void SetAudio(IReadOnlyList<AiAudioContextInput> audio) => _audio = audio;
    internal void SetResponseContentStore(string? credential,
        IReadOnlyList<AiResponseRedactionRule> redactions,
        Func<Stream, CancellationToken, Task<AiStoredResponseContent>> store)
    {
        _responseCredential = credential;
        _responseRedactions = redactions;
        _storeResponse = store;
    }
    internal string? ResponseCredential => _responseCredential;
    internal IReadOnlyList<AiResponseRedactionRule> ResponseRedactions => _responseRedactions;
    internal bool CanStoreResponse => _storeResponse is not null;
    internal void MarkResponseStorageFailed(Exception error)
    {
        ResponseStorageFailed = true;
        ResponseStorageFailureKind = error.GetType().Name;
    }
    internal void MarkResponseBodyComplete(bool complete) => ResponseBodyComplete = complete;
    internal async Task PersistResponseAsync(string path, bool complete, bool redacted)
    {
        ResponseBodyComplete = complete;
        if (_storeResponse is null)
        {
            ResponseStorageFailed = true;
            ResponseStorageFailureKind = "store_unavailable";
            return;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            StoredResponseContent = await _storeResponse(stream, CancellationToken.None);
            ResponseContentRedacted = redacted;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ResponseStorageFailed = true;
            ResponseStorageFailureKind = error.GetType().Name;
        }
    }
    internal void SetBeforeFirstSend(Func<Task> beforeFirstSend) => BeforeFirstSend = beforeFirstSend;
    public void SetAsrAudit(Func<byte[], string> audit, long maxRequestBytes = 8L * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRequestBytes);
        _requestAudit = audit;
        _requestLimitBytes = maxRequestBytes;
        UsesExplicitRequestBodyBudget = true;
    }
    public void Request(byte[] bytes)
    {
        if (_requestAudit is not null)
        {
            try
            {
                RequestBody = _requestAudit(bytes);
                RecordProviderRequestBody(bytes);
            }
            catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
            { RequestRejected = true; throw new InvalidDataException("ASR请求与固定输入不一致，本次未发送", error); }
            return;
        }
        if (_documentedOutputLimitParameter is not null)
            ValidateDocumentedOutputLimit(bytes);
        if (_audio is null && _images is null)
        {
            RequestBody = System.Text.Encoding.UTF8.GetString(bytes);
            RecordProviderRequestBody(bytes);
            return;
        }

        var body = JsonNode.Parse(bytes) as JsonObject ??
            throw new InvalidDataException("SDK 请求正文不是 JSON 对象");
        var messageParts = body["messages"] is JsonArray messages
            ? messages.SelectMany(message => message?["content"] is JsonArray content
                ? content.OfType<JsonObject>() : Enumerable.Empty<JsonObject>()).ToArray()
            : [];
        var audioParts = messageParts
            .Where(part => part["type"]?.GetValue<string>() == "input_audio").ToArray();
        var imageParts = messageParts
            .Where(part => part["type"]?.GetValue<string>() == "image_url").ToArray();

        if (_audio is not null)
        {
            if (audioParts.Length != _audio.Count) RejectAudio();
            for (var index = 0; index < audioParts.Length; index++)
            {
                var input = audioParts[index]["input_audio"] as JsonObject;
                var data = input?["data"]?.GetValue<string>();
                var expected = Convert.ToBase64String(_audio[index].Bytes);
                if (data != expected && data != $"data:{_audio[index].ContentType};base64,{expected}") RejectAudio();
                if (_acceptedAudioMediaTypes is not null &&
                        !_acceptedAudioMediaTypes.Contains(_audio[index].ContentType) ||
                    _maxAudioBase64PayloadBytes is { } maxAudio && expected.Length > maxAudio)
                    RejectAudioBudget();
                if (input?["format"] is JsonNode format &&
                    format.GetValue<string>() != _audio[index].AudioFormat) RejectAudio();
                input!["data"] = $"pim-ai-audio:{index + 1:D5}";
            }
        }
        else if (audioParts.Length > 0)
        {
            RejectAudio();
        }

        // Normalize only the SDK's binary image parts for audit storage. Sent bytes remain untouched.
        // All referenced bytes are separately stored and hashed; text is never summarized/replaced.
        if (_images is not null)
        {
            if (imageParts.Length != _images.Count) Reject();
            for (var index = 0; index < imageParts.Length; index++)
            {
                var dataUrl = imageParts[index]["image_url"]?["url"]?.GetValue<string>();
                if (dataUrl != _images[index].DataUrl) Reject();
                if (_acceptedImageMediaTypes is not null || _maxImageBase64PayloadBytes is not null)
                    ValidateImageInputBudget(dataUrl!);
                imageParts[index]["image_url"]!["url"] = $"pim-ai-image:{_images[index].Id:D}";
            }
        }
        else if (imageParts.Length > 0) Reject();

        RequestBody = body.ToJsonString();
        RecordProviderRequestBody(bytes);
    }
    private void RecordProviderRequestBody(byte[] bytes)
    {
        ProviderRequestBodyBytes = bytes.LongLength;
        ProviderRequestBodySha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
    internal void ValidateProviderRequestBodyLimit(long requestBodyBytes)
    {
        if (_providerRequestBodyLimitBytes is not { } maxBytes || requestBodyBytes <= maxBytes)
            return;

        RequestRejected = true;
        RequestBodyTooLarge = true;
        RequestRejectionCode = "provider_request_body_too_large";
        RequestRejectionMessage =
            "实际 SDK 请求正文超过所选 profile 声明的 provider 上限；请求摘要已记录，未发送模型";
        throw new InvalidDataException(RequestRejectionMessage);
    }
    private void ValidateDocumentedOutputLimit(byte[] bytes)
    {
        using var document = System.Text.Json.JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !root.TryGetProperty(_documentedOutputLimitParameter!, out var value) ||
            !value.TryGetInt32(out var actualTokens) ||
            actualTokens != _documentedOutputLimitTokens)
        {
            RequestRejected = true;
            RequestRejectionCode = "output_limit_parameter_mismatch";
            RequestRejectionMessage =
                "实际 SDK 请求没有按所选模型文档参数提交指定输出 token 上限，本次未发送";
            throw new InvalidDataException(RequestRejectionMessage);
        }
    }
    private static bool IsSha256(string value)
    {
        if (value.Length != 64) return false;
        try { _ = Convert.FromHexString(value); return true; }
        catch (FormatException) { return false; }
    }
    private void Reject()
    {
        RequestRejected = true;
        RequestRejectionCode = "image_manifest_mismatch";
        RequestRejectionMessage = "SDK图片清单与固定材料不一致，本次未发送模型";
        throw new InvalidDataException(RequestRejectionMessage);
    }
    private void RejectAudio()
    {
        RequestRejected = true;
        RequestRejectionCode = "audio_manifest_mismatch";
        RequestRejectionMessage = "SDK音频清单与固定材料不一致，本次未发送模型";
        throw new InvalidDataException(RequestRejectionMessage);
    }
    private void RejectAudioBudget()
    {
        RequestRejected = true;
        RequestRejectionCode = "audio_input_budget_exceeded";
        RequestRejectionMessage = "实际 SDK 音频输入超过所选模型的格式或Base64预算，本次未发送";
        throw new InvalidDataException(RequestRejectionMessage);
    }
    private void ValidateImageInputBudget(string dataUrl)
    {
        const string separator = ";base64,";
        var separatorIndex = dataUrl.IndexOf(separator, StringComparison.Ordinal);
        if (!dataUrl.StartsWith("data:", StringComparison.Ordinal) || separatorIndex < 5)
            RejectImageBudget();
        var mediaType = dataUrl[5..separatorIndex];
        var payloadLength = dataUrl.Length - separatorIndex - separator.Length;
        if (_acceptedImageMediaTypes is not null && !_acceptedImageMediaTypes.Contains(mediaType) ||
            _maxImageBase64PayloadBytes is { } max && payloadLength > max)
            RejectImageBudget();
    }
    private void RejectImageBudget()
    {
        RequestRejected = true;
        RequestRejectionCode = "image_input_budget_exceeded";
        RequestRejectionMessage = "实际 SDK 图片输入超过所选模型的格式或Base64预算，本次未发送";
        throw new InvalidDataException(RequestRejectionMessage);
    }
    internal void RejectRequestBodyTooLarge(string message =
        "实际 SDK 请求正文超过当前应用请求体预算；请求未发送")
    {
        RequestRejected = true;
        RequestRejectionCode = "request_body_too_large";
        RequestRejectionMessage = message;
        RequestBodyTooLarge = true;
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

public sealed record AiStoredResponseContent(string Key, string Sha256, long SizeBytes);

internal sealed record AiResponseRedactionRule(string Value, string Replacement,
    bool AppliesToTranscript = true, bool ExactMatchOnly = false);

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
    public const long MaxRequestBodyBytes = 12L * 1024 * 1024;
    public const long DefaultMaxRequestBodyBytes = MaxRequestBodyBytes;
    public const long PimRequestBodyResourceLimitBytes = 64L * 1024 * 1024;
    // MiMo's 50 MiB decoded audio expands to about 67 MiB before the finite JSON envelope.
    public const long AsrRequestBodyResourceLimitBytes = 72L * 1024 * 1024;
    public const long HardMaxBytes = 64L * 1024 * 1024;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var capture = AiTextWireCapture.Current;
        if (request.Content is { } requestContent)
        {
            byte[] bytes;
            try
            {
                bytes = await ReadAsync(requestContent, capture?.MaxRequestBytes ?? 2 * 1024 * 1024, ct);
            }
            catch (InvalidDataException)
            {
                capture?.RejectRequestBodyTooLarge();
                throw new InvalidDataException(
                    "实际 SDK 请求正文超过所选 provider 或服务端资源上限，未发送模型");
            }
            capture?.Request(bytes);
            capture?.ValidateProviderRequestBodyLimit(bytes.LongLength);
            // H04 profile calls and audited ASR calls supply their own measured request budget.
            // The 12 MiB ceiling is the fallback for calls without an explicit input budget.
            if (bytes.LongLength > MaxRequestBodyBytes &&
                capture?.UsesExplicitRequestBodyBudget != true)
            {
                const string message =
                    "实际 SDK 请求正文超过默认 12 MiB 发送前上限；请求已核验，未发送模型";
                capture?.RejectRequestBodyTooLarge(message);
                throw new InvalidDataException(
                    message);
            }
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
            var replacement = await ReadResponseAsync(original, capture, ct);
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

    private static async Task<HttpContent> ReadResponseAsync(HttpContent content,
        AiTextWireCapture? capture, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var buffer = new byte[64 * 1024];
        var maySpill = capture?.CanStoreResponse == true;
        var max = maySpill ? HardMaxBytes : MaxBytes;
        string? path = null;
        FileStream? file = null;
        long length = 0;
        var contentTransferred = false;
        try
        {
            while (true)
            {
                var remaining = max - length;
                var readLimit = (int)Math.Min(buffer.Length, remaining + 1);
                var read = await stream.ReadAsync(buffer.AsMemory(0, readLimit), ct);
                if (read == 0)
                {
                    if (file is null)
                    {
                        var complete = memory.ToArray();
                        capture?.Response(complete, complete: true);
                        contentTransferred = true;
                        return new ByteArrayContent(complete);
                    }

                    try
                    {
                        await file.FlushAsync(ct);
                        file.Flush(flushToDisk: true);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        capture?.MarkResponseStorageFailed(error);
                        throw;
                    }
                    await PersistLargeResponseAsync(path!, capture!, complete: true);
                    var replacement = new FileBackedResponseContent(path!, length);
                    contentTransferred = true;
                    return replacement;
                }

                if (read > remaining)
                {
                    if (remaining > 0)
                    {
                        (path, file) = await WriteResponseBytesAsync(buffer.AsMemory(0, (int)remaining),
                            memory, path, file, maySpill, capture, ct);
                        length += remaining;
                    }
                    capture?.TooLarge();
                    throw new InvalidDataException("AI响应超过大小上限");
                }

                (path, file) = await WriteResponseBytesAsync(buffer.AsMemory(0, read), memory, path,
                    file, maySpill, capture, ct);
                length += read;
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException ||
                                      error is InvalidDataException || capture?.ResponseStorageFailed == true)
        {
            if (error is InvalidDataException) capture?.TooLarge();
            if (file is null || capture?.ResponseStorageFailed == true)
                capture?.Response(memory.ToArray(), complete: false);
            else
            {
                try
                {
                    await file.FlushAsync(CancellationToken.None);
                    file.Flush(flushToDisk: true);
                    await PersistLargeResponseAsync(path!, capture!, complete: false);
                    if (capture?.ResponseStorageFailed == true)
                        capture.Response(memory.ToArray(), complete: false);
                }
                catch (Exception storageError) when (storageError is not OperationCanceledException)
                {
                    capture?.MarkResponseStorageFailed(storageError);
                    capture?.Response(memory.ToArray(), complete: false);
                }
                finally
                {
                    try { await file.DisposeAsync(); }
                    catch (Exception storageError) when (storageError is not OperationCanceledException)
                    {
                        capture?.MarkResponseStorageFailed(storageError);
                    }
                    file = null;
                }
            }
            throw;
        }
        finally
        {
            if (file is not null) await file.DisposeAsync();
            if (!contentTransferred && path is not null && File.Exists(path)) File.Delete(path);
        }
    }

    private static async Task<(string? Path, FileStream? File)> WriteResponseBytesAsync(
        ReadOnlyMemory<byte> bytes, MemoryStream memory, string? path, FileStream? file,
        bool maySpill, AiTextWireCapture? capture, CancellationToken ct)
    {
        if (file is null && memory.Length + bytes.Length <= MaxBytes)
        {
            await memory.WriteAsync(bytes, ct);
            return (path, file);
        }

        if (!maySpill)
            throw new InvalidDataException("AI响应超过内存捕获上限，受控内容存储不可用");

        try
        {
            if (file is null)
            {
                path = Path.Combine(Path.GetTempPath(), "pim-ai-response-" + Guid.NewGuid().ToString("N") + ".tmp");
                file = CreatePrivateTemporaryFile(path, FileShare.Read | FileShare.Delete,
                    FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
                memory.Position = 0;
                await memory.CopyToAsync(file, ct);
            }

            await file.WriteAsync(bytes, ct);
            return (path, file);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            capture?.MarkResponseStorageFailed(error);
            throw;
        }
    }

    private static async Task PersistLargeResponseAsync(string path, AiTextWireCapture capture, bool complete)
    {
        capture.MarkResponseBodyComplete(complete);
        string? redactedPath = null;
        try
        {
            var redacted = await RedactResponseToFileAsync(path, capture.ResponseCredential,
                capture.ResponseRedactions);
            redactedPath = redacted.Path;
            await capture.PersistResponseAsync(redacted.Path, complete, redacted.Redacted);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            capture.MarkResponseStorageFailed(error);
        }
        finally
        {
            if (redactedPath is not null && File.Exists(redactedPath)) File.Delete(redactedPath);
        }
    }

    private static async Task<(string Path, bool Redacted)> RedactResponseToFileAsync(
        string sourcePath, string? credential, IReadOnlyList<AiResponseRedactionRule> responseRedactions)
    {
        var destinationPath = Path.Combine(Path.GetTempPath(),
            "pim-ai-response-safe-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            try
            {
                await using var jsonSource = File.OpenRead(sourcePath);
                using var document = await System.Text.Json.JsonDocument.ParseAsync(jsonSource,
                    cancellationToken: CancellationToken.None);
                await using var jsonDestination = CreatePrivateTemporaryFile(destinationPath, FileShare.None,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var jsonRedacted = AiResponseContentAudit.WriteSanitizedJson(document, jsonDestination,
                    credential, responseRedactions);
                await jsonDestination.FlushAsync(CancellationToken.None);
                return (destinationPath, jsonRedacted);
            }
            catch (System.Text.Json.JsonException)
            {
                // Provider error bodies can be plain text. The byte pass below still masks
                // credentials and URL/query material when no JSON structure is available.
                if (File.Exists(destinationPath)) File.Delete(destinationPath);
            }

            var patterns = BuildResponseRedactionPatterns(credential, responseRedactions);

            await using var source = File.OpenRead(sourcePath);
            await using var destination = CreatePrivateTemporaryFile(destinationPath, FileShare.None,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (patterns.Length == 0)
            {
                await source.CopyToAsync(destination, CancellationToken.None);
                return (destinationPath, false);
            }

            var maxPatternLength = patterns.Max(pattern => pattern.Value.Length);
            var patternsByFirstByte = patterns.GroupBy(pattern => pattern.Value[0])
                .ToDictionary(group => group.Key, group => group.ToArray());
            var input = new byte[64 * 1024];
            var carry = Array.Empty<byte>();
            var redacted = false;
            while (true)
            {
                var read = await source.ReadAsync(input, CancellationToken.None);
                var combined = new byte[carry.Length + read];
                carry.CopyTo(combined, 0);
                input.AsSpan(0, read).CopyTo(combined.AsSpan(carry.Length));
                var endOfFile = read == 0;
                var safeLength = endOfFile
                    ? combined.Length
                    : Math.Max(0, combined.Length - maxPatternLength + 1);
                using var output = new MemoryStream(safeLength);
                var index = 0;
                while (index < safeLength)
                {
                    ByteResponseRedaction? pattern = null;
                    if (patternsByFirstByte.TryGetValue(combined[index], out var candidates))
                        pattern = candidates.FirstOrDefault(candidate =>
                            index + candidate.Value.Length <= combined.Length &&
                            combined.AsSpan(index, candidate.Value.Length).SequenceEqual(candidate.Value));
                    if (pattern is null)
                    {
                        output.WriteByte(combined[index++]);
                        continue;
                    }

                    output.Write(pattern.Replacement);
                    index += pattern.Value.Length;
                    redacted = true;
                }
                await destination.WriteAsync(output.ToArray(), CancellationToken.None);
                carry = combined.AsSpan(index).ToArray();
                if (endOfFile) break;
            }
            return (destinationPath, redacted);
        }
        catch
        {
            if (File.Exists(destinationPath)) File.Delete(destinationPath);
            throw;
        }
    }

    private static ByteResponseRedaction[] BuildResponseRedactionPatterns(string? credential,
        IReadOnlyList<AiResponseRedactionRule> responseRedactions)
    {
        var patterns = new List<ByteResponseRedaction>();
        if (!string.IsNullOrEmpty(credential))
        {
            var replacement = Encoding.UTF8.GetBytes("[REDACTED_CREDENTIAL]");
            patterns.Add(new(Encoding.UTF8.GetBytes(credential), replacement));
            patterns.Add(new(Encoding.UTF8.GetBytes(
                System.Text.Json.JsonEncodedText.Encode(credential).ToString()), replacement));
        }

        foreach (var redaction in responseRedactions)
            if (redaction.Value.Length > 0)
                patterns.Add(new(Encoding.UTF8.GetBytes(redaction.Value),
                    Encoding.UTF8.GetBytes(redaction.Replacement)));

        if (patterns.Any(pattern => pattern.Value.Length > 4096))
            throw new InvalidDataException("response_redaction_pattern_too_large");

        return patterns.Where(pattern => pattern.Value.Length > 0)
            .OrderByDescending(pattern => pattern.Value.Length)
            .ToArray();
    }

    private sealed record ByteResponseRedaction(byte[] Value, byte[] Replacement);

    private static FileStream CreatePrivateTemporaryFile(string path, FileShare share, FileOptions options)
    {
        var settings = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = share,
            BufferSize = 64 * 1024,
            Options = options
        };
        if (!OperatingSystem.IsWindows())
            settings.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, settings);
    }

    private sealed class FileBackedResponseContent(string path, long length) : HttpContent
    {
        private FileStream? _stream = new(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        protected override bool TryComputeLength(out long computedLength)
        {
            computedLength = length;
            return true;
        }
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            (_stream ?? throw new ObjectDisposedException(nameof(FileBackedResponseContent)))
                .CopyToAsync(stream);
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context,
            CancellationToken cancellationToken) =>
            (_stream ?? throw new ObjectDisposedException(nameof(FileBackedResponseContent)))
                .CopyToAsync(stream, cancellationToken);
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(_stream ?? throw new ObjectDisposedException(nameof(FileBackedResponseContent)));
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            CreateContentReadStreamAsync();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _stream?.Dispose();
                _stream = null;
                if (File.Exists(path)) File.Delete(path);
            }
            base.Dispose(disposing);
        }
    }
}
