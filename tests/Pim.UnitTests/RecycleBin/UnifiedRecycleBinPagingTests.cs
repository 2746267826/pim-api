using Pim.Api.Endpoints;
using Xunit;

namespace Pim.UnitTests.RecycleBin;

public sealed class UnifiedRecycleBinPagingTests
{
    [Fact]
    public void CreatePage_SortsAllDomainsBeforeApplyingTheGlobalPageWindow()
    {
        var notes = NewItem("notes", "note", DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var files = NewItem("files", "file", DateTimeOffset.Parse("2026-12-10T12:00:00Z"));
        var tasks = NewItem("tasks", "task", DateTimeOffset.Parse("2026-12-10T11:00:00Z"));

        var firstPage = UnifiedRecycleBinPaging.CreatePage([notes, tasks, files], 1, 2);
        var secondPage = UnifiedRecycleBinPaging.CreatePage([notes, tasks, files], 2, 2);

        Assert.Equal(3, firstPage.TotalCount);
        Assert.Collection(firstPage.Items,
            item => Assert.Equal(files.Id, item.Id),
            item => Assert.Equal(tasks.Id, item.Id));
        Assert.Collection(secondPage.Items, item => Assert.Equal(notes.Id, item.Id));
    }

    [Fact]
    public void CreatePage_WithVeryLargePageNumberReturnsAnEmptyPageWithoutOverflow()
    {
        var item = NewItem("notes", "note", DateTimeOffset.Parse("2026-12-10T10:00:00Z"));

        var result = UnifiedRecycleBinPaging.CreatePage([item], int.MaxValue, 100);

        Assert.Equal(1, result.TotalCount);
        Assert.Empty(result.Items);
    }

    private static UnifiedRecycleBinItemDto NewItem(
        string domain, string type, DateTimeOffset recycledAt)
        => new(domain, type, Guid.NewGuid(), $"{domain}-{type}", recycledAt,
            null, "test", 1, null);
}
