using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Pim.Api.Infrastructure;
using Pim.Api.Services;
using Pim.Core.Exceptions;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// Q01 / e377：私有启动日志与 OpsLogsService 可读目录必须用真实文件系统边界隔离，
/// 不能只比较路径字符串；OpsLogs 的 list/tail/query 必须按真实路径排除私有文件。
/// </summary>
public sealed class BootstrapLogIsolationTests : IDisposable
{
    private readonly string _root;

    public BootstrapLogIsolationTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(), "pim-bootstrap-isolation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响断言结果。
        }
    }

    [Fact]
    public void SeparatePrivateDirectory_IsAccepted()
    {
        var logDirectory = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logDirectory);

        var result = BootstrapLogIsolation.Validate(
            Path.Combine(_root, "private", "pim-api-bootstrap.jsonl"),
            logDirectory);

        Assert.True(result.IsIsolated, result.Detail);
        Assert.Equal("ok", result.Code);
    }

    [Fact]
    public void PrivateFileDirectlyInsideOpsLogsDirectory_IsRejected()
    {
        var logDirectory = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logDirectory);

        var result = BootstrapLogIsolation.Validate(
            Path.Combine(logDirectory, "pim-api-bootstrap.jsonl"),
            logDirectory);

        Assert.False(result.IsIsolated);
        Assert.Equal("bootstrap-inside-opslogs", result.Code);
    }

    [Fact]
    public void PrivateFileInParentOfOpsLogsDirectory_IsAccepted()
    {
        var privateDirectory = Path.Combine(_root, "private");
        var logDirectory = Path.Combine(privateDirectory, "logs");
        Directory.CreateDirectory(logDirectory);
        var privatePath = Path.Combine(privateDirectory, "pim-api-bootstrap.jsonl");

        var result = BootstrapLogIsolation.Validate(privatePath, logDirectory);

        Assert.True(result.IsIsolated, result.Detail);
    }

    [Fact]
    public void OpsLogsDirectoryParentOfPrivateFile_IsRejected()
    {
        var logDirectory = Path.Combine(_root, "logs");
        Directory.CreateDirectory(Path.Combine(logDirectory, "private"));

        var result = BootstrapLogIsolation.Validate(
            Path.Combine(logDirectory, "private", "pim-api-bootstrap.jsonl"),
            logDirectory);

        Assert.False(result.IsIsolated);
        Assert.Equal("bootstrap-inside-opslogs", result.Code);
    }

    [Fact]
    public void DirectorySymlinkAlias_IsRejected()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logDirectory = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logDirectory);
        var alias = Path.Combine(_root, "private-link");
        Directory.CreateSymbolicLink(alias, logDirectory);

        var result = BootstrapLogIsolation.Validate(
            Path.Combine(alias, "pim-api-bootstrap.jsonl"),
            logDirectory);

        Assert.False(result.IsIsolated);
        Assert.Equal("bootstrap-inside-opslogs", result.Code);
    }

    [Fact]
    public void FileSymlinkIntoOpsLogsDirectory_IsRejected()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logDirectory = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logDirectory);
        var exposed = Path.Combine(logDirectory, "pim-api-20261202.jsonl");
        File.WriteAllText(exposed, "{\"@t\":\"2026-12-02T00:00:00Z\",\"@m\":\"normal\"}\n");
        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(privateDirectory, "pim-api-bootstrap.jsonl");
        File.CreateSymbolicLink(privatePath, exposed);

        var result = BootstrapLogIsolation.Validate(privatePath, logDirectory);

        Assert.False(result.IsIsolated);
        Assert.Equal("bootstrap-inside-opslogs", result.Code);
    }

    [Fact]
    public void SymlinkInsideOpsLogsDirectoryPointingOutside_IsRejected()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logDirectory = Path.Combine(_root, "logs");
        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(logDirectory);
        Directory.CreateDirectory(privateDirectory);
        var privateTarget = Path.Combine(privateDirectory, "pim-api-bootstrap.jsonl");
        File.WriteAllText(privateTarget, "{}\n");
        var linkInsideLogs = Path.Combine(logDirectory, "pim-api-bootstrap.jsonl");
        File.CreateSymbolicLink(linkInsideLogs, privateTarget);

        // temp file + rename 会替换链接本身；token 最终落在 logs 目录，必须拒绝。
        var result = BootstrapLogIsolation.Validate(linkInsideLogs, logDirectory);

        Assert.False(result.IsIsolated);
        Assert.Equal("bootstrap-inside-opslogs", result.Code);
    }

    [Fact]
    public void DanglingSymlink_FailsClosed()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logDirectory = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logDirectory);
        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(privateDirectory, "pim-api-bootstrap.jsonl");
        File.CreateSymbolicLink(
            privatePath, Path.Combine(_root, "missing-target.jsonl"));

        Assert.False(LoggingConfig.TryResolveRealPath(privatePath, out _));

        var result = BootstrapLogIsolation.Validate(privatePath, logDirectory);

        Assert.False(result.IsIsolated);
        Assert.Equal("bootstrap-path-unresolvable", result.Code);
    }

    [Fact]
    public void TryResolveRealPath_ResolvesThroughDirectorySymlink_AndMissingTail()
    {
        if (OperatingSystem.IsWindows())
            return;

        var realDirectory = Path.Combine(_root, "real");
        Directory.CreateDirectory(realDirectory);
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, realDirectory);

        Assert.True(LoggingConfig.TryResolveRealPath(
            Path.Combine(alias, "nested", "file.jsonl"), out var resolved));
        Assert.Equal(
            Path.Combine(realDirectory, "nested", "file.jsonl"),
            resolved);
    }

    [Fact]
    public async Task OpsLogs_ExcludesPrivateFile_EvenWhenSymlinkAliasIsInLogDirectory()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logDirectory = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(logDirectory, "pim-api-20261202.jsonl"),
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@l\":\"Information\",\"@m\":\"normal ops line\"}\n");

        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(privateDirectory, "pim-api-bootstrap.jsonl");
        var token = new string('Q', 43);
        await File.WriteAllTextAsync(
            privatePath,
            $"{{\"@t\":\"2026-12-02T00:00:00Z\",\"BootstrapToken\":\"{token}\"}}\n");

        var alias = Path.Combine(logDirectory, "bootstrap-alias.jsonl");
        File.CreateSymbolicLink(alias, privatePath);

        var service = new OpsLogsService(logDirectory, privatePath);

        var files = await service.ListFilesAsync(CancellationToken.None);
        Assert.Contains(files, file => file.Name == "pim-api-20261202.jsonl");
        Assert.DoesNotContain(files, file => file.Name == "bootstrap-alias.jsonl");

        var tailException = await Assert.ThrowsAsync<DomainException>(
            () => service.TailAsync("bootstrap-alias.jsonl", 10, null, null));
        Assert.Equal(40401, tailException.ErrorCode);

        var queryException = await Assert.ThrowsAsync<DomainException>(
            () => service.QueryAsync(new OpsLogsQuery
            {
                File = "bootstrap-alias.jsonl",
                Limit = 10
            }));
        Assert.Equal(40401, queryException.ErrorCode);

        var all = await service.QueryAsync(new OpsLogsQuery { Limit = 50 });
        var text = string.Join("\n", all.Lines);
        Assert.Contains("normal ops line", text);
        Assert.DoesNotContain(token, text);
        Assert.DoesNotContain("bootstrap-alias", text);
    }

    [Fact]
    public async Task OpsLogs_ExcludesPrivateFile_WhenItIsMisconfiguredIntoLogDirectory()
    {
        var logDirectory = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(logDirectory, "pim-api-20261202.jsonl"),
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@l\":\"Information\",\"@m\":\"normal ops line\"}\n");
        var privatePath = Path.Combine(logDirectory, "pim-api-bootstrap.jsonl");
        var token = new string('R', 43);
        await File.WriteAllTextAsync(
            privatePath,
            $"{{\"@t\":\"2026-12-02T00:00:00Z\",\"BootstrapToken\":\"{token}\"}}\n");

        var service = new OpsLogsService(logDirectory, privatePath);

        var files = await service.ListFilesAsync(CancellationToken.None);
        Assert.DoesNotContain(files, file => file.Name == "pim-api-bootstrap.jsonl");

        var tailException = await Assert.ThrowsAsync<DomainException>(
            () => service.TailAsync("pim-api-bootstrap.jsonl", 10, null, null));
        Assert.Equal(40401, tailException.ErrorCode);

        var queryException = await Assert.ThrowsAsync<DomainException>(
            () => service.QueryAsync(new OpsLogsQuery
            {
                File = "pim-api-bootstrap.jsonl",
                Limit = 10
            }));
        Assert.Equal(40401, queryException.ErrorCode);

        var all = await service.QueryAsync(new OpsLogsQuery { Limit = 50 });
        Assert.DoesNotContain(token, string.Join("\n", all.Lines));
        Assert.DoesNotContain("BootstrapToken", string.Join("\n", all.Lines));
    }
}
