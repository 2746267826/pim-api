using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace Pim.UnitTests.Mcp;

/// <summary>Runs the checkout's API on a Kestrel-assigned loopback port, outside the test process.</summary>
internal sealed class McpNamingHttpHost : IAsyncDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pim-r01-");
    private Process? _api;

    public async Task<Uri> StartAsync(string connectionString)
    {
        var configuration = typeof(McpNamingHttpHost).Assembly
            .GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var apiDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "Pim.Api", "bin", configuration, "net8.0", "Pim.Api.dll"));
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(apiDll)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { apiDll },
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Test";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["ConnectionStrings__DefaultConnection"] = connectionString;
        start.Environment["Jwt__PrivateKeyPath"] = ""; // Test mode generates an in-memory signing key.
        start.Environment["DataProtection__KeysPath"] = Path.Combine(_root.FullName, "keys");
        start.Environment["ManagedStorage__Root"] = Path.Combine(_root.FullName, "files");
        start.Environment["PIM_LOG_DIR"] = Path.Combine(_root.FullName, "logs");
        start.Environment["PIM_LOG_LEVEL"] = "Warning";
        start.Environment["Logging__LogLevel__Pim.Module.Mcp.Services.McpClientService"] = "Information";
        start.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";
        start.Environment["Auth__Setup__LogBootstrapToken"] = "false";
        start.Environment["DisableHangfire"] = "true";

        _api = Process.Start(start) ?? throw new InvalidOperationException("Could not start Pim.Api");
        _api.BeginErrorReadLine();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        while (await _api.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
        {
            // Read only the bound address. Never relay the child process's logs to test artifacts.
            if (!line.Contains("Now listening on:", StringComparison.Ordinal)) continue;
            using var entry = JsonDocument.Parse(line);
            var uri = new Uri(entry.RootElement.GetProperty("address").GetString()!);
            if (uri.Host != "127.0.0.1" || uri.Port == 0)
                throw new InvalidOperationException("Expected a bound IPv4 loopback endpoint");
            _ = _api.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            return uri;
        }
        throw new InvalidOperationException("Pim.Api exited before binding its loopback listener");
    }

    public void AssertRejectionsLogged(IReadOnlyDictionary<string, (Guid ClientId, string RequestId)> expected)
    {
        var found = new HashSet<string>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(_root.FullName, "logs"), "*.jsonl"))
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains("McpParameter", StringComparison.Ordinal)) continue;
                using var entry = JsonDocument.Parse(line);
                var fields = entry.RootElement;
                var tool = fields.GetProperty("McpTool").GetString()!;
                var row = expected[tool];
                var alias = McpToolParameterNamingTests.RemovedAliases.Single(a => a.Tool == tool);
                Assert.Equal(alias.Legacy, fields.GetProperty("McpParameter").GetString());
                Assert.Equal(alias.Canonical, fields.GetProperty("McpReplacement").GetString());
                Assert.Equal(row.ClientId, fields.GetProperty("McpClientId").GetGuid());
                Assert.Equal(row.RequestId, fields.GetProperty("McpRequestId").GetString());
                Assert.False(line.Contains("pim_mcp_", StringComparison.Ordinal), "Credential in MCP log");
                Assert.True(found.Add(tool), $"Duplicate rejection log for {tool}");
            }
        }
        Assert.Equal(expected.Keys.Order(), found.Order());
    }

    public async ValueTask DisposeAsync()
    {
        if (_api is not null)
        {
            if (!_api.HasExited) _api.Kill(entireProcessTree: true);
            await _api.WaitForExitAsync();
            _api.Dispose();
        }
        _root.Delete(recursive: true);
    }
}
