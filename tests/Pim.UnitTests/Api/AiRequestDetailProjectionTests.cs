using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Api;

public sealed class AiRequestDetailProjectionTests(ITestOutputHelper output)
{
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
        var administrator = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "projection-fixture-c", "admin", Guid.NewGuid().ToString("N"));
        var image = CreateLog(imageOwner.UserId, "ai.vision-call", "pim-ai-image:");
        var audio = CreateLog(audioOwner.UserId, "ai.asr-call", "pim-ai-audio:");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AiRequestLogs.AddRange(image, audio);
            await db.SaveChangesAsync();
        }

        using var imageOwnerClient = AuthRegistrationTestHost.Authed(factory, imageOwner.AccessToken);
        using var ownerResponse = await imageOwnerClient.GetAsync(DetailPath(image.Id));
        Assert.Equal(HttpStatusCode.OK, ownerResponse.StatusCode);
        var ownerEnvelope = await AuthRegistrationTestHost.ReadJsonAsync(ownerResponse);
        var ownerDetail = ownerEnvelope.GetProperty("data");
        Assert.True(HasSameString(ownerDetail, "responseText", image.ResponseText),
            "The owning administrator must receive the stored reply.");
        Assert.True(HasSameString(ownerDetail, "requestMessagesJson", image.RequestMessagesJson),
            "The owning administrator must receive the stored prompt and material reference.");
        RecordShape("administrator", "self / image", ownerResponse, ownerEnvelope);

        using var audioOwnerClient = AuthRegistrationTestHost.Authed(factory, audioOwner.AccessToken);
        using var ordinaryResponse = await audioOwnerClient.GetAsync(DetailPath(audio.Id));
        output.WriteLine($"requester=ordinary, target=self / audio, HTTP={(int)ordinaryResponse.StatusCode}");
        using var unrelatedResponse = await audioOwnerClient.GetAsync(DetailPath(image.Id));
        Assert.Equal(HttpStatusCode.Forbidden, unrelatedResponse.StatusCode);
        using var anonymous = factory.CreateClient();
        using var anonymousResponse = await anonymous.GetAsync(DetailPath(image.Id));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        // Use a separate client for the cross-account detail requests.
        using var adminClient = AuthRegistrationTestHost.Authed(factory, administrator.AccessToken);
        using var missingResponse = await adminClient.GetAsync(DetailPath(Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);
        var imageObservation = await ObserveOtherAccountAsync(adminClient, image, "A / image");
        var audioObservation = await ObserveOtherAccountAsync(adminClient, audio, "B / audio");

        Assert.True(imageObservation && audioObservation,
            "Cross-account detail must omit private fields, prompts, replies and material references. "
            + "The HTTP receipts list the returned field names and the fields containing fixture-only content.");
    }

    private async Task<bool> ObserveOtherAccountAsync(HttpClient client, AiRequestLogEntity log, string target)
    {
        using var response = await client.GetAsync(DetailPath(log.Id));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var envelope = await AuthRegistrationTestHost.ReadJsonAsync(response);
        var detail = envelope.GetProperty("data");
        Assert.True(detail.GetProperty("id").GetGuid() == log.Id);
        Assert.True(detail.GetProperty("userId").GetGuid() == log.UserId);
        Assert.True(HasSameString(detail, "purpose", log.Purpose));
        Assert.True(HasSameString(detail, "model", log.Model));
        Assert.True(HasSameString(detail, "errorCode", log.ErrorCode));
        Assert.Equal(log.TotalTokens, detail.GetProperty("usage").GetProperty("totalTokens").GetInt32());
        RecordShape("cross-account administrator", target, response, envelope);

        string[] diagnostics =
        [
            "id", "userId", "purpose", "model", "status", "startedAt", "initiatedAt", "finishedAt",
            "durationMs", "usage", "errorCode", "errorMessage"
        ];
        var unexpected = Fields(detail).Except(diagnostics, StringComparer.Ordinal).ToArray();
        var contentFields = detail.EnumerateObject()
            .Where(field => field.Value.GetRawText().Contains(log.SourceObjectId, StringComparison.Ordinal))
            .Select(field => field.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        output.WriteLine($"target={target}, unexpected=[{string.Join(", ", unexpected)}], "
            + $"contains fixture-only content=[{string.Join(", ", contentFields)}], material requests=0");
        return unexpected.Length == 0 && contentFields.Length == 0;
    }

    private void RecordShape(string role, string target, HttpResponseMessage response, JsonElement envelope)
    {
        var detail = envelope.GetProperty("data");
        output.WriteLine($"requester={role}, target={target}, HTTP={(int)response.StatusCode}, "
            + $"envelope=[{string.Join(", ", Fields(envelope))}], detail=[{string.Join(", ", Fields(detail))}], "
            + $"usage=[{string.Join(", ", Fields(detail.GetProperty("usage")))}]");
    }

    private static string[] Fields(JsonElement value) =>
        value.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();

    private static bool HasSameString(JsonElement value, string field, string? expected) =>
        value.TryGetProperty(field, out var property) && property.GetString() == expected;

    private static string DetailPath(Guid id) => $"/api/v1/ai/requests/{id:D}";

    private static AiRequestLogEntity CreateLog(Guid owner, string purpose, string materialScheme)
    {
        var marker = Guid.NewGuid().ToString("N");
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
            Model = "fixture-model",
            Status = "failed",
            FinishedAt = DateTimeOffset.UtcNow,
            DurationMs = 25,
            AttemptNumber = 1,
            MaxAttempts = 1,
            RequestMessagesJson = JsonSerializer.Serialize(messages),
            RequestPayloadJson = JsonSerializer.Serialize(new { messages }),
            ResponseRawJson = JsonSerializer.Serialize(new { reply = $"raw-{marker}" }),
            ResponseText = $"reply-{marker}",
            ParsedOutputJson = JsonSerializer.Serialize(new { text = $"parsed-{marker}" }),
            SchemaJsonSnapshot = JsonSerializer.Serialize(new { description = $"schema-{marker}" }),
            SchemaValidationErrorsJson = JsonSerializer.Serialize(new[] { $"validation-{marker}" }),
            ErrorCode = "upstream_http_429",
            ErrorMessage = $"error-{marker}",
            MetadataJson = JsonSerializer.Serialize(new { path = $"private/{marker}" }),
            PromptTokens = 4,
            CompletionTokens = 1,
            TotalTokens = 5
        };
    }
}
