using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Pim.UnitTests.Mcp;

/// <summary>External Streamable HTTP client. Only the public wire format crosses this boundary.</summary>
internal sealed class McpNamingHttpClient : IDisposable
{
    private readonly HttpClient _http;
    private int _nextId;

    public McpNamingHttpClient(Uri address, string token)
    {
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = address };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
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

    public async Task<(bool IsError, JsonObject Payload)> CallAsync(string tool, object arguments)
    {
        var result = await SendAsync("tools/call", new { name = tool, arguments });
        var content = Assert.Single(result["content"]!.AsArray())!;
        Assert.Equal("text", (string?)content["type"]);
        return ((bool?)result["isError"] ?? false, JsonNode.Parse((string)content["text"]!)!.AsObject());
    }

    public void Dispose() => _http.Dispose();
}
