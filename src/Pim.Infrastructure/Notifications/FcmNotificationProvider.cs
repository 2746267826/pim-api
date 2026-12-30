using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pim.Core.Notifications;

namespace Pim.Infrastructure.Notifications;

public sealed class FcmNotificationProvider : INotificationPushTransport
{
    private const string MessagingScope = "https://www.googleapis.com/auth/firebase.messaging";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly FcmOptions _options;
    private readonly ILogger<FcmNotificationProvider> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly string? _projectId;
    private readonly string? _clientEmail;
    private readonly string? _privateKey;
    private readonly Uri? _tokenEndpoint;
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;

    public FcmNotificationProvider(
        HttpClient http,
        IOptions<FcmOptions> options,
        ILogger<FcmNotificationProvider> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
        try
        {
            using var document = JsonDocument.Parse(_options.ServiceAccountJson ?? string.Empty);
            var root = document.RootElement;
            _projectId = root.GetProperty("project_id").GetString();
            _clientEmail = root.GetProperty("client_email").GetString();
            _privateKey = root.GetProperty("private_key").GetString();
            var endpointText = root.GetProperty("token_uri").GetString();
            if (Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint) &&
                endpoint.Scheme == Uri.UriSchemeHttps &&
                endpoint.Port == 443 &&
                endpoint.IdnHost.Equals("oauth2.googleapis.com", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrEmpty(endpoint.UserInfo) && string.IsNullOrEmpty(endpoint.Fragment) &&
                string.IsNullOrEmpty(endpoint.Query))
                _tokenEndpoint = endpoint;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            _logger.LogInformation("FCM provider is not configured ({ErrorType})", error.GetType().Name);
        }
    }

    public string Channel => NotificationChannels.Fcm;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_projectId) &&
        !string.IsNullOrWhiteSpace(_clientEmail) &&
        !string.IsNullOrWhiteSpace(_privateKey) &&
        _tokenEndpoint is not null;

    public string? PublicKey => null;

    public async Task<PushSendResult> SendAsync(
        PushSubscriptionSecret subscription,
        PushNotificationMessage message,
        CancellationToken ct)
    {
        if (!IsConfigured) return PushSendResult.Permanent("provider_not_configured");

        try
        {
            var token = await GetAccessTokenAsync(ct);
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"https://fcm.googleapis.com/v1/projects/{Uri.EscapeDataString(_projectId!)}/messages:send");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                message = new
                {
                    token = subscription.Endpoint,
                    data = new Dictionary<string, string>
                    {
                        ["notificationId"] = message.NotificationId.ToString("D"),
                        ["eventType"] = message.EventType,
                        ["categoryKey"] = message.CategoryKey,
                        ["silentUpdate"] = message.SilentUpdate ? "true" : "false",
                        ["title"] = message.Title,
                        ["body"] = message.Body,
                        ["detailUrl"] = message.DetailUrl ?? string.Empty,
                        ["deviceId"] = message.DeviceId ?? string.Empty,
                        ["notificationStatePath"] = $"/api/v1/notifications/{message.NotificationId:D}",
                        ["markReadPath"] = $"/api/v1/notifications/{message.NotificationId:D}/read",
                        ["noteId"] = message.SourceNoteId?.ToString("D") ?? string.Empty,
                        ["runId"] = message.SourceRunId?.ToString("D") ?? string.Empty
                    },
                    android = new { priority = "high" }
                }
            }, Json), Encoding.UTF8, "application/json");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)));
            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.IsSuccessStatusCode)
                return PushSendResult.Accepted(await ReadProviderMessageIdAsync(response, ct));
            if ((int)response.StatusCode == 404 && await HasUnregisteredTokenAsync(response, ct))
                return PushSendResult.Gone("fcm_unregistered");
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable ||
                (int)response.StatusCode >= 500)
                return PushSendResult.Retryable("fcm_temporarily_unavailable");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                InvalidateAccessToken(token);
                return PushSendResult.Retryable("fcm_credentials_rejected");
            }
            return PushSendResult.Permanent("fcm_request_rejected");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return PushSendResult.Retryable("fcm_timeout");
        }
        catch (HttpRequestException error)
        {
            _logger.LogWarning("FCM transport failed ({ErrorType})", error.GetType().Name);
            return PushSendResult.Retryable("fcm_transport_error");
        }
        catch (CryptographicException error)
        {
            _logger.LogError("FCM credential signing failed ({ErrorType})", error.GetType().Name);
            return PushSendResult.Permanent("fcm_credentials_invalid");
        }
        catch (ArgumentException error)
        {
            _logger.LogError("FCM private key is invalid ({ErrorType})", error.GetType().Name);
            return PushSendResult.Permanent("fcm_credentials_invalid");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            _logger.LogWarning("FCM token endpoint returned an invalid response ({ErrorType})", error.GetType().Name);
            return PushSendResult.Retryable("fcm_token_response_invalid");
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        if (_accessToken is not null && _accessTokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
            return _accessToken;

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_accessToken is not null && _accessTokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
                return _accessToken;

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var header = Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\"}"));
            var claims = JsonSerializer.SerializeToUtf8Bytes(new
            {
                iss = _clientEmail,
                scope = MessagingScope,
                aud = _tokenEndpoint!.AbsoluteUri,
                iat = now,
                exp = now + 3600
            }, Json);
            var unsigned = $"{header}.{Base64Url(claims)}";
            using var rsa = RSA.Create();
            rsa.ImportFromPem(_privateKey);
            var signature = rsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var assertion = $"{unsigned}.{Base64Url(signature)}";
            using var request = new HttpRequestMessage(HttpMethod.Post, _tokenEndpoint);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion
            });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)));
            using var response = await _http.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            _accessToken = document.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("FCM token response is empty");
            var lifetime = document.RootElement.TryGetProperty("expires_in", out var expires)
                ? Math.Clamp(expires.GetInt32(), 60, 3600)
                : 3600;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetime);
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static async Task<string?> ReadProviderMessageIdAsync(
        HttpResponseMessage response,
        CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return document.RootElement.TryGetProperty("name", out var name) &&
                   name.ValueKind == JsonValueKind.String
                ? name.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void InvalidateAccessToken(string rejectedToken)
    {
        if (string.Equals(_accessToken, rejectedToken, StringComparison.Ordinal))
        {
            _accessToken = null;
            _accessTokenExpiresAt = DateTimeOffset.MinValue;
        }
    }

    private static async Task<bool> HasUnregisteredTokenAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            return document.RootElement.GetProperty("error").GetProperty("details")
                .EnumerateArray()
                .Any(detail => detail.TryGetProperty("errorCode", out var code) &&
                               code.GetString() == "UNREGISTERED");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }

    private static string Base64Url(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
