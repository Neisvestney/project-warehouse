using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintDemandPlannerTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);
    private static readonly Guid Right = Guid.NewGuid();
    private static readonly Guid Left = Guid.NewGuid();
    private static readonly PrintDemandPrinter Printer = new(Guid.NewGuid(), "1", 125);

    [Theory]
    [InlineData(1, 0, 50, 50, 50)]
    [InlineData(1, 24, 38, 62, 62)]
    [InlineData(2, 0, 67, 33, 33)]
    public void LimitedProposalBalancesKitOutput(
        int rightPerKit, int availableRight, int rightRuns, int leftRuns, int proposedKits)
    {
        var demand = Demand(88, rightPerKit);
        var right = Version(Right, 3);
        var left = Version(Left, 1);
        PrintPartSupply[] available = availableRight == 0 ? [] : [new(Right, availableRight, Today, null)];

        var plan = PrintDemandPlanner.Calculate([demand], new Dictionary<Guid, long>(), [], available,
            [right, left], new Dictionary<Guid, long>(), Today);

        Assert.True(plan.BatchLimitReached);
        Assert.Equal(rightRuns, plan.Batches.Where(batch => batch.PlateVersionId == right.Id).Sum(batch => batch.RunCount));
        Assert.Equal(leftRuns, plan.Batches.Where(batch => batch.PlateVersionId == left.Id).Sum(batch => batch.RunCount));
        Assert.Equal(proposedKits, Assert.Single(plan.Demands).ProposedQuantity);
        Assert.Equal(availableRight == 0 ? right.Id : left.Id, plan.Batches[0].PlateVersionId);
        Assert.Equal(availableRight == 0 ? left.Id : right.Id, plan.Batches[1].PlateVersionId);
    }

    [Fact]
    public void MissingCompatiblePlateDoesNotBlockOtherParts()
    {
        var demand = Demand(3, 1);
        var right = Version(Right, 3);
        var left = Version(Left, 1) with { Printers = [] };

        var plan = PrintDemandPlanner.Calculate([demand], new Dictionary<Guid, long>(), [], [],
            [right, left], new Dictionary<Guid, long>(), Today);

        Assert.False(plan.BatchLimitReached);
        var batch = Assert.Single(plan.Batches);
        Assert.Equal(right.Id, batch.PlateVersionId);
        Assert.Equal(3, batch.RunCount);
        Assert.Equal(Left, Assert.Single(Assert.Single(plan.Demands).MissingParts).PartId);
    }

    [Fact]
    public void ThroughputUsesCycleMinutesInsteadOfPrintMinutes()
    {
        var demand = Demand(1, 1) with { Recipe = [new(Right, "Right", 1)] };
        var shortPrint = Version(Right, 2) with
        {
            DurationMinutes = 10,
            Printers = [Printer with { CycleMinutes = 60 }],
        };
        var shortCycle = Version(Right, 1) with
        {
            DurationMinutes = 15,
            Printers = [Printer with { CycleMinutes = 30 }],
        };

        var plan = PrintDemandPlanner.Calculate([demand], new Dictionary<Guid, long>(), [], [],
            [shortPrint, shortCycle], new Dictionary<Guid, long>(), Today);

        var batch = Assert.Single(plan.Batches);
        Assert.Equal(shortCycle.Id, batch.PlateVersionId);
        Assert.Equal(shortCycle.DurationMinutes, batch.DurationMinutes);
    }

    [Fact]
    public void ChoosesPrinterByQueueAndCycleThenAddsTheFullCycleToLoad()
    {
        var demand = Demand(3, 1) with { Recipe = [new(Right, "Right", 1)] };
        var fast = Printer with { CycleMinutes = 20 };
        var slow = new PrintDemandPrinter(Guid.NewGuid(), "Slow", 55);
        var version = Version(Right, 1) with { DurationMinutes = 10, Printers = [slow, fast] };

        var plan = PrintDemandPlanner.Calculate([demand], new Dictionary<Guid, long>(), [], [],
            [version], new Dictionary<Guid, long> { [fast.Id] = 25 }, Today);

        Assert.Equal(new[] { fast.Id, slow.Id, fast.Id }, plan.Batches.Select(batch => batch.PrinterId));
    }

    [Fact]
    public void KitWithUnconfirmedPartsHasCoverageWithoutAnAvailabilityDate()
    {
        var demand = Demand(1, 1);
        var confirmedRun = Guid.NewGuid();
        var unconfirmedRun = Guid.NewGuid();
        var ready = Today.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc);
        var source = new PrintDemandService.ScheduleSource([demand], [], new Dictionary<Guid, long>(), [],
            [Version(Right, 1), Version(Left, 1)], new Dictionary<Guid, long>(),
            [new(Right, 1, Today, confirmedRun, ready),
                new(Left, 1, DateOnly.MaxValue, unconfirmedRun, IsUnconfirmed: true)],
            [confirmedRun, unconfirmedRun], Today, TimeZoneInfo.Utc);

        var plan = source.Calculate(new Dictionary<Guid, DateTime> { [confirmedRun] = ready });

        var coverage = Assert.Single(plan.Demands);
        Assert.Equal(1, coverage.UnscheduledAssignedQuantity);
        Assert.Equal(0, coverage.LateAssignedQuantity);
        Assert.Equal(2, plan.RunAllocations.Count);
        Assert.Empty(plan.AssignedAvailability);
        Assert.Empty(plan.Batches);
    }

    private static PrintDemandInput Demand(int quantity, int rightPerKit) =>
        new(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Kit", quantity, Today,
            PrintDemandPriority.Normal, Today.ToDateTime(TimeOnly.MinValue), null), 0,
            [new(Right, "Right", rightPerKit), new(Left, "Left", 1)]);

    private static PrintVersionCandidate Version(Guid part, int number) =>
        new(Guid.NewGuid(), part == Right ? "Right" : "Left", number, 120,
            [new(part, part == Right ? "Right" : "Left", 1)], [Printer]);
}
