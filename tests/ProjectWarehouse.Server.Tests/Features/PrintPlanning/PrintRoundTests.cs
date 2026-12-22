using System.Text.Json;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintRoundTests
{
    private static readonly DateTime Day = new(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
    private static readonly PrintSchedulePeriod Shift = new(Day.AddHours(7), Day.AddHours(15.5));

    [Theory]
    [InlineData(14, 15, 12, "140055 135832 140651 140259 144221 143809 140024 141919 142003 140319 135311 135953 135311 141442 150025 141102 135552 144333")]
    [InlineData(17, 5, 18, "164915 165224 165015 164915 170059 170404 164956 165408 165032 165031 164939 164956 165030 165031 170013 165031 164619 170141")]
    public void December19RoundOnlyConfirmsFinishedBeds(int hour, int minute, int expected, string moscowTimes)
    {
        var call = Day.AddHours(hour - 3).AddMinutes(minute);
        var rows = moscowTimes.Split(' ').Select(t => Row(call,
            Day.Add(TimeOnly.ParseExact(t, "HHmmss").ToTimeSpan()).AddHours(-3))).ToArray();
        var tasks = rows.Select(r => new PrintOperatorTask(PrintOperatorTaskKind.ReleaseBed, r.Run.Id,
            "A", call, r.Run.Outcome.HasValue, true) { GroupId = "group", GroupNotifyAt = call,
                CanGroupConfirm = expected == 18 }).ToArray();
        var board = new PrintScheduleBoard("Europe/Moscow", Shift.Start, Shift.End, call, true, true,
            [], [Shift], [], rows, [], tasks, WarehousePrintSettings.Default(true));
        var main = Assert.Single(PrintScheduleService.MainRounds(board, [], Shift));
        Assert.Equal(expected, main.ReadyPrinterIds.Count);
        Assert.Equal(18 - expected, main.DelayedPrinterIds.Count);
        Assert.Equal(call, main.PlannedAt);
        var split = PrintScheduleService.SplitDueRounds(board with { MainVisits = [main] });
        Assert.Equal(expected, split.Tasks.Count(t => t.CanGroupConfirm));
        Assert.All(split.Tasks.Where(t => !t.IsReady), t => Assert.Null(t.GroupId));
        var denied = board with { MainVisits = [main], Tasks = tasks.Select(t => t with
            { CanAct = false, CanGroupConfirm = false }).ToArray() };
        Assert.DoesNotContain(PrintScheduleService.SplitDueRounds(denied).Tasks, t => t.CanGroupConfirm);
    }

    [Fact]
    public void DistinctPersistedCallsRemainSeparateForBatchConfirmation()
    {
        var call = Shift.Start.AddHours(1);
        var settings = WarehousePrintSettings.Default(true) with { WalkMinutes = 5, RemovalMinutes = 1 };
        var rows = new[] { Row(call, call.AddMinutes(-4)), Row(call, call.AddMinutes(-1)),
            Row(call, call.AddMinutes(10)) };
        var tasks = rows.Select((r, i) => new PrintOperatorTask(PrintOperatorTaskKind.ReleaseBed,
            r.Run.Id, "A", call.AddMinutes(6 * i), r.Run.Outcome.HasValue, true)
            { GroupId = $"group-{i}", GroupNotifyAt = call.AddMinutes(6 * i) }).ToArray();
        var board = new PrintScheduleBoard("UTC", Shift.Start, Shift.End, call, true, true, [], [Shift],
            [], rows, [], tasks, settings);
        var main = PrintScheduleService.MainRounds(board, [], Shift);
        Assert.Equal(3, main.Count);
        Assert.Single(main[0].ReadyPrinterIds);
        Assert.Equal(call.AddMinutes(12), main[2].PlannedAt);
    }

    [Fact]
    public void SavedIdentitySurvivesRecalculationAndDelayedRemovalPersistsUntilReleased()
    {
        var call = Shift.Start.AddHours(2);
        var row = Row(call, call.AddMinutes(15));
        var runs = new Dictionary<Guid, PrintRunDto> { [row.Run.Id] = row.Run };
        var visit = new PrintVisitForecast(call, call, call, call.AddMinutes(5),
            [new(new(row.Run.PrinterId, "file", 100, 1, 120, RunId: Guid.NewGuid()),
                default, default, call, call, call.AddHours(2))]);
        var plan = new PrintVisitAssignments([visit], [], null, new Dictionary<Guid, PlannedPrint>(),
            new Dictionary<Guid, PrintScheduleSlot?>(), new Dictionary<Guid, DateTime> { [row.Run.Id] = visit.ServiceEnd });
        plan = plan with { Rounds = PrintScheduleService.AnchorRounds(plan, [], runs, Shift.Start, null) };
        var saved = JsonSerializer.Deserialize<PrintVisitAssignments>(JsonSerializer.Serialize(plan))!;
        var revised = PrintScheduleService.AnchorRounds(saved with { Visits = [visit with
            { NotifyAt = call.AddMinutes(10) }] }, saved.Rounds, runs, call, null);
        Assert.Equal(Assert.Single(plan.Rounds).Id, Assert.Single(revised).Id);
        Assert.NotNull(revised[0].ChangeReason);
        var missed = PrintScheduleService.MissedRemovals(saved, runs, call);
        Assert.Equal(call, missed[row.Run.Id]);
        runs[row.Run.Id] = row.Run with { BedReleasedAt = call.AddMinutes(20) };
        Assert.Empty(PrintScheduleService.MissedRemovals(saved with { MissedRemovals = missed },
            runs, call.AddMinutes(21)));
    }

    private static PrintScheduleRun Row(DateTime call, DateTime end)
    {
        var printer = Guid.NewGuid();
        var run = new PrintRunDto(Guid.NewGuid(), Guid.NewGuid(), "Warehouse", printer, "A", PrinterType.Unmanaged,
            null, null, "Plate", null, 120, "file.gcode", [], Shift.Start, null, false, Shift.Start,
            end <= call ? PrintRunOutcome.Completed : null, end <= call ? end : null, null, null,
            PrintRunStatus.Assigned, []);
        return new(run, new(printer, Shift.Start, end, call.AddMinutes(5), null,
            PrintSlotReason.InProgress), false, [], [], []);
    }
}
