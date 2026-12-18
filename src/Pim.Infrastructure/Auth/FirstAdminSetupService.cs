using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Auth;

public enum FirstAdminSetupOutcome
{
    /// <summary>管理员已创建，bootstrap token 已作废。</summary>
    Created,

    /// <summary>token / 用户名 / 密码任一不合法、过期或已消费。对外统一文案。</summary>
    Invalid,

    /// <summary>库已非空，初始化入口关闭。</summary>
    Closed
}

public static class FirstAdminSetupErrors
{
    public const int InvalidCode = 40010;

    /// <summary>e377：参数与凭据类失败必须统一为同一条文案。</summary>
    public const string InvalidMessage = "token 或参数无效";
}

public interface IFirstAdminSetupService
{
    Task<FirstAdminSetupOutcome> InitializeAsync(
        string? token, string? username, string? password, CancellationToken ct);
}

/// <summary>
/// 空库首次管理员初始化（Q01 / e377）。
///
/// <para>
/// 与旧 <c>POST /api/v1/auth/register</c> 的根本差别：建号不再信任匿名请求本身，
/// 必须同时持有服务端启动日志里的一次性 token。token 校验、用户行插入与 token
/// 消费在同一把 PostgreSQL advisory lock + 同一事务内完成，因此并发初始化只会
/// 产生一个管理员，且成功响应之前 token 已作废。
/// </para>
/// </summary>
public sealed class FirstAdminSetupService(PimDbContext db) : IFirstAdminSetupService
{
    private const string PlaceholderEmailDomain = "setup.invalid";

    public async Task<FirstAdminSetupOutcome> InitializeAsync(
        string? token, string? username, string? password, CancellationToken ct)
    {
        // 库一旦非空，整个入口关闭（e377：初始化成功后恒 false，端点 404/403）。
        if (await db.Users.IgnoreQueryFilters().AnyAsync(ct))
            return FirstAdminSetupOutcome.Closed;

        var trimmedUsername = username?.Trim() ?? string.Empty;
        var tokenValue = token?.Trim() ?? string.Empty;
        var passwordValue = password ?? string.Empty;
        if (!IsValidInput(tokenValue, trimmedUsername, passwordValue))
            return FirstAdminSetupOutcome.Invalid;

        // 先在锁外验一次 token，避免无凭据请求触发 BCrypt 和锁争用。
        var now = DateTimeOffset.UtcNow;
        var stored = await db.FirstAdminBootstrapTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == FirstAdminBootstrapTokenEntity.SingletonId, ct);
        if (!IsUsableToken(stored, tokenValue, now))
            return FirstAdminSetupOutcome.Invalid;

        // BCrypt 很慢，放在锁外；锁内只做最终复核与两条 INSERT/UPDATE。
        var passwordHash = PasswordHasher.Hash(passwordValue);

        return await AdvisoryLock.RunAsync(db, AdvisoryLock.BootstrapRegistrationKey, async () =>
        {
            if (await db.Users.IgnoreQueryFilters().AnyAsync(ct))
                return FirstAdminSetupOutcome.Closed;

            var current = await db.FirstAdminBootstrapTokens
                .FirstOrDefaultAsync(t => t.Id == FirstAdminBootstrapTokenEntity.SingletonId, ct);
            var committedAt = DateTimeOffset.UtcNow;
            if (!IsUsableToken(current, tokenValue, committedAt))
                return FirstAdminSetupOutcome.Invalid;

            var user = new UserEntity
            {
                Username = trimmedUsername,
                // e377 只收 token/用户名/密码；邮箱是既有 users.email 非空列，
                // 用保留 TLD 的占位值，不冒充真实邮箱。
                Email = $"{trimmedUsername.ToLowerInvariant()}@{PlaceholderEmailDomain}",
                PasswordHash = passwordHash,
                DisplayName = trimmedUsername,
                Role = AdminBootstrap.AdminRole,
                IsActive = true
            };

            db.Users.Add(user);
            current!.ConsumedAt = committedAt;

            // 用户行与 token 消费由 advisory lock 的事务一起提交：要么都成功，要么都不落库。
            await db.SaveChangesAsync(ct);
            return FirstAdminSetupOutcome.Created;
        }, ct);
    }

    private static bool IsValidInput(string token, string username, string password)
        => token.Length is > 0 and <= FirstAdminBootstrapTokens.MaxInputLength
           && username.Length is > 0 and <= 50
           && !string.IsNullOrWhiteSpace(password)
           && password.Length is >= 8 and <= 100;

    private static bool IsUsableToken(
        FirstAdminBootstrapTokenEntity? token, string presentedToken, DateTimeOffset now)
        => token is not null
           && token.ConsumedAt is null
           && token.ExpiresAt > now
           && FirstAdminBootstrapTokens.Matches(token.TokenHash, presentedToken);
}
