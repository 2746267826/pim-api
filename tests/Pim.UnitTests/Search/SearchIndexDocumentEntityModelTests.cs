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

        var entityType = db.Model.FindEntityType(typeof(SearchIndexDocumentEntity));
        Assert.NotNull(entityType);
        var key = entityType.FindPrimaryKey();
        Assert.NotNull(key);
        Assert.Equal(
            new[]
            {
                nameof(SearchIndexDocumentEntity.OwnerId),
                nameof(SearchIndexDocumentEntity.Domain),
                nameof(SearchIndexDocumentEntity.SearchIndexId),
                nameof(SearchIndexDocumentEntity.DocumentId)
            },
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
