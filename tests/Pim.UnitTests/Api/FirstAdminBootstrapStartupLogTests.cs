using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Xunit;

namespace Pim.UnitTests.Api;

public sealed class FirstAdminBootstrapStartupLogTests
{
    [Fact]
    public async Task PrivateStartupLog_WritesOnlyCurrentToken_WithRestrictedPermissions()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "pim-bootstrap-log-" + System.Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(root, "private", "pim-api-bootstrap.jsonl");
            var first = new string('A', 43);
            var second = new string('B', 43);
            var log = new FileFirstAdminBootstrapStartupLog(path);

            await log.WriteAsync(first, DateTimeOffset.Parse("2026-12-02T00:00:00Z"), default);
            var firstText = await File.ReadAllTextAsync(path);
            Assert.Contains($"\"BootstrapToken\":\"{first}\"", firstText);
            Assert.Contains("\"Channel\":\"bootstrap-startup\"", firstText);
            Assert.Single(File.ReadAllLines(path));

            await log.WriteAsync(second, DateTimeOffset.Parse("2026-12-02T01:00:00Z"), default);
            var secondText = await File.ReadAllTextAsync(path);
            Assert.Contains($"\"BootstrapToken\":\"{second}\"", secondText);
            Assert.DoesNotContain(first, secondText);
            Assert.Single(File.ReadAllLines(path));

            using var document = JsonDocument.Parse(secondText);
            Assert.Equal("Warning", document.RootElement.GetProperty("@l").GetString());
            Assert.Equal(second, document.RootElement.GetProperty("BootstrapToken").GetString());

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(path));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(Path.GetDirectoryName(path)!));
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TokenStore_WritesRotatedTokenToPrivateStartupLog()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase("bootstrap-startup-" + System.Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new PimDbContext(options);
        var startupLog = new RecordingStartupLog();
        var store = new FirstAdminBootstrapTokenStore(db, startupLog);

        var token = await store.RotateIfDatabaseEmptyAsync(CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Equal(token, startupLog.Token);
        var row = await db.FirstAdminBootstrapTokens.SingleAsync();
        Assert.True(FirstAdminBootstrapTokens.Matches(row.TokenHash, token!));
    }

    private sealed class RecordingStartupLog : IFirstAdminBootstrapStartupLog
    {
        public string? Token { get; private set; }

        public Task WriteAsync(string token, DateTimeOffset createdAt, CancellationToken ct)
        {
            Token = token;
            return Task.CompletedTask;
        }
    }
}
