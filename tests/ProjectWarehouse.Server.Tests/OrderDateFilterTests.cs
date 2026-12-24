using System.Security.Claims;
using AutoMapper;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Orders;

namespace ProjectWarehouse.Server.Tests;

public class OrderDateFilterTests(TokenDatabase database) : IClassFixture<TokenDatabase>
{
    [Theory]
    [InlineData(3, 8, 23)]
    [InlineData(11, 1, 25)]
    public void LocalDayBoundariesUseTheOffsetAtEachMidnight(int month, int day, int hours)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var date = new DateOnly(2026, month, day);

        Assert.Equal(TimeSpan.FromHours(hours), zone.StartOfDayUtc(date.AddDays(1)) - zone.StartOfDayUtc(date));
    }

    [Theory]
    [InlineData("America/Santiago", 9, 6)]
    [InlineData("America/Havana", 11, 1)]
    public void LocalDayStartsAtTheFirstValidInstant(string zoneId, int month, int day)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var date = new DateOnly(2026, month, day);

        Assert.Equal(new DateTime(2026, month, day, 4, 0, 0, DateTimeKind.Utc), zone.StartOfDayUtc(date));
    }

    [Fact]
    public void EffectiveDateRangeAndCalendarGroupingTranslateToSql()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql().UseProjectables().Options);
        var date = new DateOnly(2026, 3, 8);
        const string zoneId = "America/New_York";
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var filtered = OrdersController.WhereDateRange(db.Orders, o => o.EffectiveDate, date, date, zone);

        var rangeSql = filtered.Select(o => o.Id).ToQueryString();
        var groupingSql = db.Orders
            .GroupBy(o => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(o.EffectiveDate, zoneId)))
            .Select(g => new { Date = g.Key, Count = g.Count() })
            .ToQueryString();

        Assert.Contains("COALESCE(", rangeSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("05:00:00", rangeSql);
        Assert.Contains("04:00:00", rangeSql);
        Assert.Contains("AT TIME ZONE", groupingSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GROUP BY", groupingSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RangePredicatesTranslateToSqlWithNullableTimestampsAndParcelAggregates()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql().Options);
        var date = new DateOnly(2026, 1, 18);
        var confirmed = OrdersController.WhereDateRange(db.Orders, o => o.ConfirmedAt, date, null, TimeZoneInfo.Utc);
        var filtered = OrdersController.WhereDateRange(confirmed, o => o.MarketplaceOrder!.Parcels.Max(p => p.LabelFetchedAt),
            null, date, TimeZoneInfo.Utc);

        var sql = filtered.Select(o => o.Id).ToQueryString();

        Assert.Contains("\"ConfirmedAt\" >=", sql);
        Assert.Contains("max(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"LabelFetchedAt\"", sql);
        Assert.Contains(" < ", sql);
    }

    [PostgresFact]
    public async Task DateFiltersCombineAndApplyToRowsAndFacets()
    {
        await using var testScope = database.Services.CreateAsyncScope();
        var db = testScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var warehouse = new Warehouse { Name = "Date filter test", TimeZoneId = "UTC" };
        var start = new DateTime(2026, 1, 17, 21, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);

        Order OrderAt(DateTime createdAt, DateTime? planned, DateTime? assembled, DateTime? shipped) => new()
        {
            Type = OrderType.Direct,
            Status = OrderStatus.Shipped,
            Warehouse = warehouse,
            CreatedAt = createdAt,
            ConfirmedAt = start,
            AssemblyStartedAt = start,
            PlannedShipmentAt = planned,
            AssembledAt = assembled,
            ShippedAt = shipped,
        };

        var expected = OrderAt(start, end, start, end.AddSeconds(-1));
        var unconfirmed = OrderAt(start, start, start, start);
        unconfirmed.ConfirmedAt = null;
        var assemblyStartedLater = OrderAt(start, start, start, start);
        assemblyStartedLater.AssemblyStartedAt = end;
        db.AddRange(expected,
            unconfirmed,
            assemblyStartedLater,
            OrderAt(start.AddSeconds(-1), start, start, start),
            OrderAt(end, start, start, start),
            OrderAt(start, null, start, start),
            OrderAt(start, start, end, start),
            OrderAt(start, start, null, start),
            OrderAt(start, start, start, start.AddSeconds(-1)),
            OrderAt(start, start, start, end));
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        var date = new DateOnly(2026, 1, 18);

        var result = await controller.GetAll(warehouseId: warehouse.Id, createdFrom: date, createdTo: date,
            confirmedFrom: date, plannedShipmentFrom: date, assemblyStartedTo: date, assembledTo: date,
            shippedFrom: date, shippedTo: date);

        var page = GetPage(result);
        Assert.Equal(expected.Id, Assert.Single(page.Items).Id);
        Assert.Equal(1, page.Total);
        Assert.Equal(1, page.Meta.StatusCounts.Single(count => count.Status == OrderStatus.Shipped).Count);
        Assert.Equal(1, Assert.Single(page.Meta.WarehouseCounts).Count);
    }

    [PostgresFact]
    public async Task FbsDatesUseLatestParcelFetchAndRespectExplicitOtherOrderTypes()
    {
        await using var testScope = database.Services.CreateAsyncScope();
        var db = testScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var warehouse = new Warehouse { Name = "Marketplace date filter test" };
        var account = new MarketplaceAccount
        {
            Type = MarketplaceType.Ozon, Name = "Marketplace date filter test",
            ApiKeyProtected = "unused", ApiKeyLast4 = "test",
        };
        var start = new DateTime(2026, 1, 17, 21, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1);

        Order Posting(OrderType type, DateTime? latestFetch) => new()
        {
            Type = type,
            Warehouse = warehouse,
            MarketplaceOrder = new MarketplaceOrder
            {
                MarketplaceAccount = account,
                PostingNumber = Guid.NewGuid().ToString("N"),
                InProcessAt = start,
                ShipmentDate = start,
                ShipmentDateWithoutDelay = start,
                DeliveringAt = start,
                StatusSyncedAt = start,
                Parcels =
                [
                    new MarketplaceParcel { Index = 1, LabelFetchedAt = latestFetch == null ? null : start },
                    new MarketplaceParcel { Index = 2, LabelFetchedAt = latestFetch },
                ],
            },
        };

        var expected = Posting(OrderType.FBS, start.AddHours(1));
        var supply = Posting(OrderType.FboSupply, start);
        var noInProcessDate = Posting(OrderType.FBS, start);
        noInProcessDate.MarketplaceOrder!.InProcessAt = null;
        var shippedTooEarly = Posting(OrderType.FBS, start);
        shippedTooEarly.MarketplaceOrder!.ShipmentDate = start.AddSeconds(-1);
        var lateShipmentDeadline = Posting(OrderType.FBS, start);
        lateShipmentDeadline.MarketplaceOrder!.ShipmentDateWithoutDelay = end;
        var handedOffTooEarly = Posting(OrderType.FBS, start);
        handedOffTooEarly.MarketplaceOrder!.DeliveringAt = start.AddSeconds(-1);
        var syncedTooLate = Posting(OrderType.FBS, start);
        syncedTooLate.MarketplaceOrder!.StatusSyncedAt = end;
        db.AddRange(expected, supply, Posting(OrderType.FBS, end), Posting(OrderType.FBS, null),
            noInProcessDate, shippedTooEarly, lateShipmentDeadline, handedOffTooEarly, syncedTooLate);
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        var date = new DateOnly(2026, 1, 18);
        var filtered = GetPage(await controller.GetAll(warehouseId: warehouse.Id, inProcessFrom: date,
            labelFetchedTo: date, shipmentDateFrom: date, shipmentDateWithoutDelayTo: date, deliveringFrom: date,
            statusSyncedTo: date));
        var explicitSupply = GetPage(await controller.GetAll(warehouseId: warehouse.Id, type: OrderType.FboSupply,
            labelFetchedFrom: date.AddDays(1), statusSyncedFrom: date.AddDays(1)));

        Assert.Equal(expected.Id, Assert.Single(filtered.Items).Id);
        Assert.Equal(1, filtered.Total);
        Assert.Equal(1, Assert.Single(filtered.Meta.WarehouseCounts).Count);
        Assert.Equal(supply.Id, Assert.Single(explicitSupply.Items).Id);
    }

    private static OrdersController CreateController(ApplicationDbContext db)
    {
        var mapper = new MapperConfiguration(options => options.AddProfile<AppMapperProfile>()).CreateMapper();
        var scope = new AccessScope(db);
        return new OrdersController(db, mapper, null!, null!, new EntityAccessRegistry(db, scope), scope,
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new MoscowRequestTimeZone(), null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("permission", Permissions.Orders.View)])),
                },
            },
        };
    }

    private static PaginatedWithMeta<OrderSummaryDto, OrderListMetaDto> GetPage(IActionResult result) =>
        Assert.IsType<PaginatedWithMeta<OrderSummaryDto, OrderListMetaDto>>(Assert.IsType<OkObjectResult>(result).Value);

    private sealed class MoscowRequestTimeZone : IRequestTimeZoneAccessor
    {
        public TimeZoneInfo TimeZone => TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    }
}
