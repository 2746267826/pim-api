using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pim.Infrastructure.Data;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Providers.Local;
using Pim.Core.Exceptions;

namespace Pim.Module.Files.Services;

public static class BuiltinLocalAccount
{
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
                var hasAnyDefault = await db.Set<FileProviderEntity>()
                    .AsNoTracking()
                    .AnyAsync(item => item.UserId == userId && item.IsDefault, ct);
                if (!hasAnyDefault)
                {
                    var tracked = await db.Set<FileProviderEntity>().SingleAsync(item => item.Id == id && item.UserId == userId, ct);
                    tracked.IsDefault = true;
                    tracked.UpdatedAt = DateTimeOffset.UtcNow;
                    try
                    {
                        await db.SaveChangesAsync(ct);
                        return tracked;
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        db.ChangeTracker.Clear();
                        var fresh = await db.Set<FileProviderEntity>().AsNoTracking().SingleAsync(item => item.Id == id && item.UserId == userId, ct);
                        return fresh;
                    }
                }
            }
            return existing;
        }
        var hasDefault = await db.Set<FileProviderEntity>()
            .AsNoTracking()
            .AnyAsync(item => item.UserId == userId && item.IsDefault, ct);
        var row = new FileProviderEntity
        {
            Id = id, UserId = userId, Provider = LocalFileProvider.Key, AccountId = "builtin", AccountName = "内置存储（服务器）",
            Status = "connected", IsDefault = !hasDefault
        };
        db.Add(row);
        db.Add(new FileItemEntity { ProviderId = id, ExternalFileId = LocalFileStore.RootId, Name = "内置存储", Path = "/", ItemType = "folder" });
        try { await db.SaveChangesAsync(ct); return row; }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var winner = await db.Set<FileProviderEntity>().AsNoTracking().SingleOrDefaultAsync(item => item.Id == id && item.UserId == userId, ct);
            if (winner is null) throw;
            return winner;
        }
    }
}
