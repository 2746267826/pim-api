using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Notes;
using Pim.Infrastructure.Data;
using Pim.Module.NoteTaskSuggestions;
using Pim.Module.NoteTaskSuggestions.DTOs;
using Pim.Module.NoteTaskSuggestions.Entities;
using Pim.Module.NoteTaskSuggestions.Services;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteTaskSuggestionEndpointsTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-note-task-suggestion-http",
        Guid.NewGuid().ToString("N"));

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task TestHostDiscoversAuthorizedRoutesAndExportsTypedContract()
    {
        using var factory = AuthRegistrationTestHost.Create(
                AuthRegistrationTestHost.NewDbName("note-task-suggestion-http"))
            .WithWebHostBuilder(builder => builder.UseEnvironment("Test")
                .UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys")));

        using var anonymous = factory.CreateClient();
        var unauthorized = await anonymous.PostAsJsonAsync(
            NoteTaskSuggestionEndpointPaths.Root + "/extractions", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(factory, "task-suggestion-http");
        using var client = AuthRegistrationTestHost.Authed(factory, session.AccessToken);
        var request = new StartNoteTaskSuggestionExtractionRequest(
            Guid.NewGuid(),
            session.UserId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            new string('0', 64),
            new NoteDerivedGenerationConsent(
                Guid.NewGuid(), Guid.NewGuid(), "https://text.invalid/v1", true),
            AcknowledgePossibleCharge: false);

        var rejected = await client.PostAsJsonAsync(
            NoteTaskSuggestionEndpointPaths.Root + "/extractions", request);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var error = await AuthRegistrationTestHost.ReadErrorAsync(rejected);
        Assert.Equal(40001, error.Code);
        Assert.Contains("可能产生费用", error.Message);

        var unavailable = await client.PostAsJsonAsync(
            NoteTaskSuggestionEndpointPaths.Root + "/extractions", request with
            {
                RequestId = Guid.NewGuid(),
                Consent = new NoteDerivedGenerationConsent(
                    Guid.NewGuid(), Guid.NewGuid(), "https://text.invalid/v1", true),
                AcknowledgePossibleCharge = true
            });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        var unavailableError = await AuthRegistrationTestHost.ReadErrorAsync(unavailable);
        Assert.Equal(50301, unavailableError.Code);
        Assert.Contains("后台处理未配置", unavailableError.Message);

        var swagger = await client.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, swagger.StatusCode);
        using var document = JsonDocument.Parse(await swagger.Content.ReadAsStringAsync());
        var paths = document.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty(
            NoteTaskSuggestionEndpointPaths.Root + "/extractions/{id}", out var extractionById));
        Assert.True(extractionById.TryGetProperty("get", out _));
        Assert.True(paths.GetProperty(NoteTaskSuggestionEndpointPaths.Root + "/extractions")
            .TryGetProperty("post", out var create));
        Assert.True(create.TryGetProperty("requestBody", out _));
        Assert.True(create.GetProperty("responses").TryGetProperty("503", out _));
        Assert.True(paths.TryGetProperty(NoteTaskSuggestionEndpointPaths.Root + "/{id}/confirm", out _));
        Assert.True(paths.TryGetProperty(NoteTaskSuggestionEndpointPaths.Root + "/{id}/dismiss", out _));
        Assert.True(paths.TryGetProperty(NoteTaskSuggestionEndpointPaths.Root + "/{id}/restore", out _));
        Assert.True(paths.TryGetProperty(NoteTaskSuggestionEndpointPaths.Root + "/{id}/link-existing", out _));
        Assert.True(paths.TryGetProperty(NoteTaskSuggestionEndpointPaths.Root + "/{id}/recreate", out _));
        Assert.True(paths.TryGetProperty(
            NoteTaskSuggestionEndpointPaths.ImportDerivedRecommendations, out var recommendationImport));
        Assert.True(recommendationImport.TryGetProperty("post", out var importOperation));
        Assert.True(importOperation.GetProperty("responses").TryGetProperty("202", out var importAccepted));
        Assert.True(paths.TryGetProperty(
            NoteTaskSuggestionEndpointPaths.Root + "/derived-recommendations/imports/{id}",
            out var importById));
        Assert.True(importById.TryGetProperty("get", out _));
        Assert.True(paths.TryGetProperty(
            NoteTaskSuggestionEndpointPaths.Root + "/{id}/link-candidates", out _));

        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        Assert.True(schemas.TryGetProperty(nameof(StartNoteTaskSuggestionExtractionRequest), out _));
        Assert.True(schemas.TryGetProperty(nameof(NoteTaskSuggestionDto), out _));
        Assert.True(schemas.TryGetProperty(nameof(NoteTaskSuggestionExtractionDto), out _));
        Assert.True(schemas.TryGetProperty(nameof(NoteTaskSuggestionDerivedImportDto), out _));
        Assert.True(schemas.TryGetProperty(nameof(NoteTaskSuggestionKindDto), out _));
        Assert.True(schemas.TryGetProperty(nameof(NoteTaskSuggestionObjectStateDto), out _));
        Assert.True(schemas.TryGetProperty(nameof(NoteTaskSuggestionDuplicateCandidateDto), out _));
        Assert.True(schemas.TryGetProperty(nameof(ImportNoteDerivedRecommendationsRequest), out _));
        Assert.True(schemas.TryGetProperty(nameof(RecreateNoteTaskSuggestionRequest), out _));
        Assert.True(schemas.TryGetProperty(nameof(NoteTaskSuggestionLinkCandidateListDto), out _));
        var suggestionSchema = schemas.GetProperty(nameof(NoteTaskSuggestionDto));
        foreach (var field in new[]
        {
            "kind", "start", "end", "timeZoneId", "eventId", "sourceReference",
            "actionReference", "stableItemKey", "possibleDuplicates"
        })
            Assert.True(suggestionSchema.GetProperty("properties").TryGetProperty(field, out _));
        var linkedObject = suggestionSchema.GetProperty("properties").GetProperty("linkedObject");
        Assert.True(linkedObject.GetProperty("nullable").GetBoolean());
        var extractionProperties = schemas.GetProperty(nameof(NoteTaskSuggestionExtractionDto))
            .GetProperty("properties");
        Assert.True(extractionProperties.TryGetProperty("sourceKind", out _));
        var extractionSchema = schemas.GetProperty(nameof(NoteTaskSuggestionExtractionDto));
        var extractionRequired = extractionSchema.GetProperty("required").EnumerateArray()
            .Select(value => value.GetString()).ToHashSet(StringComparer.Ordinal);
        foreach (var field in new[] { "modelProfileId", "modelRevision", "modelEndpoint" })
        {
            Assert.Contains(field, extractionRequired);
            var property = extractionProperties.GetProperty(field);
            Assert.False(property.TryGetProperty("nullable", out var nullable) && nullable.GetBoolean());
        }
        var importResponseReference = importAccepted.GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("$ref").GetString();
        Assert.EndsWith(nameof(NoteTaskSuggestionDerivedImportDto) + "ApiResponse", importResponseReference);
        var importProperties = schemas.GetProperty(nameof(NoteTaskSuggestionDerivedImportDto))
            .GetProperty("properties");
        Assert.False(importProperties.TryGetProperty("modelProfileId", out _));
        Assert.False(importProperties.TryGetProperty("modelRevision", out _));
        Assert.False(importProperties.TryGetProperty("modelEndpoint", out _));
        var recreateProperties = schemas.GetProperty(nameof(RecreateNoteTaskSuggestionRequest))
            .GetProperty("properties");
        Assert.True(recreateProperties.TryGetProperty("expectedPreviousTargetId", out _));
        var updateProperties = schemas.GetProperty(nameof(UpdateNoteTaskSuggestionRequest))
            .GetProperty("properties");
        foreach (var field in new[] { "start", "end", "timeZoneId" })
            Assert.True(updateProperties.TryGetProperty(field, out _));
    }

    [SkippableFact]
    public async Task HttpUpdateKeepsWallClockSemanticsAndFailsClosedWithoutAnIanaZone()
    {
        using var factory = AuthRegistrationTestHost.Create(
                AuthRegistrationTestHost.NewDbName("note-task-suggestion-update-http"))
            .WithWebHostBuilder(builder => builder.UseEnvironment("Test")
                .UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys-http")));

        var session = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "task-suggestion-http-update");
        Guid suggestionId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var extraction = new NoteTaskSuggestionExtractionEntity
            {
                UserId = session.UserId,
                RequestId = Guid.NewGuid(),
                RequestFingerprint = NoteTaskSuggestionService.Hash("http-update"),
                NoteId = Guid.NewGuid(),
                ArtifactId = Guid.NewGuid(),
                ArtifactVersionId = Guid.NewGuid(),
                SourceContentSha256 = NoteTaskSuggestionService.Hash("http-content"),
                SourceInputSha256 = NoteTaskSuggestionService.Hash("http-input"),
                SourceManifestSha256 = NoteTaskSuggestionService.Hash("http-manifest"),
                SourceContentMarkdown = "http",
                ModelProfileId = Guid.NewGuid(),
                ModelRevision = Guid.NewGuid(),
                ModelEndpoint = "https://synthetic.invalid/v1",
                PromptVersion = NoteTaskSuggestionPrompt.Version
            };
            var suggestion = new NoteTaskSuggestionEntity
            {
                UserId = session.UserId,
                ExtractionId = extraction.Id,
                Ordinal = 0,
                NoteId = extraction.NoteId,
                ArtifactId = extraction.ArtifactId,
                ArtifactVersionId = extraction.ArtifactVersionId,
                SourceContentSha256 = extraction.SourceContentSha256,
                SourceInputSha256 = extraction.SourceInputSha256,
                SourceManifestSha256 = extraction.SourceManifestSha256,
                Title = "HTTP 无偏移日程",
                Kind = NoteTaskSuggestionKinds.Event,
                Priority = 5,
                Status = NoteTaskSuggestionStatuses.Draft
            };
            db.AddRange(extraction, suggestion);
            await db.SaveChangesAsync();
            suggestionId = suggestion.Id;
        }

        using var client = AuthRegistrationTestHost.Authed(factory, session.AccessToken);
        var revisionJson = JsonDocument.Parse(await (await client.GetAsync(
            $"{NoteTaskSuggestionEndpointPaths.Root}/{suggestionId}"))
            .Content.ReadAsStringAsync())
            .RootElement.GetProperty("data").GetProperty("revision").GetString();
        var missingZone = await client.PutAsync(
            $"{NoteTaskSuggestionEndpointPaths.Root}/{suggestionId}",
            Json("""
                {"expectedRevision":"__REVISION__","title":"HTTP 无偏移日程","priority":5,
                 "start":"2026-11-21T19:00:00","end":"2026-11-21T20:00:00"}
                """.Replace("__REVISION__", revisionJson)));
        Assert.Equal(HttpStatusCode.BadRequest, missingZone.StatusCode);
        var missingError = await AuthRegistrationTestHost.ReadErrorAsync(missingZone);
        Assert.Equal(40001, missingError.Code);
        Assert.Contains("必须提供有效 timeZoneId", missingError.Message);

        var windowsZone = await client.PutAsync(
            $"{NoteTaskSuggestionEndpointPaths.Root}/{suggestionId}",
            Json("""
                {"expectedRevision":"__REVISION__","title":"HTTP 无偏移日程","priority":5,
                 "start":"2026-11-21T19:00:00","end":"2026-11-21T20:00:00",
                 "timeZoneId":"China Standard Time"}
                """.Replace("__REVISION__", revisionJson)));
        Assert.Equal(HttpStatusCode.BadRequest, windowsZone.StatusCode);
        var windowsError = await AuthRegistrationTestHost.ReadErrorAsync(windowsZone);
        Assert.Equal(40001, windowsError.Code);
        Assert.Contains("有效的 IANA 时区", windowsError.Message);

        var accepted = await client.PutAsync(
            $"{NoteTaskSuggestionEndpointPaths.Root}/{suggestionId}",
            Json("""
                {"expectedRevision":"__REVISION__","title":"HTTP 无偏移日程","priority":5,
                 "start":" 2026-11-21t19:00:00 ","end":" 2026-11-21t20:00:00 ",
                 "timeZoneId":"Asia/Shanghai"}
                """.Replace("__REVISION__", revisionJson)));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var body = await AuthRegistrationTestHost.ReadJsonAsync(accepted);
        var data = body.GetProperty("data");
        Assert.Equal("2026-11-21T11:00:00+00:00", data.GetProperty("start").GetString());
        Assert.Equal("2026-11-21T12:00:00+00:00", data.GetProperty("end").GetString());
        Assert.Equal("Asia/Shanghai", data.GetProperty("timeZoneId").GetString());

        var acceptedRevision = data.GetProperty("revision").GetString();
        var explicitOffset = await client.PutAsync(
            $"{NoteTaskSuggestionEndpointPaths.Root}/{suggestionId}",
            Json("""
                {"expectedRevision":"__REVISION__","title":"HTTP 无偏移日程","priority":5,
                 "start":" 2026-11-21t20:00:00+08:00 ","end":" 2026-11-21t21:00:00+08:00 ",
                 "timeZoneId":null}
                """.Replace("__REVISION__", acceptedRevision)));
        Assert.Equal(HttpStatusCode.OK, explicitOffset.StatusCode);
        var offsetData = (await AuthRegistrationTestHost.ReadJsonAsync(explicitOffset))
            .GetProperty("data");
        Assert.Equal("2026-11-21T12:00:00+00:00", offsetData.GetProperty("start").GetString());
        Assert.Equal("2026-11-21T13:00:00+00:00", offsetData.GetProperty("end").GetString());
        Assert.Equal(JsonValueKind.Null, offsetData.GetProperty("timeZoneId").ValueKind);
    }

    private static StringContent Json(string value) =>
        new(value, Encoding.UTF8, "application/json");
}
