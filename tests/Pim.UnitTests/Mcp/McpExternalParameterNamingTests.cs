using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data.Entities;
using Pim.UnitTests.Harness.RealDb;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.Mcp;

public sealed class McpExternalParameterNamingTests(ITestOutputHelper output)
{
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
        using var api = new HttpClient { BaseAddress = address };
        await LoginAsync(api, "fixture-admin", adminPassword);
        const string username = "r01-external-owner";
        var password = NewPassword();
        await PostAsync(api, "/api/v1/admin/users", new
        {
            username, password, email = "owner@example.invalid", displayName = "R01 fixture", role = "user",
        });
        await LoginAsync(api, username, password);
        var grant = await PostAsync(api, "/api/v1/mcp/clients", new { name = "r01-external" });
        using var mcp = new McpNamingHttpClient(address, (string)grant["token"]!);
        const string title = "R01 selected task";
        var task = await PostAsync(api, "/api/v1/calendar/tasks", new { title, priority = 3 });
        var taskId = (string)task["id"]!;

        await mcp.InitializeAsync();
        var listed = await mcp.SendAsync("tools/list", new { });
        var schemas = listed["tools"]!.AsArray().ToDictionary(
            t => (string)t!["name"]!, t => t!["inputSchema"]!.AsObject());
        foreach (var alias in McpToolParameterNamingTests.RemovedAliases)
        {
            var schema = schemas[alias.Tool];
            Assert.True(schema["properties"]!.AsObject().ContainsKey(alias.Canonical), alias.Tool);
            Assert.False(schema["properties"]!.AsObject().ContainsKey(alias.Legacy), alias.Tool);
            var required = schema["required"]?.AsArray().Select(p => (string)p!).ToArray() ?? [];
            Assert.DoesNotContain(alias.Legacy, required);
            Assert.Equal(alias.CanonicalRequired, required.Contains(alias.Canonical));
        }

        var canonical = await mcp.CallAsync("get_task_by_id", new { taskId });
        Assert.False(canonical.IsError);
        Assert.Equal(taskId, (string?)canonical.Payload["data"]!["id"]);
        Assert.Equal(title, (string?)canonical.Payload["data"]!["title"]);
        var legacy = await mcp.CallAsync("get_task_by_id", new { task_id = taskId });
        Assert.True(legacy.IsError);
        Assert.Equal(400, (int?)legacy.Payload["code"]);
        var message = (string)legacy.Payload["error"]!;
        Assert.Contains("task_id", message);
        // A human can also correct an older server's text-only diagnostic. Exercise the retry
        // before asserting the exact machine-readable shape so a baseline run records both facts.
        var taskProperties = schemas["get_task_by_id"]["properties"]!.AsObject();
        var suggested = (string?)legacy.Payload["replacement"] ??
            taskProperties.Single(property => message.Contains(property.Key, StringComparison.Ordinal)).Key;
        var retry = await mcp.CallAsync("get_task_by_id", new JsonObject { [suggested] = taskId });
        Assert.False(retry.IsError);
        Assert.Equal(taskId, (string?)retry.Payload["data"]!["id"]);
        Assert.Equal(title, (string?)retry.Payload["data"]!["title"]);
        var receipt = $"R01 Kestrel: 14 schemas; taskId={taskId}; original and retry matched ID/title; " +
            $"HTTP 200 result.isError=true content[0].text.code=400; " +
            $"parameter present={legacy.Payload.ContainsKey("parameter")}; replacement present={legacy.Payload.ContainsKey("replacement")}";
        output.WriteLine(receipt);
        Console.WriteLine(receipt);
        Assert.Equal("task_id", (string?)legacy.Payload["parameter"]);
        Assert.Equal("taskId", (string?)legacy.Payload["replacement"]);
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
}
