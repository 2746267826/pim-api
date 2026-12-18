using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Pim.UnitTests.Mcp;

internal sealed record NamingToolResult(bool IsError, JsonObject Payload)
{
    public JsonNode Data(string tool)
    {
        Assert.False(IsError, $"{tool}: tool error code={(int?)Payload["code"]}");
        Assert.Equal(0, (int?)Payload["code"]);
        return Assert.IsAssignableFrom<JsonNode>(Payload["data"]);
    }
}

/// <summary>External Streamable HTTP client. Only the public wire format crosses this boundary.</summary>
internal sealed class McpNamingHttpClient : IDisposable
{
    private readonly HttpClient _http;
    private int _nextId;

    public Guid Id { get; }

    public McpNamingHttpClient(Uri address, JsonNode grant)
    {
        Id = (Guid)grant["client"]!["id"]!;
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = address };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (string)grant["token"]!);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
    }

    public async Task InitializeAsync()
    {
        var initialized = await SendAsync("initialize", new
        {
            protocolVersion = "2025-03-26",
            capabilities = new { },
            clientInfo = new { name = "r01-external", version = "1" },
        });
        Assert.Equal("pim-mcp-server", (string?)initialized["serverInfo"]!["name"]);
        var version = (string?)initialized["protocolVersion"];
        Assert.Equal("2025-03-26", version);
        _http.DefaultRequestHeaders.Add("MCP-Protocol-Version", version);
        using var ack = await _http.PostAsJsonAsync("/mcp",
            new { jsonrpc = "2.0", method = "notifications/initialized" });
        Assert.Equal(HttpStatusCode.Accepted, ack.StatusCode);
    }

    public async Task<JsonObject> SendAsync(string method, object parameters)
    {
        var id = ++_nextId;
        using var response = await _http.PostAsJsonAsync("/mcp",
            new { jsonrpc = "2.0", id, method, @params = parameters });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        if (method == "initialize" && response.Headers.TryGetValues("MCP-Session-Id", out var session))
            _http.DefaultRequestHeaders.Add("MCP-Session-Id", session.Single());

        var body = await response.Content.ReadAsStringAsync();
        var message = response.Content.Headers.ContentType?.MediaType == "text/event-stream"
            ? body.Split('\n').Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                .Select(line => line[5..].Trim()).First(data => data.Length > 0)
            : body;
        var envelope = JsonNode.Parse(message)!.AsObject();
        Assert.Equal("2.0", (string?)envelope["jsonrpc"]);
        Assert.Equal(id, (int?)envelope["id"]);
        Assert.False(envelope.ContainsKey("error"), $"{method} returned a JSON-RPC error for id={id}");
        return envelope["result"]!.AsObject();
    }

    public async Task<NamingToolResult> CallAsync(string tool, object arguments)
    {
        var result = await SendAsync("tools/call", new { name = tool, arguments });
        var content = Assert.Single(result["content"]!.AsArray())!;
        Assert.Equal("text", (string?)content["type"]);
        return new((bool?)result["isError"] ?? false, JsonNode.Parse((string)content["text"]!)!.AsObject());
    }

    public async Task<(NamingToolResult Original, NamingToolResult Retry, string RequestId)> ExerciseAsync(
        string tool, JsonObject arguments)
    {
        var alias = McpToolParameterNamingTests.RemovedAliases.Single(a => a.Tool == tool);
        var original = await CallAsync(tool, arguments);
        var oldArguments = arguments.DeepClone().AsObject();
        oldArguments.Remove(alias.Canonical);
        oldArguments[alias.Legacy] = arguments[alias.Canonical]!.DeepClone();
        var rejected = await CallAsync(tool, oldArguments);
        Assert.True(rejected.IsError, tool);
        Assert.Equal(400, (int?)rejected.Payload["code"]);
        Assert.Contains(alias.Canonical, (string)rejected.Payload["error"]!);
        var parameter = (string?)rejected.Payload["parameter"];
        var replacement = (string?)rejected.Payload["replacement"];
        Assert.Equal(alias.Legacy, parameter);
        Assert.Equal(alias.Canonical, replacement);
        var requestId = (string?)rejected.Payload["requestId"];
        Assert.False(string.IsNullOrWhiteSpace(requestId), tool);

        // Apply the server's correction to the actual rejected arguments, retaining the value
        // and every other argument (notably the time window on get_habit_occurrences).
        var value = oldArguments[parameter!]!.DeepClone();
        oldArguments.Remove(parameter!);
        oldArguments[replacement!] = value;
        return (original, await CallAsync(tool, oldArguments), requestId!);
    }

    public void Dispose() => _http.Dispose();
}
