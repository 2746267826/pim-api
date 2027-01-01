using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Operations;
using Pim.Module.Mcp.Entities;
using Pim.Module.Mcp.Services;
using Xunit;

namespace Pim.UnitTests.Mcp;

/// <summary>
/// Executor behavior tests (Python reference parity): param validation, response
/// shaping, redaction, truncation, local pagination, auth outcomes, special tools.
/// Uses a scripted in-process pipeline plus a real McpClientService over InMemory EF.
/// </summary>
public sealed class McpToolExecutorTests : IDisposable
{
    private sealed record ScriptedResponse(
        int Status,
        string Body,
        string ContentType = "application/json",
        Exception? Failure = null,
        string? BatchId = null);

    private readonly PimDbContext _db;
    private readonly JwtService _jwt;
    private readonly McpClientService _verifyService;
    private readonly Guid _owner;
    private string _clientToken = string.Empty;

    private readonly List<(string Method, string Path, string? Query, string? Body, string? Auth)> _requests = new();
    private readonly Dictionary<string, ScriptedResponse> _routes = new();
    private McpToolExecutor _executor = null!;
    private HttpContext? _httpContext;
    private int _requestSequence;

    public McpToolExecutorTests()
    {
        PimDbContext.RegisterModuleAssembly(typeof(McpClientEntity).Assembly);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase("mcp-executor-" + Guid.NewGuid())
            .Options;
        _db = new PimDbContext(options);
        var env = new StubHostEnvironment();
        _jwt = new JwtService(new ConfigurationBuilder().Build(), env, NullLogger<JwtService>.Instance);
        _verifyService = new McpClientService(_db, new AuditLogService(_db), _jwt);
        _owner = Guid.NewGuid();
        _db.Users.Add(new UserEntity { Id = _owner, Username = "alice", Email = "a@b.com", PasswordHash = "x", Role = "admin" });
        _db.SaveChanges();
    }

    private string? _tokenDir;

    public void Dispose()
    {
        _jwt.Dispose();
        _db.Dispose();
        if (_tokenDir is not null)
            Directory.Delete(_tokenDir, recursive: true);
    }

    private string TokenFileDir(string? token)
    {
        _tokenDir = Path.Combine(Path.GetTempPath(), "mcp-executor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tokenDir);
        if (token is not null)
            File.WriteAllText(Path.Combine(_tokenDir, ".token"), token);
        return _tokenDir;
    }

    private void CreateExecutor(
        bool http = true,
        bool withWritePermission = false,
        bool withReadPermission = true,
        string? stdioToken = null,
        string? stdioTokenDir = null,
        string? stdioMcpToken = null,
        bool stdioUseRegisteredMcpToken = false)
    {
        var client = _verifyService.CreateAsync("executor-test", _owner).GetAwaiter().GetResult();
        _clientToken = client.Token;

        if (withWritePermission)
        {
            var perms = Pim.Module.Mcp.Services.McpToolCatalog.DefaultPermissions();
            perms["write"] = perms["write"].ToDictionary(kv => kv.Key, kv => true);
            if (!withReadPermission)
                perms["read"] = perms["read"].ToDictionary(kv => kv.Key, kv => false);
            _verifyService.UpdateAsync(client.Client.Id, null, perms, _owner).GetAwaiter().GetResult();
        }
        else if (!withReadPermission)
        {
            var perms = Pim.Module.Mcp.Services.McpToolCatalog.DefaultPermissions();
            perms["read"] = perms["read"].ToDictionary(kv => kv.Key, kv => false);
            _verifyService.UpdateAsync(client.Client.Id, null, perms, _owner).GetAwaiter().GetResult();
        }

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider();
        var dispatcher = new McpInProcessDispatcher();
        dispatcher.Initialize(async context =>
        {
            var path = context.Request.Path.Value ?? string.Empty;
            _requests.Add((context.Request.Method, path, context.Request.QueryString.Value, ReadBody(context.Request), context.Request.Headers.Authorization.ToString()));
            if (_routes.TryGetValue(context.Request.Method + " " + path, out var scripted))
            {
                if (scripted.Failure is not null)
                    throw scripted.Failure;

                context.Response.StatusCode = scripted.Status;
                context.Response.ContentType = scripted.ContentType;
                if (scripted.BatchId is not null)
                    context.Response.Headers["X-Pim-Outlook-Sync-Batch-Id"] = scripted.BatchId;
                var bytes = Encoding.UTF8.GetBytes(scripted.Body);
                context.Response.ContentLength = bytes.Length;
                await context.Response.Body.WriteAsync(bytes);
                return;
            }
            context.Response.StatusCode = 404;
            await context.Response.WriteAsync("{\"code\":404,\"error\":\"not found\"}");
        }, services);
        var client2 = new McpInProcessClient(dispatcher);
        var tokenSource = new McpStdioTokenSource(
            stdioTokenDir ?? TokenFileDir(stdioToken),
            () => stdioUseRegisteredMcpToken ? _clientToken : stdioMcpToken);

        if (!http)
        {
            _executor = new McpToolExecutor(_verifyService, client2, tokenSource, httpContext: null);
            return;
        }

        _httpContext = new DefaultHttpContext();
        _httpContext.Request.Headers.Authorization = $"Bearer {_clientToken}";
        _executor = new McpToolExecutor(_verifyService, client2, tokenSource, _httpContext);
    }

    private static string ReadBody(HttpRequest request)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private async Task<JsonNode?> CallTool(
        string name,
        Dictionary<string, JsonElement>? args = null,
        string? mcpRequestId = null)
    {
        var result = await _executor.ExecuteAsync(new CallToolRequestParams
        {
            Name = name,
            Arguments = args ?? new Dictionary<string, JsonElement>(),
        }, CancellationToken.None, mcpRequestId ?? $"test-{System.Threading.Interlocked.Increment(ref _requestSequence)}");
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        return JsonNode.Parse(text);
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static Dictionary<string, string> ParseQuery(string? query)
        => (query ?? string.Empty)
            .TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(
                part => Uri.UnescapeDataString(part[0]),
                part => Uri.UnescapeDataString(part.Length > 1 ? part[1] : string.Empty),
                StringComparer.Ordinal);

    public sealed record ParameterAliasCase(
        string Tool,
        string Canonical,
        string Legacy,
        string Value,
        string Method,
        string Path,
        string? ExpectedQuery,
        string ExtraArgsJson = "{}",
        string ResponseJson = "{\"code\":0,\"data\":{}}");

    public static TheoryData<ParameterAliasCase> ParameterAliasCases => new()
    {
        new("get_report", "reportId", "report_id", "r1", "GET", "/api/v1/calendar/reports/r1", null),
        new("get_task_segments", "taskId", "task_id", "t1", "GET", "/api/v1/calendar/tasks/t1/segments", null),
        new("get_event_by_id", "eventId", "event_id", "e1", "GET", "/api/v1/calendar/events/e1", null),
        new("get_task_by_id", "taskId", "task_id", "t1", "GET", "/api/v1/calendar/tasks/t1", null),
        new(
            "get_habit_occurrences",
            "habitId",
            "habit_id",
            "h1",
            "GET",
            "/api/v1/calendar/habits/h1/occurrences",
            "start=2026-09-01&end=2026-09-02",
            "{\"start\":\"2026-09-01\",\"end\":\"2026-09-02\"}"),
        new(
            "get_calendar_by_id",
            "calendarId",
            "calendar_id",
            "cal-2",
            "GET",
            "/api/v1/calendar/calendars",
            null,
            ResponseJson: "{\"code\":0,\"data\":[{\"id\":\"cal-1\"},{\"id\":\"cal-2\"}]}"),
        new("get_task_checklist", "taskId", "task_id", "t1", "GET", "/api/v1/calendar/tasks/t1/checklist", null),
        new("get_quick_note", "noteId", "note_id", "n1", "GET", "/api/v1/quick-notes/n1", null),
        new(
            "get_quick_note_attachment_meta",
            "attachmentId",
            "attachment_id",
            "a1",
            "HEAD",
            "/api/v1/quick-notes/attachments/a1/download",
            null),
        new("get_file", "fileId", "file_id", "f1", "GET", "/api/v1/files/items/f1", null),
        new("read_file_text", "fileId", "file_id", "f1", "GET", "/api/v1/files/items/f1/extracted-text", null),
        new("get_file_open_link", "fileId", "file_id", "f1", "GET", "/api/v1/files/items/f1/open-link", null),
        new(
            "get_ai_requests",
            "fromTime",
            "from_time",
            "2026-09-01T00:00:00Z",
            "GET",
            "/api/v1/ai/requests",
            "from=2026-09-01T00%3A00%3A00Z"),
        new(
            "get_ai_usage_summary",
            "fromTime",
            "from_time",
            "2026-09-01T00:00:00Z",
            "GET",
            "/api/v1/ai/usage/summary",
            "from=2026-09-01T00%3A00%3A00Z"),
    };

    [Theory]
    [MemberData(nameof(ParameterAliasCases))]
    public async Task CamelCaseParameter_DispatchesToRestEndpoint(ParameterAliasCase testCase)
        => await AssertCanonicalParameterDispatches(testCase);

    [Theory]
    [MemberData(nameof(ParameterAliasCases))]
    public async Task LegacySnakeCaseParameter_Returns400WithCamelCaseReplacement(ParameterAliasCase testCase)
    {
        CreateExecutor();

        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(testCase.ExtraArgsJson)!;
        args[testCase.Legacy] = Json($"\"{testCase.Value}\"");

        var result = await CallTool(testCase.Tool, args);

        Assert.Equal(400, result!["code"]!.GetValue<int>());
        var message = result["error"]!.GetValue<string>();
        Assert.Contains(testCase.Legacy, message);
        Assert.Contains(testCase.Canonical, message);
        Assert.Empty(_requests);
    }

    private async Task AssertCanonicalParameterDispatches(ParameterAliasCase testCase)
    {
        CreateExecutor();
        _routes[$"{testCase.Method} {testCase.Path}"] = new(200, testCase.ResponseJson);

        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(testCase.ExtraArgsJson)!;
        args[testCase.Canonical] = Json($"\"{testCase.Value}\"");

        var result = await CallTool(testCase.Tool, args);

        Assert.Equal(0, result!["code"]!.GetValue<int>());
        var request = Assert.Single(_requests);
        Assert.Equal(testCase.Method, request.Method);
        Assert.Equal(testCase.Path, request.Path);
        Assert.Contains($"Bearer ", request.Auth ?? string.Empty);
        if (testCase.ExpectedQuery is null)
            Assert.True(string.IsNullOrEmpty(request.Query), $"{testCase.Tool}: unexpected query {request.Query}");
        else
            Assert.Contains(testCase.ExpectedQuery, request.Query);

        Assert.DoesNotContain(testCase.Legacy, request.Query ?? string.Empty);
        Assert.DoesNotContain(testCase.Legacy, request.Body ?? string.Empty);
    }

    [Fact]
    public async Task LegacyAliasAlongsideCanonical_IsRejectedBeforeDispatch()
    {
        CreateExecutor();

        var result = await CallTool("get_task_checklist", new Dictionary<string, JsonElement>
        {
            ["taskId"] = Json("\"t1\""),
            ["task_id"] = Json("\"t1\""),
        });

        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Contains("taskId", result["error"]!.GetValue<string>());
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task LegacyAliasWithNullValue_IsRejectedBeforeDispatch()
    {
        CreateExecutor();

        var result = await CallTool("get_report", new Dictionary<string, JsonElement>
        {
            ["report_id"] = Json("null"),
        });

        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Contains("reportId", result["error"]!.GetValue<string>());
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task LegacyAliasInJsonBody_IsRejectedBeforeDispatch()
    {
        CreateExecutor(withWritePermission: true);

        var result = await CallTool("create_task", new Dictionary<string, JsonElement>
        {
            ["title"] = Json("\"Demo\""),
            ["calendar_id"] = Json("\"cal-1\""),
        });

        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Contains("calendarId", result["error"]!.GetValue<string>());
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task LegacyAliasInMultipart_IsRejectedBeforeDispatch()
    {
        CreateExecutor(withWritePermission: true);

        var result = await CallTool("upload_file", new Dictionary<string, JsonElement>
        {
            ["providerId"] = Json("\"p1\""),
            ["path"] = Json("\"/\""),
            ["fileName"] = Json("\"a.txt\""),
            ["fileContentBase64"] = Json("\"YQ==\""),
            ["file_id"] = Json("\"f1\""),
        });

        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Contains("fileId", result["error"]!.GetValue<string>());
        Assert.Empty(_requests);
    }

    public static TheoryData<string> HabitRangeParams => new() { "start", "end" };

    [Theory]
    [MemberData(nameof(HabitRangeParams))]
    public async Task HabitOccurrences_MissingCanonicalRangeParam_Returns400BeforeDispatch(string missing)
    {
        CreateExecutor();
        var args = new Dictionary<string, JsonElement>
        {
            ["habitId"] = Json("\"h1\""),
        };
        AddOtherHabitRangeParam(args, missing);

        var result = await CallTool("get_habit_occurrences", args);

        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Equal($"{missing} is required", result["error"]!.GetValue<string>());
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task HabitOccurrences_LegacyHabitId_Returns400BeforeAuthentication()
    {
        CreateExecutor(http: false, stdioToken: null);

        var result = await CallTool("get_habit_occurrences", new Dictionary<string, JsonElement>
        {
            ["habit_id"] = Json("\"h1\""),
            ["start"] = Json("\"2026-09-01\""),
            ["end"] = Json("\"2026-09-02\""),
        });

        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Contains("habitId", result["error"]!.GetValue<string>());
        Assert.Empty(_requests);
    }

    private static void AddOtherHabitRangeParam(Dictionary<string, JsonElement> args, string missing)
    {
        var other = missing == "start" ? "end" : "start";
        args[other] = Json(other == "start" ? "\"2026-09-01\"" : "\"2026-09-02\"");
    }

    // ---------- validation ----------

    [Fact]
    public async Task Pagination_PageBelowOne_Returns400()
    {
        CreateExecutor();
        var result = await CallTool("get_events", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-01T00:00:00Z\""),
            ["end"] = Json("\"2026-09-02T00:00:00Z\""),
            ["page"] = Json("0"),
        });
        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Equal("page must be >=1", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Pagination_PageSizeAbove100_Returns400()
    {
        CreateExecutor();
        var result = await CallTool("get_events", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-01T00:00:00Z\""),
            ["end"] = Json("\"2026-09-02T00:00:00Z\""),
            ["pageSize"] = Json("101"),
        });
        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Equal("pageSize must be between 1 and 100", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task SearchPim_PageSizeAbove100_Returns400()
    {
        CreateExecutor();
        var result = await CallTool("search_pim", new Dictionary<string, JsonElement>
        {
            ["q"] = Json("\"x\""),
            ["pageSize"] = Json("101"),
        });
        Assert.Equal("pageSize must be between 1 and 100", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task BlockMinutes_Invalid_Returns400()
    {
        CreateExecutor();
        var result = await CallTool("get_pc_activity_analysis", new Dictionary<string, JsonElement>
        {
            ["date"] = Json("\"2026-09-01\""),
            ["blockMinutes"] = Json("20"),
        });
        Assert.Equal("blockMinutes must be 15, 30 or 60", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Date_Invalid_Returns400()
    {
        CreateExecutor();
        var result = await CallTool("get_pc_summary", new Dictionary<string, JsonElement> { ["date"] = Json("\"2026/09/01\"") });
        Assert.Equal("date must be YYYY-MM-DD", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task TimeRange_StartAfterEnd_Returns400()
    {
        CreateExecutor();
        var result = await CallTool("get_calendar_layers", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-02T00:00:00Z\""),
            ["end"] = Json("\"2026-09-01T00:00:00Z\""),
        });
        Assert.Equal("invalid time range: start must be <= end", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task TimeRange_SpanTooLarge_Returns400()
    {
        CreateExecutor();
        var result = await CallTool("get_events", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2024-01-01T00:00:00Z\""),
            ["end"] = Json("\"2026-09-01T00:00:00Z\""),
        });
        Assert.Equal("time range too large: max span 366 days", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task TimeRange_Exact366Days_IsAccepted()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/events"] = new(200, "{\"code\":0,\"data\":[]}");
        var result = await CallTool("get_events", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2025-01-01T00:00:00Z\""),
            ["end"] = Json("\"2026-01-02T00:00:00Z\""),
        });
        Assert.Equal(0, result!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task TimeRange_366DaysPlusOneSecond_Returns400()
    {
        CreateExecutor();
        var result = await CallTool("get_events", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2025-01-01T00:00:00Z\""),
            ["end"] = Json("\"2026-01-02T00:00:01Z\""),
        });
        Assert.Equal("time range too large: max span 366 days", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task SuccessPayload_NullError_IsNotMarkedAsToolError()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/calendars"] = new(200, "{\"code\":0,\"error\":null,\"data\":[]}");
        var result = await _executor.ExecuteAsync(new CallToolRequestParams
        {
            Name = "get_calendars",
            Arguments = new Dictionary<string, JsonElement>(),
        }, CancellationToken.None);
        Assert.False(result.IsError);
    }

    [Fact]
    public async Task FailedToolCall_MarksIsError_TrueWhileSuccessDoesNot()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/calendars"] = new(200, "{\"code\":0,\"data\":[]}");
        var ok = await _executor.ExecuteAsync(new CallToolRequestParams
        {
            Name = "get_calendars",
            Arguments = new Dictionary<string, JsonElement>(),
        }, CancellationToken.None);
        Assert.False(ok.IsError);

        _routes["GET /api/v1/calendar/calendars"] = new(500, "{\"error\":\"boom\",\"code\":500}");
        var failed = await _executor.ExecuteAsync(new CallToolRequestParams
        {
            Name = "get_calendars",
            Arguments = new Dictionary<string, JsonElement>(),
        }, CancellationToken.None);
        Assert.True(failed.IsError);
    }

    [Fact]
    public async Task WriteTool_MissingRequired_Returns400()
    {
        CreateExecutor(withWritePermission: true);
        var result = await CallTool("create_task", new Dictionary<string, JsonElement>());
        Assert.Equal("title is required", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task UpdateEvent_SendsOnlyProvidedFieldsWithPatch()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(200, "{\"code\":0,\"data\":{}}");

        await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Renamed\""),
        });

        var write = Assert.Single(_requests);
        Assert.Equal("PATCH", write.Method);
        Assert.Equal("/api/v1/calendar/events/e1", write.Path);
        var body = JsonNode.Parse(write.Body!)!.AsObject();
        Assert.Equal("Renamed", (string?)body["title"]);
        Assert.Single(body);
        Assert.DoesNotContain("expectedEtag", write.Query);
        Assert.DoesNotContain("expectedUpdatedAt", write.Query);
    }

    [Theory]
    [InlineData("dtStart")]
    [InlineData("dtEnd")]
    public async Task UpdateEvent_ExplicitNullDatetimeIsRejectedBeforeRead(string field)
    {
        CreateExecutor(withWritePermission: true);
        var result = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            [field] = Json("null"),
        });

        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task BatchUpdateTasks_NoUpdateField_Returns400()
    {
        CreateExecutor(withWritePermission: true);
        var result = await CallTool("batch_update_tasks", new Dictionary<string, JsonElement> { ["ids"] = Json("[\"a\",\"b\"]") });
        Assert.Equal("at least one of status/priority/calendarId is required", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Base64_Invalid_Returns400()
    {
        CreateExecutor(withWritePermission: true);
        var result = await CallTool("upload_quick_note_attachment", new Dictionary<string, JsonElement>
        {
            ["fileContentBase64"] = Json("\"not!!base64\""),
            ["fileName"] = Json("\"x.txt\""),
        });
        Assert.Equal("fileContentBase64 must be valid base64", result!["error"]!.GetValue<string>());
    }

    // ---------- permission model ----------

    [Fact]
    public async Task WriteTool_WithoutWritePermission_Returns403PermissionDenied()
    {
        CreateExecutor(); // read-only token by default
        var result = await CallTool("create_task", new Dictionary<string, JsonElement> { ["title"] = Json("\"x\"") });
        Assert.Equal(403, result!["code"]!.GetValue<int>());
        Assert.Equal("permission denied: create_task", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReadTool_WithoutReadPermission_Returns403()
    {
        CreateExecutor(withReadPermission: false);
        var result = await CallTool("get_calendars");
        Assert.Equal(403, result!["code"]!.GetValue<int>());
        Assert.Equal("permission denied: get_calendars", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task InvalidToken_Returns401()
    {
        CreateExecutor();
        _httpContext!.Request.Headers.Authorization = "Bearer pim_mcp_bogus";
        var result = await CallTool("get_calendars");
        Assert.Equal(401, result!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task MissingToken_HttpMode_Returns401Guidance()
    {
        CreateExecutor();
        _httpContext!.Request.Headers.Remove("Authorization");
        var result = await CallTool("get_calendars");
        Assert.Equal(401, result!["code"]!.GetValue<int>());
        Assert.Contains("missing bearer token", result!["error"]!.GetValue<string>());
        Assert.Contains("pim_mcp_", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task MissingToken_StdioMode_Returns401Guidance()
    {
        CreateExecutor(http: false, stdioTokenDir: TokenFileDir(null));
        var result = await CallTool("get_calendars");
        Assert.Equal(401, result!["code"]!.GetValue<int>());
        Assert.Contains("/api/v1/auth/login", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task StdioMode_SendsEnvTokenAsBearer()
    {
        CreateExecutor(http: false, stdioTokenDir: TokenFileDir("stdio-jwt-abc"));
        _routes["GET /api/v1/calendar/calendars"] = new(200, "{\"code\":0,\"data\":[]}");
        await CallTool("get_calendars");
        Assert.Equal("Bearer stdio-jwt-abc", Assert.Single(_requests).Auth);
    }

    // ---------- dispatch shape ----------

    /// <summary>
    /// api#443 回归：get_task_checklist 必须走**专门端点**（旧实现回退到内嵌字段，永远 404），
    /// 成功时原样返回 REST 信封（review P3）。
    /// </summary>
    [Fact]
    public async Task TaskChecklist_UsesDedicatedRoute_AndReturnsEnvelope()
    {
        CreateExecutor();
        var taskId = "11111111-1111-1111-1111-111111111111";
        _routes[$"GET /api/v1/calendar/tasks/{taskId}/checklist"] =
            new(200, "{\"code\":0,\"message\":\"ok\",\"data\":[{\"id\":\"c1\",\"title\":\"buy milk\",\"isDone\":true}]}");

        var result = await CallTool("get_task_checklist", new Dictionary<string, JsonElement>
        {
            ["taskId"] = Json($"\"{taskId}\"")
        });

        var request = Assert.Single(_requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal($"/api/v1/calendar/tasks/{taskId}/checklist", request.Path);
        Assert.Equal(0, result!["code"]!.GetValue<int>());
        var items = result!["data"]!.AsArray();
        Assert.Single(items);
        Assert.Equal("buy milk", items[0]!["title"]!.GetValue<string>());
        Assert.True(items[0]!["isDone"]!.GetValue<bool>());
    }

    /// <summary>
    /// 400 的业务码 02004 落在 <c>details.code</c>，顶层 <c>code</c> 是 HTTP 状态（与 Python 实现一致）。
    /// 回归护栏：避免把「任务不存在」误判成 404 / 顶层 2004。
    /// </summary>
    [Fact]
    public async Task TaskChecklist_Business400_ExposesCodeInDetails()
    {
        CreateExecutor();
        var taskId = "22222222-2222-2222-2222-222222222222";
        _routes[$"GET /api/v1/calendar/tasks/{taskId}/checklist"] =
            new(400, "{\"code\":2004,\"message\":\"Task does not exist\"}");

        var result = await CallTool("get_task_checklist", new Dictionary<string, JsonElement>
        {
            ["taskId"] = Json($"\"{taskId}\"")
        });

        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Equal(2004, result!["details"]!["code"]!.GetValue<int>());
        Assert.Contains("400", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetEvents_BuildsQueryWithRenamesAndBearer()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/events"] = new(200, "{\"code\":0,\"data\":[]}");
        await CallTool("get_events", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-01T00:00:00Z\""),
            ["end"] = Json("\"2026-09-02T00:00:00Z\""),
            ["calendarId"] = Json("\"cal-1\""),
            ["page"] = Json("2"),
            ["pageSize"] = Json("50"),
        });

        var request = Assert.Single(_requests);
        Assert.Equal("GET", request.Method);
        Assert.Contains("start=2026-09-01T00%3A00%3A00Z", request.Query);
        Assert.Contains("end=2026-09-02T00%3A00%3A00Z", request.Query);
        Assert.Contains("calendarId=cal-1", request.Query);
        Assert.Contains("page=2", request.Query);
        Assert.Contains("pageSize=50", request.Query);
        Assert.StartsWith("Bearer ", request.Auth ?? string.Empty);
        Assert.NotEqual("Bearer " + _clientToken, request.Auth); // scoped JWT, not the raw mcp token
    }

    [Fact]
    public async Task GetTasks_StatusesArrayExpandsToRepeatedStatusQuery()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/tasks"] = new(200, "{\"code\":0,\"data\":{\"items\":[],\"totalCount\":0}}");
        await CallTool("get_tasks", new Dictionary<string, JsonElement>
        {
            ["statuses"] = Json("[\"NEEDS-ACTION\",\"IN-PROCESS\",\"NEEDS-ACTION\"]"),
            ["page"] = Json("2"),
            ["pageSize"] = Json("10"),
        });

        var request = Assert.Single(_requests);
        Assert.Equal(
            "?status=NEEDS-ACTION&status=IN-PROCESS&page=2&pageSize=10",
            request.Query);
        Assert.DoesNotContain("statuses=", request.Query);
    }

    [Fact]
    public async Task GetTasks_ForwardsSharedFiltersToTheSameRestQuery()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/tasks"] = new(200, "{\"code\":0,\"data\":{\"items\":[],\"totalCount\":0}}");
        var book = Guid.NewGuid();
        await CallTool("get_tasks", new Dictionary<string, JsonElement>
        {
            ["statuses"] = Json("[\"NEEDS-ACTION\",\"IN-PROCESS\"]"),
            ["search"] = Json("\"alpha\""),
            ["taskBookId"] = Json($"\"{book}\""),
            ["priority"] = Json("9"),
            ["plannedFrom"] = Json("\"2026-12-21T00:00:00Z\""),
            ["plannedTo"] = Json("\"2026-12-21T23:59:59Z\""),
            ["dueFrom"] = Json("\"2026-12-20T00:00:00Z\""),
            ["dueTo"] = Json("\"2026-12-20T23:59:59Z\""),
            ["page"] = Json("2"),
            ["pageSize"] = Json("10"),
        });

        var request = Assert.Single(_requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal("/api/v1/calendar/tasks", request.Path);
        var query = request.Query ?? string.Empty;
        Assert.Contains("status=NEEDS-ACTION", query);
        Assert.Contains("status=IN-PROCESS", query);
        Assert.DoesNotContain("statuses=", query);
        Assert.Contains("search=alpha", query);
        Assert.Contains($"taskBookId={book}", query);
        Assert.Contains("priority=9", query);
        Assert.Contains("plannedFrom=2026-12-21T00%3A00%3A00Z", query);
        Assert.Contains("plannedTo=2026-12-21T23%3A59%3A59Z", query);
        Assert.Contains("dueFrom=2026-12-20T00%3A00%3A00Z", query);
        Assert.Contains("dueTo=2026-12-20T23%3A59%3A59Z", query);
        Assert.Contains("page=2", query);
        Assert.Contains("pageSize=10", query);
    }

    [Fact]
    public async Task CreateEvent_PostBody()
    {
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/events"] = new(200, "{\"code\":0,\"data\":{\"id\":\"e1\"}}");
        var result = await CallTool("create_event", new Dictionary<string, JsonElement>
        {
            ["calendarId"] = Json("\"cal-1\""),
            ["title"] = Json("\"Demo\""),
            ["dtStart"] = Json("\"2026-09-01T09:00:00Z\""),
            ["dtEnd"] = Json("\"2026-09-01T10:00:00Z\""),
            ["isAllDay"] = Json("false"),
        });

        Assert.Equal(0, result!["code"]!.GetValue<int>());
        var request = Assert.Single(_requests);
        Assert.Equal("POST", request.Method);
        var operationId = ParseQuery(request.Query)["clientOperationId"];
        Assert.False(string.IsNullOrWhiteSpace(operationId));
        Assert.Equal(operationId, result["clientOperationId"]!.GetValue<string>());
        var body = JsonNode.Parse(request.Body!)!.AsObject();
        Assert.Equal("cal-1", body["calendarId"]!.GetValue<string>());
        Assert.Equal("Demo", body["title"]!.GetValue<string>());
        Assert.False(body["isAllDay"]!.GetValue<bool>());
        Assert.Equal("Bearer ", request.Auth![..7]);
    }

    [Fact]
    public async Task CreateEvent_ClientOperationIdGoesToQueryNotBody()
    {
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/events"] = new(200, "{\"code\":0,\"data\":{\"id\":\"e1\",\"clientOperationId\":\"op-1\"}}");
        var operationId = Guid.NewGuid().ToString("D");

        var result = await CallTool("create_event", new Dictionary<string, JsonElement>
        {
            ["calendarId"] = Json("\"cal-1\""),
            ["title"] = Json("\"Demo\""),
            ["dtStart"] = Json("\"2026-09-01T09:00:00Z\""),
            ["dtEnd"] = Json("\"2026-09-01T10:00:00Z\""),
            ["clientOperationId"] = Json($"\"{operationId}\"")
        });

        Assert.Equal(0, result!["code"]!.GetValue<int>());
        var request = Assert.Single(_requests);
        Assert.Contains($"clientOperationId={operationId}", request.Query);
        Assert.DoesNotContain("clientOperationId", request.Body);
    }

    [Fact]
    public async Task CreateEvent_RetryAfterLostResponse_ReusesGeneratedOperationIdAndReturnsBatchId()
    {
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/events"] = new(
            0,
            string.Empty,
            Failure: new HttpRequestException("response was lost after the write"));
        var arguments = new Dictionary<string, JsonElement>
        {
            ["calendarId"] = Json("\"cal-1\""),
            ["title"] = Json("\"Demo\""),
            ["dtStart"] = Json("\"2026-09-01T09:00:00Z\""),
            ["dtEnd"] = Json("\"2026-09-01T10:00:00Z\""),
        };

        var first = await CallTool("create_event", arguments);
        var operationId = first!["clientOperationId"]!.GetValue<string>();
        Assert.Equal("unknown", first["status"]!.GetValue<string>());

        _routes["POST /api/v1/calendar/events"] = new(
            201,
            "{\"code\":0,\"data\":{\"id\":\"e1\"}}",
            BatchId: "55555555-5555-4555-8555-555555555555");
        var retryArguments = new Dictionary<string, JsonElement>(arguments)
        {
            ["clientOperationId"] = Json(JsonSerializer.Serialize(operationId)),
        };
        var retry = await CallTool("create_event", retryArguments);

        Assert.Equal(2, _requests.Count);
        Assert.Equal(operationId, ParseQuery(_requests[0].Query)["clientOperationId"]);
        Assert.Equal(operationId, ParseQuery(_requests[1].Query)["clientOperationId"]);
        Assert.Equal(_requests[0].Body, _requests[1].Body);
        Assert.Equal(operationId, retry!["clientOperationId"]!.GetValue<string>());
        Assert.Equal("55555555-5555-4555-8555-555555555555",
            retry["data"]!["outlookSyncBatchId"]!.GetValue<string>());
    }

    [Fact]
    public async Task CreateEvent_ConflictReturnsGeneratedOperationId()
    {
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/events"] = new(409,
            "{\"code\":409,\"data\":{\"status\":\"conflict\",\"errorCode\":\"IDEMPOTENCY_CONFLICT\"}}");

        var result = await CallTool("create_event", new Dictionary<string, JsonElement>
        {
            ["calendarId"] = Json("\"cal-1\""),
            ["title"] = Json("\"Demo\""),
            ["dtStart"] = Json("\"2026-09-01T09:00:00Z\""),
            ["dtEnd"] = Json("\"2026-09-01T10:00:00Z\""),
        });

        Assert.Equal(409, result!["code"]!.GetValue<int>());
        Assert.Equal(ParseQuery(Assert.Single(_requests).Query)["clientOperationId"],
            result["clientOperationId"]!.GetValue<string>());
    }

    [Fact]
    public async Task CreateEvent_AllDayFieldsReachRestBody()
    {
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/events"] = new(200, "{\"code\":0,\"data\":{\"id\":\"e-all-day\"}}");

        var result = await CallTool("create_event", new Dictionary<string, JsonElement>
        {
            ["calendarId"] = Json("\"cal-1\""),
            ["title"] = Json("\"Holiday\""),
            ["dtStart"] = Json("\"2026-07-12T00:00:00Z\""),
            ["dtEnd"] = Json("\"2026-07-13T00:00:00Z\""),
            ["isAllDay"] = Json("true"),
            ["allDayStartDate"] = Json("\"2026-07-12\""),
            ["allDayEndDateExclusive"] = Json("\"2026-07-13\""),
        });

        Assert.Equal(0, result!["code"]!.GetValue<int>());
        var body = JsonNode.Parse(Assert.Single(_requests).Body!)!.AsObject();
        Assert.True(body["isAllDay"]!.GetValue<bool>());
        Assert.Equal("2026-07-12", body["allDayStartDate"]!.GetValue<string>());
        Assert.Equal("2026-07-13", body["allDayEndDateExclusive"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetEventById_FallbackScanStaysWithinRestWindowLimit()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/events/e1"] = new(404, "{\"code\":404,\"error\":\"not found\"}");
        _routes["GET /api/v1/calendar/events"] = new(200,
            "{\"code\":0,\"data\":{\"items\":[{\"id\":\"e1\",\"title\":\"Found\"}],\"totalCount\":1}}");

        var result = await CallTool("get_event_by_id", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
        });

        Assert.Equal("Found", result!["data"]!["title"]!.GetValue<string>());
        var scan = Assert.Single(_requests.Where(request =>
            request.Method == "GET" && request.Path == "/api/v1/calendar/events"));
        var query = ParseQuery(scan.Query);
        var start = DateTimeOffset.Parse(query["start"]);
        var end = DateTimeOffset.Parse(query["end"]);
        Assert.Equal(TimeSpan.FromDays(366), end - start);
        Assert.Equal("1", query["page"]);
        Assert.Equal("100", query["pageSize"]);
    }

    [Fact]
    public async Task SearchCalendarEvents_WindowContractErrorFallsBackToGlobalSearch()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/events"] = new(400,
            "{\"code\":2009,\"message\":\"start/end 必填\",\"data\":null}");
        _routes["GET /api/v1/search"] = new(200, "{\"code\":0,\"data\":{\"items\":[]}}");

        var result = await CallTool("search_calendar_events", new Dictionary<string, JsonElement>
        {
            ["q"] = Json("\"planning\""),
        });

        Assert.Equal(0, result!["code"]!.GetValue<int>());
        Assert.Contains(_requests, request => request.Path == "/api/v1/search");
    }

    [Fact]
    public async Task UpdateEvent_ScopeGoesToQuery_BodyToJson()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(200, "{\"code\":0,\"data\":{\"id\":\"e1\"}}");

        var result = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Renamed\""),
            ["scope"] = Json("\"This\""),
        });

        var request = Assert.Single(_requests);
        Assert.Equal("PATCH", request.Method);
        Assert.Equal("/api/v1/calendar/events/e1", request.Path);
        Assert.Contains("scope=This", request.Query);
        var body = JsonNode.Parse(request.Body!)!.AsObject();
        Assert.Single(body);
        Assert.Equal("Renamed", (string?)body["title"]);
        Assert.DoesNotContain("scope", request.Body);
        Assert.Equal(ParseQuery(request.Query)["clientOperationId"], result!["clientOperationId"]!.GetValue<string>());
    }

    [Fact]
    public async Task UpdateEvent_SeriesScopePreservesCallerIdAndSparseFields()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/occurrence-1"] = new(200, "{\"code\":0,\"data\":{}}");

        await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"occurrence-1\""),
            ["originalEventId"] = Json("\"master-1\""),
            ["scope"] = Json("\"series\""),
            ["title"] = Json("\"Renamed series\""),
        });

        var request = Assert.Single(_requests);
        Assert.Equal("PATCH", request.Method);
        Assert.Equal("/api/v1/calendar/events/occurrence-1", request.Path);
        var query = ParseQuery(request.Query);
        Assert.Equal("series", query["scope"]);
        Assert.Equal("master-1", query["originalEventId"]);
        var body = JsonNode.Parse(request.Body!)!.AsObject();
        Assert.Single(body);
        Assert.Equal("Renamed series", (string?)body["title"]);
    }

    [Fact]
    public async Task UpdateEvent_SyntheticOccurrenceDoesNotReadOrFallBackToMaster()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/occurrence-1"] = new(404,
            "{\"code\":404,\"error\":\"occurrence not found\"}");

        var result = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"occurrence-1\""),
            ["originalEventId"] = Json("\"master-1\""),
            ["scope"] = Json("\"this\""),
            ["recurrenceId"] = Json("\"2026-09-08T09:00:00Z\""),
            ["title"] = Json("\"Edited occurrence\""),
        });

        var request = Assert.Single(_requests);
        Assert.Equal("PATCH", request.Method);
        Assert.Equal("/api/v1/calendar/events/occurrence-1", request.Path);
        var query = ParseQuery(request.Query);
        Assert.Equal("this", query["scope"]);
        Assert.Equal("master-1", query["originalEventId"]);
        Assert.Equal("2026-09-08T09:00:00Z", query["recurrenceId"]);
        var body = JsonNode.Parse(request.Body!)!.AsObject();
        Assert.Single(body);
        Assert.Equal("Edited occurrence", (string?)body["title"]);
        Assert.Equal(404, result!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task UpdateEvent_OnlyPassesExplicitConcurrencyValuesAndRedactsEtagFromActivity()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(200, "{\"code\":0,\"data\":{}}");
        var operationId = Guid.NewGuid().ToString("D");
        const string expectedEtag = "W/\"private-etag\"";

        await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Renamed\""),
            ["clientOperationId"] = Json($"\"{operationId}\""),
            ["expectedEtag"] = Json(JsonSerializer.Serialize(expectedEtag)),
            ["expectedUpdatedAt"] = Json("\"2026-09-01T08:00:00Z\""),
        });

        var request = Assert.Single(_requests);
        var query = ParseQuery(request.Query);
        Assert.Equal(operationId, query["clientOperationId"]);
        Assert.Equal(expectedEtag, query["expectedEtag"]);
        Assert.Equal("2026-09-01T08:00:00Z", query["expectedUpdatedAt"]);
        Assert.Equal("{\"title\":\"Renamed\"}", request.Body);
        var activity = McpToolExecutor.GetRecentActivity(_owner)
            .Single(item => item.ToolName == "update_event");
        Assert.DoesNotContain("private-etag", activity.ArgumentsSummary);
        Assert.Contains("[redacted ETag]", activity.ArgumentsSummary);
        Assert.DoesNotContain("private-etag", string.Join("\n", _db.AuditLogs.Select(item => item.MetadataJson)));
    }

    [Fact]
    public async Task UpdateEvent_ExplicitNullIsPreservedAsOnlyBodyField()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(200, "{\"code\":0,\"data\":{}}");

        await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["description"] = Json("null"),
        });

        var request = Assert.Single(_requests);
        var body = JsonNode.Parse(request.Body!)!.AsObject();
        Assert.Single(body);
        Assert.True(body.ContainsKey("description"));
        Assert.Null(body["description"]);
    }

    [Fact]
    public async Task UpdateEvent_TransportFailureReturnsRetryableOperationIdWithoutRawException()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(
            0,
            string.Empty,
            Failure: new HttpRequestException("raw transport response https://provider.invalid/item?token=secret"));

        var result = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Renamed\""),
        });

        var request = Assert.Single(_requests);
        var operationId = ParseQuery(request.Query)["clientOperationId"];
        Assert.Equal(operationId, result!["clientOperationId"]!.GetValue<string>());
        Assert.Equal("unknown", result["status"]!.GetValue<string>());
        Assert.False(result["noChangesApplied"]!.GetValue<bool>());
        Assert.DoesNotContain("secret", result["error"]!.GetValue<string>());
        Assert.DoesNotContain("provider.invalid", result["error"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task CalendarWrite_502Or503Or504WithoutReceiptReturnsUnknown(int statusCode)
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(statusCode, string.Empty);

        var result = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Renamed\""),
        });

        Assert.Equal(statusCode, result!["code"]!.GetValue<int>());
        Assert.Equal("unknown", result["status"]!.GetValue<string>());
        Assert.Equal("OPERATION_OUTCOME_UNKNOWN", result["errorCode"]!.GetValue<string>());
        Assert.False(result["noChangesApplied"]!.GetValue<bool>());
        Assert.Equal("Calendar write outcome is unknown.", result["error"]!.GetValue<string>());
        Assert.Equal(ParseQuery(Assert.Single(_requests).Query)["clientOperationId"],
            result["clientOperationId"]!.GetValue<string>());
        Assert.Null(result["details"]);
        Assert.Null(result["raw"]);
    }

    [Fact]
    public async Task UpdateEvent_RetryAfterLostResponse_ReusesGeneratedOperationIdAndSparseBody()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(
            0,
            string.Empty,
            Failure: new HttpRequestException("response was lost after the write"));

        var first = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Renamed\""),
        });
        var operationId = first!["clientOperationId"]!.GetValue<string>();
        Assert.Equal("unknown", first["status"]!.GetValue<string>());

        _routes["PATCH /api/v1/calendar/events/e1"] = new(
            200,
            "{\"code\":0,\"data\":{\"id\":\"e1\",\"title\":\"Renamed\"}}",
            BatchId: "11111111-1111-4111-8111-111111111111");
        var retry = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Renamed\""),
            ["clientOperationId"] = Json(JsonSerializer.Serialize(operationId)),
        });

        Assert.Equal(2, _requests.Count);
        Assert.Equal("PATCH", _requests[0].Method);
        Assert.Equal("PATCH", _requests[1].Method);
        Assert.Equal(operationId, ParseQuery(_requests[0].Query)["clientOperationId"]);
        Assert.Equal(operationId, ParseQuery(_requests[1].Query)["clientOperationId"]);
        Assert.Equal("{\"title\":\"Renamed\"}", _requests[0].Body);
        Assert.Equal(_requests[0].Body, _requests[1].Body);
        Assert.Equal(0, retry!["code"]!.GetValue<int>());
        Assert.Equal("11111111-1111-4111-8111-111111111111",
            retry["data"]!["outlookSyncBatchId"]!.GetValue<string>());
    }

    [Fact]
    public async Task CalendarWrite_RetransmittedRequestIdReusesGeneratedOperationId_AndNewRequestIdDoesNot()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(200, "{\"code\":0,\"data\":{}}");
        var args = new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Renamed\""),
        };

        var first = await CallTool("update_event", args, "rpc-write-91");
        var retransmission = await CallTool("update_event", args, "rpc-write-91");
        var intentionalSecondWrite = await CallTool("update_event", args, "rpc-write-92");

        var firstId = first!["clientOperationId"]!.GetValue<string>();
        Assert.Equal(firstId, retransmission!["clientOperationId"]!.GetValue<string>());
        Assert.NotEqual(firstId, intentionalSecondWrite!["clientOperationId"]!.GetValue<string>());
        Assert.Equal(3, _requests.Count);
        Assert.All(_requests, request => Assert.Equal("PATCH", request.Method));
        Assert.All(_requests, request => Assert.Equal("{\"title\":\"Renamed\"}", request.Body));
    }

    [Fact]
    public async Task UpdateEvent_StdioMintsUpdateScopedTokenForPatch()
    {
        CreateExecutor(
            http: false,
            withWritePermission: true,
            stdioTokenDir: TokenFileDir("regular-user-jwt"),
            stdioUseRegisteredMcpToken: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(200, "{\"code\":0,\"data\":{}}");

        var result = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Scoped\""),
        });

        var request = Assert.Single(_requests);
        Assert.Equal("PATCH", request.Method);
        Assert.NotEqual("Bearer regular-user-jwt", request.Auth);
        var token = request.Auth!["Bearer ".Length..];
        var claims = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(token).Claims;
        Assert.Equal("update_event", claims.Single(claim => claim.Type == "mcp_tool").Value);
        var verified = await _verifyService.VerifyAsync(_clientToken, "update_event", null);
        Assert.Equal(verified.Result!.ClientId.ToString(),
            claims.Single(claim => claim.Type == "mcp_client_id").Value);
        Assert.Equal(0, result!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task UpdateEvent_StdioWithoutMcpCredentialFailsClosedAndReturnsOperationId()
    {
        CreateExecutor(
            http: false,
            withWritePermission: true,
            stdioTokenDir: TokenFileDir("regular-user-jwt"));

        var result = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Scoped\""),
        });

        Assert.Empty(_requests);
        Assert.Equal(401, result!["code"]!.GetValue<int>());
        Assert.NotNull(result["clientOperationId"]);
        Assert.Contains("PIM_MCP_TOKEN", result["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task UpdateEvent_ExposesBatchCorrelationHeaderOnSuccess()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(
            200,
            "{\"code\":0,\"data\":{\"id\":\"e1\",\"onlineMeetingUrl\":\"https://meet.example.test/room?token=meeting-secret\",\"externalLink\":\"https://files.example.test/item?signature=external-secret\"}}",
            BatchId: "22222222-2222-4222-8222-222222222222");

        var result = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Renamed\""),
        });

        Assert.Equal("22222222-2222-4222-8222-222222222222",
            result!["data"]!["outlookSyncBatchId"]!.GetValue<string>());
        Assert.Null(result["data"]!["onlineMeetingUrl"]);
        Assert.Null(result["data"]!["externalLink"]);
    }

    [Fact]
    public async Task WritebackAuditRedactsCredentialBearingUrls()
    {
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/events"] = new(201,
            "{\"code\":0,\"data\":{\"id\":\"e1\"}}");
        const string meetingUrl = "https://meet.example.test/room?sig=meeting-secret&token=opaque-secret";
        const string externalLink = "https://files.example.test/item?signature=external-secret";
        const string embeddedUrl = "https://notes.example.test/view?token=embedded-secret";

        await CallTool("create_event", new Dictionary<string, JsonElement>
        {
            ["calendarId"] = Json("\"cal-1\""),
            ["title"] = Json("\"Meeting\""),
            ["dtStart"] = Json("\"2026-09-01T09:00:00Z\""),
            ["dtEnd"] = Json("\"2026-09-01T10:00:00Z\""),
            ["description"] = Json(JsonSerializer.Serialize($"Join at {embeddedUrl}")),
            ["onlineMeetingUrl"] = Json(JsonSerializer.Serialize(meetingUrl)),
            ["externalLink"] = Json(JsonSerializer.Serialize(externalLink)),
        });

        var audit = _db.AuditLogs.Single(item => item.Action == "mcp.write.create_event");
        Assert.DoesNotContain("meeting-secret", audit.MetadataJson);
        Assert.DoesNotContain("opaque-secret", audit.MetadataJson);
        Assert.DoesNotContain("external-secret", audit.MetadataJson);
        Assert.DoesNotContain("embedded-secret", audit.MetadataJson);
        Assert.Contains("[redacted URL]", audit.MetadataJson);
        var activity = McpToolExecutor.GetRecentActivity(_owner)
            .Single(item => item.ToolName == "create_event");
        Assert.DoesNotContain("meeting-secret", activity.ArgumentsSummary);
        Assert.DoesNotContain("opaque-secret", activity.ArgumentsSummary);
        Assert.DoesNotContain("external-secret", activity.ArgumentsSummary);
        Assert.DoesNotContain("embedded-secret", activity.ArgumentsSummary);
    }

    [Fact]
    public async Task DeleteEvent_MapsTargetAndConcurrencyArgumentsToQuery()
    {
        CreateExecutor(withWritePermission: true);
        _routes["DELETE /api/v1/calendar/events/e1"] = new(200,
            "{\"code\":0,\"data\":{\"status\":\"deleted\",\"clientOperationId\":\"op-1\"}}");

        var result = await CallTool("delete_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["scope"] = Json("\"This\""),
            ["recurrenceId"] = Json("\"2026-09-01T09:00:00Z\""),
            ["originalEventId"] = Json("\"11111111-1111-4111-8111-111111111111\""),
            ["expectedEtag"] = Json("\"W/\\\"etag-1\\\"\"")
        });

        var request = Assert.Single(_requests);
        var query = ParseQuery(request.Query);
        Assert.Equal("e1", request.Path.Split('/').Last());
        Assert.Equal("This", query["scope"]);
        Assert.Equal("2026-09-01T09:00:00Z", query["recurrenceId"]);
        Assert.Equal("11111111-1111-4111-8111-111111111111", query["originalEventId"]);
        Assert.Equal(query["clientOperationId"], result!["clientOperationId"]!.GetValue<string>());
        Assert.Equal("W/\"etag-1\"", query["expectedEtag"]);
        Assert.Empty(request.Body);
    }

    [Fact]
    public async Task DeleteEvent_RetryAfterLostResponse_ReusesGeneratedOperationIdAndReturnsBatchId()
    {
        CreateExecutor(withWritePermission: true);
        _routes["DELETE /api/v1/calendar/events/e1"] = new(
            0,
            string.Empty,
            Failure: new HttpRequestException("response was lost after the write"));

        var first = await CallTool("delete_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
        });
        var operationId = first!["clientOperationId"]!.GetValue<string>();
        Assert.Equal("unknown", first["status"]!.GetValue<string>());

        _routes["DELETE /api/v1/calendar/events/e1"] = new(
            200,
            "{\"code\":0,\"data\":{\"status\":\"deleted\"}}",
            BatchId: "33333333-3333-4333-8333-333333333333");
        var retry = await CallTool("delete_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["clientOperationId"] = Json(JsonSerializer.Serialize(operationId)),
        });

        Assert.Equal(2, _requests.Count);
        Assert.Equal("DELETE", _requests[0].Method);
        Assert.Equal("DELETE", _requests[1].Method);
        Assert.Equal(operationId, ParseQuery(_requests[0].Query)["clientOperationId"]);
        Assert.Equal(operationId, ParseQuery(_requests[1].Query)["clientOperationId"]);
        Assert.Equal(operationId, retry!["clientOperationId"]!.GetValue<string>());
        Assert.Equal(0, retry["code"]!.GetValue<int>());
        Assert.Equal("33333333-3333-4333-8333-333333333333",
            retry["data"]!["outlookSyncBatchId"]!.GetValue<string>());
    }

    [Fact]
    public async Task DeleteEvent_ConflictReturnsGeneratedOperationId()
    {
        CreateExecutor(withWritePermission: true);
        _routes["DELETE /api/v1/calendar/events/e1"] = new(409,
            "{\"code\":409,\"data\":{\"status\":\"conflict\",\"errorCode\":\"IDEMPOTENCY_CONFLICT\"}}");

        var result = await CallTool("delete_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
        });

        Assert.Equal(409, result!["code"]!.GetValue<int>());
        Assert.Equal(ParseQuery(Assert.Single(_requests).Query)["clientOperationId"],
            result["clientOperationId"]!.GetValue<string>());
    }

    [Fact]
    public async Task CreateEvent_Success_PreservesWritebackReceipt()
    {
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/events"] = new(201,
            """
            {
              "code": 0,
              "data": {
                "id": "e1",
                "outlookEventId": "graph-event-1",
                "outlookCalendarBindingId": "binding-1",
                "outlookChangeKey": "change-1",
                "changeKey": "change-1",
                "@odata.etag": "W/\"raw-etag\"",
                "outlookEtag": "W/\"etag-1\"",
                "clientOperationId": "cccccccc-cccc-cccc-cccc-cccccccccccc",
                "requiresConfirmation": false,
                "undoAvailable": true,
                "replayed": false,
                "userMessage": "已在 Outlook 中创建。"
              }
            }
            """,
            BatchId: "44444444-4444-4444-8444-444444444444");

        var result = await CallTool("create_event", new Dictionary<string, JsonElement>
        {
            ["calendarId"] = Json("\"cal-1\""),
            ["title"] = Json("\"Demo\""),
            ["dtStart"] = Json("\"2026-09-01T09:00:00Z\""),
            ["dtEnd"] = Json("\"2026-09-01T10:00:00Z\""),
        });

        Assert.Equal(0, result!["code"]!.GetValue<int>());
        Assert.Equal(ParseQuery(Assert.Single(_requests).Query)["clientOperationId"],
            result["clientOperationId"]!.GetValue<string>());
        Assert.Equal("44444444-4444-4444-8444-444444444444",
            result["data"]!["outlookSyncBatchId"]!.GetValue<string>());
        Assert.Null(result["data"]!["outlookEventId"]);
        Assert.Null(result["data"]!["outlookCalendarBindingId"]);
        Assert.Null(result["data"]!["outlookChangeKey"]);
        Assert.Null(result["data"]!["changeKey"]);
        Assert.Null(result["data"]!["@odata.etag"]);
        Assert.Equal("W/\"etag-1\"", result["data"]!["outlookEtag"]!.GetValue<string>());
        Assert.True(result["data"]!["undoAvailable"]!.GetValue<bool>());
        Assert.False(result["data"]!["requiresConfirmation"]!.GetValue<bool>());
    }

    [Fact]
    public async Task UpdateEvent_409_ExposesLatestSnapshotDirectly()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(409,
            """
            {
              "code": 0,
              "message": "success",
              "data": {
                "status": "conflict",
                "latestEvent": {"id": "e1", "title": "Latest Remote Subject", "outlookEventId": "graph-event-1", "outlookCalendarBindingId": "binding-1", "changeKey": "change-1", "onlineMeetingUrl": "https://meet.example.test/room?token=meeting-secret", "externalLink": "https://files.example.test/item?signature=external-secret", "outlookEtag": "W/\"latest-event\""},
                "latestEtag": "W/\"latest-etag\"",
                "noChangesApplied": true,
                "errorCode": "CONFLICT",
                "errorMessage": "事件在 Outlook 中已被修改。",
                "outlookSyncBatchId": "batch-20260901-0001",
                "clientOperationId": "cccccccc-cccc-cccc-cccc-cccccccccccc",
                "requiresConfirmation": false,
                "undoAvailable": false,
                "userMessage": "请刷新后重新编辑。",
                "replayed": false
              }
            }
            """);

        var result = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["calendarId"] = Json("\"cal-1\""),
            ["title"] = Json("\"Renamed\""),
            ["dtStart"] = Json("\"2026-09-01T09:00:00Z\""),
            ["dtEnd"] = Json("\"2026-09-01T10:00:00Z\""),
            ["expectedEtag"] = Json("\"W/\\\"stale-etag\\\"\""),
        });

        Assert.Equal(409, result!["code"]!.GetValue<int>());
        Assert.Contains("HTTP 409", result["error"]!.GetValue<string>());
        Assert.DoesNotContain("graph-event-1", result["error"]!.GetValue<string>());
        Assert.DoesNotContain("change-1", result["error"]!.GetValue<string>());
        Assert.Equal("Latest Remote Subject",
            result["latestEvent"]!["title"]!.GetValue<string>());
        Assert.Equal("W/\"latest-etag\"", result["latestEtag"]!.GetValue<string>());
        Assert.True(result["noChangesApplied"]!.GetValue<bool>());
        Assert.Equal("CONFLICT", result["errorCode"]!.GetValue<string>());
        Assert.Equal(ParseQuery(Assert.Single(_requests).Query)["clientOperationId"],
            result["clientOperationId"]!.GetValue<string>());
        Assert.Equal("batch-20260901-0001", result["outlookSyncBatchId"]!.GetValue<string>());
        Assert.Null(result["latestEvent"]!["outlookEventId"]);
        Assert.Null(result["latestEvent"]!["outlookCalendarBindingId"]);
        Assert.Null(result["latestEvent"]!["changeKey"]);
        Assert.Null(result["latestEvent"]!["onlineMeetingUrl"]);
        Assert.Null(result["latestEvent"]!["externalLink"]);
        Assert.Equal("W/\"latest-event\"", result["latestEvent"]!["outlookEtag"]!.GetValue<string>());
        Assert.Null(result["details"]);
        Assert.Null(result["raw"]);
    }

    [Fact]
    public async Task CreateEvent_502_ExposesProviderFailureDirectly()
    {
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/events"] = new(502,
            """
            {
              "code": 2099,
              "message": "Outlook 服务暂时不可用，请使用同一 clientOperationId 稍后重试。",
              "data": {
                "status": "error",
                "errorCode": "PROVIDER_UNAVAILABLE",
                "errorMessage": "Outlook 服务暂时不可用，请使用同一 clientOperationId 稍后重试。",
                "clientOperationId": "cccccccc-cccc-cccc-cccc-cccccccccccc",
                "requiresConfirmation": false,
                "undoAvailable": false,
                "userMessage": "Outlook 服务暂时不可用，请使用同一 clientOperationId 稍后重试。",
                "replayed": false,
                "noChangesApplied": false
              }
            }
            """);

        var result = await CallTool("create_event", new Dictionary<string, JsonElement>
        {
            ["calendarId"] = Json("\"cal-1\""),
            ["title"] = Json("\"Demo\""),
            ["dtStart"] = Json("\"2026-09-01T09:00:00Z\""),
            ["dtEnd"] = Json("\"2026-09-01T10:00:00Z\""),
        });

        Assert.Equal(502, result!["code"]!.GetValue<int>());
        Assert.Equal("PROVIDER_UNAVAILABLE", result["errorCode"]!.GetValue<string>());
        Assert.False(result["noChangesApplied"]!.GetValue<bool>());
        Assert.Equal(ParseQuery(Assert.Single(_requests).Query)["clientOperationId"],
            result["clientOperationId"]!.GetValue<string>());
        Assert.Contains("clientOperationId", result["userMessage"]!.GetValue<string>());
    }

    [Fact]
    public async Task UpdateEvent_502_ProjectsTopLevelErrorReceiptWithoutGraphIdentifiers()
    {
        CreateExecutor(withWritePermission: true);
        _routes["PATCH /api/v1/calendar/events/e1"] = new(502,
            """
            {
              "code": 2099,
              "error": "Provider response https://provider.invalid/event?token=private",
              "details": {
                "raw": "provider body included another-secret"
              },
              "data": {
                "status": "error",
                "errorCode": "PROVIDER_UNAVAILABLE",
                "outlookEventId": "graph-event-private",
                "outlookSyncBatchId": "batch-20260901-0002",
                "clientOperationId": "server-operation-id",
                "noChangesApplied": false,
                "userMessage": "Outlook 暂不可用，请使用同一 clientOperationId 稍后重试。"
              }
            }
            """);

        var result = await CallTool("update_event", new Dictionary<string, JsonElement>
        {
            ["eventId"] = Json("\"e1\""),
            ["title"] = Json("\"Renamed\""),
        });

        var request = Assert.Single(_requests);
        Assert.Equal(502, result!["code"]!.GetValue<int>());
        Assert.Equal("Calendar write failed with HTTP 502.", result["error"]!.GetValue<string>());
        Assert.Equal("PROVIDER_UNAVAILABLE", result["errorCode"]!.GetValue<string>());
        Assert.Equal("batch-20260901-0002", result["outlookSyncBatchId"]!.GetValue<string>());
        Assert.Equal(ParseQuery(request.Query)["clientOperationId"],
            result["clientOperationId"]!.GetValue<string>());
        Assert.DoesNotContain("private", result.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("another-secret", result.ToJsonString(), StringComparison.Ordinal);
        Assert.Null(result["details"]);
        Assert.Null(result["raw"]);
        Assert.DoesNotContain("graph-event-private", result.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetRecycleBin_MapsStartEndToDeletedRange()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/recycle-bin"] = new(200, "{\"code\":0,\"data\":[]}");
        await CallTool("get_recycle_bin", new Dictionary<string, JsonElement>
        {
            ["type"] = Json("\"event\""),
            ["start"] = Json("\"2026-08-01\""),
            ["end"] = Json("\"2026-08-31\""),
        });

        var request = Assert.Single(_requests);
        Assert.Contains("type=event", request.Query);
        Assert.Contains("deletedFrom=2026-08-01", request.Query);
        Assert.Contains("deletedTo=2026-08-31", request.Query);
        Assert.DoesNotContain("start=", request.Query);
        Assert.DoesNotContain("end=", request.Query);
    }

    [Fact]
    public async Task MobileLocationTracks_MapsStartEndToRangeStartUtc()
    {
        CreateExecutor();
        _routes["GET /api/v1/mobile/location/analytics/tracks"] = new(200, "{\"code\":0,\"data\":[]}");
        await CallTool("get_mobile_location_tracks", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-01\""),
            ["end"] = Json("\"2026-09-02\""),
        });

        var request = Assert.Single(_requests);
        Assert.Contains("rangeStartUtc=2026-09-01", request.Query);
        Assert.Contains("rangeEndUtc=2026-09-02", request.Query);
    }

    [Fact]
    public async Task ImportIcs_MultipartUpload()
    {
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/import-ics"] = new(200, "{\"code\":0,\"data\":{\"imported\":1}}");
        var result = await CallTool("import_ics", new Dictionary<string, JsonElement>
        {
            ["icsContent"] = Json("\"BEGIN:VCALENDAR\\nEND:VCALENDAR\\n\""),
        });

        Assert.Equal(0, result!["code"]!.GetValue<int>());
        var request = Assert.Single(_requests);
        Assert.Contains("Content-Disposition: form-data; name=file", request.Body);
        Assert.Contains("import.ics", request.Body);
        Assert.Contains("BEGIN:VCALENDAR", request.Body);
    }

    // ---------- response shaping ----------

    [Fact]
    public async Task ErrorPassthrough_WithErrorKey_PreservesBody()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/calendars"] = new(500, "{\"code\":50001,\"error\":\"boom\",\"message\":\"x\"}");
        var result = await CallTool("get_calendars");
        Assert.Equal("boom", result!["error"]!.GetValue<string>());
        Assert.Equal(50001, result!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task ErrorWithoutErrorKey_WrapsWithHttpStatus()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/calendars"] = new(502, "{\"code\":0,\"data\":null}");
        var result = await CallTool("get_calendars");
        Assert.StartsWith("HTTP 502:", result!["error"]!.GetValue<string>());
        Assert.Equal(502, result!["code"]!.GetValue<int>());
        Assert.NotNull(result!["details"]);
    }

    [Fact]
    public async Task NonJsonResponse_ReturnsTextFallback()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/calendars"] = new(200, "just text", "text/plain");
        var result = await CallTool("get_calendars");
        Assert.Equal("just text", result!["data"]!.GetValue<string>());
        Assert.Equal(0, result!["code"]!.GetValue<int>());
        Assert.Equal("text/plain", result!["contentType"]!.GetValue<string>());
    }

    // ---------- redaction ----------

    [Fact]
    public async Task RedactUrls_HashesUrlFields_KeepsTitle()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/events"] = new(200, """{"code":0,"data":{"items":[{"id":"e1","title":"Full title","url":"https://example.com/a","openLink":"https://example.com/b","href":"https://example.com/c","downloadUrl":"https://example.com/d"}]}}""");
        var result = await CallTool("get_events", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-01\""),
            ["end"] = Json("\"2026-09-02\""),
        });

        var item = result!["data"]!["items"]![0]!;
        Assert.Equal("Full title", item["title"]!.GetValue<string>());
        Assert.Equal(12, item["urlHash"]!.GetValue<string>().Length);
        Assert.Null(item["url"]);
        Assert.Equal(12, item["openLinkHash"]!.GetValue<string>().Length);
        Assert.Equal(12, item["hrefHash"]!.GetValue<string>().Length);
        Assert.Equal(12, item["downloadUrlHash"]!.GetValue<string>().Length);
    }

    [Fact]
    public async Task RedactUrls_False_ReturnsRaw()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/events"] = new(200, """{"code":0,"data":{"items":[{"id":"e1","url":"https://example.com/a"}]}}""");
        var result = await CallTool("get_events", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-01\""),
            ["end"] = Json("\"2026-09-02\""),
            ["redactUrls"] = Json("false"),
        });

        Assert.Equal("https://example.com/a", result!["data"]!["items"]![0]!["url"]!.GetValue<string>());
        Assert.Null(result!["data"]!["items"]![0]!["urlHash"]);
    }

    [Fact]
    public async Task FileOpenLink_AlwaysRedacts()
    {
        CreateExecutor();
        _routes["GET /api/v1/files/items/f1/open-link"] = new(200, """{"code":0,"data":{"openLink":"https://files.example.com/x"}}""");
        var result = await CallTool("get_file_open_link", new Dictionary<string, JsonElement> { ["fileId"] = Json("\"f1\"") });
        Assert.Equal(12, result!["data"]!["openLinkHash"]!.GetValue<string>().Length);
    }

    // ---------- truncation ----------

    [Fact]
    public async Task Truncation_Over50Kb_AddsHints()
    {
        CreateExecutor();
        var big = new string('a', 55 * 1024);
        _routes["GET /api/v1/calendar/events"] = new(200, $"{{\"code\":0,\"data\":{{\"items\":[{{\"id\":\"e1\",\"blob\":\"{big}\"}}]}},\"page\":1}}");
        var result = await CallTool("get_events", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-01\""),
            ["end"] = Json("\"2026-09-02\""),
            ["page"] = Json("1"),
        });

        Assert.True(result!["truncated"]!.GetValue<bool>());
        Assert.Equal(2, result!["nextPage"]!.GetValue<int>());
        Assert.NotNull(result!["_note"]);
    }

    [Fact]
    public async Task Truncation_FinalEventPage_DoesNotInventNextPage()
    {
        CreateExecutor();
        var big = new string('a', 55 * 1024);
        _routes["GET /api/v1/calendar/events"] = new(200,
            $"{{\"code\":0,\"data\":{{\"items\":[{{\"id\":\"e1\",\"blob\":\"{big}\"}}],\"page\":2,\"pageSize\":100,\"totalCount\":101,\"totalPages\":2}}}}");

        var result = await CallTool("get_events", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-01\""),
            ["end"] = Json("\"2026-09-02\""),
            ["page"] = Json("2"),
        });

        Assert.True(result!["truncated"]!.GetValue<bool>());
        Assert.Null(result["nextPage"]);
        Assert.Contains("final page", result["_note"]!.GetValue<string>());
    }

    [Fact]
    public async Task Truncation_SmallResponse_Untouched()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/calendars"] = new(200, "{\"code\":0,\"data\":[]}");
        var result = await CallTool("get_calendars");
        Assert.Null(result!["truncated"]);
    }

    // ---------- local pagination ----------

    [Fact]
    public async Task LocalPagination_SlicesBareList()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/projects"] = new(200, """{"code":0,"data":["p1","p2","p3","p4","p5"]}""");
        var result = await CallTool("get_projects", new Dictionary<string, JsonElement>
        {
            ["page"] = Json("2"),
            ["pageSize"] = Json("2"),
        });

        var data = result!["data"]!.AsArray();
        Assert.Equal(2, data.Count);
        Assert.Equal("p3", data[0]!.GetValue<string>());
        Assert.Equal("p4", data[1]!.GetValue<string>());
        Assert.Equal(2, result["page"]!.GetValue<int>());
        Assert.Equal(2, result["pageSize"]!.GetValue<int>());
        Assert.Equal(5, result["total"]!.GetValue<int>());
    }

    // ---------- special tools ----------

    [Fact]
    public async Task GetSystemHealth_PassesStdioToken()
    {
        CreateExecutor(http: false, stdioTokenDir: TokenFileDir("stdio-jwt-abc"));
        _routes["GET /health"] = new(200, "{\"status\":\"healthy\"}");
        var result = await CallTool("get_system_health");
        Assert.Equal("healthy", result!["status"]!.GetValue<string>());
        Assert.Equal("Bearer stdio-jwt-abc", Assert.Single(_requests).Auth);
    }

    [Fact]
    public async Task GetSystemHealth_NoToken_AnonymousCall()
    {
        CreateExecutor(http: false, stdioTokenDir: TokenFileDir(null));
        _routes["GET /health"] = new(200, "{\"status\":\"healthy\"}");
        var result = await CallTool("get_system_health");
        Assert.Equal("healthy", result!["status"]!.GetValue<string>());
        Assert.Empty(_requests.Single().Auth ?? string.Empty);
    }

    [Fact]
    public async Task GetMobileLocationLatest_ExtractsLatestPoint()
    {
        CreateExecutor();
        _routes["GET /api/v1/mobile/location/history"] = new(200, """{"code":0,"data":{"points":[{"lat":1},{"lat":2},{"lat":3}]}}""");
        var result = await CallTool("get_mobile_location_latest");
        Assert.Equal(3, result!["data"]!["lat"]!.GetValue<int>());
        Assert.Equal(3, result!["meta"]!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task GetCalendarById_FiltersList()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/calendars"] = new(200, """{"code":0,"data":[{"id":"cal-1","name":"Work"},{"id":"cal-2","name":"Life"}]}""");
        var result = await CallTool("get_calendar_by_id", new Dictionary<string, JsonElement> { ["calendarId"] = Json("\"cal-2\"") });
        Assert.Equal("Life", result!["data"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetCalendarById_NotFound_Returns404()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/calendars"] = new(200, """{"code":0,"data":[{"id":"cal-1"}]}""");
        var result = await CallTool("get_calendar_by_id", new Dictionary<string, JsonElement> { ["calendarId"] = Json("\"cal-zzz\"") });
        Assert.Equal(404, result!["code"]!.GetValue<int>());
        Assert.Contains("calendar cal-zzz not found", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task SchedulePreview_DefaultsTaskIdsToEmpty()
    {
        CreateExecutor();
        _routes["POST /api/v1/calendar/schedule"] = new(200, "{\"code\":0,\"data\":{}}");
        await CallTool("get_schedule_preview");
        var body = JsonNode.Parse(Assert.Single(_requests).Body!)!.AsObject();
        Assert.Equal(0, body["taskIds"]!.AsArray().Count);
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Pim.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public async Task PcHeatmap_ConvertsIsoStartEndToDates()
    {
        CreateExecutor();
        _routes["GET /api/v1/pc/heatmap/grid"] = new(200, "{\"code\":0,\"data\":[]}");
        await CallTool("get_pc_heatmap", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-01T00:00:00Z\""),
            ["end"] = Json("\"2026-09-07T23:59:59Z\""),
        });

        var request = Assert.Single(_requests);
        Assert.Contains("start=2026-09-01", request.Query);
        Assert.Contains("end=2026-09-07", request.Query);
        Assert.DoesNotContain("T00", request.Query);
    }

    [Fact]
    public async Task InvalidCalendarDate_RejectedLikePythonStrptime()
    {
        CreateExecutor();
        var result = await CallTool("get_pc_summary", new Dictionary<string, JsonElement> { ["date"] = Json("\"2026-02-30\"") });
        Assert.Equal(400, result!["code"]!.GetValue<int>());
        Assert.Equal("date must be YYYY-MM-DD", result!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExportIcs_IdsFallsBackToCalendarId()
    {
        CreateExecutor();
        _routes["GET /api/v1/calendar/export-ics"] = new(200, "{\"code\":0,\"data\":\"ICS\"}");
        await CallTool("get_export_ics", new Dictionary<string, JsonElement>
        {
            ["start"] = Json("\"2026-09-01\""),
            ["end"] = Json("\"2026-09-02\""),
            ["calendarId"] = Json("\"cal-1\""),
        });
        var request = Assert.Single(_requests);
        Assert.Contains("ids=cal-1", request.Query);
        Assert.Contains("calendarId=cal-1", request.Query);
    }

    [Fact]
    public async Task CreateReminder_OmittedOptionalChannels_SendsBodyWithoutChannelsAndSucceeds()
    {
        // Issue #196 regression: Hermes 等 MCP 客户端不传 channels/body/triggerReason 时，
        // Python 参考实现经 _clean_params 过滤掉 None 值，body 中不出现这些字段；
        // 服务端 CreateReminderRequest 若以非空类型强绑定，null 将触发 NRE -> 500/1001。
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/reminders"] = new(200, "{\"code\":0,\"data\":{\"id\":\"r1\"}}");
        var result = await CallTool("create_reminder", new Dictionary<string, JsonElement>
        {
            ["relatedObjectType"] = Json("\"task\""),
            ["relatedObjectId"] = Json("\"4e2e35a7-4488-4c12-b455-a7b41b728e85\""),
            ["title"] = Json("\"【测试】提醒权限验证\""),
            ["scheduledAt"] = Json("\"2026-09-06T12:00:00Z\""),
        });

        Assert.Equal(0, result!["code"]!.GetValue<int>());
        var request = Assert.Single(_requests);
        var body = JsonNode.Parse(request.Body!)!.AsObject();
        Assert.Equal("task", body["relatedObjectType"]!.GetValue<string>());
        Assert.Equal("2026-09-06T12:00:00Z", body["scheduledAt"]!.GetValue<string>());
        Assert.DoesNotContain("channels", body);
        Assert.DoesNotContain("body", body);
        Assert.DoesNotContain("triggerReason", body);
    }

    [Fact]
    public async Task CreateReminder_WithChannels_PreservesChannelsArray()
    {
        CreateExecutor(withWritePermission: true);
        _routes["POST /api/v1/calendar/reminders"] = new(200, "{\"code\":0,\"data\":{\"id\":\"r2\"}}");
        await CallTool("create_reminder", new Dictionary<string, JsonElement>
        {
            ["relatedObjectType"] = Json("\"task\""),
            ["relatedObjectId"] = Json("\"4e2e35a7-4488-4c12-b455-a7b41b728e85\""),
            ["title"] = Json("\"with channels\""),
            ["scheduledAt"] = Json("\"2026-09-06T12:00:00Z\""),
            ["channels"] = Json("[\"web\",\"desktop\"]"),
            ["riskLevel"] = Json("\"LOW\""),
        });

        var request = Assert.Single(_requests);
        var body = JsonNode.Parse(request.Body!)!.AsObject();
        Assert.Equal("web", body["channels"]![0]!.GetValue<string>());
        Assert.Equal("desktop", body["channels"]![1]!.GetValue<string>());
        Assert.Equal("LOW", body["riskLevel"]!.GetValue<string>());
    }
}
