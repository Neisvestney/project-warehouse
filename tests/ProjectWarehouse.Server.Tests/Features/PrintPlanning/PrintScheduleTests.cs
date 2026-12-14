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

    [Fact]
    public void OvernightPrintOccupiesBedUntilOperatorReturns()
    {
        var first = Input(Printer, duration: 180, priority: PrintDemandPriority.Urgent);
        var second = Input(Printer, duration: 30);
        var planner = Planner(At(1, 16), true,
            new(At(1, 9), At(1, 17)), new(At(2, 9), At(2, 17)));

        var plan = planner.Build([second, first], [], true);

        Assert.Equal(At(1, 19), plan[0].Slot!.PrintEndAt);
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
        Assert.Equal(At(2, 12, 5), row.Slot.ReleaseAt);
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
    [InlineData(11, 29, 0, false)]
    [InlineData(11, 30, 0, true)]
    [InlineData(11, 30, 5, false)]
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
        Assert.Equal(At(1, 9, 55), placement.Slot!.PrintEndAt);
        Assert.Equal(At(1, 10), placement.Slot.ReleaseAt);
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

    [Fact]
    public void NearRemovalsCanShareAnOperatorVisitAcrossPrinters()
    {
        var early = Input(Printer, duration: 30, priority: PrintDemandPriority.Urgent);
        var late = Input(Alternative, duration: 37);
        var planner = Planner(At(1, 9), false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));

        var plan = planner.Build([early, late], [], true).ToDictionary(row => row.Input.Run.Id);

        Assert.Equal(At(1, 9, 42), plan[early.Run.Id].Slot!.ReleaseAt);
        Assert.Equal(plan[late.Run.Id].Slot!.ReleaseAt, plan[early.Run.Id].Slot!.ReleaseAt);
        Assert.Equal(PrintSlotReason.CombinedRemoval, plan[early.Run.Id].Slot!.Reason);
    }

    [Fact]
    public void ConfirmedRunWithoutSlotCannotCoverSchedule()
    {
        var planner = Planner(At(1, 9), false, new PrintSchedulePeriod(At(1, 9), At(1, 17)));
        var row = Assert.Single(planner.Build([Input(Printer, duration: 60)], [], false));

        Assert.Null(row.Slot);
        Assert.Contains(PrintScheduleIssue.NoSlot, row.Issues);
    }

    [Fact]
    public void RunQueuedForReassignmentPreventsDuplicateProposalAndGetsAnAvailabilityDateAfterScheduling()
    {
        var input = Input(Printer, duration: 60, plannedAt: At(1, 10), compatible: [Alternative]);
        var part = new PrintPartQuantityDto(Guid.NewGuid(), "Part", 1);
        var demand = new PrintDemandInput(new(Guid.NewGuid(), Warehouse, Guid.NewGuid(), "Product", 1,
            new(2026, 12, 1), PrintDemandPriority.Normal, At(1, 8), null), 0, [part]);
        var version = new PrintVersionCandidate(input.Run.PlateVersionId, "Plate", 1, 60, [part],
            [new(Alternative, "Alternative", 65)]);
        var source = new PrintDemandService.ScheduleSource([demand], [], new Dictionary<Guid, long>(), [],
            [version], new Dictionary<Guid, long>(), [new(part.PartId, 1, DateOnly.MaxValue, input.Run.Id)],
            [input.Run.Id], demand.Demand.DueDate, TimeZoneInfo.Utc);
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
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void UnconfirmedRemoteRunKeepsItsBedAndHasNoDatedOutput(bool unconfirmed, bool needsReview)
    {
        var initial = Input(Printer, duration: 30, startedAt: At(1, 9));
        var tracking = initial with
        {
            Run = initial.Run with
            {
                TracksPrinterTelemetry = true,
                RemoteStartUnconfirmed = unconfirmed,
                RemoteNeedsReview = needsReview,
            },
        };
        var pending = Input(Printer, duration: 15);
        var work = new PrintSchedulePeriod(At(1, 9), At(1, 17));

        foreach (var now in new[] { At(1, 9, 20), At(1, 10) })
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
