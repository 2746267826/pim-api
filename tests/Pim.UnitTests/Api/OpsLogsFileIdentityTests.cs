using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Pim.Api.Infrastructure;
using Pim.Api.Services;
using Pim.Core.Exceptions;
using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// Q01 复审阻断 1：OpsLogs 的读取边界必须落在实际打开的文件对象上。
/// 路径、符号链接和硬链接都可以指向同一 inode，只有句柄身份能证明隔离。
/// </summary>
public sealed class OpsLogsFileIdentityTests : IDisposable
{
    private readonly string _root;

    public OpsLogsFileIdentityTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(), "pim-opslogs-identity-" + Guid.NewGuid().ToString("N"));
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
            // 清理失败不影响断言。
        }
    }

    [Fact]
    public void NativeIdentity_IsAvailable_ForRegularFile_AndSharedByHardLinks()
    {
        if (OperatingSystem.IsWindows())
            return;

        var first = Path.Combine(_root, "first.jsonl");
        var second = Path.Combine(_root, "second.jsonl");
        File.WriteAllText(first, "{\"@m\":\"normal\"}\n");
        CreateHardLink(second, first);

        using var firstStream = File.OpenRead(first);
        using var secondStream = File.OpenRead(second);
        var firstIdentity = FileObjectIdentityReader.TryGet(firstStream);
        var secondIdentity = FileObjectIdentityReader.TryGet(secondStream);

        Assert.True(firstIdentity.Available);
        Assert.True(secondIdentity.Available);
        Assert.Equal(firstIdentity.Identity, secondIdentity.Identity);
    }

    [Fact]
    public async Task HardLinkAlias_IsExcludedFromList_AndRejectedByTailAndQuery()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(
            Path.Combine(logs, "pim-api-20261202.jsonl"),
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@l\":\"Information\",\"@m\":\"normal ops line\"}\n");

        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(
            privateDirectory, "pim-api-bootstrap.jsonl");
        var token = new string('H', 43);
        File.WriteAllText(
            privatePath,
            $"{{\"@t\":\"2026-12-02T00:00:00Z\",\"BootstrapToken\":\"{token}\"}}\n");

        CreateHardLink(
            Path.Combine(logs, "pim-api-hardlink-alias.jsonl"), privatePath);

        var service = new OpsLogsService(logs, privatePath);
        var files = await service.ListFilesAsync(CancellationToken.None);
        Assert.Contains(files, file => file.Name == "pim-api-20261202.jsonl");
        Assert.DoesNotContain(
            files, file => file.Name == "pim-api-hardlink-alias.jsonl");

        var tail = await Assert.ThrowsAsync<DomainException>(
            () => service.TailAsync(
                "pim-api-hardlink-alias.jsonl", 10, null, null));
        Assert.Equal(40401, tail.ErrorCode);

        var query = await Assert.ThrowsAsync<DomainException>(
            () => service.QueryAsync(new OpsLogsQuery
            {
                File = "pim-api-hardlink-alias.jsonl",
                Limit = 10
            }));
        Assert.Equal(40401, query.ErrorCode);

        var all = await service.QueryAsync(new OpsLogsQuery { Limit = 50 });
        var text = string.Join("\n", all.Lines);
        Assert.Contains("normal ops line", text);
        Assert.DoesNotContain(token, text);
        Assert.DoesNotContain("BootstrapToken", text);
    }

    [Fact]
    public async Task PrivatePathThroughDirectoryAlias_StillRejectsHardLinkInLogDirectory()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(
            Path.Combine(logs, "pim-api-20261202.jsonl"),
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@m\":\"normal\"}\n");

        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(
            privateDirectory, "pim-api-bootstrap.jsonl");
        File.WriteAllText(
            privatePath,
            $"{{\"@t\":\"2026-12-02T00:00:00Z\",\"BootstrapToken\":\"{new string('L', 43)}\"}}\n");

        var directoryAlias = Path.Combine(_root, "private-link");
        Directory.CreateSymbolicLink(directoryAlias, privateDirectory);
        CreateHardLink(
            Path.Combine(logs, "pim-api-directory-alias.jsonl"), privatePath);

        var service = new OpsLogsService(
            logs, Path.Combine(directoryAlias, "pim-api-bootstrap.jsonl"));
        var files = await service.ListFilesAsync(CancellationToken.None);
        Assert.Contains(files, file => file.Name == "pim-api-20261202.jsonl");
        Assert.DoesNotContain(
            files, file => file.Name == "pim-api-directory-alias.jsonl");

        var tail = await Assert.ThrowsAsync<DomainException>(
            () => service.TailAsync("pim-api-directory-alias.jsonl", 10, null, null));
        Assert.Equal(40401, tail.ErrorCode);
    }

    [Fact]
    public async Task SymbolicLinkAndDanglingAliases_AreExcluded_WhileNormalLogsRemainReadable()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(
            Path.Combine(logs, "pim-api-20261202.jsonl"),
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@l\":\"Information\",\"@m\":\"normal ops line\"}\n");

        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(
            privateDirectory, "pim-api-bootstrap.jsonl");
        var token = new string('S', 43);
        File.WriteAllText(
            privatePath,
            $"{{\"@t\":\"2026-12-02T00:00:00Z\",\"BootstrapToken\":\"{token}\"}}\n");

        var symlinkAlias = Path.Combine(logs, "pim-api-symlink-alias.jsonl");
        File.CreateSymbolicLink(symlinkAlias, privatePath);
        var danglingAlias = Path.Combine(logs, "pim-api-dangling-alias.jsonl");
        File.CreateSymbolicLink(
            danglingAlias, Path.Combine(_root, "missing-target.jsonl"));

        var service = new OpsLogsService(logs, privatePath);
        var files = await service.ListFilesAsync(CancellationToken.None);
        Assert.Contains(files, file => file.Name == "pim-api-20261202.jsonl");
        Assert.DoesNotContain(files, file => file.Name == "pim-api-symlink-alias.jsonl");
        Assert.DoesNotContain(files, file => file.Name == "pim-api-dangling-alias.jsonl");

        foreach (var alias in new[] { "pim-api-symlink-alias.jsonl", "pim-api-dangling-alias.jsonl" })
        {
            var tail = await Assert.ThrowsAsync<DomainException>(
                () => service.TailAsync(alias, 10, null, null));
            Assert.Equal(40401, tail.ErrorCode);

            var query = await Assert.ThrowsAsync<DomainException>(
                () => service.QueryAsync(new OpsLogsQuery
                {
                    File = alias,
                    Limit = 10
                }));
            Assert.Equal(40401, query.ErrorCode);
        }

        var all = await service.QueryAsync(new OpsLogsQuery { Limit = 50 });
        var text = string.Join("\n", all.Lines);
        Assert.Contains("normal ops line", text);
        Assert.DoesNotContain(token, text);
        Assert.DoesNotContain("BootstrapToken", text);
    }

    [Fact]
    public async Task IdentityCheck_UsesOpenedHandle_WhenPathIsReplacedAfterOpen()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        var normalPath = Path.Combine(logs, "pim-api-20261202.jsonl");
        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(
            privateDirectory, "pim-api-bootstrap.jsonl");
        var token = new string('T', 43);
        File.WriteAllText(
            normalPath,
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@m\":\"normal\"}\n");
        File.WriteAllText(
            privatePath,
            $"{{\"@t\":\"2026-12-02T00:00:00Z\",\"BootstrapToken\":\"{token}\"}}\n");

        var service = new OpsLogsService(logs, privatePath);

        // 打开普通文件后把路径换成私有文件的硬链接：已打开句柄仍是普通文件对象。
        using (var openedNormal = new FileStream(
            normalPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete))
        {
            File.Delete(normalPath);
            CreateHardLink(normalPath, privatePath);
            Assert.True(service.IsReadableLogStream(openedNormal));
        }

        // 打开私有文件的硬链接后把路径换成普通文件：句柄仍是私有文件对象。
        var aliasPath = Path.Combine(logs, "pim-api-alias.jsonl");
        CreateHardLink(aliasPath, privatePath);
        using (var openedPrivate = new FileStream(
            aliasPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete))
        {
            File.Delete(aliasPath);
            File.WriteAllText(
                aliasPath,
                "{\"@t\":\"2026-12-02T00:00:00Z\",\"@m\":\"normal now\"}\n");
            Assert.False(service.IsReadableLogStream(openedPrivate));
        }
    }

    [Fact]
    public async Task PublicRead_UsesOpenedHandle_WhenPrivatePathIsReplacedDuringCheck()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        var normalPath = Path.Combine(logs, "pim-api-20261202.jsonl");
        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(
            privateDirectory, "pim-api-bootstrap.jsonl");
        var aliasPath = Path.Combine(logs, "pim-api-alias.jsonl");
        var token = new string('U', 43);
        File.WriteAllText(
            normalPath,
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@m\":\"normal\"}\n");
        File.WriteAllText(
            privatePath,
            $"{{\"@t\":\"2026-12-02T00:00:00Z\",\"BootstrapToken\":\"{token}\"}}\n");
        CreateHardLink(aliasPath, privatePath);

        var calls = 0;
        var service = new OpsLogsService(
            logs,
            privatePath,
            stream =>
            {
                calls++;
                var identity = FileObjectIdentityReader.TryGet(stream);
                if (calls == 2)
                {
                    // 候选文件已打开后，把私有路径替换成普通文件。路径判定会
                    // 误以为候选不再是私有文件；已打开句柄仍必须被拒绝。
                    File.Delete(privatePath);
                    CreateHardLink(privatePath, normalPath);
                }
                return identity;
            });

        var tail = await Assert.ThrowsAsync<DomainException>(
            () => service.TailAsync("pim-api-alias.jsonl", 10, null, null));
        Assert.Equal(40401, tail.ErrorCode);
        Assert.Equal(2, calls);

        File.Delete(privatePath);
        File.WriteAllText(
            privatePath,
            $"{{\"@t\":\"2026-12-02T00:00:00Z\",\"BootstrapToken\":\"{token}\"}}\n");
        var files = await service.ListFilesAsync(CancellationToken.None);
        Assert.Contains(files, file => file.Name == "pim-api-20261202.jsonl");
        Assert.DoesNotContain(files, file => file.Name == "pim-api-alias.jsonl");
    }

    [Fact]
    public async Task PrivatePathBecomingDangling_FailsClosed_ForAllReads()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(
            Path.Combine(logs, "pim-api-20261202.jsonl"),
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@m\":\"normal\"}\n");

        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(
            privateDirectory, "pim-api-bootstrap.jsonl");
        File.WriteAllText(privatePath, "{\"BootstrapToken\":\"secret\"}\n");

        var service = new OpsLogsService(logs, privatePath);
        File.Delete(privatePath);
        File.CreateSymbolicLink(
            privatePath, Path.Combine(_root, "missing-target.jsonl"));

        Assert.Empty(await service.ListFilesAsync(CancellationToken.None));

        var tail = await Assert.ThrowsAsync<DomainException>(
            () => service.TailAsync("pim-api-20261202.jsonl", 10, null, null));
        Assert.Equal(40401, tail.ErrorCode);

        var all = await service.QueryAsync(new OpsLogsQuery { Limit = 50 });
        Assert.Empty(all.Lines);
    }

    [Fact]
    public async Task RemovedPrivateFile_HardLinkAlias_RemainsKnownAndRejected()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(
            privateDirectory, "pim-api-bootstrap.jsonl");
        var token = new string('K', 43);
        File.WriteAllText(
            privatePath,
            $"{{\"@t\":\"2026-12-02T00:00:00Z\",\"BootstrapToken\":\"{token}\"}}\n");

        var service = new OpsLogsService(logs, privatePath);
        Assert.Empty(await service.ListFilesAsync(CancellationToken.None));

        var aliasPath = Path.Combine(logs, "pim-api-old-bootstrap.jsonl");
        CreateHardLink(aliasPath, privatePath);
        File.Delete(privatePath);

        var tail = await Assert.ThrowsAsync<DomainException>(
            () => service.TailAsync("pim-api-old-bootstrap.jsonl", 10, null, null));
        Assert.Equal(40401, tail.ErrorCode);

        var query = await Assert.ThrowsAsync<DomainException>(
            () => service.QueryAsync(new OpsLogsQuery
            {
                File = "pim-api-old-bootstrap.jsonl",
                Limit = 10
            }));
        Assert.Equal(40401, query.ErrorCode);
        Assert.DoesNotContain(token, string.Join(
            "\n", (await service.QueryAsync(new OpsLogsQuery { Limit = 50 })).Lines));
    }

    [Fact]
    public async Task IdentityUnavailable_RejectsAllReads_FailClosed()
    {
        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(
            Path.Combine(logs, "pim-api-20261202.jsonl"),
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@m\":\"normal\"}\n");

        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(
            privateDirectory, "pim-api-bootstrap.jsonl");
        File.WriteAllText(privatePath, "{\"BootstrapToken\":\"secret\"}\n");

        var service = new OpsLogsService(
            logs, privatePath, _ => FileIdentityResult.Unavailable);

        Assert.Empty(await service.ListFilesAsync(CancellationToken.None));

        var tail = await Assert.ThrowsAsync<DomainException>(
            () => service.TailAsync("pim-api-20261202.jsonl", 10, null, null));
        Assert.Equal(40401, tail.ErrorCode);

        var all = await service.QueryAsync(new OpsLogsQuery { Limit = 50 });
        Assert.Empty(all.Lines);
    }

    [Fact]
    public async Task PrivateFileAbsent_NormalLogsRemainReadable()
    {
        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(
            Path.Combine(logs, "pim-api-20261202.jsonl"),
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@m\":\"normal\"}\n");

        var service = new OpsLogsService(
            logs,
            Path.Combine(_root, "private", "pim-api-bootstrap.jsonl"));

        var files = await service.ListFilesAsync(CancellationToken.None);
        Assert.Contains(files, file => file.Name == "pim-api-20261202.jsonl");
        var tail = await service.TailAsync(
            "pim-api-20261202.jsonl", 10, null, null);
        Assert.Contains("normal", string.Join("\n", tail.Lines));
    }

    private static void CreateHardLink(string linkPath, string targetPath)
    {
        var startInfo = new ProcessStartInfo("ln")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(targetPath);
        startInfo.ArgumentList.Add(linkPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("ln 启动失败");
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
