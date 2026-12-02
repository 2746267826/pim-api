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

    public OpsLogsService(IConfiguration cfg) : this(LoggingConfig.ResolveLogDirectory(
        cfg["Logging:LogDir"]
        ?? Environment.GetEnvironmentVariable(LoggingConfig.LogDirectoryEnvironmentVariable)),
        LoggingConfig.ResolveBootstrapLogFilePath(
            cfg["Logging:BootstrapLogPath"]
            ?? Environment.GetEnvironmentVariable(LoggingConfig.BootstrapLogPathEnvironmentVariable),
            useDefaultWhenUnset: false)) { }
    public OpsLogsService(string dir) : this(dir, null) { }
    public OpsLogsService(string dir, string? privateBootstrapLogPath)
    {
        _logDir = dir;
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

    public Task<IReadOnlyList<LogFileInfo>> ListFilesAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_logDir))
            return Task.FromResult<IReadOnlyList<LogFileInfo>>(Array.Empty<LogFileInfo>());
        var files = Directory.GetFiles(_logDir, "*.jsonl")
            .Where(f => !IsPrivateBootstrapFile(f))
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new LogFileInfo(f.Name, f.Length, f.LastWriteTimeUtc, null))
            .ToList();
        return Task.FromResult<IReadOnlyList<LogFileInfo>>(files);
    }

    public async Task<OpsLogsResult> TailAsync(string file, int lines, string? level, string? keyword, CancellationToken ct = default)
    {
        if (!FileNameRegex.IsMatch(file)) throw new DomainException(40002, "InvalidFileName");
        if (lines < 1 || lines > MaxLimit) throw new DomainException(40003, "Limit must be 1-500");
        var path = Path.Combine(_logDir, file);
        if (IsPrivateBootstrapFile(path)) throw new DomainException(40401, "LogFileNotFound");
        if (!File.Exists(path)) throw new DomainException(40401, "LogFileNotFound");
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, true);
        var result = await ReadTailAsync(fs, lines, level, keyword, ct);
        return result;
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

        string? cursorFile = null;
        long cursorOffset = 0;
        if (!string.IsNullOrWhiteSpace(q.Cursor))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(q.Cursor));
                var sep = decoded.IndexOf(':');
                if (sep <= 0) throw new DomainException(40002, "InvalidCursor");
                cursorFile = decoded[..sep];
                if (!long.TryParse(
                        decoded[(sep + 1)..],
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out cursorOffset)
                    || cursorOffset < 0
                    || !FileNameRegex.IsMatch(cursorFile))
                {
                    throw new DomainException(40002, "InvalidCursor");
                }
            }
            catch (DomainException) { throw; }
            catch { throw new DomainException(40002, "InvalidCursor"); }
        }

        List<string> filesToScan;
        if (q.File != null)
        {
            var p = Path.Combine(_logDir, q.File);
            if (IsPrivateBootstrapFile(p)) throw new DomainException(40401, "LogFileNotFound");
            if (!File.Exists(p)) throw new DomainException(40401, "LogFileNotFound");
            filesToScan = new() { p };
            if (cursorFile != null && !string.Equals(cursorFile, q.File, StringComparison.Ordinal))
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
            if (cursorFile != null)
            {
                var idx = filesToScan.FindIndex(f => Path.GetFileName(f) == cursorFile);
                if (idx < 0) throw new DomainException(40002, "InvalidCursor");
                filesToScan = filesToScan.Skip(idx).ToList();
            }
        }

        if (cursorFile != null)
        {
            var cursorPath = Path.Combine(_logDir, cursorFile);
            if (IsPrivateBootstrapFile(cursorPath)) throw new DomainException(40401, "LogFileNotFound");
            if (!File.Exists(cursorPath)) throw new DomainException(40002, "InvalidCursor");
            await ValidateCursorBoundaryAsync(cursorPath, cursorOffset, ct);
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
            if (cursorFile != null && fileName == cursorFile)
                startOffset = cursorOffset;
            var (lines, fileTruncated, nextOffset, newBytes) = await ReadQueryFileAsync(filePath, startOffset, q, from, to, collected.Count, sw, bytes, ct);
            bytes = newBytes;
            foreach (var l in lines)
            {
                if (collected.Count >= q.Limit) break;
                collected.Add(l);
            }
            if (fileTruncated) { truncated = true; nextCursor = EncodeCursor(fileName, nextOffset); break; }
            if (collected.Count >= q.Limit)
            {
                var remaining = await HasMoreLinesAsync(filePath, nextOffset, q, from, to, ct);
                if (remaining) nextCursor = EncodeCursor(fileName, nextOffset);
                else
                {
                    var idx = filesToScan.IndexOf(filePath);
                    if (idx + 1 < filesToScan.Count)
                        nextCursor = EncodeCursor(Path.GetFileName(filesToScan[idx + 1]), 0);
                }
                break;
            }
            cursorFile = null;
            cursorOffset = 0;
            if (sw.Elapsed > MaxDuration) { truncated = true; if (nextCursor == null) nextCursor = EncodeCursor(fileName, nextOffset); break; }
            if (bytes >= MaxBytes) { truncated = true; if (nextCursor == null) nextCursor = EncodeCursor(fileName, nextOffset); break; }
        }

        return new OpsLogsResult(collected, truncated, nextCursor);
    }

    private async Task<(List<string> lines, bool truncated, long nextOffset, long newBytes)> ReadQueryFileAsync(
        string path, long startOffset, OpsLogsQuery q, DateTimeOffset? from, DateTimeOffset? to,
        int alreadyCollected, Stopwatch sw, long bytes, CancellationToken ct)
    {
        var result = new List<string>();
        bool truncated = false;
        long nextOffset;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, true);
        if (startOffset < 0 || startOffset > fs.Length)
            throw new DomainException(40002, "InvalidCursor");
        await EnsureRecordBoundaryAsync(fs, startOffset, ct);
        fs.Seek(startOffset, SeekOrigin.Begin);

        long currentOffset = startOffset;
        nextOffset = startOffset;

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
            if (result.Count + alreadyCollected >= q.Limit) { truncated = false; nextOffset = lineStartOffset; break; }

            result.Add(line);
            bytes += outBytes;
            currentOffset += rawBytes;
            nextOffset = currentOffset;

            if (bytes >= MaxBytes) { truncated = true; break; }
            if (sw.Elapsed > MaxDuration) { truncated = true; break; }
        }

        return (result, truncated, nextOffset, bytes);
    }

    private async Task<bool> HasMoreLinesAsync(string path, long offset, OpsLogsQuery q, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, true);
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

    private static async Task ValidateCursorBoundaryAsync(
        string path, long offset, CancellationToken ct)
    {
        using var fs = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, true);
        await EnsureRecordBoundaryAsync(fs, offset, ct);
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

    private static string EncodeCursor(string file, long offset)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{file}:{offset}"));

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
