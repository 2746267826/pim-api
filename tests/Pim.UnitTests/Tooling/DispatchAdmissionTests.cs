using System.Diagnostics;
using Xunit;

namespace Pim.UnitTests.Tooling;

public sealed class DispatchAdmissionTests
{
    [Fact]
    public async Task TeamAdmissionCliPassesIsolatedProcessScenarios()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../scripts/dev/dispatch/test_admission.py"));
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-B", script }
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        Assert.True(process.ExitCode == 0, await output + await error);
    }
}
