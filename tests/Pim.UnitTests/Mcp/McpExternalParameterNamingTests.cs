using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Mcp;

public sealed class McpExternalParameterNamingTests(ITestOutputHelper output)
{
    private const string Start = "2026-11-22T08:00:00Z";
    private const string End = "2026-11-22T09:00:00Z";
    private readonly Dictionary<string, (Guid ClientId, string RequestId)> _rejections = new();

    [SkippableFact]
    public async Task PublishedArgumentsAndLegacyCorrectionsOverKestrel()
    {
        await using var database = await TempMigrationDatabase.CreateAsync("pim_r01");
        await database.MigrateAsync();
        // Provision only the prerequisite administrator. The subject account, user session,
        // MCP permission grant and all selected objects are created through published endpoints.
        var adminPassword = NewPassword();
        database.Db.Users.Add(new UserEntity
        {
            Username = "fixture-admin", Email = "admin@example.invalid",
            PasswordHash = PasswordHasher.Hash(adminPassword), Role = "admin",
        });
        await database.Db.SaveChangesAsync();
        await using var host = new McpNamingHttpHost();
        var address = await host.StartAsync(database.ConnectionString);
        using var admin = new HttpClient { BaseAddress = address };
        using var api = new HttpClient { BaseAddress = address };
        await LoginAsync(admin, "fixture-admin", adminPassword);
        const string username = "r01-external-owner";
        var password = NewPassword();
        await PostAsync(admin, "/api/v1/admin/users", new
        {
            username, password, email = "owner@example.invalid", displayName = "R01 fixture", role = "user",
        });
        await LoginAsync(api, username, password);
        var grant = await PostAsync(api, "/api/v1/mcp/clients", new { name = "r01-external" });
        using var mcp = new McpNamingHttpClient(address, grant);
        const string title = "R01 selected task";
        var task = await PostAsync(api, "/api/v1/calendar/tasks", new { title, priority = 3 });
        var taskId = (string)task["id"]!;

        await mcp.InitializeAsync();
        var listed = await mcp.SendAsync("tools/list", new { });
        var schemas = listed["tools"]!.AsArray().ToDictionary(
            t => (string)t!["name"]!, t => t!["inputSchema"]!.AsObject());
        foreach (var schema in schemas.Values)
            foreach (var property in schema["properties"]?.AsObject() ?? new JsonObject())
                Assert.Matches("^[a-z][a-zA-Z0-9]*$", property.Key);
        foreach (var alias in McpToolParameterNamingTests.RemovedAliases)
        {
            var schema = schemas[alias.Tool];
            Assert.True(schema["properties"]!.AsObject().ContainsKey(alias.Canonical), alias.Tool);
            Assert.False(schema["properties"]!.AsObject().ContainsKey(alias.Legacy), alias.Tool);
            var required = schema["required"]?.AsArray().Select(p => (string)p!).ToArray() ?? [];
            Assert.DoesNotContain(alias.Legacy, required);
            Assert.Equal(alias.CanonicalRequired, required.Contains(alias.Canonical));
        }

        await CheckReadAsync(mcp, "get_task_by_id", new() { ["taskId"] = taskId }, data =>
        {
            Assert.Equal(taskId, (string?)data["id"]);
            Assert.Equal(title, (string?)data["title"]);
        });
        await ReportAsync("task", new { taskId = Guid.Parse(taskId), originalAndRetryMatched = true,
            httpStatus = 200, isError = true, code = 400, parameter = "task_id", replacement = "taskId" });

        // The two writes prove JSON and multipart mapping through the MCP executor. All other
        // object setup uses the owner's ordinary REST endpoints, independently of MCP reads.
        using var update = await api.PutAsJsonAsync($"/api/v1/mcp/clients/{mcp.Id}", new
        {
            permissions = new { write = new { create_event = true, upload_quick_note_attachment = true } },
        });
        update.EnsureSuccessStatusCode();
        await CheckCalendarReadsAsync(api, mcp, taskId);
        await CheckNoteAndFileReadsAsync(api, mcp);
        await CheckHabitWindowAsync(admin, api, mcp, address);

        // The published AI usage routes require an active admin. The ordinary owner's grant
        // above is deliberately not elevated; issue a separate, real MCP grant for these reads.
        var usageGrant = await PostAsync(admin, "/api/v1/mcp/clients", new { name = "r01-usage" });
        using var usageClient = new McpNamingHttpClient(address, usageGrant);
        await usageClient.InitializeAsync();
        var window = new JsonObject { ["fromTime"] = Start, ["to"] = End };
        await CheckReadAsync(usageClient, "get_ai_requests", window,
            data => Assert.Empty(data["items"]!.AsArray()));
        await CheckReadAsync(usageClient, "get_ai_usage_summary", window,
            data => Assert.Equal(0, (int?)data["requestCount"]));

        Assert.Equal(McpToolParameterNamingTests.RemovedAliases.Length, _rejections.Count);
        host.AssertRejectionsLogged(_rejections);
        await ReportAsync("coverage", new { toolsListed = schemas.Count,
            rejectionsAndRetries = _rejections.Keys.Order().ToArray(), correlatedRejections = _rejections.Count });
    }

    private async Task CheckCalendarReadsAsync(HttpClient api, McpNamingHttpClient mcp, string taskId)
    {
        const string root = "/api/v1/calendar";
        var segment = await PostAsync(api, $"{root}/tasks/{taskId}/segments",
            new { startsAt = Start, endsAt = End, status = "planned", source = "manual" });
        var checklist = await PostAsync(api, $"{root}/tasks/{taskId}/checklist", new { title = "R01 item" });
        var taskArgs = new JsonObject { ["taskId"] = taskId };
        await CheckReadAsync(mcp, "get_task_segments", taskArgs,
            data => Assert.Equal((string?)segment["id"], (string?)Assert.Single(data.AsArray())!["id"]));
        await CheckReadAsync(mcp, "get_task_checklist", taskArgs,
            data => Assert.Equal((string?)checklist["id"], (string?)Assert.Single(data.AsArray())!["id"]));
        var calendar = await PostAsync(api, root + "/calendars", new { name = "R01 calendar" });
        var calendarId = (string)calendar["id"]!;
        await CheckReadAsync(mcp, "get_calendar_by_id", new() { ["calendarId"] = calendarId },
            data => Assert.Equal(calendarId, (string?)data["id"]));
        var created = await mcp.CallAsync("create_event", new { calendarId, title = "R01 event",
            dtStart = Start, dtEnd = End, timeZoneId = "UTC" });
        var eventId = (string)created.Data("create_event")["id"]!;
        await CheckReadAsync(mcp, "get_event_by_id", new() { ["eventId"] = eventId }, data =>
        {
            Assert.Equal(eventId, (string?)data["id"]);
            Assert.Equal(calendarId, (string?)data["calendarId"]);
        });
        var report = await PostAsync(api, root + "/reports/generate", new { kind = "Daily", date = "2026-11-22" });
        var reportId = (string)report["id"]!;
        await CheckReadAsync(mcp, "get_report", new() { ["reportId"] = reportId },
            data => Assert.Equal(reportId, (string?)data["id"]));
    }

    private async Task CheckNoteAndFileReadsAsync(HttpClient api, McpNamingHttpClient mcp)
    {
        const string contents = "R01 selected file contents";
        var note = await PostAsync(api, "/api/v1/quick-notes", new { contentMarkdown = "R01 note" });
        var noteId = (string)note["id"]!;
        await CheckReadAsync(mcp, "get_quick_note", new() { ["noteId"] = noteId },
            data => Assert.Equal(noteId, (string?)data["id"]));
        var providers = await api.GetFromJsonAsync<JsonObject>("/api/v1/files/providers");
        var provider = providers!["data"]!.AsArray().Single(p => (string?)p!["provider"] == "local")!;
        var uploaded = await mcp.CallAsync("upload_quick_note_attachment", new
        {
            fileName = "r01-attachment.txt", fileContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(contents)),
        });
        var attachmentId = (string)uploaded.Data("upload_quick_note_attachment")["id"]!;
        await CheckReadAsync(mcp, "get_quick_note_attachment_meta", new() { ["attachmentId"] = attachmentId },
            data => Assert.Equal(attachmentId, (string?)data["attachmentId"]));

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent((string)provider["id"]!), "providerId");
        form.Add(new StringContent("/r01.txt"), "path");
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(contents));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", "r01.txt");
        using var response = await api.PostAsync("/api/v1/files/items/upload", form);
        response.EnsureSuccessStatusCode();
        var item = await response.Content.ReadFromJsonAsync<JsonObject>();
        var fileId = (string)item!["data"]!["id"]!;
        var args = new JsonObject { ["fileId"] = fileId };
        await CheckReadAsync(mcp, "get_file", args, data => Assert.Equal(fileId, (string?)data["id"]));
        await CheckReadAsync(mcp, "read_file_text", args, data => Assert.Equal(contents, (string?)data["content"]));
        await CheckReadAsync(mcp, "get_file_open_link", args, data =>
        {
            Assert.Equal("local-web", (string?)data["mode"]);
            Assert.Matches("^[0-9a-f]{12}$", (string?)data["urlHash"]);
            Assert.False(data.AsObject().ContainsKey("url"));
        });
    }

    private async Task CheckHabitWindowAsync(
        HttpClient admin,
        HttpClient api,
        McpNamingHttpClient mcp,
        Uri address)
    {
        const string habits = "/api/v1/calendar/habits";
        var sameTitle = new { title = "R01 same title" };
        var selected = (Guid)(await PostAsync(api, habits, sameTitle))["id"]!;
        var sibling = (Guid)(await PostAsync(api, habits, sameTitle))["id"]!;
        Assert.NotEqual(selected, sibling);
        async Task<Guid> CreateOccurrence(Guid parent, string start, string end)
        {
            var row = await PostAsync(api, $"{habits}/{parent}/occurrences", new { startsAt = start, endsAt = end });
            Assert.Equal(parent, (Guid?)row["habitRoutineId"]);
            return (Guid)row["id"]!;
        }
        var expected = await CreateOccurrence(selected, "2026-11-22T08:10:00Z", "2026-11-22T08:20:00Z");
        var other = await CreateOccurrence(sibling, "2026-11-22T08:10:00Z", "2026-11-22T08:20:00Z");
        var crossStart = await CreateOccurrence(selected, "2026-11-22T07:50:00Z", "2026-11-22T08:10:00Z");
        var crossEnd = await CreateOccurrence(selected, "2026-11-22T08:50:00Z", "2026-11-22T09:10:00Z");
        var before = await CreateOccurrence(selected, "2026-11-22T07:00:00Z", "2026-11-22T07:10:00Z");
        var after = await CreateOccurrence(selected, "2026-11-22T09:10:00Z", "2026-11-22T09:20:00Z");
        var path = $"{habits}/{selected}/occurrences?start={Uri.EscapeDataString(Start)}&end={Uri.EscapeDataString(End)}";
        var direct = await GetJsonAsync(api, path, HttpStatusCode.OK);
        static Guid[] RestOccurrences(JsonObject payload) =>
            payload["data"]!.AsArray().Select(item => (Guid)item!["id"]!).ToArray();
        var directIds = RestOccurrences(direct);
        Assert.Equal([crossStart, expected, crossEnd], directIds);
        Assert.All(direct["data"]!.AsArray(), row =>
        {
            Assert.Equal(selected, (Guid?)row!["habitRoutineId"]);
            Assert.Equal("Planned", (string?)row["status"]);
        });
        var empty = await GetJsonAsync(api,
            $"{habits}/{selected}/occurrences?start=2026-11-22T12%3A00%3A00Z&end=2026-11-22T13%3A00%3A00Z",
            HttpStatusCode.OK);
        Assert.Empty(empty["data"]!.AsArray());

        var missingStart = await GetJsonAsync(api,
            $"{habits}/{selected}/occurrences?end={Uri.EscapeDataString(End)}", HttpStatusCode.BadRequest);
        var invalidStart = await GetJsonAsync(api,
            $"{habits}/{selected}/occurrences?start=not-a-date&end={Uri.EscapeDataString(End)}",
            HttpStatusCode.BadRequest);
        var reversed = await GetJsonAsync(api,
            $"{habits}/{selected}/occurrences?start={Uri.EscapeDataString(End)}&end={Uri.EscapeDataString(Start)}",
            HttpStatusCode.BadRequest);
        Assert.Equal(40000, (int?)missingStart["code"]);
        Assert.Equal(40000, (int?)invalidStart["code"]);
        Assert.Equal(02029, (int?)reversed["code"]);

        var password = NewPassword();
        const string otherUsername = "r01-external-other";
        await PostAsync(admin, "/api/v1/admin/users", new
        {
            username = otherUsername, password,
            email = "other@example.invalid", displayName = "R01 other fixture", role = "user",
        });
        using var otherUser = new HttpClient { BaseAddress = address };
        await LoginAsync(otherUser, otherUsername, password);
        var crossAccount = await GetJsonAsync(otherUser,
            $"{habits}/{selected}/occurrences?start={Uri.EscapeDataString(Start)}&end={Uri.EscapeDataString(End)}",
            HttpStatusCode.BadRequest);
        Assert.Equal(02030, (int?)crossAccount["code"]);
        Assert.Equal("Habit does not exist", (string?)crossAccount["message"]);
        Assert.Null(crossAccount["data"]);

        const string tool = "get_habit_occurrences";
        var calls = await mcp.ExerciseAsync(tool, new() { ["habitId"] = selected.ToString(), ["start"] = Start, ["end"] = End });
        _rejections.Add(tool, (mcp.Id, calls.RequestId));
        static Guid[] Occurrences(NamingToolResult result)
        {
            var data = result.Payload["data"];
            var items = data as JsonArray ?? (data as JsonObject)?["items"] as JsonArray;
            return items?.Select(item => (Guid)(item!["id"] ?? item["objectId"])!).ToArray() ?? [];
        }
        var original = Occurrences(calls.Original);
        var retry = Occurrences(calls.Retry);
        var expectedIds = new[] { crossStart, expected, crossEnd };
        var matches = !calls.Original.IsError && !calls.Retry.IsError &&
            original.SequenceEqual(expectedIds) && retry.SequenceEqual(expectedIds);
        await ReportAsync("habit", new
        {
            selected, sibling, expected, other, crossStart, crossEnd, before, after,
            start = Start, end = End, directIds, emptyIds = Array.Empty<Guid>(), original, retry,
            originalCode = (int?)calls.Original.Payload["code"], retryCode = (int?)calls.Retry.Payload["code"],
            originalIsError = calls.Original.IsError, retryIsError = calls.Retry.IsError, matches,
            missingStartCode = (int?)missingStart["code"], invalidStartCode = (int?)invalidStart["code"],
            reversedCode = (int?)reversed["code"], crossAccountStatus = (int)HttpStatusCode.BadRequest,
            crossAccountCode = (int?)crossAccount["code"], crossAccountMessage = (string?)crossAccount["message"],
        });
        Assert.True(matches, "get_habit_occurrences must return the selected parent's in-window occurrences");
    }

    private async Task CheckReadAsync(McpNamingHttpClient client, string tool, JsonObject args, Action<JsonNode> check)
    {
        var calls = await client.ExerciseAsync(tool, args);
        check(calls.Original.Data(tool));
        check(calls.Retry.Data(tool));
        _rejections.Add(tool, (client.Id, calls.RequestId));
        output.WriteLine($"{tool}: canonical result and corrected retry matched the fixture");
    }

    private async Task ReportAsync(string name, object observation)
    {
        var row = JsonSerializer.Serialize(observation);
        output.WriteLine($"R01 {name}: {row}");
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
            await File.AppendAllTextAsync(summary, $"\nR01 {name}\n\n```json\n{row}\n```\n");
        if (Environment.GetEnvironmentVariable("GITHUB_ENV") is { Length: > 0 } env)
            await File.AppendAllTextAsync(env, $"PIM_R01_{name.ToUpperInvariant()}={row}\n");
    }

    private static string NewPassword() => "R01!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    private static async Task LoginAsync(HttpClient api, string username, string password)
    {
        api.DefaultRequestHeaders.Authorization = null;
        var session = await PostAsync(api, "/api/v1/auth/login", new { username, password });
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (string)session["accessToken"]!);
    }

    private static async Task<JsonNode> PostAsync(HttpClient api, string path, object body)
    {
        using var response = await api.PostAsJsonAsync(path, body);
        Assert.True(response.IsSuccessStatusCode, $"POST {path}: HTTP {(int)response.StatusCode}");
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["data"]!;
    }

    private static async Task<JsonObject> GetJsonAsync(
        HttpClient api,
        string path,
        HttpStatusCode expectedStatus)
    {
        using var response = await api.GetAsync(path);
        Assert.Equal(expectedStatus, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }
}
