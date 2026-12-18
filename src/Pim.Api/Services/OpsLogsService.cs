using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Pim.Api.Infrastructure;
using Pim.Core.Exceptions;

namespace Pim.Api.Services;

public record LogFileInfo(string Name, long Size, DateTimeOffset Mtime, int? RowsEstimate);
public record OpsLogsQuery
{
    public string? File { get; set; }
    public int Limit { get; set; } = 50;
    public string? Level { get; set; }
    public string? Keyword { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Cursor { get; set; }
}
public record OpsLogsResult(IReadOnlyList<string> Lines, bool Truncated, string? NextCursor = null);

public sealed class OpsLogsService
{
    private readonly string _logDir;
    private readonly string? _privateBootstrapFilePath;
    private readonly string? _privateBootstrapRealPath;
    private readonly string? _privateBootstrapDirectoryRealPath;
    private readonly Func<FileStream, FileIdentityResult> _readFileIdentity;
    private readonly object _privateIdentityLock = new();
    private readonly HashSet<FileObjectIdentity> _knownPrivateIdentities = new();
    private static readonly Regex FileNameRegex = new(@"^[a-zA-Z0-9_.-]+\.jsonl$", RegexOptions.Compiled);
    private static readonly Regex BootstrapTokenJsonRegex = new(
        "\"BootstrapToken\"\\s*:\\s*\"[^\"]*\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex BootstrapTokenTextRegex = new(
        @"PIM_BOOTSTRAP_TOKEN=[A-Za-z0-9_-]{20,128}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private const string BootstrapTokenMarker = "[REDACTED_BOOTSTRAP_TOKEN]";
    private const int MaxLimit = 500;
    private const long MaxBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 测试屏障：在读取一页前完成长度取样后触发，用于确定性复现
    /// 「取样后同一文件对象继续追加」的游标场景；生产路径保持为 null。
    /// </summary>
    internal Func<long, Task>? OnQueryLengthSampledAsync { get; set; }

    public OpsLogsService(IConfiguration cfg) : this(LoggingConfig.ResolveLogDirectory(
        cfg["Logging:LogDir"]
        ?? Environment.GetEnvironmentVariable(LoggingConfig.LogDirectoryEnvironmentVariable)),
        LoggingConfig.ResolveBootstrapLogFilePath(
            cfg["Logging:BootstrapLogPath"]
            ?? Environment.GetEnvironmentVariable(LoggingConfig.BootstrapLogPathEnvironmentVariable),
            useDefaultWhenUnset: false),
        FileObjectIdentityReader.TryGet) { }
    public OpsLogsService(string dir) : this(dir, null) { }
    public OpsLogsService(string dir, string? privateBootstrapLogPath)
        : this(dir, privateBootstrapLogPath, FileObjectIdentityReader.TryGet) { }
    internal OpsLogsService(
        string dir,
        string? privateBootstrapLogPath,
        Func<FileStream, FileIdentityResult> readFileIdentity)
    {
        _logDir = dir;
        _readFileIdentity = readFileIdentity
            ?? throw new ArgumentNullException(nameof(readFileIdentity));
        if (string.IsNullOrWhiteSpace(privateBootstrapLogPath))
            return;

        _privateBootstrapFilePath = Path.GetFullPath(privateBootstrapLogPath.Trim());
        if (LoggingConfig.TryResolveRealPath(_privateBootstrapFilePath, out var realPath))
            _privateBootstrapRealPath = realPath;
        var privateDirectory = Path.GetDirectoryName(_privateBootstrapFilePath);
        if (privateDirectory is not null
            && LoggingConfig.TryResolveRealPath(privateDirectory, out var realDirectory))
        {
            _privateBootstrapDirectoryRealPath = realDirectory;
        }
    }

    /// <summary>
    /// 私有启动日志不是 OpsLogs 的可读输入。路径可能经符号链接/目录联接别名进入
    /// 日志目录，所以比较真实路径、真实父目录与文件名，而不是只看原始字符串。
    /// </summary>
    private bool IsPrivateBootstrapFile(string candidatePath)
    {
        if (_privateBootstrapFilePath is null)
            return false;

        var fullPath = Path.GetFullPath(candidatePath);
        if (string.Equals(
            fullPath, _privateBootstrapFilePath, LoggingConfig.PathComparison))
        {
            return true;
        }

        // 每次请求都重新解析配置路径：若启动后目录/链接被替换，仍能按当前
        // 真实边界排除私有文件，而不是只依赖构造时缓存的路径。
        if (LoggingConfig.TryResolveRealPath(fullPath, out var currentRealPath)
            && LoggingConfig.TryResolveRealPath(
                _privateBootstrapFilePath, out var currentPrivatePath)
            && string.Equals(
                currentRealPath, currentPrivatePath, LoggingConfig.PathComparison))
        {
            return true;
        }

        if (LoggingConfig.TryResolveRealPath(fullPath, out var realPath)
            && _privateBootstrapRealPath is not null
            && string.Equals(
                realPath, _privateBootstrapRealPath, LoggingConfig.PathComparison))
        {
            return true;
        }

        var candidateDirectory = Path.GetDirectoryName(fullPath);
        return candidateDirectory is not null
            && _privateBootstrapDirectoryRealPath is not null
            && string.Equals(
                Path.GetFileName(fullPath),
                Path.GetFileName(_privateBootstrapFilePath),
                LoggingConfig.PathComparison)
            && LoggingConfig.TryResolveRealPath(
                candidateDirectory, out var candidateRealDirectory)
            && string.Equals(
                candidateRealDirectory,
                _privateBootstrapDirectoryRealPath,
                LoggingConfig.PathComparison);
    }

    private enum PrivateFileState
    {
        NotConfigured,
        Absent,
        Available,
        Unavailable
    }

    private readonly record struct PrivateFileSnapshot(
        PrivateFileState State, FileObjectIdentity Identity);

    /// <summary>
    /// 每次请求重新读取私有启动日志的文件对象身份。配置了路径但无法确认身份
    /// （权限、悬空、statx 失败等）时返回 <see cref="PrivateFileState.Unavailable"/>，
    /// 调用方必须拒绝读取，不能把“无法判断”当成“不是私有文件”。
    /// </summary>
    private PrivateFileSnapshot ReadPrivateFileIdentity()
    {
        if (_privateBootstrapFilePath is null)
            return new(PrivateFileState.NotConfigured, default);

        // 配置路径若因运行期链接被替换/删除而无法解析，不能退化成“文件不存在”；
        // 旧路径可能仍以硬链接或目录别名留在 OpsLogs 目录里，必须 fail-closed。
        if (!LoggingConfig.TryResolveRealPath(_privateBootstrapFilePath, out _))
            return new(PrivateFileState.Unavailable, default);

        try
        {
            var attributes = File.GetAttributes(_privateBootstrapFilePath);
            if ((attributes & FileAttributes.Directory) != 0)
                return new(PrivateFileState.Unavailable, default);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                var target = new FileInfo(_privateBootstrapFilePath)
                    .ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || !target.Exists || Directory.Exists(target.FullName))
                    return new(PrivateFileState.Unavailable, default);
            }
        }
        catch (FileNotFoundException)
        {
            return new(PrivateFileState.Absent, default);
        }
        catch (DirectoryNotFoundException)
        {
            return new(PrivateFileState.Absent, default);
        }
        catch
        {
            return new(PrivateFileState.Unavailable, default);
        }

        try
        {
            using var privateStream = OpenRead(_privateBootstrapFilePath);
            var result = _readFileIdentity(privateStream);
            if (!result.Available)
                return new(PrivateFileState.Unavailable, default);
            lock (_privateIdentityLock)
            {
                // 轮换后旧对象可能仍以硬链接/别名留在日志目录；记住本轮已见到的
                // 私有身份，主路径消失时也不能重新放行该对象。
                _knownPrivateIdentities.Add(result.Identity);
            }
            return new(PrivateFileState.Available, result.Identity);
        }
        catch (FileNotFoundException)
        {
            return new(PrivateFileState.Absent, default);
        }
        catch (DirectoryNotFoundException)
        {
            return new(PrivateFileState.Absent, default);
        }
        catch
        {
            return new(PrivateFileState.Unavailable, default);
        }
    }

    private static FileStream OpenRead(string path)
        => new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1,
            FileOptions.None);

    /// <summary>
    /// 读取边界必须落在已经打开的句柄上：路径校验只能作为预过滤，
    /// 真正决定能否读取的是打开对象的设备/文件 ID 与私有启动日志是否同一对象。
    /// 身份不可读、私有身份不可确认、或候选对象就是私有文件时一律返回 false。
    /// </summary>
    internal bool IsReadableLogStream(FileStream stream)
    {
        if (stream is null || !stream.CanRead || !stream.CanSeek)
            return false;

        var before = ReadPrivateFileIdentity();
        if (before.State == PrivateFileState.Unavailable)
            return false;
        if (before.State == PrivateFileState.NotConfigured)
            return true;

        var candidate = _readFileIdentity(stream);
        if (!candidate.Available)
            return false;
        lock (_privateIdentityLock)
        {
            if (_knownPrivateIdentities.Contains(candidate.Identity))
                return false;
        }
        if (before.State == PrivateFileState.Available
            && candidate.Identity.Equals(before.Identity))
        {
            return false;
        }

        // 打开前私有文件尚不存在、打开后才出现（或刚轮换）的窗口：再读一次。
        var after = ReadPrivateFileIdentity();
        if (after.State == PrivateFileState.Unavailable)
            return false;
        if (after.State == PrivateFileState.Available
            && candidate.Identity.Equals(after.Identity))
        {
            return false;
        }
        lock (_privateIdentityLock)
        {
            if (_knownPrivateIdentities.Contains(candidate.Identity))
                return false;
        }

        return true;
    }

    private bool TryOpenVerified(string path, out FileStream? stream)
    {
        stream = null;
        if (IsPrivateBootstrapFile(path))
            return false;

        FileStream candidate;
        try
        {
            candidate = OpenRead(path);
        }
        catch
        {
            return false;
        }

        if (!IsReadableLogStream(candidate))
        {
            candidate.Dispose();
            return false;
        }

        stream = candidate;
        return true;
    }

    public Task<IReadOnlyList<LogFileInfo>> ListFilesAsync(CancellationToken ct)
    {
        if (ReadPrivateFileIdentity().State == PrivateFileState.Unavailable)
            return Task.FromResult<IReadOnlyList<LogFileInfo>>(Array.Empty<LogFileInfo>());
        if (!Directory.Exists(_logDir))
            return Task.FromResult<IReadOnlyList<LogFileInfo>>(Array.Empty<LogFileInfo>());

        var files = new List<LogFileInfo>();
        foreach (var path in Directory.GetFiles(_logDir, "*.jsonl"))
        {
            ct.ThrowIfCancellationRequested();
            FileStream? stream = null;
            try
            {
                if (!TryOpenVerified(path, out stream) || stream is null)
                    continue;
                var info = new FileInfo(path);
                files.Add(new LogFileInfo(
                    info.Name, stream.Length, info.LastWriteTimeUtc, null));
            }
            catch
            {
                // 单个文件身份/元数据读取失败时从列表剔除（fail-closed）。
            }
            finally
            {
                stream?.Dispose();
            }
        }

        return Task.FromResult<IReadOnlyList<LogFileInfo>>(
            files.OrderByDescending(f => f.Mtime).ToList());
    }

    public async Task<OpsLogsResult> TailAsync(string file, int lines, string? level, string? keyword, CancellationToken ct = default)
    {
        if (!FileNameRegex.IsMatch(file)) throw new DomainException(40002, "InvalidFileName");
        if (lines < 1 || lines > MaxLimit) throw new DomainException(40003, "Limit must be 1-500");
        var path = Path.Combine(_logDir, file);
        if (IsPrivateBootstrapFile(path)) throw new DomainException(40401, "LogFileNotFound");
        if (!TryOpenVerified(path, out var fs) || fs is null)
            throw new DomainException(40401, "LogFileNotFound");
        using (fs)
        {
            return await ReadTailAsync(fs, lines, level, keyword, ct);
        }
    }

    public async Task<OpsLogsResult> QueryAsync(OpsLogsQuery q, CancellationToken ct = default)
    {
        if (q.Limit < 1 || q.Limit > MaxLimit) throw new DomainException(40003, "Limit must be 1-500");
        if (q.File != null && !FileNameRegex.IsMatch(q.File)) throw new DomainException(40002, "InvalidFileName");

        DateTimeOffset? from = null, to = null;
        if (!string.IsNullOrWhiteSpace(q.From))
        {
            if (!DateTimeOffset.TryParse(q.From, out var f)) throw new DomainException(40002, "InvalidFrom");
            from = f;
        }
        if (!string.IsNullOrWhiteSpace(q.To))
        {
            if (!DateTimeOffset.TryParse(q.To, out var t)) throw new DomainException(40002, "InvalidTo");
            to = t;
        }

        QueryCursor? cursor = null;
        if (!string.IsNullOrWhiteSpace(q.Cursor))
            cursor = DecodeCursor(q.Cursor);

        List<string> filesToScan;
        if (q.File != null)
        {
            var p = Path.Combine(_logDir, q.File);
            if (IsPrivateBootstrapFile(p)) throw new DomainException(40401, "LogFileNotFound");
            if (!TryOpenVerified(p, out var explicitStream) || explicitStream is null)
                throw new DomainException(40401, "LogFileNotFound");
            explicitStream.Dispose();
            filesToScan = new() { p };
            if (cursor != null
                && !string.Equals(cursor.Value.FileName, q.File, StringComparison.Ordinal))
                throw new DomainException(40002, "InvalidCursor");
        }
        else
        {
            if (!Directory.Exists(_logDir)) return new OpsLogsResult(Array.Empty<string>(), false, null);
            var all = Directory.GetFiles(_logDir, "*.jsonl")
                .Where(f => !IsPrivateBootstrapFile(f))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
            filesToScan = all;
            if (cursor != null)
            {
                var idx = filesToScan.FindIndex(
                    f => Path.GetFileName(f) == cursor.Value.FileName);
                if (idx < 0) throw new DomainException(40002, "InvalidCursor");
                filesToScan = filesToScan.Skip(idx).ToList();
            }
        }

        // 续读必须锚定签发时实际打开的文件对象。只比较文件名和偏移会让
        // “同名换代且偏移仍合法”的新文件被当成旧文件继续读取。
        FileStream? cursorStream = null;
        try
        {
            if (cursor != null)
            {
                var cursorPath = Path.Combine(_logDir, cursor.Value.FileName);
                if (IsPrivateBootstrapFile(cursorPath)) throw new DomainException(40401, "LogFileNotFound");
                if (!TryOpenVerified(cursorPath, out cursorStream) || cursorStream is null)
                    throw new DomainException(40002, "InvalidCursor");
                // 身份、长度和记录边界都在同一个已打开句柄上核对；任何一项
                // 不成立都按失效游标拒绝，不能改用路径或偏移重新定位。
                var opened = _readFileIdentity(cursorStream);
                if (!opened.Available || !opened.Identity.Equals(cursor.Value.Identity))
                    throw new DomainException(40002, "InvalidCursor");
                if (cursorStream.Length < cursor.Value.Length)
                    throw new DomainException(40002, "InvalidCursor");
                await EnsureRecordBoundaryAsync(cursorStream, cursor.Value.Offset, ct);
            }

            var sw = Stopwatch.StartNew();
            long bytes = 0;
            var collected = new List<string>();
            string? nextCursor = null;
            bool truncated = false;

            foreach (var filePath in filesToScan)
            {
                if (collected.Count >= q.Limit) break;
                if (sw.Elapsed > MaxDuration) { truncated = true; break; }
                var fileName = Path.GetFileName(filePath);
                long startOffset = 0;
                FileStream? openedStream = null;
                if (cursor != null && fileName == cursor.Value.FileName)
                {
                    // 直接复用已经通过身份/长度/边界核对的句柄，避免再次
                    // 打开时被同名新对象顶替（TOCTOU）。
                    openedStream = cursorStream;
                    startOffset = cursor.Value.Offset;
                }
                var read = await ReadQueryFileAsync(
                    filePath, openedStream, startOffset, q, from, to,
                    collected.Count, sw, bytes, ct);
                if (!read.Opened)
                {
                    if (openedStream is not null)
                    {
                        // 游标文件在核对之后仍无法读取：按失效游标关闭。
                        throw new DomainException(40002, "InvalidCursor");
                    }
                    cursor = null;
                    continue;
                }
                bytes = read.NewBytes;
                foreach (var l in read.Lines)
                {
                    if (collected.Count >= q.Limit) break;
                    collected.Add(l);
                }
                cursor = null;
                if (read.Truncated)
                {
                    truncated = true;
                    nextCursor = EncodeCursor(
                        fileName, read.NextOffset, read.Identity, read.Length);
                    break;
                }
                if (collected.Count >= q.Limit)
                {
                    if (read.HasPendingMatch)
                    {
                        nextCursor = EncodeCursor(
                            fileName, read.NextOffset, read.Identity, read.Length);
                    }
                    else
                    {
                        var idx = filesToScan.IndexOf(filePath);
                        if (idx >= 0)
                        {
                            // 游标只能指向已经通过同一打开/身份/可读性判定的文件。
                            // 预筛路径列表中的下一项可能不可读，不能直接拿来签发游标。
                            var next = await FindNextReadableQueryFileAsync(
                                filesToScan, idx, q, from, to, ct);
                            if (next is { } target)
                            {
                                nextCursor = EncodeCursor(
                                    target.FileName, target.Offset,
                                    target.Identity, target.Length);
                            }
                        }
                    }
                    break;
                }
                if (sw.Elapsed > MaxDuration)
                {
                    truncated = true;
                    nextCursor = EncodeCursor(
                        fileName, read.NextOffset, read.Identity, read.Length);
                    break;
                }
                if (bytes >= MaxBytes)
                {
                    truncated = true;
                    nextCursor = EncodeCursor(
                        fileName, read.NextOffset, read.Identity, read.Length);
                    break;
                }
            }

            return new OpsLogsResult(collected, truncated, nextCursor);
        }
        finally
        {
            cursorStream?.Dispose();
        }
    }

    private async Task<QueryFileRead> ReadQueryFileAsync(
        string path, FileStream? openedStream, long startOffset,
        OpsLogsQuery q, DateTimeOffset? from, DateTimeOffset? to,
        int alreadyCollected, Stopwatch sw, long bytes, CancellationToken ct)
    {
        var result = new List<string>();
        bool truncated = false;
        long nextOffset;
        FileStream? fs = openedStream;
        if (fs is null)
        {
            if (!TryOpenVerified(path, out fs) || fs is null)
                return new QueryFileRead(false, result, truncated, startOffset, bytes,
                    false, default, 0);
        }
        using var owned = openedStream is null ? fs : null;
        var identity = _readFileIdentity(fs);
        if (!identity.Available)
            return new QueryFileRead(false, result, truncated, startOffset, bytes,
                false, default, 0);
        long openedLength = fs.Length;
        if (OnQueryLengthSampledAsync is { } onLengthSampled)
            await onLengthSampled(openedLength);
        if (startOffset < 0 || startOffset > fs.Length)
            throw new DomainException(40002, "InvalidCursor");
        await EnsureRecordBoundaryAsync(fs, startOffset, ct);
        fs.Seek(startOffset, SeekOrigin.Begin);

        long currentOffset = startOffset;
        nextOffset = startOffset;
        bool hasPendingMatch = false;

        // 逐字节读完整 JSONL 记录（以 \n 结束）；EOF 处没有 \n 的尾部视为
        // 写日志过程中的半条记录，不匹配、不输出，也不作为游标边界。
        var buffer = new byte[8192];
        int bufLen = 0, bufPos = 0;
        var lineBytes = new List<byte>(1024);
        long lastLineBytes = 0;

        async Task<string?> ReadCompleteLineAsync()
        {
            lineBytes.Clear();
            long consumed = 0;
            while (true)
            {
                if (bufPos >= bufLen)
                {
                    bufLen = await fs.ReadAsync(buffer, 0, buffer.Length, ct);
                    bufPos = 0;
                    if (bufLen == 0)
                        return null;
                }
                byte b = buffer[bufPos++];
                consumed++;
                if (b == (byte)'\n')
                    break;
                lineBytes.Add(b);
            }
            if (lineBytes.Count > 0 && lineBytes[lineBytes.Count - 1] == (byte)'\r')
                lineBytes.RemoveAt(lineBytes.Count - 1);
            lastLineBytes = consumed;
            return Encoding.UTF8.GetString(lineBytes.ToArray());
        }

        string? rawLine;
        while ((rawLine = await ReadCompleteLineAsync()) != null)
        {
            ct.ThrowIfCancellationRequested();
            if (sw.Elapsed > MaxDuration) { truncated = true; nextOffset = currentOffset; break; }

            long lineStartOffset = currentOffset;
            long rawBytes = lastLineBytes;
            var line = RedactBootstrapToken(rawLine);
            if (!MatchesFilters(line, q.Level, q.Keyword, from, to))
            {
                currentOffset += rawBytes;
                nextOffset = currentOffset;
                continue;
            }

            // 预算按脱敏后的输出字节计算，避免脱敏变短/变长影响分页边界。
            var outBytes = Encoding.UTF8.GetByteCount(line) + 1;
            if (bytes + outBytes > MaxBytes) { truncated = true; nextOffset = lineStartOffset; break; }
            if (result.Count + alreadyCollected >= q.Limit)
            {
                // 当前这条匹配记录尚未输出，游标必须停在这里。
                truncated = false;
                hasPendingMatch = true;
                nextOffset = lineStartOffset;
                break;
            }

            result.Add(line);
            bytes += outBytes;
            currentOffset += rawBytes;
            nextOffset = currentOffset;

            if (bytes >= MaxBytes) { truncated = true; break; }
            if (sw.Elapsed > MaxDuration) { truncated = true; break; }
        }

        // 签发游标的长度必须覆盖 NextOffset：长度取样之后同一文件对象还可能
        // 继续追加，读取循环会读到实际 EOF。若继续沿用取样时的旧长度，
        // DecodeCursor 的 length < offset 校验会拒绝服务自己刚签发的游标。
        var issuedLength = Math.Max(openedLength, nextOffset);
        return new QueryFileRead(
            true, result, truncated, nextOffset, bytes, hasPendingMatch,
            identity.Identity, issuedLength);
    }

    private readonly record struct QueryFileRead(
        bool Opened,
        List<string> Lines,
        bool Truncated,
        long NextOffset,
        long NewBytes,
        bool HasPendingMatch,
        FileObjectIdentity Identity,
        long Length);

    private readonly record struct QueryCursor(
        string FileName, long Offset, FileObjectIdentity Identity, long Length);

    /// <summary>
    /// 按文件名顺序寻找下一份已经过真实打开、对象身份和可读性判定、
    /// 且仍能匹配出记录的文件。只有这样的文件才能作为跨文件游标锚点。
    /// 不可读、身份不可确认或被替换的候选直接跳过。
    /// </summary>
    private async Task<(string FileName, long Offset, FileObjectIdentity Identity, long Length)?>
        FindNextReadableQueryFileAsync(
        List<string> files,
        int currentIndex,
        OpsLogsQuery q,
        DateTimeOffset? from,
        DateTimeOffset? to,
        CancellationToken ct)
    {
        for (var index = currentIndex + 1; index < files.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryOpenVerified(files[index], out var fs) || fs is null)
                continue;
            using (fs)
            {
                if (await HasMatchingLinesAsync(fs, 0, q, from, to, ct))
                {
                    var identity = _readFileIdentity(fs);
                    if (!identity.Available)
                        continue;
                    return (Path.GetFileName(files[index]), 0,
                        identity.Identity, fs.Length);
                }
            }
        }
        return null;
    }

    private static async Task<bool> HasMatchingLinesAsync(
        FileStream fs,
        long offset,
        OpsLogsQuery q,
        DateTimeOffset? from,
        DateTimeOffset? to,
        CancellationToken ct)
    {
        if (offset < 0 || offset > fs.Length)
            throw new DomainException(40002, "InvalidCursor");
        await EnsureRecordBoundaryAsync(fs, offset, ct);
        fs.Seek(offset, SeekOrigin.Begin);
        await foreach (var rawLine in ReadCompleteLinesAsync(fs, ct))
        {
            var line = RedactBootstrapToken(rawLine);
            if (MatchesFilters(line, q.Level, q.Keyword, from, to)) return true;
        }
        return false;
    }

    private static async Task EnsureRecordBoundaryAsync(
        FileStream fs, long offset, CancellationToken ct)
    {
        if (offset < 0 || offset > fs.Length)
            throw new DomainException(40002, "InvalidCursor");
        if (offset == 0) return;

        var probe = new byte[1];
        if (offset == fs.Length)
        {
            // EOF 只有在最后一条记录以 \n 结束时才是合法边界；
            // 否则说明尾部还有半条 JSONL 记录。
            fs.Seek(fs.Length - 1, SeekOrigin.Begin);
            var read = await fs.ReadAsync(probe.AsMemory(0, 1), ct);
            if (read != 1 || probe[0] != (byte)'\n')
                throw new DomainException(40002, "InvalidCursor");
            return;
        }

        fs.Seek(offset - 1, SeekOrigin.Begin);
        var prev = await fs.ReadAsync(probe.AsMemory(0, 1), ct);
        if (prev != 1 || probe[0] != (byte)'\n')
            throw new DomainException(40002, "InvalidCursor");
    }

    /// <summary>
    /// 只产出以 \n 结束的完整记录；EOF 处没有换行的尾部半条记录直接丢弃。
    /// </summary>
    private static async IAsyncEnumerable<string> ReadCompleteLinesAsync(
        FileStream fs, [EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new byte[8192];
        int bufLen = 0, bufPos = 0;
        var lineBytes = new List<byte>(1024);
        while (true)
        {
            lineBytes.Clear();
            while (true)
            {
                if (bufPos >= bufLen)
                {
                    bufLen = await fs.ReadAsync(buffer, 0, buffer.Length, ct);
                    bufPos = 0;
                    if (bufLen == 0)
                        yield break;
                }
                byte b = buffer[bufPos++];
                if (b == (byte)'\n') break;
                lineBytes.Add(b);
            }
            if (lineBytes.Count > 0 && lineBytes[lineBytes.Count - 1] == (byte)'\r')
                lineBytes.RemoveAt(lineBytes.Count - 1);
            yield return Encoding.UTF8.GetString(lineBytes.ToArray());
        }
    }

    /// <summary>
    /// 游标绑定签发时实际打开的流：文件名、偏移、设备/文件 ID 与长度。
    /// 旧的无身份游标一律按非法游标拒绝，不能退化成路径+偏移。
    /// </summary>
    private static string EncodeCursor(
        string file, long offset, FileObjectIdentity identity, long length)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Format(
            CultureInfo.InvariantCulture,
            "v2:{0}:{1}:{2}:{3}:{4}",
            file, offset, identity.Device, identity.FileId, length)));

    private static QueryCursor DecodeCursor(string encoded)
    {
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            var parts = decoded.Split(':');
            if (parts.Length != 6 || parts[0] != "v2")
                throw new DomainException(40002, "InvalidCursor");
            if (!FileNameRegex.IsMatch(parts[1]))
                throw new DomainException(40002, "InvalidCursor");
            if (!long.TryParse(parts[2], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var offset)
                || offset < 0)
                throw new DomainException(40002, "InvalidCursor");
            if (!ulong.TryParse(parts[3], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var device))
                throw new DomainException(40002, "InvalidCursor");
            if (!ulong.TryParse(parts[4], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var fileId))
                throw new DomainException(40002, "InvalidCursor");
            if (!long.TryParse(parts[5], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var length)
                || length < offset)
                throw new DomainException(40002, "InvalidCursor");
            return new QueryCursor(
                parts[1], offset, new FileObjectIdentity(device, fileId), length);
        }
        catch (DomainException) { throw; }
        catch { throw new DomainException(40002, "InvalidCursor"); }
    }

    private async Task<OpsLogsResult> ReadTailAsync(FileStream fs, int lines, string? level, string? keyword, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var queue = new Queue<string>(lines);
        bool timedOut = false;
        await foreach (var rawLine in ReadCompleteLinesAsync(fs, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (sw.Elapsed > MaxDuration) { timedOut = true; break; }
            // 匹配与输出都使用脱敏后的文本；原始记录只在本方法内短暂存在。
            var line = RedactBootstrapToken(rawLine);
            if (!MatchesFilters(line, level, keyword, null, null)) continue;
            if (queue.Count == lines) queue.Dequeue();
            queue.Enqueue(line);
        }

        var tail = queue.ToList();
        var output = new List<string>();
        bool truncated = timedOut;
        long outBytes = 0;
        foreach (var l in tail)
        {
            if (sw.Elapsed > MaxDuration) { truncated = true; break; }
            var lb = Encoding.UTF8.GetByteCount(l) + 1;
            if (outBytes + lb > MaxBytes) { truncated = true; break; }
            output.Add(l);
            outBytes += lb;
        }
        if (sw.Elapsed > MaxDuration) truncated = true;
        return new OpsLogsResult(output, truncated);
    }

    /// <summary>
    /// 启动令牌已改由独立私有启动日志承载，正常 OpsLogs 文件 sink 不再写入明文；
    /// 这里保留输出边界脱敏，作为历史文件/轮换残留的纵深防护。
    /// 匹配和输出都必须使用本方法返回的脱敏文本。
    /// </summary>
    private static string RedactBootstrapToken(string line)
    {
        if (!line.Contains("BootstrapToken", StringComparison.OrdinalIgnoreCase)
            && !line.Contains("PIM_BOOTSTRAP_TOKEN", StringComparison.Ordinal))
        {
            return line;
        }

        var redacted = BootstrapTokenJsonRegex.Replace(
            line, $"\"BootstrapToken\":\"{BootstrapTokenMarker}\"");
        return BootstrapTokenTextRegex.Replace(
            redacted, $"PIM_BOOTSTRAP_TOKEN={BootstrapTokenMarker}");
    }

    private static bool MatchesFilters(string line, string? level, string? keyword, DateTimeOffset? from, DateTimeOffset? to)
    {
        if (!string.IsNullOrWhiteSpace(level))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("@l", out var lv))
                {
                    var lvStr = lv.GetString();
                    if (!string.Equals(lvStr, level, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                else return false;
            }
            catch { return false; }
        }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            if (!line.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (from != null || to != null)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("@t", out var tp))
                {
                    var ts = tp.GetString();
                    if (ts != null && DateTimeOffset.TryParse(ts, out var dto))
                    {
                        if (from != null && dto < from) return false;
                        if (to != null && dto > to) return false;
                    }
                    else return false;
                }
                else return false;
            }
            catch { return false; }
        }
        return true;
    }
}
