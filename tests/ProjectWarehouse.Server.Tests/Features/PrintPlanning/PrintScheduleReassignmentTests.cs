using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintScheduleReassignmentTests
{
    private static readonly Guid AssignedPrinter = Guid.NewGuid();
    private static readonly Guid SparePrinter = Guid.NewGuid();
    private static readonly PrintSchedulePeriod Shift = new(At(9), At(17));
    private static readonly IReadOnlyDictionary<Guid, DateTime> Releases = new Dictionary<Guid, DateTime>();

    [Fact]
    public void ReassignsAnUnavailablePrinterAndKeepsTheNewAssignment()
    {
        var target = AutoRun() with { CompatiblePrinterIds = [SparePrinter] };
        var planner = Planner();
        var baseline = planner.Build([target], [], propose: false);
        Assert.Null(Assert.Single(baseline).Slot);

        var (placements, slots) = PrintScheduleService.ReassignDisruptedRuns(planner, Shift, At(9), TimeZoneInfo.Utc,
            baseline, [], Releases);

        Assert.Equal(SparePrinter, slots[target.Run.Id].PrinterId);
        Assert.Equal(At(9, 15), slots[target.Run.Id].StartAt);
        Assert.Equal(SparePrinter, Assert.Single(placements).Input.Run.PrinterId);
        var (_, nextSlots) = PrintScheduleService.ReassignDisruptedRuns(planner, Shift, At(9), TimeZoneInfo.Utc,
            placements, [], Releases);
        Assert.Empty(nextSlots);
    }

    [Fact]
    public void LeavesTheRunUnscheduledWhenNoCompatiblePrinterIsAvailable()
    {
        var target = AutoRun() with { CompatiblePrinterIds = [] };
        var planner = Planner();
        var baseline = planner.Build([target], [], propose: false);

        var (placements, slots) = PrintScheduleService.ReassignDisruptedRuns(planner, Shift, At(9), TimeZoneInfo.Utc,
            baseline, [], Releases);

        Assert.Empty(slots);
        var unchanged = Assert.Single(placements);
        Assert.Equal(AssignedPrinter, unchanged.Input.Run.PrinterId);
        Assert.Null(unchanged.Slot);
        Assert.Contains(PrintScheduleIssue.PrinterUnavailable, unchanged.Issues);
    }

    [Theory]
    [InlineData(9, 25, 9, 30, 10, 35, false)]
    [InlineData(10, 0, 10, 5, 11, 10, true)]
    public void MovesOnlyForAUsefulImprovementWhenTheAssignedPrinterIsBusy(
        int hour, int minute, int startHour, int startMinute, int readyHour, int readyMinute, bool expectMove)
    {
        var target = AutoRun();
        var occupied = new PrintScheduleOccupancy(AssignedPrinter, At(8), At(hour, minute), 45, null, false, false);
        var planner = Planner();
        var baseline = planner.Build([target], [occupied], propose: false);

        var (placements, slots) = PrintScheduleService.ReassignDisruptedRuns(planner, Shift, At(9), TimeZoneInfo.Utc,
            baseline, [occupied], Releases);

        var delayed = Assert.Single(baseline).Slot!;
        Assert.Equal(At(startHour, startMinute), delayed.StartAt);
        Assert.Equal(At(readyHour, readyMinute), delayed.AvailableAt);
        Assert.Equal(expectMove, slots.ContainsKey(target.Run.Id));
        var resolved = Assert.Single(placements).Slot!;
        Assert.Equal(expectMove ? SparePrinter : AssignedPrinter, resolved.PrinterId);
        Assert.Equal(expectMove ? At(9, 15) : delayed.StartAt, resolved.StartAt);
        Assert.Equal(expectMove ? At(10, 25) : delayed.AvailableAt, resolved.AvailableAt);
    }

    [Fact]
    public void ReassignsForAnEarlierDeadlineEvenWhenTheTimeSavedIsSmall()
    {
        var due = DateOnly.FromDateTime(At(9));
        var target = AutoRun(plannedAt: At(22, 45)) with { DueDate = due };
        var occupied = new PrintScheduleOccupancy(AssignedPrinter, At(22), At(23), 45, null, false, false);
        var overnight = Shift with { End = At(1).AddDays(1) };
        var planner = new PrintSchedulePlanner([overnight], TimeZoneInfo.Utc, At(9), overnight.End,
            WarehousePrintSettings.Default(false) with { PreparationMinutes = 0 }, new Dictionary<Guid, int>());
        var baseline = planner.Build([target], [occupied], propose: false);
        Assert.True(Assert.Single(baseline).Slot!.AvailableAt > At(0).AddDays(1));

        var (_, slots) = PrintScheduleService.ReassignDisruptedRuns(planner, overnight, At(9), TimeZoneInfo.Utc,
            baseline, [occupied], Releases);

        Assert.Equal(SparePrinter, slots[target.Run.Id].PrinterId);
        Assert.True(slots[target.Run.Id].AvailableAt < At(0).AddDays(1));
    }

    [Fact]
    public void DoesNotDelayAnExistingRunOnTheSparePrinter()
    {
        var target = AutoRun() with { CompatiblePrinterIds = [SparePrinter] };
        var booked = AutoRun(plannedAt: At(9, 20));
        booked = booked with
        {
            Run = booked.Run with { PrinterId = SparePrinter, AutoPlanShiftStartAt = null },
            CompatiblePrinterIds = [SparePrinter],
        };
        var planner = Planner();
        var baseline = planner.Build([target, booked], [], propose: false);

        var (placements, slots) = PrintScheduleService.ReassignDisruptedRuns(planner, Shift, At(9), TimeZoneInfo.Utc,
            baseline, [], Releases);

        Assert.Equal(SparePrinter, slots[target.Run.Id].PrinterId);
        Assert.Equal(At(9, 20), Assert.Single(placements, row => row.Input.Run.Id == booked.Run.Id).Slot!.StartAt);
        Assert.True(slots[target.Run.Id].StartAt >= At(9, 20));
    }

    [Theory]
    [InlineData("pinned")]
    [InlineData("commanded")]
    [InlineData("unconfirmed")]
    [InlineData("manual")]
    public void PreservesAssignmentsThatAreIneligibleForAutomaticReassignment(string state)
    {
        var target = AutoRun() with { CompatiblePrinterIds = [SparePrinter] };
        target = target with
        {
            Run = state switch
            {
                "pinned" => target.Run with { IsSchedulePinned = true },
                "commanded" => target.Run with { OperatorStartedAt = At(9) },
                "unconfirmed" => target.Run with { RemoteStartUnconfirmed = true },
                _ => target.Run with { AutoPlanShiftStartAt = null },
            },
        };
        var planner = Planner();
        var baseline = planner.Build([target], [], propose: false);

        var (_, slots) = PrintScheduleService.ReassignDisruptedRuns(planner, Shift, At(9), TimeZoneInfo.Utc,
            baseline, [], Releases);

        Assert.Empty(slots);
    }

    private static PrintScheduleRunInput AutoRun(DateTime? plannedAt = null) =>
        new(new PrintRunDto(Guid.NewGuid(), Guid.NewGuid(), "Warehouse", AssignedPrinter, "Printer",
                PrinterType.Unmanaged, Guid.NewGuid(), Guid.NewGuid(), "Plate", 1, 45, "print.gcode", [], At(8),
                plannedAt ?? At(9, 15), false, null, null, null, null, null, PrintRunStatus.Assigned, [])
            {
                AutoPlanShiftStartAt = Shift.Start,
            },
            [AssignedPrinter, SparePrinter], PrintDemandPriority.Normal, null, At(8));

    private static PrintSchedulePlanner Planner() =>
        new([Shift], TimeZoneInfo.Utc, At(9), At(17),
            WarehousePrintSettings.Default(false) with { PreparationMinutes = 0 }, new Dictionary<Guid, int>());

    private static DateTime At(int hour, int minute = 0) => new(2026, 12, 1, hour, minute, 0, DateTimeKind.Utc);
}
