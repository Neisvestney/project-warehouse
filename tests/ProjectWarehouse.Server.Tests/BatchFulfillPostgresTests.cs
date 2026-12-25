using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Marketplaces;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Models.Orders;
using ProjectWarehouse.Server.Services;
using Xunit.Abstractions;

namespace ProjectWarehouse.Server.Tests;

public class BatchFulfillPostgresTests(TokenDatabase database, ITestOutputHelper output) : IClassFixture<TokenDatabase>
{
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShortageRespectsPartialSuccess(bool partial)
    {
        await using var scope = database.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var request = await SeedAsync(db, 3, 1, partial);
        var result = await RunAsync(db, request);
        Assert.Equal(request.Items.Skip(1).Select(i => i.ComponentId), result.FailedItems.Select(i => i.ComponentId));
        var shortage = Assert.Single(result.InsufficientInventoryErrors);
        Assert.Equal(partial ? 2 : 3, shortage.Args!["requested"]);
        Assert.Equal(partial ? 0 : 1, shortage.Args["available"]);
        Assert.Equal(partial ? 1 : 0, result.CompletedTaskIds.Count);
        Assert.Equal(partial ? 1 : 0, await db.AssemblyFulfillments.CountAsync());
        Assert.Equal(partial ? 0 : 1, await db.Set<StoragePlaceNodeItemsGroup>().SumAsync(g => g.Count));
        Assert.Equal(partial ? 1 : 0, await db.Orders.CountAsync(o => o.Status == OrderStatus.Assembled));
        Assert.Equal(partial ? 1 : 0, await db.AssemblyTasks.CountAsync(t => t.Status == AssemblyTaskStatus.Done));
        Assert.Equal(partial ? 1 : 0, await db.ChangeLogEntries.CountAsync());
        if (partial)
            await CheckAuditAsync(db, request.Items[0].OrderId);
    }

    [PostgresTheory]
    [InlineData(2, false, 2)]
    [InlineData(1, false, 0)]
    [InlineData(1, true, 1)]
    public async Task RepeatedBundlesAndStandardPickRespectLeafRollback(int stock, bool partial, int savedBundles)
    {
        await using var scope = database.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var seed = await SeedAsync(db, 2, 5, partial);
        var first = seed.Items[0];
        var standard = seed.Items[1];
        var nodeId = first.Fulfillment.SourceNodeId!.Value;
        var leaf = await db.CatalogItems.SingleAsync();
        var second = new CatalogItem { Name = "Fastener", Article = "FIX", Type = CatalogItemType.Standard };
        var bundle = new CatalogItem
        {
            Type = CatalogItemType.Bundle, Name = "Kit", Article = "KIT",
            BundleComponents = [new() { Component = leaf, Quantity = 2 }, new() { Component = second, Quantity = 1, Order = 1 }]
        };
        db.Add(bundle);
        db.Add(new StoragePlaceNodeItemsGroup { StoragePlaceNodeId = nodeId, CatalogItem = second, Count = stock });
        var component = await db.AssemblyTaskBoxComponents.Include(c => c.AssemblyTaskBox)
            .SingleAsync(c => c.Id == first.ComponentId);
        var boxComponent = await db.Set<OrderBoxComponent>().SingleAsync(c => c.OrderBoxId == component.AssemblyTaskBox.OrderBoxId);
        component.CatalogItem = boxComponent.CatalogItem = bundle;
        component.Quantity = boxComponent.Quantity = 2;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var pick = new BatchFulfillItemRequest
        {
            OrderId = first.OrderId, TaskId = first.TaskId, TaskBoxId = first.TaskBoxId, ComponentId = first.ComponentId,
            Fulfillment = new AddFulfillmentRequest
            {
                BundleComponents = [
                    new() { CatalogItemId = leaf.Id, SourceNodeId = nodeId, Quantity = 2 },
                    new() { CatalogItemId = second.Id, SourceNodeId = nodeId, Quantity = 1 }
                ]
            }
        };
        var result = await RunAsync(db, new BatchFulfillRequest
        {
            Items = [pick, pick, standard], AutoCompleteTasks = true, AllowPartialSuccess = partial
        });

        if (stock == 1)
        {
            Assert.Equal(first.ComponentId, Assert.Single(result.FailedItems).ComponentId);
            var shortage = Assert.Single(result.InsufficientInventoryErrors);
            Assert.Equal(2 - savedBundles, shortage.Args!["requested"]);
            Assert.Equal(stock - savedBundles, shortage.Args["available"]);
        }
        else Assert.Empty(result.FailedItems);

        var savedStandard = savedBundles > 0 ? 1 : 0;
        var balances = await db.Set<StoragePlaceNodeItemsGroup>().ToDictionaryAsync(g => g.CatalogItemId, g => g.Count);
        Assert.Equal(5 - 2 * savedBundles - savedStandard, balances.GetValueOrDefault(leaf.Id));
        Assert.Equal(stock - savedBundles, balances.GetValueOrDefault(second.Id));
        var movements = await db.StockMovements.ToListAsync();
        Assert.Equal(savedBundles * 2 + savedStandard, movements.Count);
        Assert.All(movements, m => Assert.Equal(StockMovementDirection.Out, m.Direction));
        Assert.Equal(2 * savedBundles, movements.Where(m => m.OrderId == first.OrderId && m.CatalogItemId == leaf.Id).Sum(m => m.Quantity));
        Assert.Equal(savedBundles, movements.Where(m => m.OrderId == first.OrderId && m.CatalogItemId == second.Id).Sum(m => m.Quantity));
        Assert.Equal(savedBundles + savedStandard, await db.AssemblyFulfillments.CountAsync());
        Assert.Equal(2 * savedBundles, await db.AssemblyFulfillmentBundleComponents.CountAsync());
        var expected = savedBundles switch
        {
            0 => AssemblyTaskStatus.Pending, 1 => AssemblyTaskStatus.InProgress, _ => AssemblyTaskStatus.Done
        };
        Assert.Equal(expected, await db.AssemblyTasks.Where(t => t.Id == first.TaskId).Select(t => t.Status).SingleAsync());
        var closed = (await db.Orders.Where(o => o.Status == OrderStatus.Assembled).Select(o => o.Id).ToListAsync()).ToHashSet();
        Assert.Equal(savedBundles == 2, closed.Contains(first.OrderId));
        Assert.Equal(savedStandard == 1, closed.Contains(standard.OrderId));
        Assert.Equal(closed, (await db.ChangeLogEntries.Select(e => e.EntityId).ToListAsync()).ToHashSet());
        Assert.Equal(closed.Count, result.CompletedTaskIds.Count);
    }

    [PostgresTheory]
    [InlineData(null, false, 2)]
    [InlineData(ErrorCode.InventoryItemNodeMismatch, true, 1)]
    [InlineData(ErrorCode.InventoryItemNodeMismatch, false, 0)]
    [InlineData(ErrorCode.InsufficientInventory, true, 1)]
    [InlineData(ErrorCode.CatalogItemNotVariationMember, true, 1)]
    public async Task NestedVariationBundleTracksIndividualUnits(ErrorCode? failure, bool partial, int saved)
    {
        await using var scope = database.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var stock = failure == ErrorCode.InsufficientInventory ? 3 : 4;
        var row = Assert.Single((await SeedAsync(db, 1, stock, partial)).Items);
        var nodeId = row.Fulfillment.SourceNodeId!.Value;
        var standard = await db.CatalogItems.SingleAsync();
        var unit = new CatalogItem { Type = CatalogItemType.Unit, Name = "Device", Article = "DEVICE" };
        var first = new UnitInventoryItem { CatalogItem = unit, StoragePlaceNodeId = nodeId, InventoryNumber = "SN1" };
        var second = new UnitInventoryItem { CatalogItem = unit, StoragePlaceNodeId = nodeId, InventoryNumber = "SN2" };
        var bundle = new CatalogItem
        {
            Type = CatalogItemType.Bundle, Name = "Kit", Article = "KIT",
            BundleComponents = [new() { Component = unit, Quantity = 1 }, new() { Component = standard, Quantity = 2, Order = 1 }]
        };
        var other = new CatalogItem { Type = CatalogItemType.Bundle, Name = "Other", Article = "OTHER" };
        var inner = new CatalogItem
        {
            Type = CatalogItemType.Variation, Name = "Inner", Article = "INNER",
            VariationMembers = [new() { Item = bundle }]
        };
        var outer = new CatalogItem
        {
            Type = CatalogItemType.Variation, Name = "Outer", Article = "OUTER",
            VariationMembers = [new() { Item = inner }]
        };
        db.AddRange(first, second, outer, other);
        var component = await db.AssemblyTaskBoxComponents.SingleAsync();
        var boxComponent = await db.Set<OrderBoxComponent>().SingleAsync();
        component.CatalogItem = boxComponent.CatalogItem = outer;
        component.Quantity = boxComponent.Quantity = 2;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        BatchFulfillItemRequest Pick(Guid unitId, Guid bundleId) => new()
        {
            OrderId = row.OrderId, TaskId = row.TaskId, TaskBoxId = row.TaskBoxId, ComponentId = row.ComponentId,
            Fulfillment = new AddFulfillmentRequest
            {
                ResolvedCatalogItemId = bundleId,
                BundleComponents = [
                    new() { CatalogItemId = unit.Id, SourceNodeId = nodeId, UnitInventoryItemId = unitId },
                    new() { CatalogItemId = standard.Id, SourceNodeId = nodeId, Quantity = 2 }
                ]
            }
        };
        var next = Pick(failure == ErrorCode.InventoryItemNodeMismatch ? first.Id : second.Id,
            failure == ErrorCode.CatalogItemNotVariationMember ? other.Id : bundle.Id);
        var result = await RunAsync(db, new BatchFulfillRequest
        {
            Items = [Pick(first.Id, bundle.Id), next], AutoCompleteTasks = true, AllowPartialSuccess = partial
        });

        if (failure.HasValue)
            Assert.Equal(failure.Value, Assert.Single(result.FailedItems).Error.Code);
        else
            Assert.Empty(result.FailedItems);
        var locations = await db.InventoryItems.ToDictionaryAsync(i => i.Id, i => i.StoragePlaceNodeId);
        Assert.Equal(saved >= 1 ? null : nodeId, locations[first.Id]);
        Assert.Equal(saved == 2 ? null : nodeId, locations[second.Id]);
        Assert.Equal(stock - saved * 2, await db.Set<StoragePlaceNodeItemsGroup>().SumAsync(g => g.Count));
        var fulfilled = await db.AssemblyFulfillments.Include(f => f.BundleComponents).ToListAsync();
        Assert.Equal(saved, fulfilled.Count);
        var numbers = new Dictionary<Guid, string> { [first.Id] = "SN1", [second.Id] = "SN2" };
        foreach (var f in fulfilled)
        {
            Assert.Equal(bundle.Id, f.ResolvedCatalogItemId);
            var picked = Assert.Single(f.BundleComponents, c => c.CatalogItemId == unit.Id);
            Assert.Equal(numbers[picked.UnitInventoryItemId!.Value], picked.UnitInventoryNumber);
            Assert.Equal(2, Assert.Single(f.BundleComponents, c => c.CatalogItemId == standard.Id).Quantity);
        }
        var movements = await db.StockMovements.ToListAsync();
        Assert.Equal(saved * 2, movements.Count);
        Assert.All(movements, m => Assert.Equal((row.OrderId, StockMovementDirection.Out), (m.OrderId!.Value, m.Direction)));
        var detached = locations.Where(p => p.Value is null).Select(p => p.Key).Order().ToArray();
        Assert.Equal(detached, movements.Where(m => m.CatalogItemId == unit.Id).Select(m => m.UnitInventoryItemId!.Value).Order());
        Assert.Equal(detached, fulfilled.SelectMany(f => f.BundleComponents).Where(c => c.CatalogItemId == unit.Id)
            .Select(c => c.UnitInventoryItemId!.Value).Order());
        var expected = saved switch
        {
            0 => AssemblyTaskStatus.Pending, 1 => AssemblyTaskStatus.InProgress, _ => AssemblyTaskStatus.Done
        };
        Assert.Equal(expected, await db.AssemblyTasks.Select(t => t.Status).SingleAsync());
        Assert.Equal(saved == 2 ? OrderStatus.Assembled : OrderStatus.Assembly, await db.Orders.Select(o => o.Status).SingleAsync());
        if (saved == 2)
        {
            Assert.Equal(row.TaskId.ToString(), Assert.Single(result.CompletedTaskIds));
            await CheckAuditAsync(db, row.OrderId);
        }
        else
        {
            Assert.Empty(result.CompletedTaskIds);
            Assert.False(await db.ChangeLogEntries.AnyAsync());
        }
    }

    [PostgresFact]
    public async Task TwoTasksCompleteOneOrderWithOneAuditEntry()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var request = await SeedAsync(db, 1, 2, false);
        var first = request.Items[0];
        var box = await db.Set<OrderBox>().SingleAsync();
        var item = await db.Set<CatalogItem>().SingleAsync();
        var task = new AssemblyTask { OrderId = first.OrderId, AssignedToId = await db.Users.Select(u => u.Id).SingleAsync() };
        var taskBox = new AssemblyTaskBox { AssemblyTask = task, OrderBox = box };
        var component = new AssemblyTaskBoxComponent { AssemblyTaskBox = taskBox, CatalogItem = item, Quantity = 1 };
        db.Add(component);
        await db.Set<OrderBoxComponent>().ExecuteUpdateAsync(s => s.SetProperty(c => c.Quantity, 2));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var second = new BatchFulfillItemRequest
        {
            OrderId = first.OrderId, TaskId = task.Id, TaskBoxId = taskBox.Id, ComponentId = component.Id,
            Fulfillment = first.Fulfillment
        };
        var result = await RunAsync(db, new BatchFulfillRequest { Items = [first, second], AutoCompleteTasks = true });
        Assert.Empty(result.FailedItems);
        Assert.Equal(2, result.CompletedTaskIds.Count);
        Assert.Contains(first.TaskId.ToString(), result.CompletedTaskIds);
        Assert.Contains(second.TaskId.ToString(), result.CompletedTaskIds);
        Assert.Equal(2, await db.AssemblyTasks.CountAsync(t => t.Status == AssemblyTaskStatus.Done));
        Assert.Equal(OrderStatus.Assembled, await db.Orders.Select(o => o.Status).SingleAsync());
        await CheckAuditAsync(db, first.OrderId);
        var entry = await db.ChangeLogEntries.SingleAsync();
        using var before = JsonDocument.Parse(entry.Snapshot!);
        using var after = JsonDocument.Parse(entry.Context!);
        var statuses = before.RootElement.GetProperty("assemblyTasks").EnumerateArray()
            .ToDictionary(t => t.GetProperty("id").GetGuid(), t => t.GetProperty("status").GetString());
        Assert.Equal("done", statuses[first.TaskId]);
        Assert.Equal("inProgress", statuses[second.TaskId]);
        Assert.All(after.RootElement.GetProperty("assemblyTasks").EnumerateArray(),
            t => Assert.Equal("done", t.GetProperty("status").GetString()));
    }

    [PostgresFact]
    public async Task DisabledAutoCompletionLeavesTaskPending()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var request = await SeedAsync(db, 1, 1, false);
        var result = await RunAsync(db, new BatchFulfillRequest { Items = request.Items, AutoCompleteTasks = false });
        Assert.Empty(result.FailedItems);
        Assert.Empty(result.CompletedTaskIds);
        Assert.Equal(1, await db.AssemblyFulfillments.CountAsync());
        Assert.Equal(AssemblyTaskStatus.Pending, await db.AssemblyTasks.Select(t => t.Status).SingleAsync());
        Assert.Equal(OrderStatus.Assembly, await db.Orders.Select(o => o.Status).SingleAsync());
        Assert.Empty(await db.ChangeLogEntries.ToListAsync());
    }

    [PostgresFact]
    public async Task IncompleteTaskAdvancesWithoutCompletingOrder()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var request = await SeedAsync(db, 1, 1, false);
        await db.AssemblyTaskBoxComponents.ExecuteUpdateAsync(s => s.SetProperty(c => c.Quantity, 2));
        await db.Set<OrderBoxComponent>().ExecuteUpdateAsync(s => s.SetProperty(c => c.Quantity, 2));
        var result = await RunAsync(db, request);
        Assert.Empty(result.FailedItems);
        Assert.Empty(result.CompletedTaskIds);
        Assert.Equal(AssemblyTaskStatus.InProgress, await db.AssemblyTasks.Select(t => t.Status).SingleAsync());
        Assert.Equal(OrderStatus.Assembly, await db.Orders.Select(o => o.Status).SingleAsync());
        Assert.Empty(await db.ChangeLogEntries.ToListAsync());
    }

    [PostgresFact]
    public async Task CompletionFailureRollsBackOnlyOneTask()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var request = await SeedAsync(db, 2, 2, false);
        var first = request.Items[0];
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_completion() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'Injected completion failure';
            END $$;
            CREATE TRIGGER reject_completion BEFORE INSERT ON "ChangeLogEntries"
            FOR EACH ROW WHEN (NEW."Context" ->> 'number' = '1') EXECUTE FUNCTION reject_completion();
            """);
        var result = await RunAsync(db, request);
        Assert.Empty(result.FailedItems);
        Assert.Equal([request.Items[1].TaskId.ToString()], result.CompletedTaskIds);
        Assert.Equal(2, await db.AssemblyFulfillments.CountAsync());
        Assert.Equal(OrderStatus.Assembly, await db.Orders.Where(o => o.Id == first.OrderId).Select(o => o.Status).SingleAsync());
        Assert.Equal(AssemblyTaskStatus.Pending, await db.AssemblyTasks.Where(t => t.Id == first.TaskId).Select(t => t.Status).SingleAsync());
        await CheckAuditAsync(db, request.Items[1].OrderId);
    }

    [BatchBenchmarkFact]
    [Trait("Category", "Benchmark")]
    public async Task Benchmark355Orders()
    {
        await using var scope = database.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var request = await SeedAsync(db, 355, 355, false);
        using var counter = new CommandCounter(db);
        using var subscription = DiagnosticListener.AllListeners.Subscribe(counter);
        var timer = Stopwatch.StartNew();
        var result = await RunAsync(db, request);
        timer.Stop();
        output.WriteLine($"355 orders, {timer.ElapsedMilliseconds} ms, {counter.Count} EF commands");
        Assert.Empty(result.FailedItems);
        Assert.Equal(355, result.CompletedTaskIds.Count);
        Assert.Equal(355, await db.ChangeLogEntries.CountAsync());
    }

    private static async Task CheckAuditAsync(ApplicationDbContext db, Guid orderId)
    {
        var entry = await db.ChangeLogEntries.SingleAsync();
        Assert.Equal(orderId, entry.EntityId);
        Assert.Single(entry.Diffs, d => d.Path.Equals("status", StringComparison.OrdinalIgnoreCase));
        using var before = JsonDocument.Parse(entry.Snapshot!);
        using var after = JsonDocument.Parse(entry.Context!);
        Assert.Equal("assembly", before.RootElement.GetProperty("status").GetString());
        Assert.Equal("assembled", after.RootElement.GetProperty("status").GetString());
    }

    private static async Task<BatchFulfillRequest> SeedAsync(ApplicationDbContext db, int count, int stock, bool partial)
    {
        var warehouse = new Warehouse { Name = "Warehouse" };
        var user = new ApplicationUser { UserName = "assembler", AssignedWarehouses = [warehouse] };
        var item = new CatalogItem { Name = "Item", Article = "SKU", Type = CatalogItemType.Standard };
        var node = new StoragePlaceNode
        {
            Name = "Shelf",
            RootStoragePlace = new StoragePlace { Name = "Rack", Warehouse = warehouse },
            ItemsGroups = [new StoragePlaceNodeItemsGroup { CatalogItem = item, Count = stock }]
        };
        db.AddRange(user, node);
        var items = new List<BatchFulfillItemRequest>();
        for (var number = 1; number <= count; number++)
        {
            var order = new Order { Number = number, Type = OrderType.Direct, Status = OrderStatus.Assembly, Warehouse = warehouse };
            var box = new OrderBox { Order = order, Components = [new OrderBoxComponent { CatalogItem = item, Quantity = 1 }] };
            var task = new AssemblyTask { Order = order, AssignedTo = user };
            var taskBox = new AssemblyTaskBox { AssemblyTask = task, OrderBox = box };
            var component = new AssemblyTaskBoxComponent { AssemblyTaskBox = taskBox, CatalogItem = item, Quantity = 1 };
            db.Add(component);
            items.Add(new BatchFulfillItemRequest
            {
                OrderId = order.Id, TaskId = task.Id, TaskBoxId = taskBox.Id, ComponentId = component.Id,
                Fulfillment = new AddFulfillmentRequest { Quantity = 1, SourceNodeId = node.Id }
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new BatchFulfillRequest { Items = items, AutoCompleteTasks = true, AllowPartialSuccess = partial };
    }

    private static async Task<BatchFulfillResponse> RunAsync(ApplicationDbContext db, BatchFulfillRequest request)
    {
        var userId = await db.Users.Select(u => u.Id).SingleAsync();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("sub", userId.ToString()), new Claim("permission", Permissions.Orders.Edit)
            ], "test"))
        };
        var accessor = new HttpContextAccessor { HttpContext = context };
        var realtime = new Notifier();
        var access = new AccessScope(db);
        var locks = new EntityLockService(db);
        var catalog = new CatalogService(db, locks);
        var inventory = new InventoryService(db, accessor);
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<JsonOptions>(options =>
            options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
        services.AddAutoMapper(typeof(AppMapperProfile).Assembly);
        services.AddSingleton(db);
        services.AddSingleton<IHttpContextAccessor>(accessor);
        services.AddSingleton<IRealtimeNotifier>(realtime);
        services.AddSingleton<IChangeLogService, AppChangeLogService>();
        await using var provider = services.BuildServiceProvider();
        var controller = new OrdersController(db, provider.GetRequiredService<AutoMapper.IMapper>(),
            new OrderService(db, inventory, catalog), null!, new EntityAccessRegistry(db, access), access, realtime,
            catalog, new OrderDetailsDtoChangelogService(provider.GetRequiredService<IChangeLogService>()),
            null!, null!, new AssemblyChangeNotifier(db, realtime), locks, null!,
            new AssemblyCheckService(db, catalog, inventory), null!, null!, Options.Create(new MarketplacesOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        var response = Assert.IsType<OkObjectResult>(await controller.BatchFulfill(request));
        db.ChangeTracker.Clear();
        return Assert.IsType<BatchFulfillResponse>(response.Value);
    }

    private sealed class Notifier : IRealtimeNotifier
    {
        public ValueTask PublishAsync(RealtimeAddress address, RealtimeEvent evt, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class CommandCounter(ApplicationDbContext db) : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private IDisposable? _subscription;
        public int Count { get; private set; }
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.EntityFrameworkCore")
                _subscription = listener.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name);
        }

        public void OnNext(KeyValuePair<string, object?> evt)
        {
            if (evt.Value is CommandEventData data && data.Context == db)
                Count++;
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
        public void Dispose() => _subscription?.Dispose();
    }
}

public sealed class BatchBenchmarkFactAttribute : FactAttribute
{
    public BatchBenchmarkFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PW_TEST_POSTGRES"))
            || Environment.GetEnvironmentVariable("PW_BENCH_BATCH_FULFILL") != "1")
            Skip = "Set PW_TEST_POSTGRES and PW_BENCH_BATCH_FULFILL=1 to run the batch benchmark.";
    }
}
