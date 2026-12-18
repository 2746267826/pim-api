using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Auth;

/// <summary>
/// 空库首次管理员初始化的唯一服务端凭据（Q01 / e377）。
///
/// <para>
/// 表只允许一行（<see cref="SingletonId"/>）。每次服务启动且 <c>users</c> 物理为空时，
/// 启动流程调用 <see cref="IFirstAdminBootstrapTokenStore.RotateIfDatabaseEmptyAsync"/>
/// 生成新的明文 token，旧 hash 被覆盖，因此旧 token 立即失效。明文只交给启动日志，
/// 数据库只保存 SHA-256，API 响应从不返回它。
/// </para>
/// </summary>
[Table("first_admin_bootstrap_tokens")]
public sealed class FirstAdminBootstrapTokenEntity
{
    public const int SingletonId = 1;

    [Key]
    [Column("id")]
    public int Id { get; set; } = SingletonId;

    [Column("token_hash")]
    public byte[] TokenHash { get; set; } = [];

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("expires_at")]
    public DateTimeOffset ExpiresAt { get; set; }

    [Column("consumed_at")]
    public DateTimeOffset? ConsumedAt { get; set; }
}

/// <summary>生成、哈希与比对一次性 bootstrap token。明文不落库、不进响应。</summary>
public static class FirstAdminBootstrapTokens
{
    /// <summary>e377：token 24 小时到期。</summary>
    public const int LifetimeHours = 24;

    /// <summary>256-bit 随机量，Base64Url 后约 43 个字符。</summary>
    public const int EntropyBytes = 32;

    /// <summary>防止超长输入把哈希/校验变成无谓开销；合法 token 恒为 43 字符。</summary>
    public const int MaxInputLength = 128;

    public static string Generate()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(EntropyBytes))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    public static byte[] Hash(string token)
        => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public static bool Matches(byte[] storedHash, string presentedToken)
    {
        if (storedHash.Length == 0 || presentedToken.Length > MaxInputLength)
            return false;

        var presentedHash = Hash(presentedToken);
        return storedHash.Length == presentedHash.Length
            && CryptographicOperations.FixedTimeEquals(storedHash, presentedHash);
    }
}

/// <summary>空库启动时生成（或轮换）一次性 bootstrap token。</summary>
public interface IFirstAdminBootstrapTokenStore
{
    /// <summary>
    /// 物理空库时生成新 token、覆盖旧 token 并返回明文；库非空时返回 <c>null</c>。
    /// 取全局引导 advisory lock，保证多进程共享同库时轮换也串行。
    /// </summary>
    Task<string?> RotateIfDatabaseEmptyAsync(CancellationToken ct);
}

/// <summary>
/// 一次性 bootstrap token 的私有启动日志出口。生产实现写独立目录（0700/0600），
/// 不进入 OpsLogsService 扫描的文件 sink；测试/未配置时使用 no-op。
/// </summary>
public interface IFirstAdminBootstrapStartupLog
{
    Task WriteAsync(string token, DateTimeOffset createdAt, CancellationToken ct);
}

public sealed class NullFirstAdminBootstrapStartupLog : IFirstAdminBootstrapStartupLog
{
    public static readonly NullFirstAdminBootstrapStartupLog Instance = new();

    public Task WriteAsync(string token, DateTimeOffset createdAt, CancellationToken ct)
        => Task.CompletedTask;
}

public sealed class FileFirstAdminBootstrapStartupLog(string path) : IFirstAdminBootstrapStartupLog
{
    private readonly string _path = Path.GetFullPath(path);

    public async Task WriteAsync(string token, DateTimeOffset createdAt, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(_path)
            ?? throw new InvalidOperationException("PIM_BOOTSTRAP_LOG_PATH 缺少目录");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var tempPath = Path.Combine(
            directory, $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var record = new Dictionary<string, object?>
            {
                ["@t"] = createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                ["@l"] = "Warning",
                ["@mt"] = "PIM_BOOTSTRAP_TOKEN={BootstrapToken}（一次性，24 小时有效；库仍为空时重启会重新生成，旧 token 立即作废）",
                ["BootstrapToken"] = token,
                ["Service"] = "pim-api",
                ["Channel"] = "bootstrap-startup"
            };
            var json = JsonSerializer.Serialize(record);

            await using (var stream = new FileStream(
                tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            await using (var writer = new StreamWriter(
                stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                await writer.WriteLineAsync(json);
                await writer.FlushAsync();
                stream.Flush(flushToDisk: true);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.Move(tempPath, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }
}

public sealed class FirstAdminBootstrapTokenStore(
    PimDbContext db,
    IFirstAdminBootstrapStartupLog startupLog) : IFirstAdminBootstrapTokenStore
{
    /// <summary>
    /// 私有启动日志写入的最大尝试次数（含首次）。token 已在同一事务内持久化，
    /// 瞬时 I/O 失败时只允许用同一个 token 有限次重试；耗尽后异常继续传播。
    /// </summary>
    internal const int StartupLogWriteMaxAttempts = 3;

    public async Task<string?> RotateIfDatabaseEmptyAsync(CancellationToken ct)
        => await AdvisoryLock.RunAsync(db, AdvisoryLock.BootstrapRegistrationKey, async () =>
        {
            if (await db.Users.IgnoreQueryFilters().AnyAsync(ct))
                return (string?)null;

            var token = FirstAdminBootstrapTokens.Generate();
            var now = DateTimeOffset.UtcNow;

            var row = await db.FirstAdminBootstrapTokens
                .FirstOrDefaultAsync(t => t.Id == FirstAdminBootstrapTokenEntity.SingletonId, ct);
            if (row is null)
            {
                row = new FirstAdminBootstrapTokenEntity();
                db.FirstAdminBootstrapTokens.Add(row);
            }

            row.TokenHash = FirstAdminBootstrapTokens.Hash(token);
            row.CreatedAt = now;
            row.ExpiresAt = now.AddHours(FirstAdminBootstrapTokens.LifetimeHours);
            row.ConsumedAt = null;

            await db.SaveChangesAsync(ct);
            // 与数据库轮换处于同一 advisory lock 内：共享同库的多个进程不会出现
            // “文件里是 A 的 token、数据库里是 B 的 token”的错位。
            await WriteStartupLogWithRetryAsync(token, now, ct);
            return token;
        }, ct);

    /// <summary>
    /// 只重试同一个明文 token：token 已在本次事务内持久化，绝不重新生成或重新写库。
    /// 只把 <see cref="IOException"/> 视为可恢复的瞬时写失败；取消立即传播；
    /// 达到 <see cref="StartupLogWriteMaxAttempts"/> 后仍抛出最后一次异常（fail-closed）。
    /// </summary>
    private async Task WriteStartupLogWithRetryAsync(
        string token, DateTimeOffset createdAt, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await startupLog.WriteAsync(token, createdAt, ct);
                return;
            }
            catch (IOException) when (attempt < StartupLogWriteMaxAttempts)
            {
                // 瞬时失败：不重新生成 token、不重复 SaveChanges，直接重试同一 token。
            }
        }
    }
}
