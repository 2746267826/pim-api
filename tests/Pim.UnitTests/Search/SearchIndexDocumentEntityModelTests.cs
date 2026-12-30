using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Xunit;

namespace Pim.UnitTests.Search;

public sealed class SearchIndexDocumentEntityModelTests
{
    [Fact]
    public void CompositeKeyIsDiscoveredWithoutBaseOnModelCreating()
    {
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase($"search-index-document-model-{Guid.NewGuid():N}")
            .Options;
        using var db = new CoreOnlyDbContext(options);

        AssertPrimaryKey<SearchIndexStateEntity>(db,
            nameof(SearchIndexStateEntity.OwnerId),
            nameof(SearchIndexStateEntity.Domain));
        AssertPrimaryKey<SearchIndexDocumentEntity>(db,
            nameof(SearchIndexDocumentEntity.OwnerId),
            nameof(SearchIndexDocumentEntity.Domain),
            nameof(SearchIndexDocumentEntity.SearchIndexId),
            nameof(SearchIndexDocumentEntity.DocumentId));
        AssertPrimaryKey<SearchIndexRunEntity>(db, nameof(SearchIndexRunEntity.Id));
        AssertPrimaryKey<SearchResultSnapshotEntity>(db, nameof(SearchResultSnapshotEntity.Revision));
    }

    private static void AssertPrimaryKey<TEntity>(PimDbContext db, params string[] propertyNames)
        where TEntity : class
    {
        var annotation = typeof(TEntity).GetCustomAttribute<PrimaryKeyAttribute>();
        Assert.NotNull(annotation);
        Assert.Equal(propertyNames, annotation.PropertyNames);

        var entityType = db.Model.FindEntityType(typeof(TEntity));
        Assert.NotNull(entityType);
        var key = entityType.FindPrimaryKey();
        Assert.NotNull(key);
        Assert.Equal(
            propertyNames,
            key.Properties.Select(property => property.Name).ToArray());
    }

    private sealed class CoreOnlyDbContext(DbContextOptions<PimDbContext> options)
        : PimDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // Mirrors test contexts that intentionally omit the production base mappings.
        }
    }
}
