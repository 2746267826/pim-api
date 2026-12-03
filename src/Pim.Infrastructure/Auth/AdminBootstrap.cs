using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Auth;

/// <summary>
/// 管理员引导：保证已部署系统始终存在至少一名管理员。
/// 全新空库的首个管理员由 Q01 初始化入口创建，本类不再参与空库注册发号。
/// </summary>
public static class AdminBootstrap
{
    public const string AdminRole = "admin";
    public const string UserRole = "user";

    /// <summary>
    /// 启动引导（幂等）：无管理员时提升最早注册的活跃用户。
    /// 返回被提升的用户 Id；无需处理（已有活跃管理员或无活跃用户）时返回 null。
    /// </summary>
    public static async Task<Guid?> EnsureAdminExistsAsync(PimDbContext db, CancellationToken ct)
    {
        var hasActiveAdmin = await db.Users.AnyAsync(u => u.Role == AdminRole && u.IsActive, ct);
        if (hasActiveAdmin) return null;

        var earliest = await db.Users
            .Where(u => u.IsActive)
            .OrderBy(u => u.CreatedAt)
            .ThenBy(u => u.Id)
            .FirstOrDefaultAsync(ct);
        if (earliest is null) return null;

        earliest.Role = AdminRole;
        earliest.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return earliest.Id;
    }
}
