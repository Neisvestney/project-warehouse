using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintVisitDemandTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);
    private static readonly Guid Left = Guid.NewGuid();
    private static readonly Guid Right = Guid.NewGuid();

    [Fact]
    public void StockReservesPartialKitsAndOnlyNewCompletionsCount()
    {
        var demand = Demand(2, [new(Left, "L", 1), new(Right, "R", 2)]);
        var visit = new PrintVisitDemand(Source([demand]), new Dictionary<Guid, long> { [Left] = 3, [Right] = 2 });
        Assert.Equal(1, visit.FreeParts[Left]);
        var ledger = visit.CreateLedger();
        ledger.Allocate(new Dictionary<Guid, long> { [Right] = 1 });
        Assert.Equal(1, ledger.AllocatedUnits);
        Assert.Equal(0, ledger.Covered()[demand.Demand.Id]);

        var batch = new Dictionary<Guid, long> { [Right] = 3 };
        ledger.Allocate(batch);
        Assert.Equal(2, batch[Right]);
        Assert.Equal(2, ledger.AllocatedUnits);
        Assert.Equal(1, ledger.Covered()[demand.Demand.Id]);
        Assert.Equal(0, visit.CreateLedger().Covered()[demand.Demand.Id]);
    }

    [Fact]
    public void SharedPartsGoToUrgentDemandBeforeEarlierNormalDemand()
    {
        var normal = Demand(1, [new(Left, "L", 1)]);
        var urgent = Demand(1, normal.Recipe, PrintDemandPriority.Urgent);
        var visit = new PrintVisitDemand(Source([normal, urgent]), new Dictionary<Guid, long>());
        var ledger = visit.CreateLedger();
        var batch = new Dictionary<Guid, long> { [Left] = 1 };
        ledger.Allocate(batch);
        Assert.Empty(batch);
        Assert.Equal(1, ledger.Covered()[urgent.Demand.Id]);
        Assert.Equal(0, ledger.Covered()[normal.Demand.Id]);
    }

    [Fact]
    public void ProposalsReplaceSourceStockAndCountExpectedOutputOnce()
    {
        var demand = Demand(4, [new(Left, "L", 1)]);
        var source = Source([demand]) with
        {
            FreeParts = [new(Left, 4, Today, null)],
            EstimatedParts = [new(Left, 1, Today, Guid.NewGuid())]
        };
        var visit = new PrintVisitDemand(source, new Dictionary<Guid, long> { [Left] = 1 });
        var version = new PrintVersionCandidate(Guid.NewGuid(), "Left", 1, 10, demand.Recipe,
            [new(Guid.NewGuid(), "Printer", 15)]);
        Assert.Equal(2, visit.Propose([version], demand.Recipe, 10).Count);
        Assert.Single(visit.Propose([version], demand.Recipe, 1));
    }

    [Fact]
    public void FixedLotsAreCountedOnceAndNeverBecomePhysicalStock()
    {
        var demand = Demand(3, [new(Left, "L", 1)]);
        PrintPartSupply[] lots = [new(Left, 1, Today, Guid.NewGuid()), new(Right, 2, Today, Guid.NewGuid()),
            new(Right, 4, DateOnly.MaxValue, Guid.NewGuid(), IsUnconfirmed: true)];
        var source = Source([demand]) with { EstimatedParts = lots };
        var visit = new PrintVisitDemand(source, new Dictionary<Guid, long> { [Left] = 1 }, lots);
        Assert.Equal(0, visit.FreeParts[Right]);
        Assert.Equal(2, visit.RemainingExpected[Right]);
        Assert.False(visit.RemainingExpected.ContainsKey(Left));
        var version = new PrintVersionCandidate(Guid.NewGuid(), "Left", 1, 10, demand.Recipe,
            [new(Guid.NewGuid(), "Printer", 15)]);
        Assert.Single(visit.Propose([version], [], 10));
        Assert.Empty(visit.Propose([version], demand.Recipe, 10));
    }

    [Fact]
    public void LateFixedJobDoesNotSuppressTimelyProposal()
    {
        var demand = Demand(1, [new(Left, "L", 1)]);
        var visit = new PrintVisitDemand(Source([demand]), new Dictionary<Guid, long>(),
            [new(Left, 1, Today.AddDays(1), Guid.NewGuid())]);
        var version = new PrintVersionCandidate(Guid.NewGuid(), "Left", 1, 10, demand.Recipe,
            [new(Guid.NewGuid(), "Printer", 15)]);
        Assert.Single(visit.Propose([version], [], 10));
    }

    [Fact]
    public void ForecastCountsOvernightPrintOnlyAfterNextShiftPickup()
    {
        var fixture = PrintVisitPlannerTests.Fixture(1);
        var version = fixture.Versions.First();
        var demand = Demand(1, version.Output, PrintDemandPriority.Urgent);
        var start = Today.ToDateTime(new TimeOnly(9, 0), DateTimeKind.Utc);
        var first = new PrintSchedulePeriod(start, start.AddHours(2));
        var second = new PrintSchedulePeriod(start.AddDays(1), start.AddDays(1).AddHours(2));
        var input = fixture with
        {
            Mix = [], Versions = [version], DemandSource = Source([demand]) with { Versions = [version] },
            Window = fixture.Window with
            {
                Shift = first, ReadyAt = new Dictionary<Guid, DateTime> { [version.Printers.Single().Id] = start }
            }
        };
        var printer = version.Printers.Single().Id;
        PrintSchedulePlacement Pin(DateTime at)
        {
            var run = new PrintRunDto(Guid.NewGuid(), Guid.NewGuid(), "Warehouse", printer, "Printer",
                PrinterType.Unmanaged, Guid.NewGuid(), Guid.NewGuid(), "Other", 1, 120, "other.gcode", [],
                start, at, true, null, null, null, null, null, PrintRunStatus.Assigned, []);
            return new(new(run, [printer], PrintDemandPriority.Normal, null, at),
                new(printer, at, at.AddHours(2), at.AddHours(3), at.AddHours(4), PrintSlotReason.Pinned), true, []);
        }
        int Shortfall(PrintSchedulePlacement[] pins, params PrintSchedulePeriod[] shifts) => PrintScheduleService.ForecastVisits(input, pins,
            shifts, shifts, new Dictionary<Guid, DateTime>(), default).Coverage.Demands.Single().ShortfallByDue;
        Assert.Equal(1, Shortfall([], first));
        Assert.Equal(0, Shortfall([], first, second));
        Assert.Equal(0, Shortfall([Pin(start.AddDays(7))], first, second));
        Assert.Equal(1, Shortfall([Pin(second.Start)], first, second));
    }

    private static PrintDemandInput Demand(int quantity, IReadOnlyList<PrintPartQuantityDto> recipe,
        PrintDemandPriority priority = PrintDemandPriority.Normal) =>
        new(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Kit", quantity,
            Today.AddDays(priority == PrintDemandPriority.Urgent ? 1 : 0), priority, default, null), 0, recipe);

    private static PrintDemandService.ScheduleSource Source(IReadOnlyList<PrintDemandInput> demands) =>
        new(demands, [], new Dictionary<Guid, long>(), [], [], new Dictionary<Guid, long>(), [], [], Today,
            TimeZoneInfo.Utc, demands.ToDictionary(input => input.Demand.CatalogItemId, input => input.Recipe));
}
