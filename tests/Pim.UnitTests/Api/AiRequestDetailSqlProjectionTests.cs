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
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Api;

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
            var log = CreateLog(ownerId);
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

            var crossCommands = recorder.ForAiRequestLogs();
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
                Assert.Equal(log.RequestMessagesJson, data.GetProperty("requestMessagesJson").GetString());
                Assert.Equal(log.ResponseText, data.GetProperty("responseText").GetString());
                Assert.Equal(log.ParsedOutputJson, data.GetProperty("parsedOutputJson").GetString());
                Assert.Equal(log.SchemaJsonSnapshot, data.GetProperty("schemaJsonSnapshot").GetString());
                Assert.Equal(log.MetadataJson, data.GetProperty("metadataJson").GetString());
                Assert.Equal(log.ErrorMessage, data.GetProperty("errorMessage").GetString());
                Assert.Equal(log.SourceObjectId, data.GetProperty("sourceObjectId").GetString());
            }

            var ownerCommands = recorder.ForAiRequestLogs();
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

    private static AiRequestLogEntity CreateLog(Guid ownerId)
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

        public List<RecordedCommand> ForAiRequestLogs()
        {
            lock (_gate)
            {
                return _commands
                    .Where(c => c.Text.Contains("ai_request_logs", StringComparison.OrdinalIgnoreCase))
                    .Where(c => c.Text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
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
