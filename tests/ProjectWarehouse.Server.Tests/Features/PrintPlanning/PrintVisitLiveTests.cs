using System.Data;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Services;
using Xunit.Abstractions;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintVisitLiveTests(ITestOutputHelper output)
{
    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("PRINT_VISIT_LIVE") != "1")
                Skip = "Set PRINT_VISIT_LIVE=1 to compare the local development schedule.";
        }
    }

    [LiveFact]
    public async Task CompareShift()
    {
        var directory = Path.GetFullPath("../../../../../src/ProjectWarehouse.Server", AppContext.BaseDirectory);
        var config = new ConfigurationBuilder().SetBasePath(directory)
            .AddJsonFile("appsettings.json").AddJsonFile("appsettings.Development.json")
            .AddInMemoryCollection(DotNetEnv.Env.NoEnvVars().Load(Path.Combine(directory, "../../.env")))
            .AddUserSecrets<ApplicationDbContext>(optional: true).AddEnvironmentVariables().Build();
        var connection = new NpgsqlConnectionStringBuilder(config.GetConnectionString("DefaultConnection"));
        if (string.IsNullOrEmpty(connection.Password))
            connection.Password = config["POSTGRES_PASSWORD"];
        Assert.True(connection.Host is "localhost" or "127.0.0.1" or "::1");
        await using var dataSource = new NpgsqlDataSourceBuilder(connection.ConnectionString).EnableDynamicJson().Build();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(dataSource).UseProjectables().Options);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
        var inventory = new InventoryService(db, new HttpContextAccessor());
        var demand = new PrintDemandService(db, null!, null!, inventory, null!, null!);
        var options = config.GetSection(PrintPlanningOptions.SectionName).Get<PrintPlanningOptions>() ?? new();
        var service = new PrintScheduleService(db, new WarehouseWorkScheduleService(db), demand,
            null!, null!, null!, null!, null!, null!, null!, new PrintAutoPlanState(), Options.Create(options));
        var warehouses = await db.Warehouses.Where(w => db.PrintPrinters.Any(p => p.WarehouseId == w.Id && p.IsActive))
            .OrderBy(w => w.Id).Select(w => new { w.Id, w.TimeZoneId }).ToListAsync();
        Assert.NotEmpty(warehouses);
        var now = DateTime.UtcNow;
        foreach (var warehouse in warehouses)
        {
            var zone = WarehouseWorkSchedule.ResolveTimeZone(warehouse.TimeZoneId);
            var asOf = Environment.GetEnvironmentVariable("PRINT_VISIT_AS_OF") is { } timestamp
                ? DateTime.Parse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)
                : PrintSchedulePlanner.ToUtc(PrintSchedulePlanner.LocalDate(now, zone), TimeSpan.Zero, zone);
            var source = await service.LoadAsync(warehouse.Id, asOf, CancellationToken.None);
            Assert.NotNull(source);
            Assert.Empty(source.RemotePrinters);
            Assert.All(source.LocalPrinters, printer => Assert.Equal(printer.IsActive, printer.IsAvailable));
            var result = await service.CompareVisitsAsync(warehouse.Id, asOf, CancellationToken.None);
            output.WriteLine($"Zone={zone.Id} asOf={result.AsOf:O} shift={result.Shift} movable={result.MovableCount}");
            output.WriteLine($"Baseline runs={result.Baseline.Count} ms={result.BaselineTime.TotalMilliseconds:F2}");
            Assert.Null(result.Error);
            output.WriteLine($"Replanned={result.Replanned} carried={result.Carried} held={result.OverdueRuns - result.Replanned - result.Carried}");
            output.WriteLine($"Manual visits={result.ManualVisits.Count} pickups={result.ManualPickups.Count} waiting={result.Waiting.Count}");
            var plan = Assert.IsType<PrintVisitPlan>(result.Plan);
            var input = Assert.IsType<PrintVisitInput>(result.Input);
            var ids = input.Mix.Select(m => m.CatalogItemId).ToArray();
            var names = await db.CatalogItems.Where(item => ids.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, item => item.FullName);
            Compare(result, names);
            if (Environment.GetEnvironmentVariable("PRINT_VISIT_EVENTS") == "1")
            {
                var early = await service.CompareVisitsAsync(warehouse.Id, asOf, CancellationToken.None, earlyMinutes: 20);
                Assert.Null(early.Error);
                Assert.Equal(result.Shift, early.Shift);
                new PrintVisitEvents(output).Run(input, early.Input!, warehouse.Id, names);
            }
            if (Environment.GetEnvironmentVariable("PRINT_VISIT_SERIES") == "1")
                PrintVisitSeries.Run(input, output);
            output.WriteLine($"Expected lots={input.ExpectedParts.Count} units={input.ExpectedParts.Sum(p => p.Quantity)}");

            var cycles = plan.Visits.SelectMany(v => v.Cycles).ToArray();
            output.WriteLine($"Printers={input.Window.ReadyAt.Count} beds={input.OnBeds.Count} stock={input.Stock.Values.Sum()}");
            output.WriteLine($"Visits={plan.Visits.Count} runs={cycles.Length} ms={result.VisitTime.TotalMilliseconds:F2} " +
                $"transferSeconds={cycles.Sum(c => c.Transfer.TotalSeconds):F1} projectedAfterClose={cycles.Count(c => c.FinishedAt > input.Window.Shift.End)}");
            output.WriteLine($"Removed kits={plan.RemovedKits.Values.Sum()} projected={plan.ProjectedKits.Values.Sum()} leftover={plan.LeftoverParts.Values.Sum()}");
            output.WriteLine($"Demands={input.DemandSource?.Demands.Count} handled={plan.DemandCoverage?.HandledInShift.Values.Sum()} projected={plan.DemandCoverage?.Projected.Values.Sum()}");
            var printerNames = await db.PrintPrinters.Where(p => p.WarehouseId == warehouse.Id)
                .ToDictionaryAsync(p => p.Id, p => p.Name);
            foreach (var visit in plan.Visits)
            {
                output.WriteLine($"Printers in visit: {string.Join(", ", visit.Cycles.Select(c => printerNames[c.Job.PrinterId]).Order())}");
                output.WriteLine($"UTC ready={visit.ReadyAt:HH:mm} notify={visit.NotifyAt:HH:mm} service={visit.ArrivalAt:HH:mm}-{visit.ServiceEnd:HH:mm} runs={visit.Cycles.Count}");
                Assert.True(visit.NotifyAt >= visit.ReadyAt);
                Assert.True(visit.ServiceEnd <= input.Window.Shift.End);
            }
            if (input.DemandSource is { Demands.Count: 0 } &&
                input.Mix.OrderByDescending(m => m.Percent).FirstOrDefault(m => m.Percent > 0 && input.Recipes.ContainsKey(m.CatalogItemId)) is { } item)
            {
                var due = PrintSchedulePlanner.LocalDate(result.Shift.Start, zone);
                var order = new PrintDemandDto(Guid.NewGuid(), warehouse.Id, item.CatalogItemId, "Scenario", 3,
                    due, PrintDemandPriority.Urgent, asOf, null);
                result = await service.CompareVisitsAsync(warehouse.Id, asOf, CancellationToken.None, order);
                Assert.Null(result.Error);
                output.WriteLine($"Synthetic demand: baseline={result.Baseline.Count} ms={result.BaselineTime.TotalMilliseconds:F2} visitsMs={result.VisitTime.TotalMilliseconds:F2}");
                Compare(result, names);
            }
            var accounting = PrintVisitAccounting.Evaluate(result.Input!, result.Plan!);
            output.WriteLine($"Overdue runs={result.OverdueRuns} printers={result.OverduePrinters} baselineAllocatedUnits={result.BaselineOverdueUnits}");
            output.WriteLine($"Baseline shortfall={result.BaselineShortfall}");
            output.WriteLine($"Shortfall by due: before={accounting.BeforePickup.Demands.Sum(d => d.ShortfallByDue)} final={accounting.Final.Demands.Sum(d => d.ShortfallByDue)} pickup={accounting.Pickup?.Printers.Count ?? 0}");
        }
    }

    private void Compare(PrintVisitComparison result, IReadOnlyDictionary<Guid, string> names)
    {
        var input = result.Input!;
        var replay = PrintVisitBaseline.Replay(input, result.SavedQueue, result.Baseline);
        Assert.Equal(result.Replanned, result.SavedQueue.Count);
        Assert.Equal(result.SavedQueue.Count + result.Baseline.Count,
            replay.Plan.Visits.Sum(v => v.Cycles.Count) + replay.Deferred.Count);
        foreach (var group in replay.Deferred.GroupBy(row => row.Reason))
        {
            output.WriteLine($"Deferred {group.Key}: {group.Count()}");
            foreach (var row in group)
                output.WriteLine($"  {row.Assignment}");
        }
        var evaluator = new PrintVisitPlanner(input);
        var opening = evaluator.Evaluate([]).ProjectedKits;
        foreach (var product in input.Mix.Where(p => p.Percent > 0))
        {
            var id = product.CatalogItemId;
            output.WriteLine($"Mix {names[id]} target={product.Percent} opening={evaluator.OpeningKits.GetValueOrDefault(id)} history={result.HistoryCarry.GetValueOrDefault(id)} confirmed={result.Confirmed.GetValueOrDefault(id)} carry={input.Carry.GetValueOrDefault(id)}");
        }
        Report("Replay", replay.Plan);
        Report("Search", result.Plan!);

        void Report(string label, PrintVisitPlan plan)
        {
            var visits = result.ManualVisits.Concat(plan.Visits).OrderBy(v => v.NotifyAt).ToArray();
            var cycles = visits.SelectMany(v => v.Cycles).ToArray();
            var coverage = PrintVisitAccounting.Evaluate(input, plan).Final.Demands;
            var pickups = result.ManualPickups.Concat(plan.Visits.Select(v => v.BeforeBreak)
                .Append(plan.Pickup).OfType<PrintVisitPickup>());
            var periods = visits.Select(v => new PrintSchedulePeriod(v.NotifyAt, v.ServiceEnd))
                .Concat(pickups.Select(p => new PrintSchedulePeriod(p.NotifyAt, p.ServiceEnd))).ToArray();
            var labor = periods.Sum(p => (p.End - p.Start).TotalMinutes);
            output.WriteLine($"{label} runs={cycles.Length} visits={periods.Length} labor={labor} transfer={cycles.Sum(c => c.Transfer.TotalMinutes)} overnight={cycles.Count(c => c.FinishedAt > result.Shift.End)} shortfall={coverage.Sum(d => d.ShortfallByDue)}");
            var idle = input.Window.ReadyAt.Values.Sum(at => Math.Max(0, (result.Shift.End - at).TotalMinutes))
                - plan.Visits.SelectMany(v => v.Cycles).Sum(c =>
                    ((c.FinishedAt < result.Shift.End ? c.FinishedAt : result.Shift.End) - c.PreparationAt).TotalMinutes);
            output.WriteLine($"{label} idle={idle:F1} residualParts={plan.LeftoverParts.Values.Sum()}");
            var free = result.Shift.Start;
            foreach (var period in periods.OrderBy(p => p.Start))
            {
                Assert.True(period.Start >= free && period.End <= result.Shift.End);
                free = period.End;
            }
            foreach (var visit in visits)
            {
                Assert.True(visit.NotifyAt >= visit.ReadyAt);
                Assert.True(visit.Cycles[^1].PreparationAt <= result.Shift.End);
            }
            foreach (var id in names.Keys.Concat(coverage.Select(d => d.Demand.CatalogItemId)).Distinct().Order())
            {
                var demands = coverage.Where(d => d.Demand.CatalogItemId == id).ToArray();
                var name = names.GetValueOrDefault(id) ?? demands.First().Demand.CatalogItemName;
                var projected = plan.ProjectedKits.GetValueOrDefault(id);
                output.WriteLine($"{label} {name} removed={plan.RemovedKits.GetValueOrDefault(id)} projected={projected} new={projected - opening.GetValueOrDefault(id)} shortfall={demands.Sum(d => d.ShortfallByDue)}");
            }
        }
    }
}
