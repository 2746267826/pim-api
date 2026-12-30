using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Ai;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.UnitTests.Harness.RealDb;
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
        var unknownOwned = CreateLog(
            imageOwner.UserId, "ai.vision-call", "pim-ai-image:", "failed",
            "vendor_secret_500", "unknown-owned-private-error");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AiRequestLogs.AddRange(image, audio, success, unclaimed, unknownOwned);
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
        Assert.Equal(image.ErrorCode, ownerDetail.GetProperty("errorCode").GetString());
        Assert.All(OwnerOnlyFields,
            field => Assert.True(ownerDetail.TryGetProperty(field, out _), $"owner detail must contain {field}"));
        Assert.Contains("pim-ai-image:", ownerCall.Body, StringComparison.Ordinal);
        RecordShape("owner administrator", "self / image", ownerCall);

        // The owner keeps the raw stored code/message even when the code is
        // not in the confirmed-public set; only cross-account reads map it.
        var ownerUnknownCall = await CallDetailAsync(imageOwnerClient, unknownOwned.Id);
        Assert.Equal(HttpStatusCode.OK, ownerUnknownCall.Status);
        var ownerUnknownDetail = ownerUnknownCall.Envelope.GetProperty("data");
        Assert.Equal(unknownOwned.ErrorCode, ownerUnknownDetail.GetProperty("errorCode").GetString());
        Assert.Equal(unknownOwned.ErrorMessage, ownerUnknownDetail.GetProperty("errorMessage").GetString());
        RecordShape("owner administrator", "self / unknown-code", ownerUnknownCall);

        using var audioOwnerClient = AuthRegistrationTestHost.Authed(factory, audioOwner.AccessToken);
        var ordinarySelf = await CallDetailAsync(audioOwnerClient, audio.Id);
        Assert.Equal(HttpStatusCode.OK, ordinarySelf.Status);
        var ordinarySelfDetail = ordinarySelf.Envelope.GetProperty("data");
        Assert.Equal(audio.UserId, ordinarySelfDetail.GetProperty("userId").GetGuid());
        Assert.Equal(audio.RequestMessagesJson, ordinarySelfDetail.GetProperty("requestMessagesJson").GetString());
        Assert.Equal(audio.ResponseText, ordinarySelfDetail.GetProperty("responseText").GetString());
        var ordinaryOther = await CallDetailAsync(audioOwnerClient, image.Id);
        Assert.Equal(HttpStatusCode.NotFound, ordinaryOther.Status);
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
        // Unknown stored codes must be mapped away entirely: the raw code
        // may not appear anywhere in the cross-account HTTP body, while the
        // fixed public reason (fallback for this code) still shows.
        var audioDetail = AssertDiagnostic(
            audioCall, audio, audioOwner.UserId, null,
            AiUsageService.PublicDiagnosticErrorMessage(AiRequestStatus.Failed, "vendor_audio_private_500")!,
            expectOwnerId: true);
        Assert.False(audioDetail.TryGetProperty("errorCode", out _),
            "an unconfirmed stored error code must be omitted cross-account");
        Assert.DoesNotContain("vendor_audio_private_500", audioCall.Body, StringComparison.Ordinal);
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
            unclaimedCall, unclaimed, null, null,
            AiUsageService.PublicDiagnosticErrorMessage(AiRequestStatus.Failed, "legacy_private_code")!,
            expectOwnerId: false);
        Assert.False(unclaimedDetail.TryGetProperty("errorCode", out _),
            "a legacy internal error code must be omitted cross-account");
        Assert.DoesNotContain("legacy_private_code", unclaimedCall.Body, StringComparison.Ordinal);
        Assert.Equal(
            AiUsageService.PublicDiagnosticErrorMessage(AiRequestStatus.Failed, "legacy_private_code"),
            AiUsageService.PublicDiagnosticErrorMessage(AiRequestStatus.Failed, "vendor_audio_private_500"));
        RecordShape("peer administrator", "unclaimed / legacy", unclaimedCall);

        var unknownOwnedCall = await CallDetailAsync(administratorClient, unknownOwned.Id);
        Assert.Equal(HttpStatusCode.OK, unknownOwnedCall.Status);
        var unknownOwnedDetail = AssertDiagnostic(
            unknownOwnedCall, unknownOwned, imageOwner.UserId, null,
            AiUsageService.PublicDiagnosticErrorMessage(AiRequestStatus.Failed, "vendor_secret_500")!,
            expectOwnerId: true);
        Assert.False(unknownOwnedDetail.TryGetProperty("errorCode", out _),
            "an unconfirmed stored error code must be omitted cross-account even for an owned record");
        Assert.DoesNotContain("vendor_secret_500", unknownOwnedCall.Body, StringComparison.Ordinal);
        RecordShape("peer administrator", "other / unknown-code", unknownOwnedCall);

        Assert.Equal(6, recorder.Paths.Count);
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
        string? expectedErrorCode,
        string expectedErrorMessage,
        bool expectOwnerId)
    {
        var detail = call.Envelope.GetProperty("data");
        var expectedFields = DiagnosticFields
            .Where(field => expectOwnerId || field != "userId")
            .Where(field => expectedErrorCode is not null || field != "errorCode")
            .ToArray();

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
        if (expectedErrorCode is not null)
        {
            Assert.Equal(expectedErrorCode, detail.GetProperty("errorCode").GetString());
        }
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

/// <summary>
/// J03 数据库最小投影回归（真实 PostgreSQL）：跨账号详情不得在 SQL 层读取
/// 完整详情列；归属本人时才允许第二次完整投影。InMemory provider 无法验证
/// EF 翻译出的真实 SELECT 列集合，因此本用例走真实迁移链 + EF command
/// interceptor 观察实际发往 Npgsql 的命令文本。
/// </summary>
[Trait("DataSource", "RealDb")]
public sealed class AiRequestDetailSqlProjectionTests(ITestOutputHelper output)
{
    /// <summary>诊断投影允许的物理列（与字段矩阵的诊断 DTO 一一对应）。</summary>
    private static readonly string[] DiagnosticColumns =
    [
        "id", "user_id", "purpose", "model", "status", "started_at", "initiated_at",
        "finished_at", "duration_ms", "prompt_tokens", "completion_tokens",
        "total_tokens", "estimated_cost", "currency", "error_code"
    ];

    /// <summary>完整详情列在跨账号 SELECT 中必须一次都不出现。</summary>
    private static readonly string[] ForbiddenDetailColumns =
    [
        "request_messages_json", "request_payload_json", "response_raw_json",
        "response_text", "parsed_output_json", "schema_name", "schema_version",
        "schema_json_snapshot", "schema_validation_errors_json", "metadata_json",
        "error_message", "source_object_type", "source_object_id", "provider",
        "module", "litellm_request_id", "correlation_id", "attempt_number",
        "max_attempts", "client_request_id", "model_profile_id",
        "model_profile_name", "model_endpoint", "model_revision",
        "provider_connection_id", "finish_reason", "content_redacted",
        "input_chars", "output_chars", "input_hash", "output_hash",
        "execution_expires_at"
    ];

    [SkippableFact]
    public async Task CrossAccountDetailSelectsOnlyDiagnosticColumnsAndOwnerLoadsFullDetail()
    {
        await using var database = await TempMigrationDatabase.CreateAsync("test_j03_sql_projection");
        await database.MigrateAsync();

        var recorder = new SqlRecorder();
        var storageRoot = Path.Combine(
            Path.GetTempPath(), "pim-j03-sql-projection", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storageRoot);
        try
        {
            using var factory = CreateHost(database.ConnectionString, storageRoot, recorder);
            var ownerId = Guid.NewGuid();
            var peerId = Guid.NewGuid();
            var log = CreateSqlLog(ownerId);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
                db.Users.AddRange(
                    NewUser(ownerId, "j03-sql-owner"),
                    NewUser(peerId, "j03-sql-peer"));
                db.AiRequestLogs.Add(log);
                await db.SaveChangesAsync();
            }

            // --- cross-account read: exactly one SELECT on ai_request_logs,
            //     and its column set is precisely the diagnostic whitelist.
            recorder.Clear();
            using (var peer = Authed(factory, peerId))
            {
                using var response = await peer.GetAsync($"/api/v1/ai/requests/{log.Id:D}");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = await response.Content.ReadAsStringAsync();
                using var document = JsonDocument.Parse(body);
                var data = document.RootElement.GetProperty("data");
                Assert.Equal(log.ErrorCode, data.GetProperty("errorCode").GetString());
                Assert.Equal(
                    AiUsageServicePublicMessageFor(log.ErrorCode),
                    data.GetProperty("errorMessage").GetString());
                Assert.DoesNotContain(log.ErrorMessage!, body, StringComparison.Ordinal);
                Assert.DoesNotContain("requestMessagesJson", body, StringComparison.Ordinal);
            }

            var crossCommands = recorder.ForAiRequestLogs(log.Id);
            Assert.True(crossCommands.Count >= 1,
                "cross-account detail must issue at least one ai_request_logs SELECT");
            foreach (var command in crossCommands)
            {
                output.WriteLine($"cross-account SQL: {command.Text}");
                output.WriteLine(
                    $"cross-account params: {string.Join(", ", command.Parameters)}");
                Assert.False(
                    command.Text.Contains("UPDATE ai_request_logs", StringComparison.OrdinalIgnoreCase),
                    "cross-account detail must not write ai_request_logs");
                Assert.Equal(
                    DiagnosticColumns.Order(StringComparer.Ordinal).ToArray(),
                    SelectedColumns(command.Text).Order(StringComparer.Ordinal).ToArray());
                Assert.All(ForbiddenDetailColumns,
                    column => Assert.DoesNotContain(column, command.Text, StringComparison.Ordinal));
            }

            // --- owner read: probe is whitelisted; only after ownership is
            //     confirmed may a second, full-detail SELECT run.
            recorder.Clear();
            using (var owner = Authed(factory, ownerId))
            {
                using var response = await owner.GetAsync($"/api/v1/ai/requests/{log.Id:D}");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = await response.Content.ReadAsStringAsync();
                using var document = JsonDocument.Parse(body);
                var data = document.RootElement.GetProperty("data");
                // jsonb columns return with PostgreSQL spacing; compare JSON
                // semantics, not the raw stored string.
                AssertJsonEqual(log.RequestMessagesJson, data.GetProperty("requestMessagesJson").GetString());
                Assert.Equal(log.ResponseText, data.GetProperty("responseText").GetString());
                AssertJsonEqual(log.ParsedOutputJson, data.GetProperty("parsedOutputJson").GetString());
                AssertJsonEqual(log.SchemaJsonSnapshot, data.GetProperty("schemaJsonSnapshot").GetString());
                AssertJsonEqual(log.MetadataJson, data.GetProperty("metadataJson").GetString());
                Assert.Equal(log.ErrorMessage, data.GetProperty("errorMessage").GetString());
                Assert.Equal(log.SourceObjectId, data.GetProperty("sourceObjectId").GetString());
            }

            var ownerCommands = recorder.ForAiRequestLogs(log.Id);
            output.WriteLine(
                $"owner ai_request_logs SELECT count: {ownerCommands.Count}");
            foreach (var command in ownerCommands)
            {
                output.WriteLine($"owner SQL: {command.Text}");
            }

            var probeCommand = Assert.Single(ownerCommands,
                c => SelectedColumns(c.Text).Order(StringComparer.Ordinal)
                    .SequenceEqual(DiagnosticColumns.Order(StringComparer.Ordinal)));
            var fullCommand = Assert.Single(ownerCommands,
                c => c.Text.Contains("request_messages_json", StringComparison.Ordinal));
            Assert.True(
                ownerCommands.IndexOf(probeCommand) < ownerCommands.IndexOf(fullCommand),
                "the full-detail SELECT must run only after the ownership probe");
            Assert.All(
                ownerCommands.TakeWhile(c => c != fullCommand),
                c => Assert.All(ForbiddenDetailColumns,
                    column => Assert.DoesNotContain(column, c.Text, StringComparison.Ordinal)));
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    private static string AiUsageServicePublicMessageFor(string? errorCode)
        => Pim.Infrastructure.Ai.AiUsageService.PublicDiagnosticErrorMessage(
            AiRequestStatus.Failed, errorCode)!;

    private static string[] SelectedColumns(string sql)
    {
        // e.g. SELECT a.id, a.user_id, a.purpose ... FROM ai_request_logs AS a
        var match = Regex.Match(sql, @"SELECT\s+(.+?)\s+FROM\s+ai_request_logs\b",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.True(match.Success, $"cannot locate SELECT list in: {sql}");
        var columns = new List<string>();
        foreach (var part in match.Groups[1].Value.Split(','))
        {
            var trimmed = part.Trim();
            var dot = trimmed.LastIndexOf('.');
            var column = (dot >= 0 ? trimmed[(dot + 1)..] : trimmed).Trim().Trim('"').ToLowerInvariant();
            var space = column.IndexOf(' ');
            if (space > 0)
            {
                column = column[..space];
            }

            columns.Add(column.Trim('"'));
        }

        return columns.ToArray();
    }

    private static WebApplicationFactory<Program> CreateHost(
        string connectionString,
        string storageRoot,
        SqlRecorder recorder)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("DisableHangfire", "true");
            builder.UseSetting("Database:Migrations:FailFast", "false");
            builder.UseSetting("GitHub:Repo", "invalid/invalid-test-repo-xyz");
            builder.UseSetting("ConnectionStrings:DefaultConnection", connectionString);
            builder.UseSetting("NativeNotes:StorageRoot", Path.Combine(storageRoot, "materials"));
            builder.UseSetting("ManagedStorage:Root", Path.Combine(storageRoot, "managed-storage"));
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(storageRoot, "keys"));
            builder.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(
                    d => d.ServiceType == typeof(DbContextOptions<PimDbContext>));
                if (descriptor is not null)
                {
                    services.Remove(descriptor);
                }

                services.AddDbContext<PimDbContext>(options =>
                {
                    options.UseNpgsql(connectionString);
                    options.AddInterceptors(
                        new Pim.Infrastructure.Data.UtcDateTimeOffsetParameterInterceptor(),
                        recorder);
                });
            });
        });

    private static HttpClient Authed(WebApplicationFactory<Program> factory, Guid userId)
    {
        var jwt = factory.Services.GetRequiredService<JwtService>();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", jwt.GenerateAccessToken(userId, $"j03-sql-{userId:N}", "admin"));
        return client;
    }

    private static UserEntity NewUser(Guid id, string username) => new()
    {
        Id = id,
        Username = username,
        Email = $"{username}@example.invalid",
        PasswordHash = "not-used-in-sql-projection-test",
        DisplayName = username,
        Role = "admin",
        IsActive = true
    };

    private static AiRequestLogEntity CreateSqlLog(Guid ownerId)
    {
        var marker = Guid.NewGuid().ToString("N");
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        return new AiRequestLogEntity
        {
            UserId = ownerId,
            Module = "ai",
            Purpose = "ai.sql-projection",
            SourceObjectType = "note",
            SourceObjectId = $"source-{marker}",
            Provider = "fixture-provider",
            CorrelationId = $"correlation-{marker}",
            Model = "fixture-model",
            Status = "failed",
            StartedAt = startedAt,
            InitiatedAt = startedAt.AddSeconds(-1),
            FinishedAt = startedAt.AddSeconds(2),
            DurationMs = 25,
            AttemptNumber = 1,
            MaxAttempts = 1,
            RequestMessagesJson = JsonSerializer.Serialize(new[]
            {
                new { role = "user", content = $"input-{marker}" }
            }),
            RequestPayloadJson = JsonSerializer.Serialize(new { marker }),
            ResponseRawJson = JsonSerializer.Serialize(new { reply = $"raw-{marker}" }),
            ResponseText = $"reply-{marker}",
            ParsedOutputJson = JsonSerializer.Serialize(new { text = $"parsed-{marker}" }),
            SchemaName = $"schema-{marker}",
            SchemaVersion = "v1",
            SchemaJsonSnapshot = JsonSerializer.Serialize(new { description = $"schema-{marker}" }),
            SchemaValidationErrorsJson = JsonSerializer.Serialize(new[] { $"validation-{marker}" }),
            ErrorCode = "upstream_http_429",
            ErrorMessage = $"stored-free-text-{marker}",
            MetadataJson = JsonSerializer.Serialize(new { path = $"private/{marker}" }),
            PromptTokens = 4,
            CompletionTokens = 1,
            TotalTokens = 5
        };
    }

    private static void AssertJsonEqual(string? expectedJson, string? actualJson)
    {
        Assert.False(string.IsNullOrWhiteSpace(expectedJson), "expected JSON must not be blank");
        Assert.False(string.IsNullOrWhiteSpace(actualJson), "actual JSON must not be blank");
        using var expected = JsonDocument.Parse(expectedJson!);
        using var actual = JsonDocument.Parse(actualJson!);
        // GetRawText would keep PostgreSQL's jsonb spacing; reserialize both
        // sides compactly so only JSON semantics are compared.
        Assert.Equal(
            JsonSerializer.Serialize(expected.RootElement),
            JsonSerializer.Serialize(actual.RootElement));
    }

    private sealed record RecordedCommand(string Text, string[] Parameters);

    /// <summary>Records every EF command so the test can assert the real SELECT list.</summary>
    private sealed class SqlRecorder : DbCommandInterceptor
    {
        private readonly object _gate = new();
        private readonly List<RecordedCommand> _commands = [];

        public void Clear()
        {
            lock (_gate)
            {
                _commands.Clear();
            }
        }

        public List<RecordedCommand> ForAiRequestLogs(Guid requestId)
        {
            lock (_gate)
            {
                return _commands
                    .Where(c => c.Text.Contains("ai_request_logs", StringComparison.OrdinalIgnoreCase))
                    .Where(c => c.Text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                    .Where(c => c.Text.Contains("WHERE a.id =", StringComparison.OrdinalIgnoreCase))
                    .Where(c => c.Parameters.Any(parameter =>
                        parameter.Contains(requestId.ToString(), StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }
        }

        private void Record(DbCommand command)
        {
            var parameters = command.Parameters
                .Cast<DbParameter>()
                .Select(p => $"{p.ParameterName}={p.Value}")
                .ToArray();
            lock (_gate)
            {
                _commands.Add(new RecordedCommand(command.CommandText, parameters));
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }
    }
}
