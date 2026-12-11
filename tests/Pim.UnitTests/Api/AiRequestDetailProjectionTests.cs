using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Ai;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Api;

public sealed class AiRequestDetailProjectionTests(ITestOutputHelper output)
{
    private static readonly string[] DiagnosticFields =
    [
        "id", "userId", "purpose", "model", "status", "startedAt", "initiatedAt", "finishedAt",
        "durationMs", "usage", "errorCode", "errorMessage"
    ];

    private static readonly string[] OwnerOnlyFields =
    [
        "module", "provider", "requestMessagesJson", "requestPayloadJson", "responseRawJson",
        "responseText", "parsedOutputJson", "schemaName", "schemaVersion", "schemaJsonSnapshot",
        "schemaValidationErrorsJson", "metadataJson", "sourceObjectId", "sourceObjectType",
        "correlationId", "attemptNumber", "maxAttempts"
    ];

    [Fact]
    public async Task CrossAccountAdministratorReceivesOnlyPublicDiagnosticsForImageAndAudioLogs()
    {
        using var factory = AuthRegistrationTestHost.Create(
            AuthRegistrationTestHost.NewDbName("ai-detail-projection"),
            configure: builder => builder.UseEnvironment("Test")
                .UseSetting("Jwt:PrivateKeyPath", string.Empty)
                .UseSetting("Logging:LogLevel:Program", "Warning")
                .UseSetting("Auth:Setup:LogBootstrapToken", "false"));
        var imageOwner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "projection-fixture-a", "admin", Guid.NewGuid().ToString("N"));
        var audioOwner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "projection-fixture-b", "user", Guid.NewGuid().ToString("N"));
        var peerAdministrator = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "projection-fixture-c", "admin", Guid.NewGuid().ToString("N"));
        var inactiveAdministrator = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "projection-fixture-d", "admin", Guid.NewGuid().ToString("N"));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var inactive = await db.Users.IgnoreQueryFilters()
                .SingleAsync(user => user.Id == inactiveAdministrator.UserId);
            inactive.IsActive = false;
            await db.SaveChangesAsync();
        }

        var image = CreateLog(
            imageOwner.UserId, "ai.vision-call", "pim-ai-image:", "failed",
            "upstream_http_429", "image-private-error");
        var audio = CreateLog(
            audioOwner.UserId, "ai.asr-call", "pim-ai-audio:", "failed",
            "vendor_audio_private_500", "audio-private-error");
        var success = CreateLog(
            imageOwner.UserId, "ai.text-call", "pim-ai-image:", "succeeded", null, null);
        var unclaimed = CreateLog(
            null, "ai.text-call", "pim-ai-image:", "failed",
            "legacy_private_code", "unclaimed-private-error");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AiRequestLogs.AddRange(image, audio, success, unclaimed);
            await db.SaveChangesAsync();
        }

        using var imageOwnerClient = AuthRegistrationTestHost.Authed(factory, imageOwner.AccessToken);
        var ownerCall = await CallDetailAsync(imageOwnerClient, image.Id);
        Assert.Equal(HttpStatusCode.OK, ownerCall.Status);
        var ownerDetail = ownerCall.Envelope.GetProperty("data");
        Assert.Equal(image.UserId, ownerDetail.GetProperty("userId").GetGuid());
        Assert.Equal(image.RequestMessagesJson, ownerDetail.GetProperty("requestMessagesJson").GetString());
        Assert.Equal(image.RequestPayloadJson, ownerDetail.GetProperty("requestPayloadJson").GetString());
        Assert.Equal(image.ResponseRawJson, ownerDetail.GetProperty("responseRawJson").GetString());
        Assert.Equal(image.ResponseText, ownerDetail.GetProperty("responseText").GetString());
        Assert.Equal(image.ParsedOutputJson, ownerDetail.GetProperty("parsedOutputJson").GetString());
        Assert.Equal(image.SchemaJsonSnapshot, ownerDetail.GetProperty("schemaJsonSnapshot").GetString());
        Assert.Equal(image.MetadataJson, ownerDetail.GetProperty("metadataJson").GetString());
        Assert.Equal(image.SourceObjectId, ownerDetail.GetProperty("sourceObjectId").GetString());
        Assert.Equal(image.SourceObjectType, ownerDetail.GetProperty("sourceObjectType").GetString());
        Assert.Equal(image.Module, ownerDetail.GetProperty("module").GetString());
        Assert.Equal(image.Provider, ownerDetail.GetProperty("provider").GetString());
        Assert.Equal(image.CorrelationId, ownerDetail.GetProperty("correlationId").GetString());
        Assert.Equal(image.ErrorMessage, ownerDetail.GetProperty("errorMessage").GetString());
        Assert.All(OwnerOnlyFields,
            field => Assert.True(ownerDetail.TryGetProperty(field, out _), $"owner detail must contain {field}"));
        Assert.Contains("pim-ai-image:", ownerCall.Body, StringComparison.Ordinal);
        RecordShape("owner administrator", "self / image", ownerCall);

        using var audioOwnerClient = AuthRegistrationTestHost.Authed(factory, audioOwner.AccessToken);
        var ordinarySelf = await CallDetailAsync(audioOwnerClient, audio.Id);
        Assert.Equal(HttpStatusCode.Forbidden, ordinarySelf.Status);
        var ordinaryOther = await CallDetailAsync(audioOwnerClient, image.Id);
        Assert.Equal(HttpStatusCode.Forbidden, ordinaryOther.Status);
        output.WriteLine(
            $"requester=ordinary owner, target=self / audio, HTTP={(int)ordinarySelf.Status}; "
            + $"target=other / image, HTTP={(int)ordinaryOther.Status}");

        using var inactiveClient = AuthRegistrationTestHost.Authed(factory, inactiveAdministrator.AccessToken);
        var inactiveCall = await CallDetailAsync(inactiveClient, image.Id);
        Assert.Equal(HttpStatusCode.Forbidden, inactiveCall.Status);
        output.WriteLine($"requester=inactive administrator, target=image, HTTP={(int)inactiveCall.Status}");

        using var anonymous = factory.CreateClient();
        var anonymousCall = await CallDetailAsync(anonymous, image.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousCall.Status);
        output.WriteLine($"requester=anonymous, target=image, HTTP={(int)anonymousCall.Status}");

        var recorder = new RecordingHandler();
        using var administratorClient = factory.CreateDefaultClient(recorder);
        administratorClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", peerAdministrator.AccessToken);

        var missingCall = await CallDetailAsync(administratorClient, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, missingCall.Status);
        output.WriteLine($"requester=peer administrator, target=unknown id, HTTP={(int)missingCall.Status}");

        var imageCall = await CallDetailAsync(administratorClient, image.Id);
        Assert.Equal(HttpStatusCode.OK, imageCall.Status);
        var imageDetail = AssertDiagnostic(
            imageCall, image, imageOwner.UserId, "upstream_http_429",
            AiUsageService.PublicDiagnosticErrorMessage(AiRequestStatus.Failed, "upstream_http_429")!,
            expectOwnerId: true);
        Assert.Equal(image.DurationMs!.Value, imageDetail.GetProperty("durationMs").GetInt64());
        Assert.Equal(image.TotalTokens!.Value, imageDetail.GetProperty("usage").GetProperty("totalTokens").GetInt32());
        RecordShape("peer administrator", "other / image", imageCall);

        var audioCall = await CallDetailAsync(administratorClient, audio.Id);
        Assert.Equal(HttpStatusCode.OK, audioCall.Status);
        AssertDiagnostic(
            audioCall, audio, audioOwner.UserId, "vendor_audio_private_500",
            AiUsageService.PublicDiagnosticErrorMessage(AiRequestStatus.Failed, "vendor_audio_private_500")!,
            expectOwnerId: true);
        RecordShape("peer administrator", "other / audio", audioCall);

        var successCall = await CallDetailAsync(administratorClient, success.Id);
        Assert.Equal(HttpStatusCode.OK, successCall.Status);
        var successDetail = successCall.Envelope.GetProperty("data");
        Assert.Equal(
            new[] { "durationMs", "finishedAt", "id", "initiatedAt", "model", "purpose", "startedAt", "status", "usage", "userId" },
            Fields(successDetail));
        Assert.False(successDetail.TryGetProperty("errorCode", out _),
            "A successful cross-account record must not invent an error code.");
        Assert.False(successDetail.TryGetProperty("errorMessage", out _),
            "A successful cross-account record must not invent an error message.");
        AssertNoPrivateFixtureContent(successCall.Body, success);
        RecordShape("peer administrator", "other / success", successCall);

        var unclaimedCall = await CallDetailAsync(administratorClient, unclaimed.Id);
        Assert.Equal(HttpStatusCode.OK, unclaimedCall.Status);
        var unclaimedDetail = AssertDiagnostic(
            unclaimedCall, unclaimed, null, "legacy_private_code",
            AiUsageService.PublicDiagnosticErrorMessage(AiRequestStatus.Failed, "legacy_private_code")!,
            expectOwnerId: false);
        Assert.Equal(
            AiUsageService.PublicDiagnosticErrorMessage(AiRequestStatus.Failed, "legacy_private_code"),
            AiUsageService.PublicDiagnosticErrorMessage(AiRequestStatus.Failed, "vendor_audio_private_500"));
        RecordShape("peer administrator", "unclaimed / legacy", unclaimedCall);

        Assert.Equal(5, recorder.Paths.Count);
        Assert.All(recorder.Paths, path => Assert.False(IsMaterialPath(path), $"material request observed: {path}"));
        Assert.DoesNotContain("pim-ai-image:", imageCall.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("pim-ai-audio:", audioCall.Body, StringComparison.Ordinal);
        AssertAllFieldsSubsetOfDiagnostics(imageDetail);
        AssertAllFieldsSubsetOfDiagnostics(unclaimedDetail);
        output.WriteLine(
            $"requester=peer administrator, material requests={recorder.Paths.Count(path => IsMaterialPath(path))}, "
            + $"paths=[{string.Join(", ", recorder.Paths)}]");
    }

    private JsonElement AssertDiagnostic(
        DetailCall call,
        AiRequestLogEntity log,
        Guid? expectedOwner,
        string expectedErrorCode,
        string expectedErrorMessage,
        bool expectOwnerId)
    {
        var detail = call.Envelope.GetProperty("data");
        var expectedFields = expectOwnerId
            ? DiagnosticFields
            : DiagnosticFields.Where(field => field != "userId").ToArray();

        Assert.Equal(expectedFields.Order(StringComparer.Ordinal), Fields(detail));
        Assert.Equal(log.Id, detail.GetProperty("id").GetGuid());
        if (expectOwnerId)
        {
            Assert.Equal(expectedOwner, detail.GetProperty("userId").GetGuid());
        }
        Assert.Equal(log.Purpose, detail.GetProperty("purpose").GetString());
        Assert.Equal(log.Model, detail.GetProperty("model").GetString());
        Assert.Equal(log.StartedAt, detail.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(log.InitiatedAt!.Value, detail.GetProperty("initiatedAt").GetDateTimeOffset());
        Assert.Equal(log.FinishedAt!.Value, detail.GetProperty("finishedAt").GetDateTimeOffset());
        Assert.Equal(log.DurationMs!.Value, detail.GetProperty("durationMs").GetInt64());
        Assert.Equal(log.TotalTokens!.Value, detail.GetProperty("usage").GetProperty("totalTokens").GetInt32());
        Assert.Equal(expectedErrorCode, detail.GetProperty("errorCode").GetString());
        Assert.Equal(expectedErrorMessage, detail.GetProperty("errorMessage").GetString());
        Assert.NotEqual(log.ErrorMessage, expectedErrorMessage);
        AssertNoPrivateFixtureContent(call.Body, log);
        AssertAllFieldsSubsetOfDiagnostics(detail);
        return detail;
    }

    private static void AssertNoPrivateFixtureContent(string body, AiRequestLogEntity log)
    {
        Assert.DoesNotContain(log.SourceObjectId, body, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(log.ErrorMessage))
        {
            Assert.DoesNotContain(log.ErrorMessage, body, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("pim-ai-image:", body, StringComparison.Ordinal);
        Assert.DoesNotContain("pim-ai-audio:", body, StringComparison.Ordinal);
        Assert.DoesNotContain("requestMessagesJson", body, StringComparison.Ordinal);
        Assert.DoesNotContain("responseRawJson", body, StringComparison.Ordinal);
        Assert.DoesNotContain("metadataJson", body, StringComparison.Ordinal);
        Assert.DoesNotContain("schemaValidationErrorsJson", body, StringComparison.Ordinal);
    }

    private static void AssertAllFieldsSubsetOfDiagnostics(JsonElement detail)
    {
        var unexpected = Fields(detail).Except(DiagnosticFields, StringComparer.Ordinal).ToArray();
        Assert.True(unexpected.Length == 0,
            $"cross-account detail returned non-whitelisted fields: {string.Join(", ", unexpected)}");
    }

    private void RecordShape(string role, string target, DetailCall call)
    {
        var envelope = call.Envelope;
        var detail = envelope.GetProperty("data");
        output.WriteLine($"requester={role}, target={target}, HTTP={(int)call.Status}, "
            + $"envelope=[{string.Join(", ", Fields(envelope))}], detail=[{string.Join(", ", Fields(detail))}], "
            + $"usage=[{string.Join(", ", Fields(detail.GetProperty("usage")))}]");
    }

    private static async Task<DetailCall> CallDetailAsync(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync(DetailPath(id));
        var body = await response.Content.ReadAsStringAsync();
        if (body.Length == 0)
        {
            return new DetailCall(response.StatusCode, body, default);
        }

        using var document = JsonDocument.Parse(body);
        return new DetailCall(response.StatusCode, body, document.RootElement.Clone());
    }

    private static string[] Fields(JsonElement value) =>
        value.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();

    private static bool IsMaterialPath(string path) =>
        path.Contains("/images", StringComparison.Ordinal) || path.Contains("/audio", StringComparison.Ordinal);

    private static string DetailPath(Guid id) => $"/api/v1/ai/requests/{id:D}";

    private static AiRequestLogEntity CreateLog(
        Guid? owner,
        string purpose,
        string materialScheme,
        string status,
        string? errorCode,
        string? errorMessage)
    {
        var marker = Guid.NewGuid().ToString("N");
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        var messages = new[]
        {
            new { role = "system", content = $"system-{marker}" },
            new { role = "user", content = $"input-{marker} {materialScheme}{marker}" }
        };
        return new AiRequestLogEntity
        {
            UserId = owner,
            Module = "ai",
            Purpose = purpose,
            SourceObjectType = "note",
            SourceObjectId = marker,
            Provider = "fixture-provider",
            CorrelationId = $"correlation-{marker}",
            Model = "fixture-model",
            Status = status,
            StartedAt = startedAt,
            InitiatedAt = startedAt.AddSeconds(-1),
            FinishedAt = startedAt.AddSeconds(2),
            DurationMs = 25,
            AttemptNumber = 1,
            MaxAttempts = 1,
            RequestMessagesJson = JsonSerializer.Serialize(messages),
            RequestPayloadJson = JsonSerializer.Serialize(new { messages }),
            ResponseRawJson = JsonSerializer.Serialize(new { reply = $"raw-{marker}" }),
            ResponseText = $"reply-{marker}",
            ParsedOutputJson = JsonSerializer.Serialize(new { text = $"parsed-{marker}" }),
            SchemaName = $"schema-{marker}",
            SchemaVersion = "v1",
            SchemaJsonSnapshot = JsonSerializer.Serialize(new { description = $"schema-{marker}" }),
            SchemaValidationErrorsJson = JsonSerializer.Serialize(new[] { $"validation-{marker}" }),
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            MetadataJson = JsonSerializer.Serialize(new { path = $"private/{marker}" }),
            PromptTokens = 4,
            CompletionTokens = 1,
            TotalTokens = 5
        };
    }

    private sealed record DetailCall(HttpStatusCode Status, string Body, JsonElement Envelope);

    private sealed class RecordingHandler : DelegatingHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri?.AbsolutePath ?? string.Empty);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
