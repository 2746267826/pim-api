using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Local;
using Pim.Core.Exceptions;

namespace Pim.Module.Files.Services;

public static class BuiltinLocalAccount
{
    /// <summary>
    /// 用户文件默认状态的串行域键（WO-K01 合后跟进，评审 6311990537 / 6312405692）：
    /// 旧内置行治愈、显式 <c>SetDefaultAsync</c>、断开补位与重绑补位共用这把
    /// 事务级 advisory lock，锁内重读默认状态，保证「至多一默认、显式选择不被覆盖」。
    /// 键直接复用既有用户锁键原语 <see cref="UserSessionLock.KeyFor"/>（高低 64 位异或，
    /// 用满 Guid 128 位熵、跨进程稳定）；此前只取低 32 位会让无关用户同键串行（6312405692 Minor 1）。
    /// </summary>
    public static long DefaultLockKey(Guid userId) => UserSessionLock.KeyFor(userId);

    public static async Task<FileProviderEntity> EnsureAsync(PimDbContext caller, Guid userId, CancellationToken ct)
    {
        if (userId == Guid.Empty) throw new DomainException(40101, "请先登录");
        // Provision independently: attachment creation may already have unsaved business entities in the caller.
        await using var db = new PimDbContext((DbContextOptions<PimDbContext>)caller.GetService<IDbContextOptions>());
        var id = LocalFileProvider.IdFor(userId);
        var existing = await db.Set<FileProviderEntity>().AsNoTracking().SingleOrDefaultAsync(item => item.Id == id && item.UserId == userId, ct);
        if (existing is not null)
        {
            // WO-K01 合后跟进：旧版本内置行为 connected 但未落默认。无任何显式默认时
            // 将其治愈为已持久化默认（GET 与附件落点共用同一来源）；已有显式默认
            // （内置或云盘）一律保留，不制造重复默认。更新走本独立上下文的跟踪行，
            // 不触碰调用方未保存的业务实体（沿用既有独立上下文模式）。
            if (!existing.IsDefault)
            {
                // 与 SetDefaultAsync 同域串行（同键同锁）：检查→写入在同一事务内完成，
                // 交错时后到者必重读到先提交者留下的显式默认而跳过，不产生双默认。
                // AdvisoryLock 在非 PG（内存库）直接执行操作（串行用例语义不变）。
                return await AdvisoryLock.RunAsync(db, DefaultLockKey(userId), async () =>
                {
                    var lockDb = db;
                    var hasAnyDefault = await lockDb.Set<FileProviderEntity>()
                        .AsNoTracking()
                        .AnyAsync(item => item.UserId == userId && item.IsDefault, ct);
                    if (hasAnyDefault)
                    {
                        return await lockDb.Set<FileProviderEntity>().AsNoTracking()
                            .SingleAsync(item => item.Id == id && item.UserId == userId, ct);
                    }
                    var tracked = await lockDb.Set<FileProviderEntity>().SingleAsync(item => item.Id == id && item.UserId == userId, ct);
                    tracked.IsDefault = true;
                    tracked.UpdatedAt = DateTimeOffset.UtcNow;
                    await lockDb.SaveChangesAsync(ct);
                    return tracked;
                }, ct);
            }
            return existing;
        }
        return await AdvisoryLock.RunAsync(db, DefaultLockKey(userId), async () =>
        {
            var lockDb = db;
            // 并发首次创建（评审 6313153744）：missing-row 读、hasDefault 读、插行、提交
            // 与冲突恢复都必须在同一 DefaultLockKey 域内。锁外抢先创建会与断开事务的
            // existingBuiltin 空读交错，后者再插入确定性主键即唯一键冲突。
            var current = await lockDb.Set<FileProviderEntity>().AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == id && item.UserId == userId, ct);
            if (current is not null)
            {
                var hasDefault = await lockDb.Set<FileProviderEntity>().AsNoTracking()
                    .AnyAsync(item => item.UserId == userId && item.IsDefault, ct);
                if (!hasDefault)
                {
                    var tracked = await lockDb.Set<FileProviderEntity>()
                        .SingleAsync(item => item.Id == id && item.UserId == userId, ct);
                    tracked.IsDefault = true;
                    tracked.UpdatedAt = DateTimeOffset.UtcNow;
                    await lockDb.SaveChangesAsync(ct);
                    return tracked;
                }
                return await lockDb.Set<FileProviderEntity>().AsNoTracking()
                    .SingleAsync(item => item.Id == id && item.UserId == userId, ct);
            }

            var hasDefault = await lockDb.Set<FileProviderEntity>().AsNoTracking()
                .AnyAsync(item => item.UserId == userId && item.IsDefault, ct);
            var row = new FileProviderEntity
            {
                Id = id, UserId = userId, Provider = LocalFileProvider.Key, AccountId = "builtin", AccountName = "内置存储（服务器）",
                Status = "connected", IsDefault = !hasDefault
            };
            lockDb.Add(row);
            lockDb.Add(new FileItemEntity { ProviderId = id, ExternalFileId = LocalFileStore.RootId, Name = "内置存储", Path = "/", ItemType = "folder" });
            try
            {
                await lockDb.SaveChangesAsync(ct);
                return row;
            }
            catch (DbUpdateException)
            {
                lockDb.ChangeTracker.Clear();
                var winner = await lockDb.Set<FileProviderEntity>().AsNoTracking()
                    .SingleOrDefaultAsync(item => item.Id == id && item.UserId == userId, ct);
                if (winner is null) throw;
                return winner;
            }
        }, ct);
    }
}
