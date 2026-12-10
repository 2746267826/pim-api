using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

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
            _ = _api.StandardOutput.ReadToEndAsync();
            return uri;
        }
        throw new InvalidOperationException("Pim.Api exited before binding its loopback listener");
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
