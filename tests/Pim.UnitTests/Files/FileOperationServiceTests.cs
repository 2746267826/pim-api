using Microsoft.EntityFrameworkCore;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Files.DTOs;
using Pim.Module.Files.Entities;
using Pim.Module.Files.Services;
using Xunit;

namespace Pim.UnitTests.Files;

/// <summary>
/// FileOperationService（文件模块 v2 的元数据读取面）：列表的「直接子项」语义、分页、
/// 单项/建议的归属校验，以及软删项不可见。
///
/// 这些行为原先由 FileOperationServiceTests 覆盖，但那个文件同时测了大量已退役的
/// WebDAV 写路径（move/rename/upload/trash/versions）而随之删除，本文件把仍生效的部分补回来。
/// </summary>
public class FileOperationServiceTests
{
    private static readonly Guid UserId = Guid.Parse("abababab-1111-2222-3333-444444444471");
    private static readonly Guid OtherUserId = Guid.Parse("abababab-9999-8888-7777-666666666671");

    private sealed class StubCurrentUser(Guid? userId) : ICurrentUserService
    {
        public Guid? UserId { get; } = userId;
        public string? Role => "user";
    }

    private static PimDbContext CreateDb()
    {
        PimDbContext.RegisterModuleAssembly(typeof(FileProviderEntity).Assembly);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase($"file-ops-{Guid.NewGuid()}")
            .Options;
        return new PimDbContext(options);
    }

    private static FileProviderEntity SeedProvider(
        PimDbContext db, Guid userId, string provider = "onedrive", string? accountName = null)
    {
        var entity = new FileProviderEntity
        {
            UserId = userId,
            Provider = provider,
            AccountId = Guid.NewGuid().ToString("N"),
            AccountName = accountName,
            Status = "connected",
        };
        db.Set<FileProviderEntity>().Add(entity);
        db.SaveChanges();
        return entity;
    }

    private static FileItemEntity SeedItem(
        PimDbContext db, FileProviderEntity provider, string path, string name,
        string type = "file", bool deleted = false)
    {
        var item = new FileItemEntity
        {
            ProviderId = provider.Id,
            Provider = provider,
            ExternalFileId = Guid.NewGuid().ToString("N"),
            Path = path,
            Name = name,
            ItemType = type,
            IsDeleted = deleted,
            DeletedAt = deleted ? DateTimeOffset.UtcNow : null,
        };
        db.Set<FileItemEntity>().Add(item);
        return item;
    }

    private static FileOperationService CreateService(PimDbContext db, Guid? userId, StubAuditLog? audit = null)
        => new(db, new StubCurrentUser(userId), audit ?? new StubAuditLog());

    [Fact]
    public async Task ListItemsAsync_RootReturnsOnlyNonDeletedDirectChildren()
    {
        await using var db = CreateDb();
        var provider = SeedProvider(db, UserId);
        SeedItem(db, provider, "/合同", "合同", "folder");
        SeedItem(db, provider, "/a.txt", "a.txt");
        // 间接子项（更深层）与软删项都不应出现在根列表
        SeedItem(db, provider, "/合同/内部.txt", "内部.txt");
        SeedItem(db, provider, "/已删.txt", "已删.txt", deleted: true);
        await db.SaveChangesAsync();
        var service = CreateService(db, UserId);

        var page = await service.ListItemsAsync(new FileListQuery("/"));

        Assert.Equal(2, page.Items.Count);
        Assert.Contains(page.Items, i => i.Name == "合同");
        Assert.Contains(page.Items, i => i.Name == "a.txt");
        Assert.DoesNotContain(page.Items, i => i.Name == "内部.txt");
        Assert.DoesNotContain(page.Items, i => i.Name == "已删.txt");
    }

    [Fact]
    public async Task ListItemsAsync_FoldersSortBeforeFiles()
    {
        await using var db = CreateDb();
        var provider = SeedProvider(db, UserId);
        SeedItem(db, provider, "/z.txt", "z.txt");
        SeedItem(db, provider, "/文件夹", "文件夹", "folder");
        await db.SaveChangesAsync();
        var service = CreateService(db, UserId);

        var page = await service.ListItemsAsync(new FileListQuery("/"));

        Assert.Equal("文件夹", page.Items[0].Name);
    }

    [Fact]
    public async Task ListItemsAsync_PaginatesWithTotals()
    {
        await using var db = CreateDb();
        var provider = SeedProvider(db, UserId);
        for (var i = 0; i < 7; i++)
        {
            SeedItem(db, provider, $"/f{i:D2}.txt", $"f{i:D2}.txt");
        }

        await db.SaveChangesAsync();
        var service = CreateService(db, UserId);

        var page1 = await service.ListItemsAsync(new FileListQuery("/"), page: 1, pageSize: 3);
        var page3 = await service.ListItemsAsync(new FileListQuery("/"), page: 3, pageSize: 3);

        Assert.Equal(3, page1.Items.Count);
        Assert.Equal(7, page1.TotalCount);
        Assert.Equal(3, page1.TotalPages);
        Assert.Single(page3.Items);
        Assert.Empty(page1.Items.Select(i => i.Id).Intersect(page3.Items.Select(i => i.Id)));
    }

    [Fact]
    public async Task ListItemsAsync_WhenNotLoggedIn_Throws1002()
    {
        await using var db = CreateDb();
        var service = CreateService(db, null);

        var error = await Assert.ThrowsAsync<DomainException>(
            () => service.ListItemsAsync(new FileListQuery("/")));

        Assert.Equal(1002, error.ErrorCode);
    }

    [Fact]
    public async Task GetItemAsync_WhenDeletedOrForeign_ThrowsNotFound()
    {
        await using var db = CreateDb();
        var mine = SeedProvider(db, UserId);
        var theirs = SeedProvider(db, OtherUserId);
        var deleted = SeedItem(db, mine, "/gone.txt", "gone.txt", deleted: true);
        var foreign = SeedItem(db, theirs, "/other.txt", "other.txt");
        await db.SaveChangesAsync();
        var service = CreateService(db, UserId);

        var deletedError = await Assert.ThrowsAsync<DomainException>(() => service.GetItemAsync(deleted.Id));
        var foreignError = await Assert.ThrowsAsync<DomainException>(() => service.GetItemAsync(foreign.Id));

        Assert.Equal(5300, deletedError.ErrorCode);
        Assert.Equal(5300, foreignError.ErrorCode);
    }

    [Fact]
    public async Task ListRecycleBinItemsAsync_CoversAllOwnerAccountsAndKeepsPimOnlyScope()
    {
        await using var db = CreateDb();
        var oneDriveA = SeedProvider(db, UserId, "onedrive", "工作账号");
        var oneDriveB = SeedProvider(db, UserId, "onedrive", "个人账号");
        var google = SeedProvider(db, UserId, "google", "Google 账号");
        var foreign = SeedProvider(db, OtherUserId, "google", "其他用户");
        var first = SeedItem(db, oneDriveA, "/deleted.txt", "deleted.txt", deleted: true);
        var second = SeedItem(db, oneDriveB, "/deleted.txt", "deleted.txt", deleted: true);
        var cloud = SeedItem(db, google, "/cloud.txt", "cloud.txt", deleted: true);
        var anotherUsersItem = SeedItem(db, foreign, "/private.txt", "private.txt", deleted: true);
        await db.SaveChangesAsync();
        var service = CreateService(db, UserId);

        var items = await service.ListRecycleBinItemsAsync();

        Assert.Equal(3, items.Count);
        Assert.Contains(items, item => item.Id == first.Id && item.AccountName == "工作账号"
            && item.ProviderId == oneDriveA.Id && item.ExpectedDeletedAt == first.DeletedAt);
        Assert.Contains(items, item => item.Id == second.Id && item.AccountName == "个人账号"
            && item.ProviderId == oneDriveB.Id && item.ExpectedDeletedAt == second.DeletedAt);
        Assert.Contains(items, item => item.Id == cloud.Id
            && item.Provider == "google" && item.RestoreScope == "pim-soft-delete-only");
        Assert.DoesNotContain(items, item => item.Id == anotherUsersItem.Id);
    }

    [Fact]
    public async Task GetRecycleBinRestoreStateAsync_ScopesItemsToOwnerAndReportsCurrentLifecycle()
    {
        await using var db = CreateDb();
        var mine = SeedProvider(db, UserId, "local", "本机");
        var foreign = SeedProvider(db, OtherUserId, "local", "其他用户");
        var deleted = SeedItem(db, mine, "/deleted.txt", "deleted.txt", deleted: true);
        var active = SeedItem(db, mine, "/active.txt", "active.txt");
        var privateItem = SeedItem(db, foreign, "/private.txt", "private.txt", deleted: true);
        await db.SaveChangesAsync();
        var service = CreateService(db, UserId);

        var deletedState = await service.GetRecycleBinRestoreStateAsync(deleted.Id);
        var activeState = await service.GetRecycleBinRestoreStateAsync(active.Id);
        var foreignError = await Assert.ThrowsAsync<DomainException>(
            () => service.GetRecycleBinRestoreStateAsync(privateItem.Id));

        Assert.Equal("local", deletedState.Provider);
        Assert.True(deletedState.IsDeleted);
        Assert.Equal("local", activeState.Provider);
        Assert.False(activeState.IsDeleted);
        Assert.Equal(5300, foreignError.ErrorCode);
    }

    [Fact]
    public async Task ListRecycleBinItemsAsync_DoesNotHideChildrenBasedOnlyOnMatchingDeletedAt()
    {
        await using var db = CreateDb();
        var provider = SeedProvider(db, UserId, "onedrive", "账号");
        var sameDeletedAt = DateTimeOffset.Parse("2026-12-01T12:00:00Z");
        var folder = SeedItem(db, provider, "/folder", "folder", "folder", deleted: true);
        var cascadedChild = SeedItem(db, provider, "/folder/cascade.txt", "cascade.txt", deleted: true);
        var independentChild = SeedItem(db, provider, "/folder/independent.txt", "independent.txt", deleted: true);
        var legacyWithoutDeletedAt = SeedItem(db, provider, "/legacy.txt", "legacy.txt", deleted: true);
        var deleteGroupId = Guid.NewGuid();
        folder.DeleteGroupId = deleteGroupId;
        cascadedChild.DeleteGroupId = deleteGroupId;
        independentChild.DeleteGroupId = Guid.NewGuid();
        folder.DeletedAt = sameDeletedAt;
        cascadedChild.DeletedAt = sameDeletedAt;
        independentChild.DeletedAt = sameDeletedAt;
        legacyWithoutDeletedAt.DeletedAt = null;
        legacyWithoutDeletedAt.ModifiedAt = sameDeletedAt;
        await db.SaveChangesAsync();
        var service = CreateService(db, UserId);

        var items = await service.ListRecycleBinItemsAsync();

        Assert.Contains(items, item => item.Id == folder.Id);
        Assert.Contains(items, item => item.Id == cascadedChild.Id);
        Assert.Contains(items, item => item.Id == independentChild.Id);
        Assert.Contains(items, item => item.Id == legacyWithoutDeletedAt.Id
            && item.RecycledAt is null && item.ExpectedDeletedAt == sameDeletedAt);
        Assert.Equal(2, items.Single(item => item.Id == folder.Id).AffectedCount);
        Assert.Equal(2, items.Single(item => item.Id == cascadedChild.Id).AffectedCount);
        Assert.Equal(1, items.Single(item => item.Id == independentChild.Id).AffectedCount);
        Assert.Equal(1, items.Single(item => item.Id == legacyWithoutDeletedAt.Id).AffectedCount);
    }

    /// <summary>整理建议的归属校验：只能看到/操作自己的建议。</summary>
    [Fact]
    public async Task Suggestions_AreScopedToCurrentUser()
    {
        await using var db = CreateDb();
        var mine = SeedProvider(db, UserId);
        var theirs = SeedProvider(db, OtherUserId);
        var myItem = SeedItem(db, mine, "/a.txt", "a.txt");
        var theirItem = SeedItem(db, theirs, "/b.txt", "b.txt");
        await db.SaveChangesAsync();

        var mySuggestion = new FileSuggestionEntity
        {
            FileItemId = myItem.Id, SuggestionType = "organize", Title = "归档",
            Reason = "-", Confidence = 0.5m, Status = "pending", PayloadJson = "{}",
        };
        var theirSuggestion = new FileSuggestionEntity
        {
            FileItemId = theirItem.Id, SuggestionType = "organize", Title = "归档他人",
            Reason = "-", Confidence = 0.5m, Status = "pending", PayloadJson = "{}",
        };
        db.Set<FileSuggestionEntity>().AddRange(mySuggestion, theirSuggestion);
        await db.SaveChangesAsync();
        var audit = new StubAuditLog();
        var service = CreateService(db, UserId, audit);

        var listed = await service.ListSuggestionsAsync();
        Assert.Single(listed);
        Assert.Equal(mySuggestion.Id, listed[0].Id);

        // 操作他人的建议应 404，且不写审计
        var error = await Assert.ThrowsAsync<DomainException>(() => service.DismissSuggestionAsync(theirSuggestion.Id));
        Assert.Equal(5305, error.ErrorCode);
        Assert.Empty(audit.Actions);

        // 操作自己的建议成功并写审计
        var dismissed = await service.DismissSuggestionAsync(mySuggestion.Id);
        Assert.Equal("dismissed", dismissed.Status);
        Assert.Contains("files.suggestion_dismiss", audit.Actions);
    }
}
