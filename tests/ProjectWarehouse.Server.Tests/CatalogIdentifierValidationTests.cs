using Microsoft.Extensions.DependencyInjection;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Tests;

public class CatalogIdentifierValidationTests(TokenDatabase database) : IClassFixture<TokenDatabase>
{
    [PostgresFact]
    public async Task ReportsEveryConflictingFieldWhileKeepingExactIdentifiersAndNullBarcodes()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = new CatalogService(db, scope.ServiceProvider.GetRequiredService<IEntityLockService>());
        var archived = new CatalogItem
        {
            Id = Guid.NewGuid(), Name = "Existing", Article = "EXISTING", Barcode = "010", IsArchived = true,
        };
        var excluded = new CatalogItem { Id = Guid.NewGuid(), Name = "Excluded", Article = "EXCLUDED" };
        db.CatalogItems.AddRange(archived, excluded);
        await db.SaveChangesAsync();

        var errors = await service.FindDuplicateIdentifiersAsync(
        [
            new("items[0].", "DUPLICATE", null),
            new("items[1].", "DUPLICATE", "010"),
            new("items[2].", "EXISTING", null),
            new("items[3].", "existing", "10"),
            new("items[4].", "EXCLUDED", null),
            new("items[5].", "NEW", "010"),
        ], [excluded.Id], CancellationToken.None);

        Assert.Equal(
        [
            ("items[0].article", ErrorCode.CatalogItemArticleDuplicate),
            ("items[1].article", ErrorCode.CatalogItemArticleDuplicate),
            ("items[1].barcode", ErrorCode.CatalogItemBarcodeDuplicate),
            ("items[2].article", ErrorCode.CatalogItemArticleDuplicate),
            ("items[5].barcode", ErrorCode.CatalogItemBarcodeDuplicate),
        ], errors.Select(e => (e.Field, e.Code)).OrderBy(e => e.Field).ToArray());
    }

    [Theory]
    [InlineData("Items[2].Name", "items[2].name")]
    [InlineData("$.items[2].cardId", "items[2].cardId")]
    [InlineData("Items[2].Children[0].Gtin", "items[2].children[0].gtin")]
    public void NormalizesNestedValidationPaths(string key, string expected) =>
        Assert.Equal(expected, ModelStateErrorMapper.NormalizeField(key));
}
