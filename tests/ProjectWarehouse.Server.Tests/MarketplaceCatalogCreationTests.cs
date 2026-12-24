using AutoMapper;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Models.Integrations;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Tests;

public class MarketplaceCatalogCreationTests(TokenDatabase database) : IClassFixture<TokenDatabase>
{
    [PostgresFact]
    public async Task CreatesCatalogItemsWithManualMappingsAndBindsAnExternalOrder()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var locks = scope.ServiceProvider.GetRequiredService<IEntityLockService>();
        var account = new MarketplaceAccount
        {
            Id = Guid.NewGuid(), Type = MarketplaceType.Ozon, Name = "Test account",
            ApiKeyProtected = "unused", ApiKeyLast4 = "test",
        };
        var first = Card(account, "first");
        var second = Card(account, "second");
        var orderLine = new OrderMarketplaceItem
        {
            Id = Guid.NewGuid(), MarketplaceCard = first, Quantity = 1,
            Order = new Order { Id = Guid.NewGuid(), Type = OrderType.FboPosting, IsExternal = true },
        };
        db.AddRange(first, second, orderLine);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var mapper = new MapperConfiguration(options => options.AddProfile<AppMapperProfile>()).CreateMapper();
        var http = new HttpContextAccessor();
        var realtime = new RealtimeNotifier(new(), new(), http, NullLogger<RealtimeNotifier>.Instance);
        var changelog = new AppChangeLogService(db, http, realtime, Options.Create(new JsonOptions()),
            NullLogger<AppChangeLogService>.Instance);
        var controller = new MarketplacesController(db, mapper, providers: null!, protector: null!, syncQueue: null!,
            syncService: null!, rebind: new OrderRebindService(db, locks), externalOrderWarehouses: null!,
            realtime, locks, options: null!, changelog, accountChangeLog: null!,
            cardChangeLog: new MarketplaceCardDtoChangelogService(changelog),
            catalogChangeLog: new CatalogItemDtoChangelogService(changelog),
            catalogService: new CatalogService(db, locks), yandexConnection: null!);

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            var result = await controller.CreateCatalogItems(account.Id, new CreateMarketplaceCatalogItemsRequest
            {
                Items =
                [
                    new() { CardId = first.Id, Type = CatalogItemType.Unit, Name = "First", Article = "FIRST", Barcode = "001" },
                    new() { CardId = second.Id, Type = CatalogItemType.Bundle, Name = "Second", Article = "SECOND" },
                ],
            }, CancellationToken.None);
            Assert.IsType<NoContentResult>(result);
            await transaction.CommitAsync();
        }

        db.ChangeTracker.Clear();
        var cards = await db.MarketplaceCards.Where(c => c.MarketplaceAccountId == account.Id)
            .Include(c => c.CatalogItem).ToDictionaryAsync(c => c.Id);
        var savedFirst = Assert.IsType<CatalogItem>(cards[first.Id].CatalogItem);
        var savedSecond = Assert.IsType<CatalogItem>(cards[second.Id].CatalogItem);
        Assert.Equal(("FIRST", "001", CatalogItemType.Unit), (savedFirst.Article, savedFirst.Barcode, savedFirst.Type));
        Assert.Equal(("SECOND", null, CatalogItemType.Bundle), (savedSecond.Article, savedSecond.Barcode, savedSecond.Type));
        Assert.All(cards.Values, c =>
        {
            Assert.Equal(MarketplaceMappingSource.Manual, c.MappingSource);
            Assert.NotNull(c.MappedAt);
        });
        Assert.Equal(savedFirst.Id, await db.OrderMarketplaceItems.Where(i => i.Id == orderLine.Id)
            .Select(i => i.CatalogItemId).SingleAsync());
        Assert.Equal(2, await db.ChangeLogEntries.CountAsync(e => e.EntityType == AppEntityType.CatalogItem &&
            e.ChangeLogEntryType == ChangeLogEntryType.Added));
        Assert.Equal(2, await db.ChangeLogEntries.CountAsync(e => e.EntityType == AppEntityType.MarketplaceCard &&
            e.Action == MarketplaceActions.MappingSet));
    }

    private static MarketplaceCard Card(MarketplaceAccount account, string code) => new()
    {
        Id = Guid.NewGuid(), MarketplaceAccount = account, ExternalId = code, OfferId = code, Name = code,
    };
}
