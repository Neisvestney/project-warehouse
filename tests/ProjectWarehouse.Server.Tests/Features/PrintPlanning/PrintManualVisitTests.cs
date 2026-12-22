using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintManualVisitTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Warehouse = Guid.NewGuid();
    private static readonly Guid Version = Guid.NewGuid();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameReadyManualRunsShareTravelAndKeepAllAssignedSlots(bool staggeredSlots)
    {
        var queue = Enumerable.Range(0, 17)
            .Select(i => Placement(Guid.NewGuid(), i, staggeredSlots ? i : 0)).ToArray();
        var snapshot = Snapshot(queue).ScheduleManual(queue.Reverse().ToArray(), TimeZoneInfo.Utc);
        var visit = Assert.Single(snapshot.ManualVisits);

        Assert.Equal(Start, visit.NotifyAt);
        Assert.Equal(Start.AddMinutes(22), visit.ServiceEnd);
        Assert.Equal(queue.Select(p => p.Input.Run.Id), visit.Cycles.Select(c => c.Job.RunId!.Value));
        Assert.Equal(visit.Cycles[^1].PreparationAt, Assert.Single(snapshot.Input.Window.Reservations).End);
        Assert.Empty(snapshot.Waiting);

        var plan = new PrintVisitPlanner(snapshot.Input).Evaluate([]);
        var assigned = PrintVisitAssignments.Create(snapshot, plan, snapshot.OpeningBeds!, _ => Guid.NewGuid());
        Assert.Single(assigned.Visits);
        Assert.Equal(17, assigned.ManualSlots.Count);
        Assert.All(assigned.ManualSlots.Values, slot => Assert.Equal(visit.ServiceEnd, slot!.OperatorStartEndsAt));
    }

    [Fact]
    public void APrinterReadyDuringTheWalkWaitsForTheNextVisit()
    {
        var queue = new[] { Placement(Guid.NewGuid(), 0), Placement(Guid.NewGuid(), 1) };
        var snapshot = Snapshot(queue, secondReady: Start.AddMinutes(1)).ScheduleManual(queue, TimeZoneInfo.Utc);

        Assert.Equal(2, snapshot.ManualVisits.Count);
        Assert.Equal(Start, snapshot.ManualVisits[0].NotifyAt);
        Assert.Equal(Start.AddMinutes(6), snapshot.ManualVisits[1].NotifyAt);
        Assert.Empty(snapshot.Waiting);
    }

    [Fact]
    public void AGroupThatWouldCrossTheBreakKeepsTheFirstRunAndRetriesTheNext()
    {
        var queue = new[] { Placement(Guid.NewGuid(), 0), Placement(Guid.NewGuid(), 1) };
        var afterBreak = Start.AddMinutes(30);
        var snapshot = Snapshot(queue, breaks: [new(Start.AddMinutes(7), afterBreak)])
            .ScheduleManual(queue, TimeZoneInfo.Utc);

        Assert.Equal(2, snapshot.ManualVisits.Count);
        Assert.Equal(Start, snapshot.ManualVisits[0].NotifyAt);
        Assert.Equal(afterBreak, snapshot.ManualVisits[1].NotifyAt);
        Assert.Equal(queue.Select(p => p.Input.Run.Id),
            snapshot.ManualVisits.Select(v => Assert.Single(v.Cycles).Job.RunId!.Value));
        Assert.Empty(snapshot.Waiting);
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(8, true)]
    public void ExtraPickupUsesTheFirstVisitOnlyWhenItFits(int breakStart, bool hasPickup)
    {
        var queue = new[] { Placement(Guid.NewGuid(), 0), Placement(Guid.NewGuid(), 1) };
        var pickup = Guid.NewGuid();
        var snapshot = Snapshot(queue, breaks: [new(Start.AddMinutes(breakStart), Start.AddMinutes(30))])
            .ScheduleManual(queue, TimeZoneInfo.Utc, [pickup]);

        Assert.Equal(2, snapshot.ManualVisits.Count);
        Assert.Equal(Start, snapshot.ManualVisits[0].NotifyAt);
        Assert.Equal(hasPickup ? [pickup] : Array.Empty<Guid>(), snapshot.ManualVisits[0].ExtraPickups);
        Assert.Empty(snapshot.ManualVisits[1].ExtraPickups);
        Assert.Empty(snapshot.Waiting);
    }

    private static PrintSchedulePlacement Placement(Guid printer, int order, int startOffset = 0)
    {
        var run = new PrintRunDto(Guid.NewGuid(), Warehouse, "Warehouse", printer, "Printer", PrinterType.Unmanaged,
            null, Version, "Plate", 1, 30, "test.gcode", [], Start.AddMinutes(-60 + order),
            null, false, null, null, null, null, null, PrintRunStatus.Assigned, []);
        var start = Start.AddMinutes(startOffset);
        return new(new(run, [printer], PrintDemandPriority.Normal, null, null),
            new(printer, start, start.AddMinutes(30), null, null, PrintSlotReason.DuringShift), false, []);
    }

    private static PrintVisitSnapshot Snapshot(IReadOnlyList<PrintSchedulePlacement> queue,
        DateTime? secondReady = null, IReadOnlyList<PrintSchedulePeriod>? breaks = null)
    {
        var printers = queue.Select(p => p.Input.Run.PrinterId).Distinct().ToArray();
        var ready = printers.ToDictionary(id => id, _ => Start);
        if (secondReady is { } time)
            ready[printers[1]] = time;
        var window = new PrintVisitWindow(new(Start, Start.AddHours(4)), 5, 1, 100, Start, Start, ready, [])
        {
            Breaks = breaks ?? []
        };
        var input = new PrintVisitInput(window, printers.ToDictionary(id => id, _ => 0),
            new Dictionary<Guid, PrintVisitFile> { [Version] = new("ab", 100) }, [],
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>(), new Dictionary<Guid, long>(), [],
            new Dictionary<Guid, decimal>(), new(0, 0, 0));
        return new(input, new HashSet<Guid>());
    }
}
