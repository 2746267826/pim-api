using System.Net;
using System.Security;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pim.Core.Notifications;

namespace Pim.Infrastructure.Notifications;

public sealed class WnsNotificationProvider : INotificationPushTransport
{
    private readonly HttpClient _http;
    private readonly WnsOptions _options;
    private readonly ILogger<WnsNotificationProvider> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;

    public WnsNotificationProvider(
        HttpClient http,
        IOptions<WnsOptions> options,
        ILogger<WnsNotificationProvider> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public string Channel => NotificationChannels.Wns;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_options.ClientId) &&
        !string.IsNullOrWhiteSpace(_options.ClientSecret) &&
        Uri.TryCreate(_options.TokenEndpoint, UriKind.Absolute, out var endpoint) &&
        endpoint.Scheme == Uri.UriSchemeHttps &&
        endpoint.Port == 443 &&
        endpoint.IdnHost.Equals("login.live.com", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(endpoint.UserInfo) &&
        string.IsNullOrEmpty(endpoint.Fragment) &&
        string.IsNullOrEmpty(endpoint.Query);

    public string? PublicKey => null;

    public async Task<PushSendResult> SendAsync(
        PushSubscriptionSecret subscription,
        PushNotificationMessage message,
        CancellationToken ct)
    {
        if (!IsConfigured) return PushSendResult.Permanent("provider_not_configured");
        if (!TryValidateChannelUri(subscription.Endpoint, out var channelUri))
            return PushSendResult.Permanent("wns_channel_invalid");

        try
        {
            var accessToken = await GetAccessTokenAsync(ct);
            var launch = $"pim://notifications/open?notificationId={Uri.EscapeDataString(message.NotificationId.ToString("D"))}&eventType={Uri.EscapeDataString(message.EventType)}&categoryKey={Uri.EscapeDataString(message.CategoryKey)}&detailUrl={Uri.EscapeDataString(message.DetailUrl ?? string.Empty)}&noteId={Uri.EscapeDataString(message.SourceNoteId?.ToString("D") ?? string.Empty)}&runId={Uri.EscapeDataString(message.SourceRunId?.ToString("D") ?? string.Empty)}";
            var dismiss = $"pim://notifications/dismiss?notificationId={Uri.EscapeDataString(message.NotificationId.ToString("D"))}";
            var xml = $"<toast launch=\"{SecurityElement.Escape(launch)}\"><visual><binding template=\"ToastGeneric\"><text>{SecurityElement.Escape(message.Title)}</text><text>{SecurityElement.Escape(message.Body)}</text></binding></visual><actions><action content=\"关闭此通知\" arguments=\"{SecurityElement.Escape(dismiss)}\" activationType=\"protocol\" /></actions></toast>";
            using var request = new HttpRequestMessage(HttpMethod.Post, channelUri);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.TryAddWithoutValidation("X-WNS-Type", "wns/toast");
            request.Headers.TryAddWithoutValidation("X-WNS-Cache-Policy", "cache");
            request.Headers.TryAddWithoutValidation("X-WNS-TTL", "2419200");
            request.Headers.TryAddWithoutValidation("X-WNS-Tag", message.NotificationId.ToString("N")[..16]);
            request.Headers.TryAddWithoutValidation("X-WNS-Group", "pim-notifications");
            if (message.SilentUpdate)
                request.Headers.TryAddWithoutValidation("X-WNS-SuppressPopup", "true");
            request.Content = new StringContent(xml, Encoding.UTF8, "text/xml");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)));
            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.IsSuccessStatusCode)
            {
                var messageId = response.Headers.TryGetValues("X-WNS-NotificationId", out var values)
                    ? values.FirstOrDefault()
                    : null;
                return PushSendResult.Delivered(messageId);
            }
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                return PushSendResult.Gone("wns_channel_gone");
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable ||
                (int)response.StatusCode >= 500)
                return PushSendResult.Retryable("wns_temporarily_unavailable");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                InvalidateAccessToken(accessToken);
                return PushSendResult.Retryable("wns_credentials_rejected");
            }
            return PushSendResult.Permanent("wns_request_rejected");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return PushSendResult.Retryable("wns_timeout");
        }
        catch (HttpRequestException error)
        {
            _logger.LogWarning("WNS transport failed ({ErrorType})", error.GetType().Name);
            return PushSendResult.Retryable("wns_transport_error");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            _logger.LogWarning("WNS token endpoint returned an invalid response ({ErrorType})", error.GetType().Name);
            return PushSendResult.Retryable("wns_token_response_invalid");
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

            using var request = new HttpRequestMessage(HttpMethod.Post, _options.TokenEndpoint);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _options.ClientId!,
                ["client_secret"] = _options.ClientSecret!,
                ["scope"] = _options.Scope
            });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)));
            using var response = await _http.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            _accessToken = document.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("WNS token response is empty");
            var lifetime = document.RootElement.TryGetProperty("expires_in", out var expires) &&
                           int.TryParse(expires.ToString(), out var parsedLifetime)
                ? Math.Clamp(parsedLifetime, 60, 86400)
                : 3600;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetime);
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateAccessToken(string rejectedToken)
    {
        if (!string.Equals(_accessToken, rejectedToken, StringComparison.Ordinal)) return;
        _accessToken = null;
        _accessTokenExpiresAt = DateTimeOffset.MinValue;
    }

    private static bool TryValidateChannelUri(string value, out Uri endpoint)
    {
        endpoint = null!;
        if (value.Length > 8192 || !Uri.TryCreate(value, UriKind.Absolute, out var candidate) ||
            candidate.Scheme != Uri.UriSchemeHttps || candidate.Port != 443 ||
            !string.IsNullOrEmpty(candidate.UserInfo) || !string.IsNullOrEmpty(candidate.Fragment) ||
            !(candidate.IdnHost.Equals("notify.windows.com", StringComparison.OrdinalIgnoreCase) ||
              candidate.IdnHost.EndsWith(".notify.windows.com", StringComparison.OrdinalIgnoreCase)))
            return false;
        endpoint = candidate;
        return true;
    }
}
