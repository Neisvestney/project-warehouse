using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintVisitReplayTests
{
    [Fact]
    public void SavedAndAddedJobsShareBedAndFileCache()
    {
        var input = PrintVisitPlannerTests.Fixture(1);
        var printer = input.Window.ReadyAt.Keys.Single();
        var version = input.Versions[0];
        var start = input.Window.Shift.Start;
        var run = new PrintRunDto(Guid.NewGuid(), Guid.NewGuid(), "Warehouse", printer, "Printer",
            PrinterType.Unmanaged, Guid.NewGuid(), version.Id, "Plate", 1, 45, "job.gcode", version.Output,
            start.AddDays(-1), start.AddHours(-1), false, null, null, null, null, null, PrintRunStatus.Assigned, []);
        var slot = new PrintScheduleSlot(printer, start, start.AddMinutes(45), null, null, default);
        var saved = new PrintSchedulePlacement(new(run, [printer], PrintDemandPriority.Normal, null, null),
            slot, false, []);
        var result = PrintVisitBaseline.Replay(input, [saved],
            [new(version.Id, null, slot with { StartAt = start.AddMinutes(50) })]);
        Assert.Empty(result.Deferred);
        Assert.Equal(2, result.Plan.Visits.Count);
        var first = result.Plan.Visits[0].Cycles.Single();
        Assert.Equal(run.Id, first.Job.RunId);
        Assert.Equal(45, first.Job.DurationMinutes);
        Assert.True(first.Transfer > TimeSpan.Zero);
        Assert.Equal(first.FinishedAt, result.Plan.Visits[1].NotifyAt);
        Assert.Equal(TimeSpan.Zero, result.Plan.Visits[1].Cycles.Single().Transfer);
        Assert.Equal(1, result.Plan.RemovedParts[version.Output[0].PartId]);
    }

    [Fact]
    public void MissBlocksOnlyItsPrinterAndKeepsLaterShiftSeparate()
    {
        var input = PrintVisitPlannerTests.Fixture(2);
        var ids = input.Window.ReadyAt.Keys.ToArray();
        var shift = input.Window.Shift;
        var ready = input.Window.ReadyAt.ToDictionary();
        ready[ids[0]] = shift.End.AddMinutes(-1);
        input = input with { Window = input.Window with { ReadyAt = ready } };
        PlannedPrint Job(int index, DateTime at) =>
            new(input.Versions[0].Id, null, new(ids[index], at, at.AddHours(3), null, null, default));
        var result = PrintVisitBaseline.Replay(input, [], [Job(0, shift.Start), Job(1, shift.Start.AddMinutes(1)),
            Job(0, shift.Start.AddMinutes(2)), Job(1, shift.End)]);
        Assert.Equal(ids[1], result.Plan.Visits.Single().Cycles.Single().Job.PrinterId);
        Assert.Equal(["Outside service window", "Earlier job deferred", "Later shift"],
            result.Deferred.Select(row => row.Reason));
    }
}
