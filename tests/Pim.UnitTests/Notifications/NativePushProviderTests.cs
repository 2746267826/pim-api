using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pim.Core.Notifications;
using Pim.Infrastructure.Notifications;
using Xunit;

namespace Pim.UnitTests.Notifications;

public sealed class NativePushProviderTests
{
    [Fact]
    public async Task FcmProvider_ExchangesSignedAssertionAndSendsStableSmallPayload()
    {
        using var rsa = RSA.Create(2048);
        var serviceAccount = JsonSerializer.Serialize(new
        {
            project_id = "pim-test-project",
            client_email = "pim-test@example.invalid",
            private_key = rsa.ExportPkcs8PrivateKeyPem(),
            token_uri = "https://oauth2.googleapis.com/token"
        });
        var recorder = new RecordingHandler(request => request.RequestUri!.Host switch
        {
            "oauth2.googleapis.com" => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"access_token\":\"test-access-token\",\"expires_in\":3600}") },
            "fcm.googleapis.com" => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"name\":\"projects/pim-test-project/messages/0:1234567890%abcdef\"}") },
            _ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        });
        using var http = new HttpClient(recorder) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new FcmNotificationProvider(
            http,
            Options.Create(new FcmOptions { ServiceAccountJson = serviceAccount }),
            NullLogger<FcmNotificationProvider>.Instance);
        var message = new PushNotificationMessage(
            "整理已完成",
            "笔记总结已就绪。",
            "/native-notes/processing?noteId=00000000-0000-0000-0000-000000000001",
            Guid.Parse("00000000-0000-0000-0000-000000000002"),
            NotificationEventTypes.NoteDerivedCompleted,
            "android-test-device",
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Guid.Parse("00000000-0000-0000-0000-000000000003"));
        const string registrationToken = "unit-test-ABCDEFGHIJKLMNOPQRSTUVWXYZ";

        var result = await provider.SendAsync(
            new PushSubscriptionSecret(registrationToken, [], []),
            message,
            CancellationToken.None);

        Assert.Equal(PushSendOutcome.Delivered, result.Outcome);
        Assert.Equal(
            "projects/pim-test-project/messages/0:1234567890%abcdef",
            result.ProviderMessageId);
        Assert.Equal(2, recorder.Requests.Count);
        Assert.Equal("https://oauth2.googleapis.com/token", recorder.Requests[0].Uri);
        Assert.Contains("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer", recorder.Requests[0].Body);
        Assert.Equal("Bearer test-access-token", recorder.Requests[1].Authorization);
        using var document = JsonDocument.Parse(recorder.Requests[1].Body);
        var payload = document.RootElement.GetProperty("message");
        Assert.False(payload.TryGetProperty("notification", out _));
        Assert.Equal("high", payload.GetProperty("android").GetProperty("priority").GetString());
        Assert.Equal(registrationToken, payload.GetProperty("token").GetString());
        var data = payload.GetProperty("data");
        Assert.Equal(message.NotificationId.ToString("D"), data.GetProperty("notificationId").GetString());
        Assert.Equal(message.Title, data.GetProperty("title").GetString());
        Assert.Equal(message.Body, data.GetProperty("body").GetString());
        Assert.Equal(message.SourceRunId.ToString(), data.GetProperty("runId").GetString());
        Assert.Equal(message.DetailUrl, data.GetProperty("detailUrl").GetString());
    }

    [Fact]
    public async Task WnsProvider_UsesStableToastTagAndEscapesServerText()
    {
        var recorder = new RecordingHandler(request => request.RequestUri!.Host switch
        {
            "login.live.com" => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"access_token\":\"test-wns-token\",\"expires_in\":3600}") },
            "notify.windows.com" => WnsAcceptedResponse(),
            _ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        });
        using var http = new HttpClient(recorder) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new WnsNotificationProvider(
            http,
            Options.Create(new WnsOptions
            {
                ClientId = "test-package-sid",
                ClientSecret = "test-client-secret"
            }),
            NullLogger<WnsNotificationProvider>.Instance);
        var notificationId = Guid.Parse("00000000-0000-0000-0000-000000000002");

        var result = await provider.SendAsync(
            new PushSubscriptionSecret("https://notify.windows.com/?token=test-channel", [], []),
            new PushNotificationMessage(
                "标题 & 状态",
                "整理结果可读。",
                "/native-notes/processing?noteId=00000000-0000-0000-0000-000000000001",
                notificationId,
                NotificationEventTypes.NoteDerivedCompleted),
            CancellationToken.None);
        var silentResult = await provider.SendAsync(
            new PushSubscriptionSecret("https://notify.windows.com/?token=test-channel", [], []),
            new PushNotificationMessage(
                "标题 & 状态",
                "整理结果和语音转写均已完成。",
                "/native-notes/processing?noteId=00000000-0000-0000-0000-000000000001",
                notificationId,
                NotificationEventTypes.NoteDerivedCompleted,
                SilentUpdate: true),
            CancellationToken.None);

        Assert.Equal(PushSendOutcome.Delivered, result.Outcome);
        Assert.Equal(PushSendOutcome.Delivered, silentResult.Outcome);
        Assert.Equal("wns-message-1", result.ProviderMessageId);
        Assert.Equal(3, recorder.Requests.Count);
        Assert.Equal("Bearer test-wns-token", recorder.Requests[1].Authorization);
        Assert.Equal(notificationId.ToString("N")[..16], recorder.Requests[1].Headers["X-WNS-Tag"]);
        Assert.Equal("wns/toast", recorder.Requests[1].Headers["X-WNS-Type"]);
        Assert.Contains("标题 &amp; 状态", recorder.Requests[1].Body, StringComparison.Ordinal);
        Assert.Contains("notificationId=00000000-0000-0000-0000-000000000002", recorder.Requests[1].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("test-channel", recorder.Requests[1].Body, StringComparison.Ordinal);
        Assert.False(recorder.Requests[1].Headers.ContainsKey("X-WNS-SuppressPopup"));
        Assert.Equal("true", recorder.Requests[2].Headers["X-WNS-SuppressPopup"]);
        Assert.Equal(recorder.Requests[1].Headers["X-WNS-Tag"],
            recorder.Requests[2].Headers["X-WNS-Tag"]);

        static HttpResponseMessage WnsAcceptedResponse()
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.TryAddWithoutValidation("X-WNS-NotificationId", "wns-message-1");
            return response;
        }
    }

    [Fact]
    public async Task WnsProvider_RejectsNonWnsTargetsBeforeSendingCredentials()
    {
        var recorder = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var http = new HttpClient(recorder);
        var provider = new WnsNotificationProvider(
            http,
            Options.Create(new WnsOptions { ClientId = "sid", ClientSecret = "secret" }),
            NullLogger<WnsNotificationProvider>.Instance);

        var result = await provider.SendAsync(
            new PushSubscriptionSecret("https://example.invalid/collect", [], []),
            new PushNotificationMessage("Title", "Body", null, Guid.NewGuid(), "test"),
            CancellationToken.None);

        Assert.Equal(PushSendOutcome.PermanentFailure, result.Outcome);
        Assert.Empty(recorder.Requests);
    }

    [Fact]
    public async Task WnsProvider_RefreshesCachedTokenAfterAuthenticationRejection()
    {
        var tokenRequestCount = 0;
        var wnsRequestCount = 0;
        var recorder = new RecordingHandler(request =>
        {
            if (request.RequestUri!.Host == "login.live.com")
            {
                tokenRequestCount++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            access_token = $"test-wns-token-{tokenRequestCount}",
                            expires_in = 3600
                        }))
                };
            }

            wnsRequestCount++;
            return new HttpResponseMessage(
                wnsRequestCount == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        });
        using var http = new HttpClient(recorder) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new WnsNotificationProvider(
            http,
            Options.Create(new WnsOptions { ClientId = "test-package-sid", ClientSecret = "test-secret" }),
            NullLogger<WnsNotificationProvider>.Instance);
        var subscription = new PushSubscriptionSecret(
            "https://notify.windows.com/?token=test-channel", [], []);
        var message = new PushNotificationMessage("标题", "状态摘要", null, Guid.NewGuid(), "test");

        var rejected = await provider.SendAsync(subscription, message, CancellationToken.None);
        var retried = await provider.SendAsync(subscription, message, CancellationToken.None);

        Assert.Equal(PushSendOutcome.RetryableFailure, rejected.Outcome);
        Assert.Equal(PushSendOutcome.Delivered, retried.Outcome);
        Assert.Equal(2, tokenRequestCount);
        Assert.Equal(2, wnsRequestCount);
        Assert.Equal("Bearer test-wns-token-1", recorder.Requests[1].Authorization);
        Assert.Equal("Bearer test-wns-token-2", recorder.Requests[3].Authorization);
    }

    [Fact]
    public async Task FcmProvider_RejectsMalformedPrivateKeyWithoutSendingCredentials()
    {
        var serviceAccount = JsonSerializer.Serialize(new
        {
            project_id = "pim-test-project",
            client_email = "pim-test@example.invalid",
            private_key = "not-a-pem-private-key",
            token_uri = "https://oauth2.googleapis.com/token"
        });
        var recorder = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var http = new HttpClient(recorder) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new FcmNotificationProvider(
            http,
            Options.Create(new FcmOptions { ServiceAccountJson = serviceAccount }),
            NullLogger<FcmNotificationProvider>.Instance);

        var result = await provider.SendAsync(
            new PushSubscriptionSecret("registration-token:unit-test-ABCDEFGHIJKLMNOPQRSTUVWXYZ", [], []),
            new PushNotificationMessage("标题", "状态摘要", null, Guid.NewGuid(), "test"),
            CancellationToken.None);

        Assert.Equal(PushSendOutcome.PermanentFailure, result.Outcome);
        Assert.Empty(recorder.Requests);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(
                request.RequestUri?.AbsoluteUri ?? string.Empty,
                body,
                request.Headers.Authorization?.ToString(),
                request.Headers.ToDictionary(
                    header => header.Key,
                    header => string.Join(",", header.Value),
                    StringComparer.OrdinalIgnoreCase)));
            return respond(request);
        }
    }

    private sealed record CapturedRequest(
        string Uri,
        string Body,
        string? Authorization,
        IReadOnlyDictionary<string, string> Headers);
}
