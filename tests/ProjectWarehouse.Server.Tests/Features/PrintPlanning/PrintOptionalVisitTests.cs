using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintOptionalVisitTests
{
    private static readonly DateTime Start = new(2026, 12, 22, 7, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void WindowIncludesApproachServicePauseTransferPreparationAndPrinting()
    {
        var candidate = Candidate(5, 23);
        var window = Window(candidate);
        var result = Assert.Single(PrintOptionalVisits.Build(window, Start.AddMinutes(50), [candidate]));
        Assert.Equal(Start.AddMinutes(5), result.EarliestAt);
        Assert.Equal(Start.AddMinutes(11), result.LatestAt);
        Assert.Equal(candidate.SourceRunId, Assert.Single(result.RunIds));
    }

    [Fact]
    public void NoSuggestionWhenPrintingCannotFinishOrWouldLeaveReservedBedOccupied()
    {
        var candidate = Candidate(5, 40);
        var window = Window(candidate);
        var main = Start.AddMinutes(50);
        Assert.Empty(PrintOptionalVisits.Build(window, main, [candidate]));
        Assert.Empty(PrintOptionalVisits.Build(window, main,
            [candidate with { Job = candidate.Job with { DurationMinutes = 10 }, ReservedAt = main.AddMinutes(2) }]));
    }

    [Fact]
    public void RecoveryMustFitWithOtherTablesAtNextVisit()
    {
        var candidate = Candidate(0, 15);
        var window = Window(candidate);
        var main = window.Shift.End.AddMinutes(-8);
        Assert.Single(PrintOptionalVisits.Build(window, main, [candidate]));
        Assert.Empty(PrintOptionalVisits.Build(window, main, [candidate], new HashSet<Guid> { Guid.NewGuid() }));
        Assert.Single(PrintOptionalVisits.Build(window, main, [candidate], new HashSet<Guid> { candidate.Job.PrinterId }));
    }

    [Fact]
    public void SuggestionsDoNotCrossReservationsOrUnattendedBreaks()
    {
        var candidate = Candidate(0, 15);
        var window = Window(candidate) with
        {
            Reservations = [new(Start.AddMinutes(1), Start.AddMinutes(20))]
        };
        var main = Start.AddMinutes(70);
        Assert.Equal(Start.AddMinutes(20),
            Assert.Single(PrintOptionalVisits.Build(window, main, [candidate])).EarliestAt);
        window = window with
        {
            Breaks = [new(Start.AddMinutes(38), Start.AddMinutes(50))],
            AllowUnattendedPrinting = false
        };
        Assert.Empty(PrintOptionalVisits.Build(window, main, [candidate]));
    }

    [Fact]
    public void OverlappingWindowsOnlyCombineWhenSharedGatewayCanFinishBothUploads()
    {
        var first = Candidate(0, 15);
        var second = Candidate(2, 15);
        var window = Window(first, second);
        var candidates = new[] { first, second };
        var result = Assert.Single(PrintOptionalVisits.Build(window, Start.AddMinutes(45), candidates));
        Assert.Equal(2, result.PrinterIds.Count);
        Assert.Equal(Start.AddMinutes(2), result.EarliestAt);
        Assert.Equal(2, PrintOptionalVisits.Build(window, Start.AddMinutes(34), candidates).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BoardUsesConcreteUnpinnedWorkAfterFailedOrLatePrint(bool failed)
    {
        var candidate = Candidate(5, 23);
        var printer = candidate.Job.PrinterId;
        var nextId = Guid.NewGuid();
        var main = Start.AddMinutes(50);
        var scheduled = Start.AddMinutes(60);
        var source = Run(candidate.SourceRunId) with
        {
            StartedAt = Start.AddHours(-1),
            EndedAt = failed ? Start.AddMinutes(5) : null,
            Outcome = failed ? PrintRunOutcome.Failed : null
        };
        var current = new PrintScheduleRun(source,
            new(printer, source.StartedAt.Value, Start.AddMinutes(5), null, null, PrintSlotReason.InProgress),
            false, [printer], [], []);
        var next = new PrintScheduleRun(Run(nextId),
            new(printer, scheduled, scheduled.AddMinutes(30), null, null, PrintSlotReason.DuringShift),
            false, [printer], [], []);
        var board = new PrintScheduleBoard("UTC", Start, Start.AddHours(2), Start, true, true, [], [], [],
            [current, next], [], [], WarehousePrintSettings.Default(true))
        {
            MainVisits =
            [
                new("missed", Start.AddMinutes(-5), null, [printer], [], [printer], [source.Id], null, false),
                new("next", main, null, [printer], [], [], [], null, false)
            ]
        };
        var visit = new PrintVisitForecast(scheduled, scheduled, scheduled, scheduled,
            [new(candidate.Job with { RunId = nextId }, default, default, scheduled, scheduled, scheduled)]);
        var assignments = new PrintVisitAssignments([visit], [], null, new Dictionary<Guid, PlannedPrint>(),
            new Dictionary<Guid, PrintScheduleSlot?>(), new Dictionary<Guid, DateTime>());

        var result = Assert.Single(PrintOptionalVisits.Build(board, [assignments], Window(candidate)));
        Assert.Equal(source.Id, Assert.Single(result.RunIds));
        Assert.Equal(failed ? "Срыв печати" : "Задержка печати", result.Reason);
        var skipped = assignments with { SkippedRemovals = [source.Id] };
        Assert.Empty(PrintOptionalVisits.Build(board, [skipped], Window(candidate)));
        var moved = board with { MainVisits = [board.MainVisits[1]] };
        var remembered = assignments with { MissedRemovals = new Dictionary<Guid, DateTime>
            { [source.Id] = Start.AddMinutes(-5) } };
        Assert.Single(PrintOptionalVisits.Build(moved, [remembered], Window(candidate)));
        Assert.Empty(PrintOptionalVisits.Build(board with { Runs = [current, next with { IsPinned = true }] },
            [assignments], Window(candidate)));

        PrintRunDto Run(Guid id) => new(id, Guid.NewGuid(), "Warehouse", printer, "A", PrinterType.Unmanaged,
            null, null, "Plate", null, 23, "file.gcode", [], Start, null, false, null, null, null, null, null,
            PrintRunStatus.Assigned, []);
    }

    private static PrintOptionalVisitCandidate Candidate(int ready, int duration) =>
        new(Guid.NewGuid(), new(Guid.NewGuid(), "ab", 20, 4, duration), Start.AddMinutes(ready), true);

    private static PrintVisitWindow Window(params PrintOptionalVisitCandidate[] candidates) =>
        new PrintVisitWindow(new PrintSchedulePeriod(Start, Start.AddHours(2)), 4, 3, 10, Start, Start,
            candidates.ToDictionary(c => c.Job.PrinterId, _ => Start), [])
        {
            BetweenRunsMinutes = 3
        };
}
