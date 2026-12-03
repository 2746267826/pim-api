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

    [Fact]
    public async Task CrossFileCursor_SkipsUnreadableMiddleFile_AndContinuesToEnd()
    {
        if (OperatingSystem.IsWindows())
            return;

        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        var privateDirectory = Path.Combine(_root, "private");
        Directory.CreateDirectory(privateDirectory);
        var privatePath = Path.Combine(
            privateDirectory, "pim-api-bootstrap.jsonl");
        File.WriteAllText(
            privatePath,
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"BootstrapToken\":\"private\"}\n");

        var first = Path.Combine(logs, "pim-api-20261201.jsonl");
        var middle = Path.Combine(logs, "pim-api-20261202.jsonl");
        var last = Path.Combine(logs, "pim-api-20261203.jsonl");
        var empty = Path.Combine(logs, "pim-api-20261204.jsonl");
        var firstRecords = new[]
        {
            "{\"@t\":\"2026-12-01T00:00:00Z\",\"@m\":\"first-0\"}",
            "{\"@t\":\"2026-12-01T00:01:00Z\",\"@m\":\"first-1\"}",
        };
        var lastRecords = new[]
        {
            "{\"@t\":\"2026-12-03T00:00:00Z\",\"@m\":\"last-0\"}",
            "{\"@t\":\"2026-12-03T00:01:00Z\",\"@m\":\"last-1\"}",
        };
        await File.WriteAllLinesAsync(first, firstRecords);
        await File.WriteAllLinesAsync(middle, new[]
        {
            "{\"@t\":\"2026-12-02T00:00:00Z\",\"@m\":\"middle-hidden\"}",
        });
        await File.WriteAllLinesAsync(last, lastRecords);
        await File.WriteAllTextAsync(empty, string.Empty);

        var middleName = Path.GetFileName(middle);
        var service = new OpsLogsService(
            logs,
            privatePath,
            stream => Path.GetFileName(stream.Name) == middleName
                ? FileIdentityResult.Unavailable
                : FileObjectIdentityReader.TryGet(stream));

        var files = await service.ListFilesAsync(CancellationToken.None);
        Assert.Contains(files, file => file.Name == Path.GetFileName(first));
        Assert.Contains(files, file => file.Name == Path.GetFileName(last));
        Assert.DoesNotContain(files, file => file.Name == middleName);

        var collected = new List<string>();
        var page1 = await service.QueryAsync(new OpsLogsQuery { Limit = 2 });
        collected.AddRange(page1.Lines);
        Assert.Equal(firstRecords, page1.Lines);
        Assert.NotNull(page1.NextCursor);
        var (cursorName, cursorOffset) = DecodeCursor(page1.NextCursor!);
        Assert.Equal(Path.GetFileName(last), cursorName);
        Assert.Equal(0, cursorOffset);

        var page2 = await service.QueryAsync(new OpsLogsQuery
        {
            Limit = 2,
            Cursor = page1.NextCursor
        });
        collected.AddRange(page2.Lines);
        Assert.Equal(lastRecords, page2.Lines);
        Assert.Null(page2.NextCursor);

        var text = string.Join("\n", collected);
        Assert.Equal(4, collected.Count);
        Assert.Equal(collected.Count, collected.Distinct().Count());
        Assert.Contains("first-0", text);
        Assert.Contains("last-1", text);
        Assert.DoesNotContain("middle-hidden", text);

        // 页满时也允许首屏跨过不可读中间文件；下一页必须从同一判定过的
        // 健康文件继续，且不重复、不漏行。
        var page3 = await service.QueryAsync(new OpsLogsQuery { Limit = 3 });
        Assert.Equal(new[] { firstRecords[0], firstRecords[1], lastRecords[0] }, page3.Lines);
        Assert.NotNull(page3.NextCursor);
        var page4 = await service.QueryAsync(new OpsLogsQuery
        {
            Limit = 3,
            Cursor = page3.NextCursor
        });
        Assert.Equal(new[] { lastRecords[1] }, page4.Lines);
        Assert.Null(page4.NextCursor);

        // 空文件是合法文件，但不会作为游标锚点，也不会触发 InvalidCursor。
        Assert.NotEqual(Path.GetFileName(empty), DecodeCursor(page1.NextCursor!).FileName);
    }

    [Fact]
    public async Task Cursor_DeletedOrReplacedFile_FailsClosed_WithoutSkipping()
    {
        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        var first = Path.Combine(logs, "pim-api-20261201.jsonl");
        var last = Path.Combine(logs, "pim-api-20261203.jsonl");
        await File.WriteAllLinesAsync(first, new[]
        {
            "{\"@t\":\"2026-12-01T00:00:00Z\",\"@m\":\"first-0\"}",
            "{\"@t\":\"2026-12-01T00:01:00Z\",\"@m\":\"first-1\"}",
        });
        await File.WriteAllLinesAsync(last, new[]
        {
            "{\"@t\":\"2026-12-03T00:00:00Z\",\"@m\":\"last-0\"}",
        });
        var service = new OpsLogsService(logs);

        var page1 = await service.QueryAsync(new OpsLogsQuery { Limit = 1 });
        Assert.Single(page1.Lines);
        Assert.NotNull(page1.NextCursor);

        // 文件在翻页间被删除：游标必须失败，而不是跳到下一份文件。
        File.Delete(first);
        var deleted = await Assert.ThrowsAsync<DomainException>(
            () => service.QueryAsync(new OpsLogsQuery
            {
                Limit = 1,
                Cursor = page1.NextCursor
            }));
        Assert.Equal(40002, deleted.ErrorCode);

        // 文件被替换成不同内容后，旧偏移不再是记录边界：同样失败。
        await File.WriteAllLinesAsync(first, new[]
        {
            "{\"@t\":\"2026-12-01T00:00:00Z\",\"@m\":\"replaced\"}",
        });
        var replaced = await Assert.ThrowsAsync<DomainException>(
            () => service.QueryAsync(new OpsLogsQuery
            {
                Limit = 1,
                Cursor = page1.NextCursor
            }));
        Assert.Equal(40002, replaced.ErrorCode);

        // 篡改成不可读中间文件位置也必须拒绝，不能被“跳过坏文件”逻辑掩盖。
        var tampered = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes(
                Path.GetFileName(last) + ":1"));
        var invalid = await Assert.ThrowsAsync<DomainException>(
            () => service.QueryAsync(new OpsLogsQuery
            {
                Limit = 1,
                Cursor = tampered
            }));
        Assert.Equal(40002, invalid.ErrorCode);
    }

    [Fact]
    public async Task Cursor_SameNameReplacement_WithStillValidOffset_IsRejected()
    {
        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        var path = Path.Combine(logs, "pim-api-20261201.jsonl");
        await File.WriteAllLinesAsync(path, new[]
        {
            "{\"@t\":\"2026-12-01T00:00:00Z\",\"@m\":\"old-0\"}",
            "{\"@t\":\"2026-12-01T00:01:00Z\",\"@m\":\"old-1\"}",
        });

        FileObjectIdentity before;
        using (var stream = File.OpenRead(path))
        {
            var identity = FileObjectIdentityReader.TryGet(stream);
            Assert.True(identity.Available);
            before = identity.Identity;
        }

        var service = new OpsLogsService(logs);
        var page1 = await service.QueryAsync(new OpsLogsQuery
        {
            File = Path.GetFileName(path),
            Limit = 1
        });
        Assert.Single(page1.Lines);
        Assert.Contains("old-0", page1.Lines[0]);
        Assert.NotNull(page1.NextCursor);
        var (cursorName, cursorOffset) = DecodeCursor(page1.NextCursor!);
        Assert.Equal(Path.GetFileName(path), cursorName);
        Assert.True(cursorOffset > 0);

        // 同名换代：写入新对象后 rename 覆盖，旧 inode 被替换。
        // 新文件第一条记录与旧记录等长，旧偏移仍是合法记录边界，
        // 只有文件对象身份能识别换代，必须按 InvalidCursor 拒绝。
        var replacement = path + ".tmp";
        await File.WriteAllLinesAsync(replacement, new[]
        {
            "{\"@t\":\"2026-12-01T00:00:00Z\",\"@m\":\"new-0\"}",
            "{\"@t\":\"2026-12-01T00:01:00Z\",\"@m\":\"new-1\"}",
            "{\"@t\":\"2026-12-01T00:02:00Z\",\"@m\":\"new-2\"}",
        });
        File.Move(replacement, path, overwrite: true);

        FileObjectIdentity after;
        using (var stream = File.OpenRead(path))
        {
            var identity = FileObjectIdentityReader.TryGet(stream);
            Assert.True(identity.Available);
            after = identity.Identity;
        }
        Assert.NotEqual(before, after);

        var bytes = await File.ReadAllBytesAsync(path);
        Assert.InRange(cursorOffset, 1, bytes.Length);
        Assert.Equal((byte)'\n', bytes[cursorOffset - 1]);

        var ex = await Assert.ThrowsAsync<DomainException>(
            () => service.QueryAsync(new OpsLogsQuery
            {
                File = Path.GetFileName(path),
                Limit = 1,
                Cursor = page1.NextCursor
            }));
        Assert.Equal(40002, ex.ErrorCode);

        // 篡改游标内的对象身份同样必须拒绝，不能只校验文件名与偏移。
        var decoded = System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(page1.NextCursor!));
        var parts = decoded.Split(':');
        Assert.Equal(6, parts.Length);
        var forged = string.Join(
            ':', "v2", parts[1], parts[2],
            (ulong.Parse(parts[3]) + 1).ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            parts[4], parts[5]);
        var forgedCursor = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes(forged));
        var forgedEx = await Assert.ThrowsAsync<DomainException>(
            () => service.QueryAsync(new OpsLogsQuery
            {
                File = Path.GetFileName(path),
                Limit = 1,
                Cursor = forgedCursor
            }));
        Assert.Equal(40002, forgedEx.ErrorCode);
    }

    [Fact]
    public async Task Query_AppendAfterLengthSample_NextPageAcceptsIssuedCursor()
    {
        var logs = Path.Combine(_root, "logs-append");
        Directory.CreateDirectory(logs);
        var path = Path.Combine(logs, "pim-api-20261204.jsonl");

        static string Line(int index)
            => $"{{\"@t\":\"2026-12-04T00:00:{index:00}Z\",\"@m\":\"append-{index}\"}}";

        var initial = Enumerable.Range(0, 3).Select(Line).ToArray();
        var appendedDuringRead = Enumerable.Range(3, 5).Select(Line).ToArray();
        var appendedBetweenPages = Enumerable.Range(8, 2).Select(Line).ToArray();
        await File.WriteAllLinesAsync(path, initial);

        var service = new OpsLogsService(logs);
        var appended = false;
        service.OnQueryLengthSampledAsync = async _ =>
        {
            if (appended) return;
            appended = true;
            // 长度取样之后、页读取期间同一文件对象继续追加多页记录。
            await File.AppendAllLinesAsync(path, appendedDuringRead);
        };

        // Limit 必须大于取样时的记录数，让第一页读到取样后追加的记录，
        // 从而在旧实现上产生 NextOffset > Length 的自拒绝游标。
        var page1 = await service.QueryAsync(new OpsLogsQuery { Limit = 5 });
        var expectedPage1 = initial.Concat(appendedDuringRead).Take(5).ToArray();
        Assert.Equal(expectedPage1, page1.Lines);
        Assert.NotNull(page1.NextCursor);

        service.OnQueryLengthSampledAsync = null;
        await File.AppendAllLinesAsync(path, appendedBetweenPages);

        // 服务自己签发的游标必须由下一页接受；追加记录完整且不重复。
        var page2 = await service.QueryAsync(new OpsLogsQuery
        {
            Limit = 50,
            Cursor = page1.NextCursor
        });
        var collected = page1.Lines.Concat(page2.Lines).ToList();
        Assert.Equal(initial.Concat(appendedDuringRead).Concat(appendedBetweenPages), collected);
        Assert.Equal(collected.Count, collected.Distinct().Count());
        Assert.Null(page2.NextCursor);
    }

    private static (string FileName, long Offset) DecodeCursor(string cursor)
    {
        var decoded = System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(cursor));
        var parts = decoded.Split(':');
        Assert.Equal(6, parts.Length);
        Assert.Equal("v2", parts[0]);
        return (
            parts[1],
            long.Parse(
                parts[2],
                System.Globalization.CultureInfo.InvariantCulture));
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
