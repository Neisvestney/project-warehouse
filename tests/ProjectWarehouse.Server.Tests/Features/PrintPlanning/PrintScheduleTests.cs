using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintScheduleTests
{
    private static readonly Guid Printer = Guid.NewGuid();
    private static readonly Guid Alternative = Guid.NewGuid();
    private static readonly Guid Warehouse = Guid.NewGuid();

    [Theory]
    [InlineData(PrinterConnectionStatus.Online, "ready", 0, true)]
    [InlineData(PrinterConnectionStatus.Online, "error", 0, false)]
    [InlineData(PrinterConnectionStatus.PrinterUnavailable, null, 0, false)]
    [InlineData(PrinterConnectionStatus.Online, "ready", 1, false)]
    [InlineData(PrinterConnectionStatus.Online, "ready", null, false)]
    public void RemoteStartRequiresCurrentGatewayObservation(PrinterConnectionStatus connection,
        string? activity, int? reconnectMinutes, bool allowed)
    {
        var now = At(1, 10);
        Assert.Equal(allowed, PrintScheduleService.AllowsRemoteStart(connection, activity, now,
            reconnectMinutes is int minutes ? now.AddMinutes(minutes) : null));
    }

    [Fact]
    public void ReadinessRequiresFreshIdleTelemetryAndFreeBed()
    {
        var now = At(1, 10);
        var status = new PrinterStatusDto(Printer, PrinterConnectionStatus.Online, now, false, "ready",
            null, false, false, null);
        Assert.True(PrinterReadinessService.IsFree(status, now));
        Assert.False(PrinterReadinessService.IsFree(status with { PreviouslyObserved = true }, now));
        Assert.False(PrinterReadinessService.IsFree(status with { Activity = null }, now));
        Assert.False(PrinterReadinessService.IsFree(status with { Activity = "printing" }, now));
        Assert.False(PrinterReadinessService.IsFree(status with { BedOccupied = true }, now));
        Assert.False(PrinterReadinessService.IsFree(status with { Connection = null }, now));
        Assert.False(PrinterReadinessService.IsFree(status, now.AddMinutes(3)));
    }

    [Fact]
    public void SeventeenApprovalsQueueTogetherWithoutOperatorStarts()
    {
        var now = At(1, 9);
        var ids = Enumerable.Range(0, 17).Select(_ => Guid.NewGuid()).ToArray();
        var jobs = ids.Select((id, i) => Input(id, 30, plannedAt: now.AddMinutes(i + 1)))
            .Select(row => row with { Run = row.Run with { CanStartRemotely = true } }).ToArray();
        var manual = Input(Printer, 30, plannedAt: now);
        PrintSchedulePeriod[] periods = [new(now, At(1, 17))];
        var queue = PrintGatewayQueue.Empty with
        {
            GatewayByPrinter = ids.ToDictionary(id => id, _ => Warehouse),
            TransferBytes = jobs.ToDictionary(row => row.Run.Id, _ => 100L),
            FreeAt = new Dictionary<Guid, DateTime> { [Warehouse] = now.AddMinutes(2) },
        };
        var source = new PrintScheduleService.ScheduleSource(Warehouse, TimeZoneInfo.Utc, At(1, 0), At(2, 0),
            now, true, periods, periods, ids.Select(id => new PrintSchedulePrinter(id, "Test",
                PrinterType.FlashForgeAdventurer5M, true)).ToArray(), [manual, .. jobs], [],
            new([], [], new Dictionary<Guid, long>(), [], [], new Dictionary<Guid, long>(), [], [],
                DateOnly.FromDateTime(now), TimeZoneInfo.Utc, new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>()),
            WarehousePrintSettings.Default(true) with { RemovalMinutes = 1 }, new Dictionary<Guid, DateTime>(),
            [], [], null, false) { ApprovedPrinters = ids.ToHashSet(), GatewayQueue = queue, TransferRate = 100 };
        var plan = source.Build(false);
        var candidates = PrinterReadinessService.Candidates(source);
        Assert.Equal(17, candidates.Count);
        for (var i = 0; i < jobs.Length; i++)
        {
            var row = plan.Runs.Single(row => row.Run.Id == candidates[ids[i]]);
            Assert.Equal(now, row.Slot!.StartAt);
            Assert.Null(row.Slot.OperatorStartEndsAt);
            Assert.Equal(now.AddMinutes(13 + i), row.Slot.PrintStartAt);
        }
        var tasks = PrintScheduleService.RunTasks(source, plan, true, false);
        Assert.Equal(manual.Run.Id, Assert.Single(tasks, t => t.Kind == PrintOperatorTaskKind.Start).Id);
        Assert.Equal(candidates, PrinterReadinessService.Candidates(source with { AsOf = now.AddMinutes(1) }));
        var pinned = jobs[0] with { Run = jobs[0].Run with { IsSchedulePinned = true } };
        Assert.Empty(PrinterReadinessService.Candidates(source with { Inputs = [pinned] }));
        Assert.Empty(PrinterReadinessService.Candidates(source with { AsOf = At(1, 16, 59) }));
    }

    [Fact]
    public void ShiftSummaryKeepsOnlyManualWorkInCalledVisit()
    {
        var now = At(1, 9);
        var window = new PrintVisitWindow(new(now, At(1, 17)), 5, 1, 100, now, now,
            new Dictionary<Guid, DateTime> { [Printer] = now, [Alternative] = now }, []);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var visit = new PrintVisitSimulation(window).TryAppend([
            new(Printer, "a", 100, 1, 30, RunId: first),
            new(Alternative, "b", 100, 1, 30, RunId: second)])!;
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            Period = window.Shift,
            Assignments = new { Visits = new[] { visit }, ManualPickups = Array.Empty<PrintVisitPickup>(),
                Metrics = new { LaborMinutes = 7 } }
        });
        var settings = WarehousePrintSettings.Default(true) with { RemovalMinutes = 1 };
        var automatic = new HashSet<Guid> { first };
        var mixed = PrintScheduleService.ReadShiftPlan(json, now, automatic, settings)!;
        Assert.Equal(Alternative, Assert.Single(Assert.Single(mixed.Visits).PrinterIds));
        Assert.Equal(6m, mixed.LaborMinutes);
        automatic.Add(second);
        var unattended = PrintScheduleService.ReadShiftPlan(json, now, automatic, settings)!;
        Assert.Empty(unattended.Visits);
        Assert.Equal(0m, unattended.LaborMinutes);
    }

    [Fact]
    public void GatewayQueuesRespectCacheRetryAndIndependentTransfers()
    {
        var now = At(1, 9);
        var first = Guid.NewGuid();
        var cached = Guid.NewGuid();
        var retry = Guid.NewGuid();
        var parallel = Guid.NewGuid();
        var queue = PrintGatewayQueue.Forecast([
            new(first, Printer, 300, now, null),
            new(cached, Printer, 0, now.AddSeconds(1), null),
            new(retry, Printer, 100, now, now.AddMinutes(5)),
            new(parallel, Alternative, 100, now, null)
        ], now, 100);
        Assert.Equal(now, queue.PreparedAt[cached]);
        Assert.Equal(now.AddMinutes(3), queue.PreparedAt[first]);
        Assert.Equal(now.AddMinutes(6), queue.FreeAt[Printer]);
        Assert.Equal(now.AddMinutes(1), queue.FreeAt[Alternative]);
    }

    [Fact]
    public void ApprovedPrinterWaitsForRunnableJobAndRespectsBreaks()
    {
        var now = At(1, 10);
        var input = Input(Printer, 30, plannedAt: now);
        var remote = input with { Run = input.Run with { CanStartRemotely = true } };
        PrintSchedulePeriod[] periods = [new(At(1, 8), At(1, 12)), new(At(1, 13), At(1, 18))];
        var source = new PrintScheduleService.ScheduleSource(Warehouse, TimeZoneInfo.Utc, At(1, 0), At(2, 0),
            now, true, periods, periods, [new(Printer, "Printer", PrinterType.FlashForgeAdventurer5M, true)],
            [], [], new([], [], new Dictionary<Guid, long>(), [], [], new Dictionary<Guid, long>(), [], [],
                DateOnly.FromDateTime(now), TimeZoneInfo.Utc, new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>()),
            WarehousePrintSettings.Default(false), new Dictionary<Guid, DateTime>(), [], [], null, false);

        Assert.Empty(PrinterReadinessService.Candidates(source));
        Assert.Empty(PrinterReadinessService.Candidates(source with { Inputs = [input] }));
        source = source with { Inputs = [remote] };
        Assert.Equal(input.Run.Id, PrinterReadinessService.Candidates(source)[Printer]);
        Assert.Empty(PrinterReadinessService.Candidates(source with { AsOf = At(1, 12) }));
        Assert.Empty(PrinterReadinessService.Candidates(source with { AsOf = At(1, 18) }));
    }

    [Fact]
    public void ReleasedRunKeepsItsInspectionGroupAcrossReplanning()
    {
        var run = Input(Printer, duration: 30, startedAt: At(1, 8)).Run with
        {
            Outcome = PrintRunOutcome.Completed,
            BedReleasedAt = At(1, 10),
            ReleaseGroupId = "visit-original",
            ReleaseGroupNotifyAt = At(1, 9),
        };

        var group = PrintScheduleService.ResolveInspectionGroup(run, "visit-next", At(1, 11), null);
        Assert.Equal("visit-original", group.Id);
        Assert.Equal(At(1, 9), group.NotifyAt);
        Assert.True(group.Ready);
    }

    [Fact]
    public void LegacyInspectionWithoutPlanHasStableGroupAndNoInventedTime()
    {
        var run = Input(Printer, duration: 30, startedAt: At(1, 8)).Run with
        {
            Outcome = PrintRunOutcome.Completed,
            BedReleasedAt = At(1, 10),
        };

        var group = PrintScheduleService.ResolveInspectionGroup(run, null, null, null);
        Assert.Equal($"released-{run.Id}", group.Id);
        Assert.Null(group.NotifyAt);
        Assert.True(group.Ready);
    }

    [Fact]
    public void GroupReadinessRequiresActualOutcomeAndClearBedBeforeStart()
    {
        var outgoing = Input(Printer, duration: 30, startedAt: At(1, 8)).Run;
        var started = Input(Alternative, duration: 30, startedAt: At(1, 9)).Run;
        var groupStarts = new HashSet<Guid> { started.Id };

        Assert.Equal((false, false), PrintScheduleService.EvaluateGroupReadiness(false,
            [outgoing, started], groupStarts));
        Assert.Equal((true, false), PrintScheduleService.EvaluateGroupReadiness(false,
            [outgoing with { Outcome = PrintRunOutcome.Completed }, started], groupStarts));
        Assert.Equal((true, true), PrintScheduleService.EvaluateGroupReadiness(false, [started], groupStarts));
        Assert.Equal((false, false), PrintScheduleService.EvaluateGroupReadiness(true, [started], groupStarts));
    }

    [Fact]
    public void LunchDoesNotStartANewShiftOrRepeatOffsets()
    {
        var settings = WarehousePrintSettings.Default(true) with
        {
            ShiftStartOffsetMinutes = 10, ShiftEndOffsetMinutes = 15
        };
        var windows = PrintScheduleService.ServiceWindows([new(At(1, 10), At(1, 13)),
            new(At(1, 14), At(1, 18)), new(At(2, 10), At(2, 18))], TimeZoneInfo.Utc, settings, At(3, 0));
        var today = new PrintSchedulePeriod(At(1, 10, 10), At(1, 17, 45));
        Assert.Equal(today, PrintScheduleService.NextShift(windows, At(1, 9), At(3, 0), TimeZoneInfo.Utc));
        Assert.Equal(windows[2], PrintScheduleService.NextShift(windows, At(1, 13, 30), At(3, 0), TimeZoneInfo.Utc));
        Assert.Equal(new PrintSchedulePeriod(At(1, 13), At(1, 14)),
            Assert.Single(PrintScheduleService.ShiftBreaks(windows, today)));
    }

    [Fact]
    public void ShiftBeginningRetainsItsAutoRunsAndAdvancesPlanningWindow()
    {
        var first = new PrintSchedulePeriod(At(1, 9), At(1, 17));
        var second = new PrintSchedulePeriod(At(2, 9), At(2, 17));
        var run = Input(Printer, duration: 30).Run with { AutoPlanShiftStartAt = first.Start };

        Assert.Equal(first, PrintScheduleService.NextShift([first, second], At(1, 8, 59), At(4, 0), TimeZoneInfo.Utc));
        Assert.True(PrintScheduleService.CanReplace(run, At(1, 8, 59)));
        Assert.Equal(second, PrintScheduleService.NextShift([first, second], first.Start, At(4, 0), TimeZoneInfo.Utc));
        Assert.False(PrintScheduleService.CanReplace(run, first.Start));
        Assert.False(PrintScheduleService.CanReplace(run with { OperatorStartedAt = At(1, 8, 50) }, At(1, 8, 59)));
    }

    [Fact]
    public void ReopeningAfternoonKeepsLunchAndLeavesTomorrowAlone()
    {
        var date = DateOnly.FromDateTime(At(1, 10));
        var tomorrow = new PrintSchedulePeriod(At(2, 10), At(2, 18));
        var windows = new List<PrintSchedulePeriod> { new(At(1, 10), At(1, 13)), new(At(1, 14), At(1, 18)), tomorrow };
        var gaps = PrintScheduleService.ShiftBreaks(windows, new(At(1, 10), At(1, 18)));
        PrintScheduleService.ReplaceDay(windows, date, TimeZoneInfo.Utc, new(At(1, 10), At(1, 13)), gaps);
        Assert.Equal(2, windows.Count);
        PrintScheduleService.ReplaceDay(windows, date, TimeZoneInfo.Utc, new(At(1, 9), At(1, 18, 20)), gaps);
        Assert.Equal(new PrintSchedulePeriod(At(1, 9), At(1, 13)), windows[0]);
        Assert.Equal(new PrintSchedulePeriod(At(1, 14), At(1, 18, 20)), windows[1]);
        Assert.Equal(tomorrow, windows[2]);
    }

    [Fact]
    public void ContinuousSchedulePlansTheNextLocalCalendarDay()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
        var endsAt = At(10, 21);
        var shift = PrintScheduleService.NextShift([new(At(1, 0), endsAt)], At(2, 12), endsAt, zone);

        Assert.Equal(new PrintSchedulePeriod(At(2, 21), At(3, 21)), shift);
    }

    [Theory]
    [InlineData(PrintRunOutcome.Completed)]
    [InlineData(PrintRunOutcome.Failed)]
    public void CurrentShiftFillsAnEarlyReleaseWithDemandThenMixBeforeTheNextCommitment(PrintRunOutcome outcome)
    {
        var demandItem = Guid.NewGuid();
        var mixItem = Guid.NewGuid();
        var neededPart = new PrintPartQuantityDto(Guid.NewGuid(), "Needed part", 1);
        var mixPart = new PrintPartQuantityDto(Guid.NewGuid(), "Mix part", 1);
        var demand = new PrintDemandInput(new PrintDemandDto(Guid.NewGuid(), Warehouse, demandItem, "Product",
            1, new(2026, 12, 1), PrintDemandPriority.Urgent, At(1, 8), null), 0, [neededPart]);
        var demandPlate = new PrintVersionCandidate(Guid.NewGuid(), "Replacement", 1, 35, [neededPart],
            [new(Printer, "Printer", 45)]);
        var mixPlate = new PrintVersionCandidate(Guid.NewGuid(), "Mix", 1, 35, [mixPart],
            [new(Printer, "Printer", 45)]);
        var now = At(1, 10, 30);
        var shift = new PrintSchedulePeriod(At(1, 9), At(1, 14));
        var next = new PrintSchedulePeriod(At(2, 9), At(2, 14));
        var previous = Input(Printer, 180, startedAt: At(1, 9));
        previous = previous with
        {
            Run = previous.Run with { Outcome = outcome, EndedAt = At(1, 10, 15), BedReleasedAt = now },
        };
        var booked = Input(Printer, 110, plannedAt: At(1, 12, 5), pinned: true);
        var planner = Planner(now, false, shift, next);
        var releases = new Dictionary<Guid, DateTime> { [Printer] = now };
        var reserved = planner.Build([previous, booked], [], propose: false, latestReleases: releases);
        var source = new PrintDemandService.ScheduleSource([demand], [], new Dictionary<Guid, long>(), [],
            [demandPlate, mixPlate], new Dictionary<Guid, long>(), [], [], new(2026, 12, 1), TimeZoneInfo.Utc,
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [demandItem] = [neededPart], [mixItem] = [mixPart] });
        var current = new PrintShiftPlanner(planner, shift, source, reserved, [], releases, earliestStart: now);

        current.CoverDemands();
        var mix = current.FillMix([new(mixItem, 100)], new Dictionary<Guid, decimal>());

        Assert.Collection(current.Prints, row =>
        {
            Assert.Equal(demandPlate.Id, row.VersionId);
            Assert.Equal(now, row.Slot.StartAt);
        }, row =>
        {
            Assert.Equal(mixPlate.Id, row.VersionId);
            Assert.Equal(mixItem, row.MixCatalogItemId);
            Assert.True(row.Slot.ReleaseAt <= booked.Run.PlannedStartAt);
        });
        Assert.Equal(1, mix[mixItem].Quantity);

        var upcoming = new PrintShiftPlanner(planner, next, source, reserved, [], releases);
        upcoming.ReserveEarlierPrints(current.Prints);
        upcoming.CoverDemands();

        Assert.Empty(upcoming.Prints);
        Assert.Equal(0, Assert.Single(upcoming.Coverage().Demands).ShortfallByDue);
    }

    [Fact]
    public void CurrentShiftMixUsesConfirmedOutputToChooseWhatToPrintNext()
    {
        var firstItem = Guid.NewGuid();
        var secondItem = Guid.NewGuid();
        var firstPart = new PrintPartQuantityDto(Guid.NewGuid(), "First part", 1);
        var secondPart = new PrintPartQuantityDto(Guid.NewGuid(), "Second part", 1);
        var firstPlate = new PrintVersionCandidate(Guid.NewGuid(), "First plate", 1, 45, [firstPart],
            [new(Printer, "Printer", 55)]);
        var secondPlate = new PrintVersionCandidate(Guid.NewGuid(), "Second plate", 1, 45, [secondPart],
            [new(Printer, "Printer", 55)]);
        var shift = new PrintSchedulePeriod(At(1, 9), At(1, 17));
        var now = At(1, 15, 45);
        var source = new PrintDemandService.ScheduleSource([], [], new Dictionary<Guid, long>(),
            [new(firstPart.PartId, 10, new(2026, 12, 1), null)], [firstPlate, secondPlate],
            new Dictionary<Guid, long>(), [], [], new(2026, 12, 1), TimeZoneInfo.Utc,
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>
                { [firstItem] = [firstPart], [secondItem] = [secondPart] });
        var plan = new PrintShiftPlanner(Planner(now, false, shift), shift, source, [], [],
            new Dictionary<Guid, DateTime>(), earliestStart: now);

        var mix = plan.FillMix([new(firstItem, 50), new(secondItem, 50)], new Dictionary<Guid, decimal>(),
            new Dictionary<Guid, int> { [firstItem] = 10 });

        Assert.Equal(secondPlate.Id, Assert.Single(plan.Prints).VersionId);
        Assert.Equal(10, mix[firstItem].Quantity);
        Assert.Equal(1, mix[secondItem].Quantity);
    }

    [Fact]
    public void UpcomingShiftMixCountsOutputFromAnAlreadyStartedEarlyRun()
    {
        var firstItem = Guid.NewGuid();
        var secondItem = Guid.NewGuid();
        var firstPart = new PrintPartQuantityDto(Guid.NewGuid(), "First part", 1);
        var secondPart = new PrintPartQuantityDto(Guid.NewGuid(), "Second part", 1);
        var now = At(1, 8, 30);
        var shift = new PrintSchedulePeriod(At(1, 9), At(1, 10, 15));
        var early = Input(Printer, 10, startedAt: now, plannedAt: shift.Start);
        early = early with { Run = early.Run with
        {
            AutoPlanShiftStartAt = shift.Start, AutoPlanMixCatalogItemId = firstItem,
        } };
        var versions = new[] { firstPart, secondPart }.Select(part => new PrintVersionCandidate(
            Guid.NewGuid(), part.PartName, 1, 45, [part], [new(Alternative, "Alternative", 45)])).ToArray();
        var source = new PrintDemandService.ScheduleSource([], [], new Dictionary<Guid, long>(), [], versions,
            new Dictionary<Guid, long>(), [new(firstPart.PartId, 1, new(2026, 12, 1), early.Run.Id)], [],
            new(2026, 12, 1), TimeZoneInfo.Utc, new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>
                { [firstItem] = [firstPart], [secondItem] = [secondPart] });
        var planner = Planner(now, false, shift);
        var reserved = planner.Build([early], [], propose: false);
        var plan = new PrintShiftPlanner(planner, shift, source, reserved, [], new Dictionary<Guid, DateTime>());

        var result = plan.FillMix([new(firstItem, 50), new(secondItem, 50)], new Dictionary<Guid, decimal>());

        Assert.Equal(1, result[firstItem].Quantity);
        Assert.Equal(secondItem, Assert.Single(plan.Prints).MixCatalogItemId);
    }

    [Fact]
    public void DistantDemandTakesAvailableSlotsInTheNextShift()
    {
        var item = Guid.NewGuid();
        var part = new PrintPartQuantityDto(Guid.NewGuid(), "Part", 1);
        var demand = new PrintDemandInput(new PrintDemandDto(Guid.NewGuid(), Warehouse, item, "Product",
            5, new(2026, 12, 6), PrintDemandPriority.Normal, At(1, 8), null), 0, [part]);
        var version = new PrintVersionCandidate(Guid.NewGuid(), "Plate", 1, 110, [part], [new(Printer, "Printer", 115)]);
        var source = new PrintDemandService.ScheduleSource([demand], [], new Dictionary<Guid, long>(), [],
            [version], new Dictionary<Guid, long>(), [], [], new(2026, 12, 1), TimeZoneInfo.Utc,
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [item] = [part] });
        var shift = new PrintSchedulePeriod(At(2, 9), At(2, 17));
        var planner = Planner(At(1, 9), false, shift, new PrintSchedulePeriod(At(3, 9), At(3, 17)));
        var plan = new PrintShiftPlanner(planner, shift, source, [], [],
            new Dictionary<Guid, DateTime>());

        plan.CoverDemands();

        Assert.Equal(4, plan.Prints.Count);
        Assert.Equal(1, Assert.Single(plan.Coverage().Demands).ShortfallByDue);
        Assert.All(plan.Prints, row => Assert.InRange(row.Slot.StartAt, shift.Start, shift.End.AddMinutes(-1)));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 0)]
    public void EarlierShiftAddsAReplacementOnlyIfItCanMeetTheDueDate(int dueDay, int replacementCount)
    {
        var item = Guid.NewGuid();
        var part = new PrintPartQuantityDto(Guid.NewGuid(), "Part", 1);
        var demand = new PrintDemandInput(new PrintDemandDto(Guid.NewGuid(), Warehouse, item, "Product",
            1, new(2026, 12, dueDay), PrintDemandPriority.Normal, At(1, 8), null), 0, [part]);
        var version = new PrintVersionCandidate(Guid.NewGuid(), "Plate", 1, 60, [part], [new(Printer, "Printer", 65)]);
        var late = Input(Printer, 60, plannedAt: At(3, 9), pinned: true);
        var lateSlot = new PrintScheduleSlot(Printer, At(3, 9), At(3, 10), At(3, 10, 5), At(3, 10, 20),
            PrintSlotReason.Pinned);
        var source = new PrintDemandService.ScheduleSource([demand], [], new Dictionary<Guid, long>(), [],
            [version], new Dictionary<Guid, long>(), [new(part.PartId, 1, new(2026, 12, 3), late.Run.Id)],
            [late.Run.Id], new(2026, 12, 1), TimeZoneInfo.Utc,
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [item] = [part] });
        var shift = new PrintSchedulePeriod(At(2, 9), At(2, 17));
        var planner = Planner(At(1, 9), false, shift, new PrintSchedulePeriod(At(3, 9), At(3, 17)));
        var plan = new PrintShiftPlanner(planner, shift, source, [new(late, lateSlot, true, [])], [],
            new Dictionary<Guid, DateTime>());

        plan.CoverDemands();

        Assert.Equal(replacementCount, plan.Prints.Count);
        Assert.Equal(1 - replacementCount, Assert.Single(plan.Coverage().Demands).ShortfallByDue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShiftMixExcludesFutureAndUnconfirmedParts(bool unconfirmed)
    {
        var item = Guid.NewGuid();
        var firstPart = new PrintPartQuantityDto(Guid.NewGuid(), "First part", 1);
        var secondPart = new PrintPartQuantityDto(Guid.NewGuid(), "Second part", 1);
        var version = new PrintVersionCandidate(Guid.NewGuid(), "Plate", 1, 60, [firstPart], [new(Printer, "Printer", 65)]);
        var late = Input(Printer, 60, plannedAt: At(3, 9), pinned: true);
        var lateSlot = new PrintScheduleSlot(Printer, At(3, 9), At(3, 10), At(3, 10, 5), At(3, 10, 20),
            PrintSlotReason.Pinned);
        var projected = new PrintPartSupply(secondPart.PartId, 1, new(2026, 12, 3), late.Run.Id,
            IsUnconfirmed: unconfirmed);
        var source = new PrintDemandService.ScheduleSource([], [], new Dictionary<Guid, long>(), [], [version],
            new Dictionary<Guid, long>(), [projected], [late.Run.Id], new(2026, 12, 1), TimeZoneInfo.Utc,
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [item] = [firstPart, secondPart] });
        var shift = new PrintSchedulePeriod(At(2, 9), At(2, 17));
        var plan = new PrintShiftPlanner(Planner(At(1, 9), false, shift), shift, source,
            unconfirmed ? [] : [new(late, lateSlot, true, [])], [], new Dictionary<Guid, DateTime>());

        var output = Assert.Single(plan.FillMix([new(item, 100)], new Dictionary<Guid, decimal>()));

        Assert.Equal(0, output.Value.Quantity);
        Assert.Equal(PrintMixLimit.NoCompatiblePlate, output.Value.Limit);
    }

    [Fact]
    public void AnEarlyReleaseDoesNotPullAnAutoRunOutOfItsFutureShift()
    {
        var upcoming = Input(Printer, 60, plannedAt: At(2, 10));
        upcoming = upcoming with
        {
            Run = upcoming.Run with { AutoPlanShiftStartAt = At(2, 9) },
            ScheduleUpdatedAt = At(1, 10),
        };
        var periods = new[] { new PrintSchedulePeriod(At(1, 9), At(1, 17)), new(At(2, 9), At(2, 17)) };

        var plan = Planner(At(1, 12), false, periods).Build([upcoming], [], propose: false,
            latestReleases: new Dictionary<Guid, DateTime> { [Printer] = At(1, 11) });

        Assert.Equal(At(2, 10), Assert.Single(plan).Slot!.StartAt);
    }

    [Fact]
    public void ShiftMixBalancesCompleteProductsInsteadOfRunCount()
    {
        var firstItem = Guid.NewGuid();
        var secondItem = Guid.NewGuid();
        var first = new PrintPartQuantityDto(Guid.NewGuid(), "First part", 1);
        var second = new PrintPartQuantityDto(Guid.NewGuid(), "Second part", 1);
        var recipes = new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>
        {
            [firstItem] = [first],
            [secondItem] = [second],
        };
        var versions = new PrintVersionCandidate[]
        {
            new(Guid.NewGuid(), "First plate", 1, 50, [first], [new(Printer, "Printer", 55)]),
            new(Guid.NewGuid(), "Second plate", 1, 50, [second with { Quantity = 2 }], [new(Printer, "Printer", 55)]),
        };
        var source = new PrintDemandService.ScheduleSource([], [], new Dictionary<Guid, long>(), [],
            versions, new Dictionary<Guid, long>(), [], [], new(2026, 12, 1), TimeZoneInfo.Utc, recipes);
        var shift = new PrintSchedulePeriod(At(2, 9), At(2, 13));
        var plan = new PrintShiftPlanner(Planner(At(1, 9), false, shift), shift, source, [], [],
            new Dictionary<Guid, DateTime>());

        var quantities = plan.FillMix([new(firstItem, 50), new(secondItem, 50)], new Dictionary<Guid, decimal>());

        Assert.Equal(4, plan.Prints.Count);
        Assert.Equal(new PrintShiftPlanner.MixPlacement(3, null), quantities[firstItem]);
        Assert.Equal(new PrintShiftPlanner.MixPlacement(2, PrintMixLimit.NoSlot), quantities[secondItem]);
    }

    [Fact]
    public void MixRevisionChangesOnlyWhenActiveProportionsChange()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var inactive = Guid.NewGuid();

        Assert.False(PrintScheduleService.MixProportionsChanged([new(first, 50), new(second, 50)],
            [new(second, 50), new(inactive, 0), new(first, 50)]));
        Assert.False(PrintScheduleService.MixProportionsChanged([new(inactive, 0)], []));
        Assert.True(PrintScheduleService.MixProportionsChanged([new(first, 50), new(second, 50)],
            [new(first, 80), new(second, 20)]));
        Assert.True(PrintScheduleService.MixProportionsChanged([new(first, 100)], [new(second, 100)]));
        Assert.True(PrintScheduleService.MixProportionsChanged([new(first, 100)], [new(first, 0)]));
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(2, 1)]
    public void ShiftMixCountsPinnedOutputLeftAfterDemands(int needed, int expected)
    {
        var item = Guid.NewGuid();
        var part = new PrintPartQuantityDto(Guid.NewGuid(), "Part", 1);
        var input = Input(Printer, duration: 60, plannedAt: At(2, 9), pinned: true);
        input = input with { Run = input.Run with { AutoPlanMixCatalogItemId = item } };
        var slot = new PrintScheduleSlot(Printer, At(2, 9), At(2, 10), At(2, 10, 5), At(2, 10, 20),
            PrintSlotReason.Pinned);
        PrintDemandInput[] demands = needed == 0 ? [] : [new(new(Guid.NewGuid(), Warehouse, item, "Product",
            needed, new(2026, 12, 2), PrintDemandPriority.Normal, At(1, 8), null), 0, [part])];
        var source = new PrintDemandService.ScheduleSource(demands, [], new Dictionary<Guid, long>(), [], [],
            new Dictionary<Guid, long>(), [new(part.PartId, 3, new(2026, 12, 2), input.Run.Id)], [input.Run.Id],
            new(2026, 12, 1), TimeZoneInfo.Utc,
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [item] = [part] });
        var shift = new PrintSchedulePeriod(At(2, 9), At(2, 17));
        var plan = new PrintShiftPlanner(Planner(At(1, 9), false, shift), shift, source,
            [new(input, slot, true, [])], [], new Dictionary<Guid, DateTime>());

        var output = plan.FillMix([new(item, 100)], new Dictionary<Guid, decimal>());

        Assert.Equal(expected, output[item].Quantity);
        Assert.Empty(plan.Prints);
    }

    [Fact]
    public void BeforeDemandsManualRunGetsTheFirstSlot()
    {
        var demand = Input(Printer, duration: 30, priority: PrintDemandPriority.Urgent) with
        {
            DueDate = new DateOnly(2026, 12, 1),
        };
        var manual = Input(Printer, duration: 30);
        var before = manual with { Run = manual.Run with { ManualPriority = PrintRunManualPriority.BeforeDemands } };
        var after = Input(Printer, duration: 30);
        var planner = Planner(At(1, 9), false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));

        var plan = planner.Build([after, demand, before], [], true);

        Assert.Equal(new[] { before.Run.Id, demand.Run.Id, after.Run.Id }, plan.Select(row => row.Input.Run.Id));
    }

    [Fact]
    public void OvernightPrintOccupiesBedUntilOperatorReturns()
    {
        var first = Input(Printer, duration: 180, priority: PrintDemandPriority.Urgent);
        var second = Input(Printer, duration: 30);
        var planner = Planner(At(1, 16), true,
            new(At(1, 9), At(1, 17)), new(At(2, 9), At(2, 17)));

        var plan = planner.Build([second, first], [], true);

        Assert.Equal(At(1, 19, 5), plan[0].Slot!.PrintEndAt);
        Assert.Equal(At(2, 9, 5), plan[0].Slot!.ReleaseAt);
        Assert.Equal(At(2, 9, 20), plan[0].Slot!.AvailableAt);
        Assert.Equal(At(2, 9, 5), plan[1].Slot!.StartAt);
        Assert.Equal(PrintSlotReason.NextShiftRemoval, plan[0].Slot!.Reason);
    }

    [Fact]
    public void UnattendedDisabledWaitsForShiftThatCanFitEntireRun()
    {
        var planner = Planner(At(1, 16), false,
            new(At(1, 9), At(1, 17)), new(At(2, 9), At(2, 17)));

        var row = Assert.Single(planner.Build([Input(Printer, duration: 180)], [], true));

        Assert.Equal(At(2, 9), row.Slot!.StartAt);
        Assert.Equal(At(2, 12, 10), row.Slot.ReleaseAt);
    }

    [Fact]
    public void RecalculationRetainsStartedAndPinnedRuns()
    {
        var active = Input(Printer, duration: 80, startedAt: At(1, 9));
        var pinned = Input(Printer, duration: 20, plannedAt: At(1, 11), pinned: true);
        var loose = Input(Printer, duration: 120, priority: PrintDemandPriority.Urgent,
            compatible: [Printer, Alternative]);
        var planner = Planner(At(1, 9, 15), false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));

        var plan = planner.Build([pinned, loose, active], [], true).ToDictionary(row => row.Input.Run.Id);

        Assert.Equal(At(1, 9), plan[active.Run.Id].Slot!.StartAt);
        Assert.Equal(At(1, 11), plan[pinned.Run.Id].Slot!.StartAt);
        Assert.True(plan[pinned.Run.Id].IsPinned);
        Assert.Equal(Alternative, plan[loose.Run.Id].Slot!.PrinterId);
    }

    [Theory]
    [InlineData(10, false, false, 0, true)]
    [InlineData(10, true, false, 0, false)]
    [InlineData(10, false, true, 0, false)]
    [InlineData(10, false, false, 5, false)]
    [InlineData(8, false, false, 0, false)]
    public void NextStartCanBeReadyBeforeItsPlannedTimeWhenTheTableIsAvailable(
        int hour, bool occupied, bool pinned, int pauseMinutes, bool expectedReady)
    {
        var now = At(1, hour);
        var plannedAt = At(1, 11);
        var first = Input(Printer, duration: 30, plannedAt: plannedAt, pinned: pinned);
        var second = Input(Printer, duration: 30, plannedAt: At(1, 13));
        var settings = WarehousePrintSettings.Default(false) with { BetweenRunsMinutes = pauseMinutes };
        var planner = new PrintSchedulePlanner([new(At(1, 9), At(1, 17))], TimeZoneInfo.Utc, now, At(2, 0),
            settings, new Dictionary<Guid, int>());
        var placements = planner.Build([first, second], [], false);
        var busyPrinters = occupied ? new HashSet<Guid> { Printer } : new HashSet<Guid>();
        var releases = new Dictionary<Guid, DateTime> { [Printer] = now.AddMinutes(-1) };

        var early = planner.FindEarlyStarts(placements, [], releases, busyPrinters);
        var placement = placements.Single(row => row.Input.Run.Id == first.Run.Id);
        var row = new PrintScheduleRun(first.Run, placement.Slot, placement.IsPinned,
            first.CompatiblePrinterIds, placement.Issues, []);
        var task = Assert.IsType<PrintOperatorTask>(PrintScheduleService.BuildStartTask(row,
            first.Run.PrinterName, now, busyPrinters, canManage: true, canStartEarly: early.Contains(first.Run.Id)));

        Assert.Equal(expectedReady, task.IsReady);
        Assert.Equal(plannedAt, task.ExpectedAt);
        Assert.DoesNotContain(second.Run.Id, early);
    }

    [Fact]
    public void EarlyStartWaitsIfOperatorsAreAlreadyBooked()
    {
        var now = At(1, 10);
        var candidate = Input(Printer, duration: 30, plannedAt: At(1, 11));
        var other = Input(Alternative, duration: 30, plannedAt: now);
        var planner = Planner(now, false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));
        var placements = planner.Build([candidate, other], [], false);

        Assert.Empty(planner.FindEarlyStarts(placements, [], new Dictionary<Guid, DateTime>(), new HashSet<Guid>()));
    }

    [Fact]
    public void EarlyStartDoesNotPullAnAutoPlannedRunFromTheNextShift()
    {
        var now = At(1, 10);
        var nextShift = At(2, 9);
        var input = Input(Printer, duration: 30, plannedAt: nextShift);
        input = input with { Run = input.Run with { AutoPlanShiftStartAt = nextShift } };
        var planner = Planner(now, false, new PrintSchedulePeriod(At(1, 9), At(1, 17)),
            new PrintSchedulePeriod(nextShift, At(2, 17)));
        var placements = planner.Build([input], [], false);

        Assert.Empty(planner.FindEarlyStarts(placements, [], new Dictionary<Guid, DateTime>(), new HashSet<Guid>()));
    }

    [Theory]
    [InlineData(2, 8, 30, false, 0, false, false)]
    [InlineData(2, 8, 30, true, 0, true, true)]
    [InlineData(2, 8, 48, false, 0, false, false)]
    [InlineData(2, 8, 50, false, 0, true, true)]
    [InlineData(2, 9, 5, false, 0, true, false)]
    [InlineData(2, 9, 5, false, 5, false, false)]
    public void NextShiftStartCanMoveIntoTheWarehouseOffsetOrBeforeOpening(int day, int hour, int minute,
        bool unattended, int pause, bool expectedReady, bool expectedOutsideHours)
    {
        var now = At(day, hour, minute);
        var work = new PrintSchedulePeriod(At(2, 10), At(2, 17));
        var warehouseWork = new PrintSchedulePeriod(At(2, 9), At(2, 17));
        var settings = WarehousePrintSettings.Default(unattended) with { BetweenRunsMinutes = pause };
        var planner = new PrintSchedulePlanner([work], TimeZoneInfo.Utc, now, At(3, 0),
            settings, new Dictionary<Guid, int>());
        var candidate = Input(Printer, duration: 30, plannedAt: At(2, 11));
        candidate = candidate with { Run = candidate.Run with { AutoPlanShiftStartAt = work.Start } };
        var later = Input(Printer, duration: 30, plannedAt: At(2, 13));
        later = later with { Run = later.Run with { AutoPlanShiftStartAt = work.Start } };
        var occupied = new HashSet<Guid>();
        var releases = new Dictionary<Guid, DateTime> { [Printer] = now.AddMinutes(-1) };
        var placements = planner.Build([candidate, later], [], false, latestReleases: releases);

        var early = planner.FindEarlyStarts(placements, [], releases, occupied, [warehouseWork]);
        var placement = placements.Single(row => row.Input.Run.Id == candidate.Run.Id);
        var row = new PrintScheduleRun(candidate.Run, placement.Slot, placement.IsPinned,
            candidate.CompatiblePrinterIds, placement.Issues, []);
        var task = Assert.IsType<PrintOperatorTask>(PrintScheduleService.BuildStartTask(row,
            candidate.Run.PrinterName, now, occupied, canManage: true, canStartEarly: early.Contains(candidate.Run.Id),
            outsideWarehouseHours: now < warehouseWork.Start));

        Assert.Equal(expectedReady, task.IsReady);
        Assert.Equal(expectedOutsideHours, task.IsOutsideWarehouseHours);
        Assert.Equal(candidate.Run.PlannedStartAt, task.ExpectedAt);
        Assert.DoesNotContain(later.Run.Id, early);
    }

    [Theory]
    [InlineData(2, true, false, 30, true)]
    [InlineData(2, false, false, 30, false)]
    [InlineData(2, true, true, 30, false)]
    [InlineData(2, true, false, 23 * 60, false)]
    [InlineData(3, true, false, 30, false)]
    public void NextDayStartCanMoveToTheEveningAndKeepRemovalInItsShift(int day, bool unattended, bool occupied,
        int duration, bool expectedReady)
    {
        var now = At(1, 18, 30);
        var work = new PrintSchedulePeriod(At(day, 9), At(day, 17));
        var followingWork = new PrintSchedulePeriod(At(day + 1, 9), At(day + 1, 17));
        var planner = Planner(now, unattended, new(At(1, 9), At(1, 17)), work, followingWork);
        var candidate = Input(Printer, duration, plannedAt: work.Start);
        candidate = candidate with { Run = candidate.Run with { AutoPlanShiftStartAt = work.Start } };
        var later = Input(Printer, 30, plannedAt: work.End.AddHours(-2));
        later = later with { Run = later.Run with { AutoPlanShiftStartAt = work.Start } };
        var occupiedPrinters = occupied ? new HashSet<Guid> { Printer } : new HashSet<Guid>();
        var releases = new Dictionary<Guid, DateTime>();
        var placements = planner.Build([candidate, later], [], false);

        var early = planner.FindEarlyStarts(placements, [], releases, occupiedPrinters);
        var placement = placements.Single(row => row.Input.Run.Id == candidate.Run.Id);
        var row = new PrintScheduleRun(candidate.Run, placement.Slot, placement.IsPinned,
            candidate.CompatiblePrinterIds, placement.Issues, []);
        var task = Assert.IsType<PrintOperatorTask>(PrintScheduleService.BuildStartTask(row,
            candidate.Run.PrinterName, now, occupiedPrinters, canManage: true, canStartEarly: early.Contains(candidate.Run.Id),
            outsideWarehouseHours: true));

        Assert.Equal(expectedReady, task.IsReady);
        Assert.Equal(expectedReady, task.IsOutsideWarehouseHours);
        Assert.DoesNotContain(later.Run.Id, early);
        if (expectedReady)
        {
            var started = candidate with { Run = candidate.Run with { StartedAt = now, OperatorStartedAt = now } };
            var recalculated = planner.Build([started, later], [], false)
                .Single(row => row.Input.Run.Id == candidate.Run.Id);
            Assert.Equal(now, recalculated.Slot!.StartAt);
            Assert.Equal(work.Start.AddMinutes(WarehousePrintSettings.Default(true).RemovalMinutes),
                recalculated.Slot.ReleaseAt);
            Assert.Equal(work.Start, recalculated.Input.Run.AutoPlanShiftStartAt);
        }
    }

    [Fact]
    public void StartOffsetCanCrossMidnightDuringAnOpenWarehouseWindow()
    {
        var now = At(1, 23, 45);
        var work = new PrintSchedulePeriod(At(2, 0, 30), At(2, 7));
        var warehouseWork = new PrintSchedulePeriod(At(1, 23, 30), work.End);
        var candidate = Input(Printer, duration: 30, plannedAt: work.Start);
        candidate = candidate with { Run = candidate.Run with { AutoPlanShiftStartAt = work.Start } };
        var planner = Planner(now, false, work);
        var placements = planner.Build([candidate], [], false);

        var early = planner.FindEarlyStarts(placements, [], new Dictionary<Guid, DateTime>(), new HashSet<Guid>(),
            [warehouseWork]);

        Assert.Contains(candidate.Run.Id, early);
    }

    [Theory]
    [InlineData(false, 11)]
    [InlineData(true, 13)]
    public void StartingBeforeTheShiftPreservesOtherWork(bool anotherOperatorBooking, int plannedHour)
    {
        var now = anotherOperatorBooking ? At(1, 9, 58) : At(1, 9);
        var work = new PrintSchedulePeriod(At(1, 10), At(1, 17));
        var warehouseWork = new PrintSchedulePeriod(At(1, 9), At(1, 17));
        var candidate = Input(Printer, duration: 30, plannedAt: At(1, plannedHour));
        candidate = candidate with { Run = candidate.Run with { AutoPlanShiftStartAt = work.Start } };
        var conflicting = anotherOperatorBooking
            ? Input(Alternative, duration: 15, plannedAt: work.Start)
            : Input(Printer, duration: 15, plannedAt: work.Start, pinned: true);
        var planner = Planner(now, false, work);
        var placements = planner.Build([candidate, conflicting], [], false);

        var early = planner.FindEarlyStarts(placements, [], new Dictionary<Guid, DateTime>(), new HashSet<Guid>(),
            [warehouseWork]);

        Assert.DoesNotContain(candidate.Run.Id, early);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void OverduePinnedStartRemainsVisibleAndRequiresAValidAssignmentAndFreeBed(
        bool compatible, bool bedOccupied, bool expectedReady)
    {
        var now = At(1, 14, 1);
        var plannedAt = At(1, 14);
        var input = Input(Printer, duration: 30, plannedAt: plannedAt, pinned: true,
            compatible: compatible ? [Printer] : [Alternative]);
        var planner = Planner(now, false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));
        var placement = Assert.Single(planner.Build([input], [], false));
        var row = new PrintScheduleRun(input.Run, placement.Slot, placement.IsPinned,
            input.CompatiblePrinterIds, placement.Issues, []);
        var occupied = bedOccupied ? new HashSet<Guid> { Printer } : new HashSet<Guid>();

        var task = Assert.IsType<PrintOperatorTask>(
            PrintScheduleService.BuildStartTask(row, input.Run.PrinterName, now, occupied, canManage: true));

        Assert.Contains(PrintScheduleIssue.StartOverdue, row.Issues);
        Assert.Equal(PrintOperatorTaskKind.Start, task.Kind);
        Assert.Equal(plannedAt, task.ExpectedAt);
        Assert.Equal(expectedReady, task.IsReady);
    }

    [Theory]
    [InlineData(10, 45, 0, false)]
    [InlineData(11, 34, 0, false)]
    [InlineData(11, 35, 0, true)]
    [InlineData(11, 35, 5, false)]
    public void OverduePinnedStartChecksTheFullCycleFromNowAgainstTheNextPin(
        int nextHour, int nextMinute, int pauseMinutes, bool expectedReady)
    {
        var now = At(1, 10, 30);
        var plannedAt = At(1, 9);
        var overdue = Input(Printer, duration: 55, plannedAt: plannedAt, pinned: true);
        var next = Input(Printer, duration: 30, plannedAt: At(1, nextHour, nextMinute), pinned: true);
        var settings = WarehousePrintSettings.Default(false) with { PreparationMinutes = 0, BetweenRunsMinutes = pauseMinutes };
        var planner = new PrintSchedulePlanner([new(At(1, 9), At(1, 17))], TimeZoneInfo.Utc, now, At(10, 0),
            settings, new Dictionary<Guid, int>());
        var placement = Assert.Single(planner.Build([overdue, next], [], false),
            row => row.Input.Run.Id == overdue.Run.Id);
        var row = new PrintScheduleRun(overdue.Run, placement.Slot, placement.IsPinned,
            overdue.CompatiblePrinterIds, placement.Issues, []);

        var task = Assert.IsType<PrintOperatorTask>(
            PrintScheduleService.BuildStartTask(row, overdue.Run.PrinterName, now, new HashSet<Guid>(), canManage: true));

        Assert.Equal(plannedAt, task.ExpectedAt);
        Assert.Equal(At(1, 10), placement.Slot!.PrintEndAt);
        Assert.Equal(At(1, 10, 5), placement.Slot.ReleaseAt);
        Assert.Contains(PrintScheduleIssue.StartOverdue, placement.Issues);
        Assert.Equal(!expectedReady, placement.Issues.Contains(PrintScheduleIssue.OverlappingBedUse));
        Assert.Equal(expectedReady, task.IsReady);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(16, false)]
    public void OverduePinnedStartChecksCurrentWorkHoursEvenWhenTheOriginalShiftIsOutsideTheBoard(
        int hour, bool expectedReady)
    {
        var now = At(2, hour);
        var overdue = Input(Printer, duration: 60, plannedAt: At(1, 9), pinned: true);
        var planner = Planner(now, false, new PrintSchedulePeriod(At(2, 9), At(2, 17)));
        var placement = Assert.Single(planner.Build([overdue], [], false));
        var row = new PrintScheduleRun(overdue.Run, placement.Slot, placement.IsPinned,
            overdue.CompatiblePrinterIds, placement.Issues, []);

        var task = Assert.IsType<PrintOperatorTask>(
            PrintScheduleService.BuildStartTask(row, overdue.Run.PrinterName, now, new HashSet<Guid>(), canManage: true));

        Assert.Equal(At(1, 9), task.ExpectedAt);
        Assert.Equal(expectedReady, task.IsReady);
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 0)]
    public void StartsAndRemovalsUseTheSharedOperatorCapacity(int operatorCount, int delay)
    {
        var early = Input(Printer, duration: 30, priority: PrintDemandPriority.Urgent);
        var late = Input(Alternative, duration: 30);
        var settings = WarehousePrintSettings.Default(false) with { PreparationMinutes = 0, OperatorCount = operatorCount };
        var planner = new PrintSchedulePlanner([new(At(1, 9), At(1, 17))], TimeZoneInfo.Utc, At(1, 9),
            At(1, 17), settings, new Dictionary<Guid, int>());

        var plan = planner.Build([early, late], [], true).ToDictionary(row => row.Input.Run.Id);

        Assert.Equal(At(1, 9, 40), plan[early.Run.Id].Slot!.ReleaseAt);
        Assert.Equal(At(1, 9, delay), plan[late.Run.Id].Slot!.StartAt);
        Assert.Equal(At(1, 9, 40 + delay), plan[late.Run.Id].Slot!.ReleaseAt);
    }

    [Fact]
    public void PendingTableServiceUsesTheAcceptedReleaseTime()
    {
        var input = Input(Printer, duration: 30, plannedAt: At(1, 9)) with { PlannedReleaseAt = At(1, 10) };
        var next = Input(Printer, duration: 30, plannedAt: At(1, 10));
        var planner = Planner(At(1, 8), false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));

        var plan = planner.Build([input, next], [], false);

        Assert.Equal(At(1, 10), plan[0].Slot!.ReleaseAt);
        Assert.Equal(At(1, 10), plan[1].Slot!.StartAt);
        Assert.Null(plan[1].Slot!.OperatorStartEndsAt);
    }

    [Fact]
    public void StartedPrintKeepsTheAcceptedVisitUntilItCanNoLongerFinishInTime()
    {
        var input = Input(Printer, duration: 30, startedAt: At(1, 9)) with { PlannedReleaseAt = At(1, 10) };
        var planner = Planner(At(1, 9, 15), false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));

        var accepted = Assert.Single(planner.Build([input], [], false));
        var delayed = Assert.Single(planner.Build([input with { Run = input.Run with { DurationMinutes = 70 } }], [], false));

        Assert.Equal(At(1, 10), accepted.Slot!.ReleaseAt);
        Assert.Equal(At(1, 10, 15), delayed.Slot!.ReleaseAt);
    }

    [Theory]
    [InlineData(true, false, 2, 9, 5)]
    [InlineData(true, true, 1, 16, 50)]
    [InlineData(false, false, 1, 16, 50)]
    public void OvernightVisitCanWaitUntilMorningAfterAnEarlyFinish(
        bool unattended, bool hasNextPin, int day, int hour, int minute)
    {
        var input = Input(Printer, duration: 45, startedAt: At(1, 16)) with { PlannedReleaseAt = At(2, 9, 5) };
        var pinned = Input(Printer, duration: 30, plannedAt: At(2, 9), pinned: true);
        var planner = Planner(At(1, 16, 30), unattended,
            new(At(1, 9), At(1, 17)), new(At(2, 9), At(2, 17)));

        var plan = planner.Build(hasNextPin ? [input, pinned] : [input], [], false);

        Assert.Equal(At(day, hour, minute), plan[0].Slot!.ReleaseAt);
    }

    [Fact]
    public void AnOvernightPrintStartsAsSoonAsItsTableIsAvailable()
    {
        var shift = new PrintSchedulePeriod(At(1, 9), At(1, 17));
        var planner = Planner(At(1, 9), true, shift, new PrintSchedulePeriod(At(2, 9), At(2, 17)));
        var calendar = planner.CalendarFrom([], [], new Dictionary<Guid, DateTime>());

        var slot = Assert.IsType<PrintScheduleSlot>(calendar.Find(Printer, 600, shift, null));

        Assert.Equal(shift.Start, slot.StartAt);
        Assert.Equal(At(1, 19, 5), slot.PrintEndAt);
        Assert.Equal(At(2, 9, 5), slot.ReleaseAt);
    }

    [Fact]
    public void OvernightPreparationCanFinishAfterTheOperatorWindow()
    {
        var shift = new PrintSchedulePeriod(At(1, 9), At(1, 17));
        var next = new PrintSchedulePeriod(At(2, 9), At(2, 17));
        var latestStart = At(1, 16, 55);
        var planner = new PrintSchedulePlanner([shift, next], TimeZoneInfo.Utc, latestStart, At(3, 0),
            WarehousePrintSettings.Default(true) with { PreparationMinutes = 10 },
            new Dictionary<Guid, int>());
        var calendar = planner.CalendarFrom([], [], new Dictionary<Guid, DateTime>());

        var slot = Assert.IsType<PrintScheduleSlot>(calendar.Find(Printer, 90, new(latestStart, shift.End), null));
        Assert.Equal(latestStart, slot.StartAt);
        Assert.Equal(shift.End, slot.OperatorStartEndsAt);
        Assert.Equal(At(1, 17, 10), slot.PrintStartAt);
        Assert.Equal(At(2, 9, 5), slot.ReleaseAt);
        Assert.Null(calendar.Find(Printer, 90, new(latestStart.AddMinutes(1), shift.End), null));

        var saved = Assert.Single(planner.Build([Input(Printer, 90, plannedAt: latestStart, pinned: true)], [], false));
        Assert.Empty(saved.Issues);
        Assert.Equal(slot.ReleaseAt, saved.Slot!.ReleaseAt);
    }

    [Fact]
    public void ConfirmedRunWithoutSlotCannotCoverSchedule()
    {
        var planner = Planner(At(1, 9), false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));
        var row = Assert.Single(planner.Build([Input(Printer, duration: 60)], [], false));

        Assert.Null(row.Slot);
        Assert.Contains(PrintScheduleIssue.NoSlot, row.Issues);
        Assert.Equal("MissingPlannedStart", row.NoSlotReason);
    }

    [Fact]
    public void UnscheduledRunsDistinguishUnavailablePrinterAndMissingRemovalWindow()
    {
        var planner = Planner(At(1, 9), false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));
        var unavailable = Input(Printer, 60, plannedAt: At(1, 10), compatible: [Alternative]);
        var late = Input(Alternative, 60, plannedAt: At(1, 16, 30));
        var rows = planner.Build([unavailable, late], [], false).ToDictionary(row => row.Input.Run.Id);

        Assert.Equal("PrinterUnavailable", rows[unavailable.Run.Id].NoSlotReason);
        Assert.Equal("NoRemovalWindow", rows[late.Run.Id].NoSlotReason);
        Assert.All(rows.Values, row => Assert.Null(row.Slot));
    }

    [Fact]
    public void UnconfirmedStartIdentifiesTheRunBlockingTheNextSlot()
    {
        var planner = Planner(At(1, 9), true, new PrintSchedulePeriod(At(1, 9), At(1, 17)));
        var active = Input(Printer, 60, startedAt: At(1, 8));
        active = active with { Run = active.Run with { RemoteStartUnconfirmed = true } };
        var next = Input(Printer, 60, plannedAt: At(1, 10));
        var row = Assert.Single(planner.Build([active, next], [], false), p => p.Slot is null);

        Assert.Equal(next.Run.Id, row.Input.Run.Id);
        Assert.Equal("UnconfirmedStart", row.NoSlotReason);
        Assert.Equal(active.Run.Id, row.BlockingRunId);

        var external = new PrintScheduleOccupancy(Printer, At(1, 8), null, 60, null, true, true) { RunId = Guid.NewGuid() };
        var blocked = Assert.Single(planner.Build([next], [external], false));
        Assert.Equal("ExternalUnconfirmedStart", blocked.NoSlotReason);
        Assert.Equal(external.RunId, blocked.BlockingRunId);
    }

    [Fact]
    public void RunQueuedForReassignmentPreventsDuplicateProposalAndGetsAnAvailabilityDateAfterScheduling()
    {
        var input = Input(Printer, duration: 60, plannedAt: At(1, 10), compatible: [Alternative]);
        var part = new PrintPartQuantityDto(Guid.NewGuid(), "Part", 1);
        var demand = new PrintDemandInput(new(Guid.NewGuid(), Warehouse, Guid.NewGuid(), "Product", 1,
            new(2026, 12, 1), PrintDemandPriority.Normal, At(1, 8), null), 0, [part]);
        var version = new PrintVersionCandidate(input.Run.PlateVersionId!.Value, "Plate", 1, 60, [part],
            [new(Alternative, "Alternative", 65)]);
        var source = new PrintDemandService.ScheduleSource([demand], [], new Dictionary<Guid, long>(), [],
            [version], new Dictionary<Guid, long>(), [new(part.PartId, 1, DateOnly.MaxValue, input.Run.Id)],
            [input.Run.Id], demand.Demand.DueDate, TimeZoneInfo.Utc,
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>());
        var planner = Planner(At(1, 9), false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));

        var current = Assert.Single(planner.Build([input], [], false));
        Assert.Null(current.Slot);
        Assert.Contains(PrintScheduleIssue.PrinterUnavailable, current.Issues);

        var demandPlan = source.Calculate(new Dictionary<Guid, DateTime>(), includeUnscheduled: true);
        Assert.Empty(demandPlan.Batches);
        Assert.Equal(1, Assert.Single(demandPlan.Demands).UnscheduledAssignedQuantity);

        var proposed = Assert.Single(planner.Build([input], [], true));
        var slot = Assert.IsType<PrintScheduleSlot>(proposed.Slot);
        Assert.Equal(Alternative, slot.PrinterId);
        var ready = Assert.IsType<DateTime>(slot.AvailableAt);
        var scheduled = source.Calculate(new Dictionary<Guid, DateTime> { [input.Run.Id] = ready });
        Assert.Equal(0, Assert.Single(scheduled.Demands).UnscheduledAssignedQuantity);
        Assert.Equal(ready, scheduled.AssignedAvailability[demand.Demand.Id]);
    }

    [Fact]
    public void PreparationRemovalAndPauseReserveSeparatePartsOfThePrinterTimeline()
    {
        var first = Input(Printer, duration: 30, priority: PrintDemandPriority.Urgent);
        var second = Input(Printer, duration: 20);
        var settings = WarehousePrintSettings.Default(false) with { BetweenRunsMinutes = 7, RemovalMinutes = 8 };
        var planner = new PrintSchedulePlanner([new(At(1, 9, 30), At(1, 16, 40))], TimeZoneInfo.Utc, At(1, 9),
            At(1, 17), settings, new Dictionary<Guid, int> { [Printer] = 15 });

        var plan = planner.Build([second, first], [], true,
            latestReleases: new Dictionary<Guid, DateTime> { [Printer] = At(1, 9, 26) });

        Assert.Equal(At(1, 9, 33), plan[0].Slot!.StartAt);
        Assert.Equal(At(1, 9, 48), plan[0].Slot!.PrintStartAt);
        Assert.Equal(At(1, 10, 18), plan[0].Slot!.PrintEndAt);
        Assert.Equal(At(1, 10, 26), plan[0].Slot!.ReleaseAt);
        Assert.Equal(At(1, 10, 33), plan[1].Slot!.StartAt);
        Assert.Equal(At(1, 10, 48), plan[1].Slot!.PrintStartAt);
        Assert.Equal(At(1, 11, 8), plan[1].Slot!.PrintEndAt);
    }

    [Theory]
    [InlineData(45, 9)]
    [InlineData(50, 9)]
    [InlineData(55, 11)]
    public void OvernightReleaseRecalculatesOnlyQueueSlotsSavedBeforeOrAtRelease(int updatedMinute, int expectedHour)
    {
        var now = At(2, 9);
        var input = Input(Printer, duration: 30, plannedAt: At(2, 11)) with
        {
            ScheduleUpdatedAt = At(1, 23, updatedMinute),
        };
        var settings = WarehousePrintSettings.Default(false) with { BetweenRunsMinutes = 7 };
        var planner = new PrintSchedulePlanner([new(now, At(2, 17))], TimeZoneInfo.Utc, now,
            At(2, 17), settings, new Dictionary<Guid, int>());

        var row = Assert.Single(planner.Build([input], [], false,
            latestReleases: new Dictionary<Guid, DateTime> { [Printer] = At(1, 23, 50) }));

        Assert.Equal(At(2, expectedHour), row.Slot!.StartAt);
    }

    [Fact]
    public void TrackedPreparationKeepsFullPrintDurationUntilTheFirstObservedLayer()
    {
        var initial = Input(Printer, duration: 30, startedAt: At(1, 9));
        var tracking = initial with
        {
            Run = initial.Run with { TracksPrinterTelemetry = true },
        };
        var planner = Planner(At(1, 9, 20), false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));

        var preparing = Assert.Single(planner.Build([tracking], [], false));
        var started = Assert.Single(planner.Build([tracking with { ObservedPrintingAt = At(1, 9, 18) }], [], false));

        Assert.Equal(At(1, 9, 50), preparing.Slot!.PrintEndAt);
        Assert.Equal(At(1, 9, 48), started.Slot!.PrintEndAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OvernightLivePrintKeepsItsBedWithoutDelayingAnApprovedPrinter(bool paused)
    {
        var now = At(2, 9);
        var initial = Input(Printer, duration: paused ? 660 : 60, startedAt: At(1, 23));
        var live = initial with
        {
            ObservedPrintingAt = At(1, 23),
            Run = initial.Run with
            {
                TracksPrinterTelemetry = true,
                IsPrinterActive = true,
                IsPrinterPaused = paused,
                EstimatedPrintEndAt = paused ? null : At(2, 8, 59),
            },
        };
        var queued = Input(Alternative, duration: 30, plannedAt: now);
        queued = queued with { Run = queued.Run with { CanStartRemotely = true } };
        var sameBed = Input(Printer, duration: 30, plannedAt: now);
        PrintSchedulePeriod[] periods = [new(now, At(2, 17))];
        var source = new PrintScheduleService.ScheduleSource(Warehouse, TimeZoneInfo.Utc, At(1, 0), At(3, 0),
            now, true, periods, periods,
            [new(Printer, "Overnight", PrinterType.FlashForgeAdventurer5M, true),
             new(Alternative, "Approved", PrinterType.FlashForgeAdventurer5M, true)],
            [live, queued, sameBed], [], new([], [], new Dictionary<Guid, long>(), [], [],
                new Dictionary<Guid, long>(), [], [], DateOnly.FromDateTime(now), TimeZoneInfo.Utc,
                new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>()),
            WarehousePrintSettings.Default(true) with { RemovalMinutes = 1, OperatorCount = 1 },
            new Dictionary<Guid, DateTime>(), [], [], null, false);
        var visitInput = PrintVisitPlannerTests.Fixture(2);
        visitInput = visitInput with { Window = visitInput.Window with
        {
            Shift = periods[0], OperatorFreeAt = now, GatewayFreeAt = now,
            ReadyAt = new Dictionary<Guid, DateTime> { [Printer] = now, [Alternative] = now },
        } };

        foreach (var tick in new[] { now, now.AddMinutes(1) })
        {
            var current = source with { AsOf = tick };
            var plan = current.Build(false);
            var overnight = Assert.Single(plan.Placements, row => row.Input.Run.Id == live.Run.Id);
            Assert.Null(overnight.Slot!.ReleaseAt);
            Assert.Null(overnight.Slot.AvailableAt);
            Assert.Null(Assert.Single(plan.Runs, row => row.Run.Id == sameBed.Run.Id).Slot);
            Assert.Equal(tick, Assert.Single(plan.Runs, row => row.Run.Id == queued.Run.Id).Slot!.StartAt);
            Assert.Equal(queued.Run.Id, PrinterReadinessService.Candidates(current)[Alternative]);
            Assert.DoesNotContain(PrintScheduleService.RunTasks(current, plan, true, false),
                task => task.Id == live.Run.Id && task.Kind == PrintOperatorTaskKind.RecordOutcome);

            var snapshot = Assert.IsType<PrintVisitSnapshot>(PrintVisitSnapshot.TryCreate(visitInput, tick, [overnight]));
            Assert.Contains(Printer, snapshot.Input.Window.OccupiedBeds);
            Assert.False(snapshot.Input.Window.ReadyAt.ContainsKey(Printer));
            Assert.Empty(snapshot.Input.Window.Reservations);
        }

        var stale = live with { Run = live.Run with
        {
            IsPrinterActive = false, IsPrinterPaused = false, EstimatedPrintEndAt = null,
        } };
        var staleSource = source with { AsOf = At(2, 10, 30), Inputs = [stale, queued] };
        Assert.Contains(PrintScheduleService.RunTasks(staleSource, staleSource.Build(false), true, false),
            task => task.Id == live.Run.Id && task.Kind == PrintOperatorTaskKind.RecordOutcome && task.IsReady);

        var completed = stale with { Run = stale.Run with { Outcome = PrintRunOutcome.Completed, EndedAt = now } };
        var terminal = source with { Inputs = [completed, queued] };
        var terminalPlan = terminal.Build(false);
        Assert.Equal(now.AddMinutes(1),
            Assert.Single(terminalPlan.Runs, row => row.Run.Id == live.Run.Id).Slot!.ReleaseAt);
        Assert.Equal(now.AddMinutes(1),
            Assert.Single(terminalPlan.Runs, row => row.Run.Id == queued.Run.Id).Slot!.StartAt);
        Assert.Empty(PrinterReadinessService.Candidates(terminal));
        Assert.Contains(PrintScheduleService.RunTasks(terminal, terminalPlan, true, false),
            task => task.Id == live.Run.Id && task.Kind == PrintOperatorTaskKind.ReleaseBed && task.IsReady);
    }

    [Fact]
    public void ResumedPrintReservesRemovalAtItsUpdatedEstimate()
    {
        var now = At(2, 9);
        var eta = At(2, 9, 20);
        var initial = Input(Printer, duration: 60, startedAt: At(1, 23));
        var live = initial with
        {
            ObservedPrintingAt = At(1, 23),
            PlannedReleaseAt = now.AddMinutes(1),
            Run = initial.Run with
            {
                TracksPrinterTelemetry = true, IsPrinterActive = true, EstimatedPrintEndAt = eta,
            },
        };
        var queued = Input(Printer, duration: 30, plannedAt: now);
        var planner = new PrintSchedulePlanner([new(now, At(2, 17))], TimeZoneInfo.Utc, now, At(3, 0),
            WarehousePrintSettings.Default(true) with { RemovalMinutes = 1, BetweenRunsMinutes = 0 },
            new Dictionary<Guid, int>());

        var plan = planner.Build([live, queued], [], false);

        var overnight = Assert.Single(plan, row => row.Input.Run.Id == live.Run.Id).Slot!;
        Assert.Equal(eta, overnight.PrintEndAt);
        Assert.Equal(eta.AddMinutes(1), overnight.ReleaseAt);
        Assert.Equal(overnight.ReleaseAt, Assert.Single(plan, row => row.Input.Run.Id == queued.Run.Id).Slot!.StartAt);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    public void SavedStartOnAnotherPrinterRespectsTheUpdatedRemoval(int operatorCount, int delay)
    {
        var input = PrintVisitPlannerTests.Fixture(1);
        var printer = Assert.Single(input.Window.ReadyAt.Keys);
        var version = input.Files.Keys.First();
        var visit = new PrintVisitSimulation(input.Window).TryAppend([new(printer, "a", 16_000_000, 5, 60, version)])!;
        var empty = new Dictionary<Guid, long>();
        var assignments = PrintVisitAssignments.Create(new(input, new HashSet<Guid>()),
            new([visit], empty, empty, empty, empty, default, 0, null), new Dictionary<Guid, Guid>(), _ => Guid.NewGuid());
        var (runId, saved) = Assert.Single(assignments.Prints);
        var queued = Input(printer, 60, plannedAt: saved.Slot.StartAt);
        queued = queued with { Run = queued.Run with { Id = runId, PlateVersionId = version } };
        var started = visit.NotifyAt.AddHours(-10);
        var overnight = Input(Printer, 60, startedAt: started);
        overnight = overnight with
        {
            ObservedPrintingAt = started,
            Run = overnight.Run with
            {
                TracksPrinterTelemetry = true, IsPrinterActive = true, EstimatedPrintEndAt = visit.NotifyAt,
            },
        };
        var shift = input.Window.Shift;
        var planner = new PrintSchedulePlanner([shift], TimeZoneInfo.Utc, visit.NotifyAt.AddMinutes(-1), shift.End,
            WarehousePrintSettings.Default(true) with { RemovalMinutes = 1, OperatorCount = operatorCount },
            new Dictionary<Guid, int>());

        var plan = planner.Build([overnight, queued], [], false, assignments: assignments);

        Assert.Equal(visit.NotifyAt.AddMinutes(1),
            Assert.Single(plan, row => row.Input.Run.Id == overnight.Run.Id).Slot!.ReleaseAt);
        Assert.Equal(visit.NotifyAt.AddMinutes(delay),
            Assert.Single(plan, row => row.Input.Run.Id == queued.Run.Id).Slot!.StartAt);
    }

    [Theory]
    [InlineData(true, false, 60)]
    [InlineData(true, true, 60)]
    [InlineData(false, false, 29)]
    public void RemoteStartReservesOnlyUntilRemovalWithoutPromisingOutput(bool queued, bool uploading, int seconds)
    {
        var active = Input(Printer, duration: 30, startedAt: At(1, 9));
        active = active with
        {
            Run = active.Run with
            {
                RemoteStartPending = queued, RemoteUploadPending = uploading, RemoteStartUnconfirmed = true,
                TracksPrinterTelemetry = true,
            },
        };
        var next = Input(Printer, duration: 15);
        var work = new PrintSchedulePeriod(At(1, 9), At(1, 17));
        var planner = new PrintSchedulePlanner([work], TimeZoneInfo.Utc, At(1, 9).AddSeconds(seconds), At(10, 0),
            WarehousePrintSettings.Default(false), new Dictionary<Guid, int>());
        var plan = planner.Build([active, next], [], true);
        var slot = Assert.Single(plan, row => row.Input.Run.Id == active.Run.Id).Slot!;
        Assert.NotNull(slot.ReleaseAt);
        Assert.True(slot.ReleaseAt >= slot.PrintEndAt);
        Assert.Null(slot.AvailableAt);
        Assert.True(Assert.Single(plan, row => row.Input.Run.Id == next.Run.Id).Slot?.StartAt >= slot.ReleaseAt);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public void UnconfirmedRemoteRunKeepsItsBedAndHasNoDatedOutput(bool unconfirmed, bool needsReview, bool pendingStart)
    {
        var initial = Input(Printer, duration: 30, startedAt: At(1, 9));
        var tracking = initial with
        {
            Run = initial.Run with
            {
                TracksPrinterTelemetry = true,
                RemoteStartUnconfirmed = unconfirmed,
                RemoteNeedsReview = needsReview,
                RemoteStartPending = pendingStart,
            },
        };
        var pending = Input(Printer, duration: 15);
        var work = new PrintSchedulePeriod(At(1, 9), At(1, 17));

        foreach (var now in new[] { At(1, 9).AddSeconds(30), At(1, 9, 20), At(1, 10) })
        {
            var planner = new PrintSchedulePlanner([work], TimeZoneInfo.Utc, now, At(10, 0),
                WarehousePrintSettings.Default(false) with { PreparationMinutes = 10 }, new Dictionary<Guid, int>());
            var plan = planner.Build([tracking, pending], [], true);
            var slot = Assert.Single(plan, row => row.Input.Run.Id == tracking.Run.Id).Slot!;
            Assert.Equal(At(1, 9, 40), slot.PrintEndAt);
            Assert.Null(slot.ReleaseAt);
            Assert.Null(slot.AvailableAt);
            Assert.Null(Assert.Single(plan, row => row.Input.Run.Id == pending.Run.Id).Slot);
        }
    }

    [Fact]
    public void ForwardClockShiftClipsMissingTimeAndFallBackUsesBothOccurrences()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var spring = PrintSchedulePlanner.ToUtc(new DateOnly(2026, 3, 29), TimeSpan.FromMinutes(150), zone);
        var fallStart = PrintSchedulePlanner.ToUtc(new DateOnly(2026, 10, 25), TimeSpan.FromHours(2), zone);
        var fallEnd = PrintSchedulePlanner.ToUtc(new DateOnly(2026, 10, 25), TimeSpan.FromHours(2.5), zone, true);

        Assert.Equal(new DateTime(2026, 3, 29, 1, 0, 0, DateTimeKind.Utc), spring);
        Assert.Equal(TimeSpan.FromMinutes(90), fallEnd - fallStart);
    }

    [Fact]
    public void PreviewWarnsWhenUncoveredDemandIsAssignedAfterItsDeadline()
    {
        var demand = new PrintDemandDto(Guid.NewGuid(), Warehouse, Guid.NewGuid(), "Product", 2,
            new(2026, 12, 1), PrintDemandPriority.Urgent, At(1, 9), null);
        var before = new PrintScheduleDemand(demand, 2, 0, null);
        var after = new PrintScheduleDemand(demand, 0, 2, At(2, 11));

        var impact = Assert.Single(PrintScheduleService.BuildImpacts([before], [after]));

        Assert.True(impact.IsNewOrIncreasedDelay);
        Assert.Equal(0, impact.BeforeLateQuantity);
        Assert.Equal(2, impact.AfterLateQuantity);
    }

    private static PrintSchedulePlanner Planner(DateTime now, bool unattended, params PrintSchedulePeriod[] periods) =>
        new(periods, TimeZoneInfo.Utc, now, At(10, 0), WarehousePrintSettings.Default(unattended) with { PreparationMinutes = 0 },
            new Dictionary<Guid, int>());

    [Fact]
    public void VisitSnapshotPreservesTransfersPickupAndOvernightBed()
    {
        var input = PrintVisitPlannerTests.Fixture(2);
        var window = input.Window;
        var ids = window.ReadyAt.Keys.ToArray();
        var version = input.Files.Keys.First();
        var mix = Guid.NewGuid();
        var visit = new PrintVisitSimulation(window).TryAppend(
            [new(ids[0], "a", 16000000, 5, 60, version),
             new(ids[1], "a", 16000000, 5, 60, version, MixCatalogItemId: mix)])!;
        var empty = new Dictionary<Guid, long>();
        var end = visit.Cycles.Last().FinishedAt.AddMinutes(10);
        var plan = new PrintVisitPlan([visit], empty, empty, empty, empty, default, 0, null)
        {
            Pickup = new(end.AddMinutes(-9), end, [ids[0]])
        };
        var saved = PrintVisitAssignments.Create(new(input, new HashSet<Guid>()), plan,
            new Dictionary<Guid, Guid>(), _ => Guid.NewGuid());
        var json = System.Text.Json.JsonSerializer.Serialize(saved);
        var loaded = System.Text.Json.JsonSerializer.Deserialize<PrintVisitAssignments>(json)!;
        var rows = saved.Prints.Select(pair =>
        {
            var slot = pair.Value.Slot;
            var row = Input(slot.PrinterId, 60, plannedAt: slot.StartAt);
            return row with
            {
                Run = row.Run with { Id = pair.Key, PlateVersionId = version },
                PlannedReleaseAt = slot.ReleaseAt
            };
        }).ToArray();
        var planner = new PrintSchedulePlanner([window.Shift], TimeZoneInfo.Utc, window.Shift.Start,
            window.Shift.End, WarehousePrintSettings.Default(true), new Dictionary<Guid, int>());
        var placements = planner.Build(rows, [], false, assignments: loaded);
        var conflict = loaded with { Visits = [], ConflictedVisit = loaded.Visits.Single() };
        Assert.All(planner.Build(rows, [], false, assignments: conflict), row =>
        {
            Assert.Null(row.Slot);
            Assert.Equal("VisitConflict", row.NoSlotReason);
        });
        var nominal = rows.Select(r => r with
            { Run = r.Run with { DurationMinutes = 75, AutoPlanShiftStartAt = window.Shift.Start } }).ToArray();
        foreach (var row in planner.Build(nominal, [], false, assignments: loaded))
            Assert.Equal(saved.Prints[row.Input.Run.Id].Slot, row.Slot);
        foreach (var placement in placements)
            Assert.Equal(saved.Prints[placement.Input.Run.Id].Slot, placement.Slot);
        var cycles = loaded.Visits.Single().Cycles;
        Assert.Equal(visit.Cycles[1].GatewayWait, cycles[1].GatewayWait);
        Assert.Equal(window.HandledAt(end), placements.Single(p => p.Input.Run.PrinterId == ids[0]).Slot!.AvailableAt);
        var overnight = loaded.Prints[cycles[1].Job.RunId!.Value];
        Assert.Equal(mix, overnight.MixCatalogItemId);
        Assert.Null(overnight.Slot.ReleaseAt);
        var next = new PrintVisitSnapshot(input, new HashSet<Guid>()).CarryForward(loaded, [], TimeZoneInfo.Utc);
        Assert.Equal(cycles[1].Job.RunId, next.Input.BedRunIds[ids[1]]);
        Assert.Equal(cycles[1].FinishedAt, next.Input.Window.ReadyAt[ids[1]]);
        Assert.Equal(cycles[0].Job.RunId, Assert.Single(next.Input.ExpectedParts).RunId);
        var release = end.AddDays(1);
        var linked = loaded.WithReleases(new Dictionary<Guid, DateTime> { [cycles[1].Job.RunId!.Value] = release }, []);
        Assert.Equal(window.HandledAt(release), linked.Prints[cycles[1].Job.RunId!.Value].Slot.AvailableAt);
        var partial = Assert.Single(planner.Build([rows[0]], [], false, assignments: loaded));
        Assert.NotEqual(saved.Prints[rows[0].Run.Id].Slot, partial.Slot);
    }

    [Fact]
    public void FivePrinterVisitKeepsRemainingGroupSlotsAsStartsAreQueued()
    {
        var input = PrintVisitPlannerTests.Fixture(5);
        var window = input.Window;
        var version = input.Files.Keys.First();
        var visit = new PrintVisitSimulation(window).TryAppend(window.ReadyAt.Keys
            .Select(id => new PrintVisitJob(id, "a", 16_000_000, 5, 60, version)).ToArray())!;
        var empty = new Dictionary<Guid, long>();
        var plan = new PrintVisitPlan([visit], empty, empty, empty, empty, default, 0, null);
        var assignments = PrintVisitAssignments.Create(new(input, new HashSet<Guid>()), plan,
            new Dictionary<Guid, Guid>(), _ => Guid.NewGuid());
        var rows = assignments.Prints.Select(pair =>
        {
            var slot = pair.Value.Slot;
            var row = Input(slot.PrinterId, 60, plannedAt: slot.StartAt);
            return row with
            {
                Run = row.Run with { Id = pair.Key, PlateVersionId = version },
                PlannedReleaseAt = slot.ReleaseAt
            };
        }).ToArray();
        var now = visit.NotifyAt.AddMinutes(1);
        var planner = new PrintSchedulePlanner([window.Shift], TimeZoneInfo.Utc, now,
            window.Shift.End, WarehousePrintSettings.Default(true), new Dictionary<Guid, int>());
        for (var index = 0; index < rows.Length; index++)
        {
            var placements = planner.Build(rows, [], false, assignments: assignments);
            foreach (var pending in placements.Where(p => p.Input.Run.StartedAt is null))
                Assert.Equal(assignments.Prints[pending.Input.Run.Id].Slot, pending.Slot);

            var run = rows[index].Run;
            rows[index] = rows[index] with
            {
                Run = run with { StartedAt = now, RemoteStartPending = true, RemoteStartUnconfirmed = true }
            };
        }
    }

    private static PrintScheduleRunInput Input(Guid id, int duration, DateTime? startedAt = null,
        DateTime? plannedAt = null, bool pinned = false, PrintDemandPriority priority = PrintDemandPriority.Normal,
        IReadOnlyList<Guid>? compatible = null)
    {
        var run = new PrintRunDto(Guid.NewGuid(), Warehouse, "Warehouse", id, "Printer", PrinterType.Unmanaged,
            Guid.NewGuid(), Guid.NewGuid(), "Plate", 1, duration, "test.gcode", [], At(1, 8), plannedAt, pinned,
            startedAt, null, null, null, null,
            startedAt == null ? PrintRunStatus.Assigned : PrintRunStatus.Printing, []);
        return new(run, compatible ?? [id], priority, null, plannedAt);
    }

    private static DateTime At(int day, int hour, int minute = 0) =>
        new(2026, 12, day, hour, minute, 0, DateTimeKind.Utc);
}
