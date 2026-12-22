using System.Diagnostics;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using Xunit.Abstractions;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintVisitPlannerTests(ITestOutputHelper output)
{
    private static readonly DateTime Start = new(2026, 12, 17, 6, 30, 0, DateTimeKind.Utc);
    private static readonly Guid[] Products = Enumerable.Range(1, 4).Select(i => Id(1, i)).ToArray();

    [Theory]
    [InlineData(18, 12, 15, 0)]
    [InlineData(18, 55, 4, 0)]
    [InlineData(18, 115, 2, 2)]
    [InlineData(18, 115, 2, 4)]
    [InlineData(15, 12, 15, 0)]
    public void PlansDevMixWithinShift(int count, int visitCost, int deviationCost, int minuteCost)
    {
        var input = Fixture(count) with { Profile = new(15, visitCost, deviationCost, minuteCost) };
        var watch = Stopwatch.StartNew();
        var plan = new PrintVisitPlanner(input).Build();
        watch.Stop();
        Report($"Search {count}/{visitCost}/{minuteCost}", plan, input, watch.ElapsedMilliseconds);
        if (visitCost == 12)
        {
            watch.Restart();
            var baseline = PrintVisitBaseline.Build(input, 6);
            Report($"Baseline {count}", baseline, input, watch.ElapsedMilliseconds);
            Assert.True(plan.ProjectedKits.Values.Sum() >= baseline.ProjectedKits.Values.Sum());
        }
        Assert.NotEmpty(plan.Visits);
        Assert.True(plan.Slack >= TimeSpan.Zero);
        var ready = input.Window.ReadyAt.ToDictionary();
        var previous = Start;
        foreach (var visit in plan.Visits)
        {
            Assert.Equal(visit.Cycles.Max(c => ready[c.Job.PrinterId]), visit.ReadyAt);
            Assert.True(visit.NotifyAt >= previous && visit.NotifyAt >= visit.ReadyAt);
            Assert.Equal(visit.NotifyAt.AddMinutes(5), visit.ArrivalAt);
            Assert.Equal(visit.ArrivalAt.AddMinutes(4 * visit.Cycles.Count), visit.ServiceEnd);
            Assert.Equal(visit.Cycles.Count, visit.Cycles.Select(c => c.Job.PrinterId).Distinct().Count());
            foreach (var cycle in visit.Cycles)
            {
                Assert.InRange(cycle.PreparationAt, visit.ServiceEnd, input.Window.Shift.End);
                ready[cycle.Job.PrinterId] = cycle.FinishedAt;
            }
            previous = visit.ServiceEnd;
        }
        Assert.True(plan.ProjectedKits.Values.Sum() > plan.RemovedKits.Values.Sum());
        Assert.All(plan.LeftoverParts.Values, value => Assert.True(value >= 0));
    }

    [Fact]
    public void ComparesFiveIndependentShiftsWithCacheAndOutputCarriedForward()
    {
        foreach (var size in new[] { 4, 6, 9 })
            Replay($"Baseline {size}", new(15, 12, 15), size);
        Replay("Search light", new(15, 12, 15));
        Replay("Search normal", new(15, 55, 4));
        Replay("Search busy", new(15, 115, 2, 2));
        Replay("Search emergency", new(15, 115, 2, 4));
    }

    private void Replay(string name, PrintVisitProfile profile, int? baselineSize = null)
    {
        var input = Fixture(18) with { Profile = profile };
        var accepted = Products.ToDictionary(id => id, _ => 0L);
        var pending = Products.ToDictionary(id => id, _ => 0L);
        var cache = new HashSet<(Guid PrinterId, string Sha256)>();
        var visits = 0;
        var starts = 0;
        var transfers = 0;
        var projectedLeftovers = 0L;
        var minutes = 0d;
        var watch = Stopwatch.StartNew();
        for (var day = 0; day < 5; day++)
        {
            var plan = baselineSize is { } size ? PrintVisitBaseline.Build(input, size) : new PrintVisitPlanner(input).Build();
            var cycles = plan.Visits.SelectMany(v => v.Cycles).ToArray();
            var next = Start.AddDays(day + 1);
            Assert.All(cycles, cycle => Assert.True(cycle.FinishedAt <= next));
            Assert.Equal(18, cycles.Select(c => c.Job.PrinterId).Distinct().Count());
            visits += plan.Visits.Count;
            starts += cycles.Length;
            minutes += plan.Visits.Sum(v => (v.ServiceEnd - v.NotifyAt).TotalMinutes);
            foreach (var cycle in cycles)
            {
                var cold = cache.Add((cycle.Job.PrinterId, cycle.Job.Sha256));
                Assert.Equal(cold, cycle.Transfer > TimeSpan.Zero);
                if (cold)
                    transfers++;
            }

            var carry = input.Carry.ToDictionary();
            projectedLeftovers = plan.LeftoverParts.Values.Sum();
            var total = plan.RemovedKits.Values.Sum();
            foreach (var product in input.Mix)
            {
                var id = product.CatalogItemId;
                accepted[id] += plan.RemovedKits[id];
                pending[id] = plan.ProjectedKits[id] - plan.RemovedKits[id];
                carry[id] = carry.GetValueOrDefault(id) + total * (decimal)product.Percent / 100 - plan.RemovedKits[id];
            }
            input = input with
            {
                Window = input.Window with
                {
                    Shift = new(next, next.AddMinutes(500)), OperatorFreeAt = next, GatewayFreeAt = next,
                    ReadyAt = input.Window.ReadyAt.Keys.ToDictionary(id => id, _ => next), CachedFiles = cache.ToArray()
                },
                Stock = plan.RemovedParts, Carry = carry,
                OnBeds = cycles.GroupBy(c => c.Job.PrinterId).ToDictionary(
                    g => g.Key, g => input.Versions.Single(v => v.Id == g.Last().Job.VersionId).Output)
            };
        }
        output.WriteLine($"{name} five shifts {watch.ElapsedMilliseconds}ms: {starts} starts, {visits} visits, " +
            $"{minutes} min, {transfers} transfers, {accepted.Values.Sum()} accepted " +
            $"({string.Join("/", Products.Select(id => accepted[id]))}), {pending.Values.Sum()} pending, " +
            $"{input.Stock.Values.Sum()} physically unpaired, {projectedLeftovers} projected unpaired");
    }

    [Fact]
    public void OpeningMixCountsOnlySurplusAfterOrderAndKeepsIncompletePair()
    {
        var input = Fixture(1);
        var id = Products[0];
        var recipe = input.Recipes[id];
        var date = DateOnly.FromDateTime(Start);
        var order = new PrintDemandDto(Id(6, 1), Id(5, 1), id, "Accord", 1, date, PrintDemandPriority.Urgent, Start, null);
        var printer = input.Window.ReadyAt.Keys.Single();
        input = input with
        {
            DemandSource = new([new(order, 0, recipe)], [], new Dictionary<Guid, long>(), [],
                input.Versions, new Dictionary<Guid, long>(), [], [], date, TimeZoneInfo.Utc, input.Recipes),
            Stock = new Dictionary<Guid, long> { [recipe[0].PartId] = 3 },
            BedRunIds = new Dictionary<Guid, Guid> { [printer] = Id(7, 1) },
            OnBeds = new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [printer] = [recipe[1]] },
            ExpectedParts = [new(recipe[1].PartId, 1, date, Id(7, 2))]
        };
        var planner = new PrintVisitPlanner(input);
        Assert.Equal(1, planner.OpeningKits[id]);
        var opening = planner.Evaluate([]);
        Assert.Equal(1, opening.ProjectedKits[id]);
        Assert.Equal(1, opening.LeftoverParts[recipe[0].PartId]);
    }

    [Fact]
    public void PreviousKitsStayInForecastWithoutDistortingNewMix()
    {
        var input = Fixture(6) with { Profile = new(15, 55, 4) };
        var id = Products[3];
        var part = input.Recipes[id].Single();
        var run = Guid.NewGuid();
        var expected = new PrintPartSupply(part.PartId, 36 * part.Quantity, DateOnly.FromDateTime(Start), run);
        var loaded = input with { ExpectedParts = [expected] };
        var planner = new PrintVisitPlanner(loaded);
        Assert.Equal(36, planner.OpeningKits[id]);
        var baseline = new PrintVisitPlanner(input).Build();
        var plan = planner.Build();
        foreach (var product in Products)
            Assert.Equal(baseline.ProjectedKits[product] + (product == id ? 36 : 0), plan.ProjectedKits[product]);
        Assert.Equal(baseline.RemovedKits, plan.RemovedKits);
        var current = loaded with { ShiftMixRuns = new HashSet<Guid> { run } };
        Assert.Equal(0, new PrintVisitPlanner(current).OpeningKits[id]);
        var unconfirmed = loaded with { ExpectedParts = [expected with { IsUnconfirmed = true }] };
        Assert.Equal(0, new PrintVisitPlanner(unconfirmed).OpeningKits[id]);
    }

    [Fact]
    public void OccupiedBedContributesOnlyAfterRemovalAndStaleOrUncertainBedsStayBlocked()
    {
        var input = Fixture(4);
        var ids = input.Window.ReadyAt.Keys.ToArray();
        var right = input.Recipes[Products[0]][1];
        var now = Start.AddMinutes(16);
        var due = Start.AddMinutes(55);
        var active = Running(ids[0], due, right);
        var stale = Running(ids[1], Start.AddMinutes(5), right);
        var uncertain = Running(ids[2], due, right);
        uncertain = uncertain with { Input = uncertain.Input with
        {
            Run = uncertain.Input.Run with { RemoteStartUnconfirmed = true }
        } };
        var snapshot = PrintVisitSnapshot.TryCreate(input with { Mix = [new(Products[0], 100)] },
            now, [active, stale, uncertain])!;
        Assert.True(snapshot.BlockedPrinterIds.SetEquals([ids[1], ids[2]]));
        Assert.Equal(now, snapshot.Input.Window.OperatorFreeAt);
        Assert.Equal(due, snapshot.Input.Window.ReadyAt[ids[0]]);
        Assert.Empty(snapshot.Input.Stock);
        var planner = new PrintVisitPlanner(snapshot.Input);
        var before = planner.Evaluate([]);
        Assert.Empty(before.RemovedParts);
        Assert.Equal(1, before.LeftoverParts[right.PartId]);
        var plan = planner.Build();
        var first = plan.Visits.First(v => v.Cycles.Any(c => c.Job.PrinterId == ids[0]));
        Assert.True(first.NotifyAt >= due);
        Assert.All(plan.Visits.SelectMany(v => v.Cycles), c => Assert.DoesNotContain(c.Job.PrinterId, snapshot.BlockedPrinterIds));
        Assert.Equal(1, planner.Evaluate([first]).RemovedParts[right.PartId]);
        Assert.Equal(4, input.Window.ReadyAt.Count);
    }

    [Fact]
    public void UploadAllowsAnotherVisitOnlyAfterEstimatedPrintEnd()
    {
        var input = Fixture(1);
        var printer = input.Window.ReadyAt.Keys.Single();
        var due = Start.AddMinutes(55);
        var active = Running(printer, due, input.Recipes[Products[0]][1]);
        var run = active.Input.Run with
        {
            RemoteStartPending = true, RemoteUploadPending = true, RemoteStartUnconfirmed = true,
        };
        active = active with { Input = active.Input with { Run = run }, HasRemoteStartForecast = true };
        var snapshot = PrintVisitSnapshot.TryCreate(input, Start, [active])!;
        Assert.DoesNotContain(printer, snapshot.BlockedPrinterIds);
        Assert.Equal(due, snapshot.Input.Window.ReadyAt[printer]);
        var plan = new PrintVisitPlanner(snapshot.Input).Build();
        Assert.True(plan.Visits.First().NotifyAt >= due);
    }

    [Fact]
    public void PinReservesApproachServiceUploadAndRemovalWithoutMovingItsPrinter()
    {
        var input = Fixture(2);
        var version = input.Versions[0];
        var id = version.Printers[0].Id;
        var other = version.Printers[1].Id;
        var active = Running(id, Start.AddMinutes(40), version.Output[0]);
        var start = Start.AddMinutes(16);
        var release = Start.AddMinutes(250);
        var run = active.Input.Run with
        {
            StartedAt = null, IsSchedulePinned = true, Status = PrintRunStatus.Assigned,
            PlannedStartAt = start, DurationMinutes = version.DurationMinutes, PlateVersionId = version.Id
        };
        var pin = active with
        {
            IsPinned = true, Input = active.Input with { Run = run },
            Slot = new PrintScheduleSlot(id, start, start.AddMinutes(195), release, null, PrintSlotReason.Pinned)
                { OperatorStartEndsAt = start.AddMinutes(4) }
        };
        var snapshot = PrintVisitSnapshot.TryCreate(input, Start, [pin])!;
        Assert.Contains(id, snapshot.BlockedPrinterIds);
        var window = snapshot.Input.Window;
        Assert.Equal(new PrintSchedulePeriod(Start.AddMinutes(11), Start.AddMinutes(24)), window.Reservations[0]);
        Assert.Equal(new PrintSchedulePeriod(Start.AddMinutes(241), release), window.Reservations[1]);
        var simulation = new PrintVisitSimulation(window);
        PrintVisitJob job = new(other, "test", 24_241_526, 10, 181);
        Assert.Null(simulation.TryAppend([job], Start));
        Assert.Equal(Start.AddMinutes(24), simulation.TryAppend([job])!.NotifyAt);
        var plan = new PrintVisitPlanner(snapshot.Input).Build();
        Assert.NotEmpty(plan.Visits);
        foreach (var visit in plan.Visits)
        {
            Assert.All(visit.Cycles, cycle => Assert.Equal(other, cycle.Job.PrinterId));
            Assert.All(window.Reservations, period =>
                Assert.True(visit.Cycles[^1].PreparationAt <= period.Start || visit.NotifyAt >= period.End));
        }
        Assert.Null(PrintVisitSnapshot.TryCreate(input, Start, [pin, pin]));
        var delayed = input.Window.ReadyAt.ToDictionary();
        delayed[id] = start.AddMinutes(-2);
        Assert.Null(PrintVisitSnapshot.TryCreate(input with { Window = input.Window with { ReadyAt = delayed } },
            Start, [pin]));
    }

    [Fact]
    public void PendingStartReservesOrderWithoutPromisingDeliveryOrDuplicatingOnSecondPrinter()
    {
        var input = Fixture(2);
        var id = Products[3];
        var date = DateOnly.FromDateTime(Start);
        var order = new PrintDemandDto(Id(6, 1), Id(5, 1), id, "UAZ", 1, date, PrintDemandPriority.Urgent, Start, null);
        var active = Running(input.Window.ReadyAt.Keys.First(), Start.AddMinutes(40), input.Recipes[id][0]);
        var run = active.Input.Run with
        {
            StartedAt = null, RemoteStartUnconfirmed = true, PlannedStartAt = Start.AddHours(-1),
            ExpectedOutputs = input.Recipes[id]
        };
        input = input with
        {
            Mix = [],
            DemandSource = new([new(order, 0, input.Recipes[id])], [], new Dictionary<Guid, long>(), [],
                input.Versions, new Dictionary<Guid, long>(), [], [], date, TimeZoneInfo.Utc, input.Recipes)
        };
        var snapshot = PrintVisitSnapshot.TryCreate(input, Start, [active with { Input = active.Input with { Run = run } }])!;
        Assert.Single(snapshot.Input.Window.ReadyAt);
        var plan = new PrintVisitPlanner(snapshot.Input).Build();
        Assert.Empty(plan.Visits);
        Assert.Equal(1, PrintVisitAccounting.Evaluate(snapshot.Input, plan).Final.Demands.Single().ShortfallByDue);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public void AfternoonManualVisitPreservesBothAttendedRemovals(int minutesAfterLunch)
    {
        var input = Fixture(2);
        var ids = input.Window.ReadyAt.Keys.ToArray();
        var part = input.Recipes[Products[0]][0];
        var morning = Running(ids[0], Start.AddMinutes(40), part);
        var row = Running(ids[1], Start.AddMinutes(40), part);
        var run = row.Input.Run with { StartedAt = null, PlateVersionId = input.Versions[0].Id };
        var lunchEnd = Start.AddMinutes(270);
        var manual = row with
        {
            Input = row.Input with { Run = run },
            Slot = row.Slot! with { StartAt = lunchEnd.AddMinutes(minutesAfterLunch) }
        };
        var window = input.Window with
        {
            AllowUnattendedPrinting = false, Breaks = [new(lunchEnd.AddHours(-1), lunchEnd)]
        };
        var snapshot = PrintVisitSnapshot.TryCreate(input with { Window = window }, Start, [morning])!
            .ScheduleManual([manual], TimeZoneInfo.Utc);
        var visit = Assert.Single(snapshot.ManualVisits);
        Assert.Equal(lunchEnd.AddMinutes(Math.Max(0, minutesAfterLunch - window.WalkMinutes)), visit.NotifyAt);
        Assert.Equal(2, snapshot.ManualPickups.Count);
        Assert.Equal(3, snapshot.Input.Window.Reservations.Count);
        Assert.Equal(2, snapshot.Input.ExpectedParts.Count);
        Assert.Empty(snapshot.Input.OnBeds);
        Assert.True(snapshot.Input.Window.CanClearBeds());
        Assert.True(snapshot.ManualPickups[0].ServiceEnd <= window.Breaks[0].Start);
        Assert.True(snapshot.ManualPickups[1].NotifyAt >= window.Breaks[0].End);
    }

    [Fact]
    public void ManualAfterDemandsLeavesMorningForUrgentRun()
    {
        var input = Fixture(1);
        var date = DateOnly.FromDateTime(Start);
        var id = Products[3];
        var order = new PrintDemandDto(Id(6, 1), Id(5, 1), id, "UAZ", 1, date, PrintDemandPriority.Urgent, Start, null);
        input = input with
        {
            DemandSource = new([new(order, 0, input.Recipes[id])], [], new Dictionary<Guid, long>(), [],
                input.Versions, new Dictionary<Guid, long>(), [], [], date, TimeZoneInfo.Utc, input.Recipes)
        };
        var printer = input.Window.ReadyAt.Keys.Single();
        var row = Running(printer, Start.AddMinutes(40), input.Recipes[Products[0]][0]);
        var run = row.Input.Run with { StartedAt = null, PlateVersionId = input.Versions[0].Id };
        var manual = row with { Input = row.Input with { Run = run }, Slot = row.Slot! with { StartAt = Start } };
        var snapshot = PrintVisitSnapshot.TryCreate(input, Start, [])!
            .ReserveDemands(TimeZoneInfo.Utc).ScheduleManual([manual], TimeZoneInfo.Utc);
        var plan = new PrintVisitPlanner(snapshot.Input).Evaluate([]);
        var saved = PrintVisitAssignments.Create(snapshot, plan, snapshot.OpeningBeds!, _ => Guid.NewGuid());
        var demand = Assert.Single(saved.Prints).Value;
        Assert.Equal(Start, demand.Slot.StartAt);
        Assert.True(demand.Slot.ReleaseAt <= saved.ManualSlots[run.Id]!.StartAt);
        Assert.Equal(input.Versions[^1].Id, demand.VersionId);
        Assert.Single(snapshot.Input.ExpectedParts);
    }

    [Fact]
    public void OverdueManualWorkKeepsPrinterAndReservesServiceBeforeMix()
    {
        var input = Fixture(2);
        var printer = input.Window.ReadyAt.Keys.First();
        var row = Running(printer, Start.AddMinutes(40), input.Recipes[Products[0]][0]);
        var run = row.Input.Run with
        {
            StartedAt = null, PlannedStartAt = Start.AddDays(-1), IsSchedulePinned = true,
            PlateVersionId = input.Versions[0].Id, ManualPriority = PrintRunManualPriority.BeforeDemands
        };
        Assert.True(PrintScheduleService.CanReplanVisit(run));
        Assert.False(PrintScheduleService.CanReplanVisit(run with { OperatorStartedAt = Start }));
        Assert.False(PrintScheduleService.CanReplanVisit(run with { RemoteStartPending = true }));
        var manual = row with { Input = row.Input with { Run = run }, Slot = row.Slot! with { StartAt = Start.AddMinutes(30) } };
        var snapshot = PrintVisitSnapshot.TryCreate(input, Start, [])!.ScheduleManual([manual], TimeZoneInfo.Utc);
        var visit = Assert.Single(snapshot.ManualVisits);
        Assert.Equal(printer, visit.Cycles.Single().Job.PrinterId);
        Assert.Equal(Start.AddMinutes(30), visit.ArrivalAt);
        Assert.Equal(visit.Cycles.Single().FinishedAt, snapshot.Input.Window.ReadyAt[printer]);
        Assert.Single(snapshot.Input.Window.Reservations);
        Assert.Empty(snapshot.Waiting);
        var waiting = snapshot.ScheduleManual([manual with { Slot = null }], TimeZoneInfo.Utc);
        Assert.Contains(run.Id, waiting.Waiting);
        Assert.All(waiting.Input.Versions, v => Assert.DoesNotContain(v.Printers, p => p.Id == printer));
    }

    [Fact]
    public void PendingCommitmentPreventsUnreservedShadowPlan()
    {
        var input = Fixture(1);
        var active = Running(input.Window.ReadyAt.Keys.Single(), Start.AddMinutes(40), input.Recipes[Products[0]][1]);
        var pin = active with { IsPinned = true, Input = active.Input with
        {
            Run = active.Input.Run with { StartedAt = null, IsSchedulePinned = true, Status = PrintRunStatus.Assigned }
        } };
        Assert.Null(PrintVisitSnapshot.TryCreate(input, Start, [pin]));
    }

    private static PrintSchedulePlacement Running(Guid id, DateTime end, PrintPartQuantityDto output)
    {
        var run = new PrintRunDto(Guid.NewGuid(), Id(5, 1), "Warehouse", id, "Printer", PrinterType.Unmanaged,
            Guid.NewGuid(), Guid.NewGuid(), "Plate", 1, 60, "test.gcode", [output], Start.AddHours(-2),
            null, false, end.AddHours(-1), null, null, null, null, PrintRunStatus.Printing, []);
        return new(new(run, [id], PrintDemandPriority.Normal, null, null),
            new(id, run.StartedAt!.Value, end, null, null, PrintSlotReason.InProgress), false, []);
    }

    [Fact]
    public void ReplanIgnoresFutureCallsAndKeepsTheCalledGroup()
    {
        var input = Fixture(18);
        var planner = new PrintVisitPlanner(input);
        var original = planner.Build();
        var first = original.Visits[0];
        var shifted = original.Visits.Select(v => v with { NotifyAt = v.NotifyAt.AddMinutes(1) }).ToArray();
        var fresh = planner.Replan(shifted, false, resetFuture: true)!;
        Assert.Equal(original.Visits.Select(v => v.NotifyAt), fresh.Visits.Select(v => v.NotifyAt));

        shifted[0] = first;
        var called = planner.Replan(shifted, true, resetFuture: true)!;
        Assert.Equal(first.NotifyAt, called.Visits[0].NotifyAt);
        Assert.Equal(first.Cycles.Select(c => c.Job), called.Visits[0].Cycles.Select(c => c.Job));
        Assert.Equal(planner.Replan([first], true)!.Visits.Select(v => v.NotifyAt),
            called.Visits.Select(v => v.NotifyAt));
    }

    [Fact]
    public void DelayedOperatorKeepsCalledGroupAndDoesNotWalkTwice()
    {
        var input = Fixture(18);
        var original = new PrintVisitPlanner(input).Build();
        var first = original.Visits[0];
        var late = first.ArrivalAt.AddMinutes(15);
        var changed = input with { Window = input.Window with { OperatorFreeAt = late } };
        var watch = Stopwatch.StartNew();
        var revised = new PrintVisitPlanner(changed).Replan(original.Visits, true)!;
        Report("Search late", revised, changed, watch.ElapsedMilliseconds);
        var locked = revised.Visits[0];
        Assert.Equal(first.NotifyAt, locked.NotifyAt);
        Assert.Equal(late, locked.ArrivalAt);
        Assert.Equal(first.Cycles.Select(c => c.Job), locked.Cycles.Select(c => c.Job));
        Assert.Equal(first.ServiceEnd.AddMinutes(15), locked.ServiceEnd);
        Assert.True(revised.Slack >= TimeSpan.Zero);
        Assert.Equal(Start.AddMinutes(5), original.Visits[0].ArrivalAt);

        var missed = changed with { Window = changed.Window with { OperatorFreeAt = input.Window.Shift.End } };
        Assert.Null(new PrintVisitPlanner(missed).Replan(original.Visits, true));
    }

    [Fact]
    public void CalledVisitKeepsRemainingJobsAfterBedsAreReleased()
    {
        var input = Fixture(5);
        var original = new PrintVisitPlanner(input).Build();
        var first = original.Visits[0];
        Assert.True(first.Cycles.Count > 1);
        var remaining = first.Cycles.Skip(1).ToArray();
        var released = first.ArrivalAt.AddSeconds(25);
        var beds = remaining.Select(cycle => cycle.Job.PrinterId).ToHashSet();
        var ready = input.Window.ReadyAt.ToDictionary();
        foreach (var id in beds)
            ready[id] = released;
        var window = input.Window with
        {
            ReadyAt = ready,
            BedReleaseReadyAt = beds.ToDictionary(id => id, _ => released),
            OperatorFreeAt = first.ArrivalAt
        };

        var revised = new PrintVisitPlanner(input with { Window = window })
            .Replan([first with { Cycles = remaining }], true);

        Assert.NotNull(revised);
        var kept = revised.Visits[0];
        Assert.Equal(first.NotifyAt, kept.NotifyAt);
        Assert.Equal(released, kept.ArrivalAt);
        Assert.Equal(remaining.Select(cycle => cycle.Job), kept.Cycles.Select(cycle => cycle.Job));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CalledVisitResumesAfterAnElapsedBreak(bool unattended)
    {
        var input = Fixture(1);
        var original = new PrintVisitPlanner(input).Build().Visits[0];
        var printer = original.Cycles[0].Job.PrinterId;
        var now = Start.AddMinutes(75);
        var released = new Dictionary<Guid, DateTime> { [printer] = now };
        var window = input.Window with
        {
            ReadyAt = released,
            BedReleaseReadyAt = released,
            OperatorFreeAt = now,
            AllowUnattendedPrinting = unattended,
            Breaks = [new(Start.AddMinutes(40), Start.AddMinutes(70))]
        };

        var revised = new PrintVisitPlanner(input with { Window = window }).Replan([original], true);

        Assert.NotNull(revised);
        Assert.Equal(original.NotifyAt, revised.Visits[0].NotifyAt);
        Assert.Equal(now, revised.Visits[0].ArrivalAt);
    }

    [Fact]
    public void UnrecoverableCalledVisitLeavesOtherPrintersAvailable()
    {
        var input = Fixture(5);
        var original = new PrintVisitPlanner(input).Build();
        var first = original.Visits[0];
        var affected = first.Cycles.First();
        var pending = first with { Cycles = [affected] };
        var ready = input.Window.ReadyAt.ToDictionary();
        ready[affected.Job.PrinterId] = first.NotifyAt.AddMinutes(1);
        var planner = new PrintVisitPlanner(input with { Window = input.Window with { ReadyAt = ready } });

        Assert.Null(planner.Replan([pending], true));
        var fallback = planner.ReplanAroundConflict([pending]);

        Assert.NotNull(fallback);
        Assert.NotEmpty(fallback.Visits);
        Assert.DoesNotContain(fallback.Visits.SelectMany(visit => visit.Cycles),
            cycle => cycle.Job.PrinterId == affected.Job.PrinterId);
    }

    [Fact]
    public void DelayedBedCannotReceiveEarlyCall()
    {
        var input = Fixture(3);
        var original = new PrintVisitPlanner(input).Build();
        var id = original.Visits[0].Cycles[0].Job.PrinterId;
        var ready = input.Window.ReadyAt.ToDictionary();
        ready[id] = Start.AddMinutes(90);
        var changed = input with { Window = input.Window with { ReadyAt = ready } };
        var planner = new PrintVisitPlanner(changed);
        var partial = planner.Replan(original.Visits, true)!;
        Assert.Equal(original.Visits[0].NotifyAt, partial.Visits[0].NotifyAt);
        Assert.Equal(original.Visits[0].ArrivalAt, partial.Visits[0].ArrivalAt);
        Assert.Equal(original.Visits[0].Cycles.Where(c => c.Job.PrinterId != id).Select(c => c.Job),
            partial.Visits[0].Cycles.Select(c => c.Job));
        Assert.True(partial.Visits.First(v => v.Cycles.Any(c => c.Job.PrinterId == id)).NotifyAt >= ready[id]);
        var revised = planner.Replan(original.Visits, false)!;
        Assert.True(revised.Visits.First(v => v.Cycles.Any(c => c.Job.PrinterId == id)).NotifyAt >= ready[id]);
    }

    [Fact]
    public void OrderBatchExcessCountsTowardsMixBeforeSelectingNextJob()
    {
        var input = Fixture(2);
        var first = Products[0];
        var second = Products[1];
        var recipes = new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>
        {
            [first] = input.Recipes[Products[3]],
            [second] = input.Versions[4].Output
        };
        var date = DateOnly.FromDateTime(Start);
        var order = new PrintDemandDto(Id(6, 1), Id(5, 1), first, "UAZ", 1, date, PrintDemandPriority.Urgent, Start, null);
        input = input with
        {
            Window = input.Window with { Shift = new(Start, Start.AddMinutes(45)) },
            Recipes = recipes, Mix = [new(first, 50), new(second, 50)],
            DemandSource = new([new(order, 0, recipes[first])], [], new Dictionary<Guid, long>(), [],
                input.Versions, new Dictionary<Guid, long>(), [], [], date, TimeZoneInfo.Utc, recipes)
        };
        var plan = new PrintVisitPlanner(input).Build();
        Assert.Equal(1, plan.DemandCoverage!.Projected[order.Id]);
        Assert.Equal(1, plan.ProjectedKits[first]);
        Assert.Equal(1, plan.ProjectedKits[second]);
    }

    [Fact]
    public void FinalPickupCountsOnlyAfterHandlingOnWarehouseDate()
    {
        var input = Fixture(1);
        var printer = input.Window.ReadyAt.Keys.Single();
        var id = Products[3];
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(-8), "Test", "Test");
        var date = PrintSchedulePlanner.LocalDate(Start, zone);
        var order = new PrintDemandDto(Id(6, 1), Id(5, 1), id, "UAZ", 1, date, PrintDemandPriority.Urgent, Start, null);
        input = input with
        {
            OnBeds = new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [printer] = input.Recipes[id] },
            DemandSource = new([new(order, 0, input.Recipes[id])], [], new Dictionary<Guid, long>(), [],
                input.Versions, new Dictionary<Guid, long>(), [], [], date, zone, input.Recipes)
        };
        input = input with { Mix = [] };
        var empty = new PrintVisitPlanner(input).Build();
        Assert.Empty(empty.Visits);
        Assert.Equal(printer, Assert.Single(empty.Pickup!.Printers));
        Assert.Equal(1, empty.DemandCoverage!.HandledInShift[order.Id]);
        Assert.Equal(-input.Profile.VisitCost, empty.Score);
        var result = PrintVisitAccounting.Evaluate(input, empty);
        Assert.Equal(1, result.BeforePickup.Demands.Single().ShortfallByDue);
        Assert.Equal(0, result.Final.Demands.Single().ShortfallByDue);
        var latePin = input with
        {
            ExpectedParts = input.Recipes[id].Select(p =>
                new PrintPartSupply(p.PartId, p.Quantity, date.AddDays(1), Id(8, 1), Start.AddDays(1))).ToArray()
        };
        var replacement = PrintVisitAccounting.Evaluate(latePin, new PrintVisitPlanner(latePin).Evaluate([]));
        Assert.Equal(1, replacement.BeforePickup.Demands.Single().ShortfallByDue);
        Assert.Equal(0, replacement.Final.Demands.Single().ShortfallByDue);
        var cutoff = result.Pickup!.ServiceEnd.AddMinutes(PrintCycleTiming.HandlingMinutes);
        var shortDay = input with { Window = input.Window with { Shift = new(Start, cutoff.AddTicks(-1)) } };
        Assert.Null(new PrintVisitPlanner(shortDay).Build().Pickup);
        var late = input with { Window = input.Window with { OperatorFreeAt = Start.AddHours(2) } };
        var latePlan = new PrintVisitPlanner(late).Build();
        Assert.Equal(0, latePlan.DemandCoverage!.HandledInShift[order.Id]);
        Assert.Equal(1, PrintVisitAccounting.Evaluate(late, latePlan).Final.Demands.Single().ShortfallByDue);
    }

    [Fact]
    public void UrgentOrderOutsideMixGoesBeforeNightAndDoesNotCountAsMixOutput()
    {
        var input = Fixture(1);
        var id = Products[3];
        var date = DateOnly.FromDateTime(Start);
        var order = new PrintDemandDto(Id(6, 1), Id(5, 1), id, "UAZ", 2, date, PrintDemandPriority.Urgent, Start, null);
        var demand = new PrintDemandService.ScheduleSource([new(order, 0, input.Recipes[id])], [],
            new Dictionary<Guid, long>(), [], input.Versions, new Dictionary<Guid, long>(), [], [],
            date, TimeZoneInfo.Utc, input.Recipes);
        input = input with { DemandSource = demand, Mix = [new(Products[0], 100), new(id, 0)] };
        var plan = new PrintVisitPlanner(input).Build();
        Assert.Equal(input.Versions[5].Id, plan.Visits[0].Cycles.Single().Job.VersionId);
        Assert.Equal(2, plan.DemandCoverage!.HandledInShift[order.Id]);
        Assert.Equal(2, plan.DemandCoverage.Projected[order.Id]);
        Assert.DoesNotContain(id, plan.ProjectedKits.Keys);
        Assert.Equal(0, plan.LeftoverParts.GetValueOrDefault(input.Recipes[id][0].PartId));

        var shortShift = input with { Window = input.Window with { Shift = new(Start, Start.AddMinutes(120)) } };
        var late = new PrintVisitPlanner(shortShift).Build();
        Assert.Equal(0, late.DemandCoverage!.HandledInShift[order.Id]);
        Assert.Equal(2, late.DemandCoverage.Projected[order.Id]);
    }

    [Fact]
    public void BlockedHighShareProductDoesNotPreventOtherCompatibleWork()
    {
        var input = Fixture(2);
        var blocked = input.Versions[0].Printers[0].Id;
        var free = input.Versions[0].Printers[1].Id;
        var versions = input.Versions.Select((v, i) => v with { Printers = [v.Printers[i < 2 ? 0 : 1]] });
        input = input with
        {
            Versions = versions.ToArray(),
            Window = input.Window with
            {
                ReadyAt = new Dictionary<Guid, DateTime> { [blocked] = input.Window.Shift.End, [free] = Start }
            }
        };
        var plan = new PrintVisitPlanner(input).Build();
        Assert.NotEmpty(plan.Visits);
        Assert.All(plan.Visits.SelectMany(v => v.Cycles), c => Assert.Equal(free, c.Job.PrinterId));
        Assert.Equal(0, plan.ProjectedKits[Products[0]]);
    }

    [Fact]
    public void ThreeRightPartsNeedOnlyThreeLeftAndAreNotCountedTwice()
    {
        var input = Fixture(3);
        var right = input.Recipes[Products[0]][1].PartId;
        input = input with
        {
            Mix = [new(Products[0], 100)],
            Stock = new Dictionary<Guid, long> { [right] = 3 },
            Window = input.Window with { Shift = new(Start, Start.AddMinutes(60)) }
        };
        var empty = input with { Stock = new Dictionary<Guid, long>() };
        var original = new PrintVisitPlanner(empty).Build();
        var plan = new PrintVisitPlanner(input).Replan(original.Visits, false)!;
        Assert.Equal(3, plan.ProjectedKits[Products[0]]);
        Assert.Equal(0, plan.RemovedKits[Products[0]]);
        Assert.Equal(0, plan.LeftoverParts[right]);
        Assert.Equal(3, input.Stock[right]);
        Assert.All(plan.Visits.SelectMany(v => v.Cycles), c => Assert.Equal(input.Versions[0].Id, c.Job.VersionId));
        var reverted = new PrintVisitPlanner(empty).Replan(plan.Visits, false)!;
        Assert.Equal(1, reverted.ProjectedKits[Products[0]]);
    }

    [Fact]
    public void LastSlotCanProduceOneHalfForTomorrow()
    {
        var input = Fixture(1);
        input = input with
        {
            Mix = [new(Products[0], 100)],
            Window = input.Window with { Shift = new(Start, Start.AddMinutes(40)) }
        };
        var plan = new PrintVisitPlanner(input).Build();
        Assert.Single(plan.Visits);
        Assert.Equal(0, plan.ProjectedKits[Products[0]]);
        Assert.Equal(1, plan.LeftoverParts.Values.Sum());
    }

    [Fact]
    public void ZeroServiceStillRequiresWalkAndFileTransfer()
    {
        var input = Fixture(1);
        var window = input.Window with { ServiceMinutes = 0, Shift = new(Start, Start.AddMinutes(40)) };
        var visit = Assert.Single(new PrintVisitPlanner(input with { Window = window }).Build().Visits);
        Assert.Equal(Start.AddMinutes(5), visit.ServiceEnd);
        Assert.True(visit.Cycles.Single().PreparationAt > visit.ServiceEnd);
    }

    [Fact]
    public void AttendedShiftRejectsUnknownOrLateOccupiedBeds()
    {
        var input = Fixture(2);
        var ids = input.Window.ReadyAt.Keys.ToArray();
        var end = input.Window.Shift.End;
        var window = input.Window with
        {
            AllowUnattendedPrinting = false, OccupiedBeds = ids,
            ReadyAt = new Dictionary<Guid, DateTime> { [ids[0]] = Start, [ids[1]] = end.AddMinutes(-1) }
        };
        var planner = new PrintVisitPlanner(input with { Window = window });
        Assert.Throws<PrintVisitSnapshotException>(() => planner.Build());
        Assert.NotNull(planner.ChangeEnd([], false, Start, end.AddMinutes(20)));
        var unknown = window with { ReadyAt = new Dictionary<Guid, DateTime> { [ids[0]] = Start } };
        Assert.Null(new PrintVisitPlanner(input with { Window = unknown }).ChangeEnd([], false, Start, end.AddMinutes(-5)));
    }

    [Fact]
    public void AttendedPrintingReservesTeamRemovalEvenWithoutDemand()
    {
        var input = Fixture(2);
        var version = input.Versions[0];
        var window = input.Window with
        {
            AllowUnattendedPrinting = false, OperatorCount = 2,
            Shift = new(Start, Start.AddMinutes(217))
        };
        var pair = input with { Window = window, Versions = [version], Mix = [new(Products[0], 100)] };
        var jobs = window.ReadyAt.Keys.Select(id => new PrintVisitJob(id, "a", 1, 10, 181, version.Id)).ToArray();
        var visit = new PrintVisitSimulation(window).TryAppend(jobs)!;
        var evaluated = new PrintVisitPlanner(pair).Evaluate([visit]);
        Assert.Equal(2, evaluated.Pickup!.Printers.Count);
        Assert.Equal(Start.AddMinutes(211), evaluated.Pickup.ServiceEnd);
        Assert.Equal(36m, evaluated.LaborMinutes);
        var shortWindow = window with { Shift = new(Start, Start.AddMinutes(211).AddTicks(-1)) };
        Assert.Null(new PrintVisitSimulation(shortWindow).TryAppend(jobs));
        var shortInput = pair with { Window = window with { Shift = new(Start, Start.AddMinutes(180)) } };
        Assert.Empty(new PrintVisitPlanner(shortInput).Build().Visits);
    }

    [Fact]
    public void DelayedArrivalChargesOnlyTheWalkAndService()
    {
        var input = Fixture(1);
        var visit = new PrintVisitPlanner(input).Build().Visits[0];
        var late = input with
        {
            Window = input.Window with { OperatorFreeAt = Start.AddMinutes(30), Shift = new(Start, Start.AddMinutes(60)) }
        };
        var free = new PrintVisitPlanner(late).Replan([visit], true)!;
        var priced = new PrintVisitPlanner(late with { Profile = late.Profile with { OperatorMinuteCost = 2 } })
            .Replan([visit], true)!;
        Assert.Single(priced.Visits);
        Assert.Equal(2m * (late.Window.WalkMinutes + late.Window.ServiceMinutes), free.Score - priced.Score);
    }

    [Fact]
    public void EarlyArrivalNeedsFreshReadinessAndSkipsOnlyOneWalk()
    {
        var input = Fixture(2);
        var original = new PrintVisitPlanner(input).Build();
        var now = Start.AddMinutes(-20);
        var ready = input.Window.ReadyAt.Keys.ToHashSet();
        var window = input.Window with
        {
            Shift = new(now, input.Window.Shift.End), ReadyAt = ready.ToDictionary(id => id, _ => now),
            OperatorFreeAt = now, GatewayFreeAt = now
        };
        Assert.Null(new PrintVisitPlanner(input).StartReadyGroup(original.Visits, now, ready));
        var planner = new PrintVisitPlanner(input with { Window = window });
        Assert.Null(planner.StartReadyGroup(original.Visits, now, new HashSet<Guid>()));
        var busy = window with { Reservations = [new(now, Start)] };
        Assert.Null(new PrintVisitPlanner(input with { Window = busy }).StartReadyGroup(original.Visits, now, ready));
        var assigned = original.Visits.Select(v => v with
        {
            Cycles = v.Cycles.Select(c => c with { Job = c.Job with { RunId = Guid.NewGuid() } }).ToArray()
        }).ToArray();
        var plan = planner.StartReadyGroup(assigned, now, ready)!;
        Assert.Equal(assigned[0].Cycles.Select(c => c.Job.RunId), plan.Visits[0].Cycles.Select(c => c.Job.RunId));
        Assert.Equal(now, plan.Visits[0].ArrivalAt);
        Assert.Equal(now, planner.Replan(plan.Visits, true)!.Visits[0].ArrivalAt);
        Assert.Equal(Start, original.Visits[0].NotifyAt);
        Assert.True(plan.Visits.Count > 1);
        Assert.All(plan.Visits.Skip(1), v => Assert.Equal(v.NotifyAt.AddMinutes(5), v.ArrivalAt));
    }

    [Fact]
    public void ExtensionUsesRemainingTimeAndPreservesReservations()
    {
        var input = Fixture(1);
        var close = input.Window.Shift.End;
        var now = close.AddMinutes(-1);
        var window = input.Window with { Reservations = [new(now, close)] };
        var planner = new PrintVisitPlanner(input with { Window = window });
        Assert.Null(planner.ChangeEnd([], false, now, close.AddTicks(-1)));
        var same = planner.ChangeEnd([], false, now, close)!;
        Assert.Empty(same.Visits);
        Assert.Equal(TimeSpan.Zero, same.Slack);
        var extended = planner.ChangeEnd([], false, now, close.AddMinutes(20))!;
        var visit = Assert.Single(extended.Visits);
        Assert.Equal(close, visit.NotifyAt);
        Assert.True(visit.Cycles.Single().PreparationAt <= close.AddMinutes(20));
        Assert.Equal(close, window.Shift.End);
    }

    private void Report(string name, PrintVisitPlan plan, PrintVisitInput input, long ms)
    {
        var cycles = plan.Visits.SelectMany(v => v.Cycles).ToArray();
        var minutes = plan.Visits.Sum(v => (v.ServiceEnd - v.NotifyAt).TotalMinutes);
        var shift = input.Window.Shift;
        var idle = (shift.End - shift.Start).TotalMinutes * input.Window.ReadyAt.Count -
            cycles.Sum(c => ((c.FinishedAt < shift.End ? c.FinishedAt : shift.End) - c.PreparationAt).TotalMinutes);
        string Kits(IReadOnlyDictionary<Guid, long> kits) => string.Join("/", Products.Select(id => kits.GetValueOrDefault(id)));
        output.WriteLine($"{name} {ms}ms, {cycles.Length} starts, {plan.Visits.Count} visits, {minutes} min, " +
            $"slack {plan.Slack.TotalMinutes}, removed {Kits(plan.RemovedKits)}, projected {Kits(plan.ProjectedKits)}, " +
            $"unpaired {plan.LeftoverParts.Values.Sum()}, idle {idle}, transfers {cycles.Count(c => c.Transfer > TimeSpan.Zero)}");
        foreach (var visit in plan.Visits)
            output.WriteLine($"{visit.ReadyAt.AddHours(3):HH:mm} / {visit.NotifyAt.AddHours(3):HH:mm} / " +
                $"{visit.ArrivalAt.AddHours(3):HH:mm}-{visit.ServiceEnd.AddHours(3):HH:mm} " +
                string.Join(" ", visit.Cycles.Select(c => $"{Convert.ToInt32(c.Job.PrinterId.ToString()[..8], 16)}:{c.Job.Sha256}")));
    }

    [Fact]
    public void ReplanCompactsOpeningVisitsByNaturalPrinterName()
    {
        var fixture = Fixture(4);
        string[] names = ["A-1L", "A-2L", "A-1R", "A-10L"];
        var version = fixture.Versions[0] with
        {
            DurationMinutes = 180,
            Printers = fixture.Versions[0].Printers.Select((p, index) => p with { Name = names[index] }).ToArray()
        };
        var ids = version.Printers.Select(p => p.Id).ToArray();
        var window = fixture.Window with
        {
            Shift = fixture.Window.Shift with { End = Start.AddHours(2) },
            OccupiedBeds = ids,
            BetweenRunsMinutes = 5
        };
        var product = Products[0];
        var input = fixture with
        {
            Window = window,
            Versions = [version],
            Mix = [new(product, 100)],
            Recipes = new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [product] = version.Output },
            Profile = new(0, 0, 0),
            OnBeds = ids.ToDictionary(id => id, _ => version.Output)
        };
        var file = input.Files[version.Id];
        var simulation = new PrintVisitSimulation(window);
        var pending = ids.Chunk(2).Select(group => simulation.TryAppend(group.Select(id =>
            new PrintVisitJob(id, file.Sha256, file.Bytes, input.PreparationMinutes[id],
                version.DurationMinutes, version.Id, RunId: Guid.NewGuid(), MixCatalogItemId: product)).ToArray())!).ToArray();
        var planner = new PrintVisitPlanner(input);
        var original = planner.Evaluate(pending);
        var revised = planner.Replan(pending, false)!;

        Assert.Equal(2, revised.Visits.Count);
        var groups = revised.Visits.Select(v => v.Cycles.Select(c => c.Job.PrinterId).ToHashSet()).ToArray();
        Assert.Contains(groups, group => group.SetEquals([ids[0], ids[2]]));
        Assert.Contains(groups, group => group.SetEquals([ids[1], ids[3]]));
        Assert.Equal(original.Score, revised.Score);
        Assert.Equal(pending.Select(v => v.ServiceEnd), revised.Visits.Select(v => v.ServiceEnd));
        Assert.Equal(pending.SelectMany(v => v.Cycles).Select(c => c.Job.RunId),
            revised.Visits.SelectMany(v => v.Cycles).Select(c => c.Job.RunId));
        var called = planner.Replan(pending, true)!;
        Assert.Equal(pending[0].Cycles.Select(c => c.Job), called.Visits[0].Cycles.Select(c => c.Job));
    }

    [Fact]
    public void MovesLongPrintToNightWithoutChangingOutputOrCalledVisit()
    {
        var input = Fixture(2) with { NextShiftStart = Start.AddDays(1) };
        var ids = input.Window.ReadyAt.Keys.ToArray();
        PrintVisitJob Job(int printer, int index)
        {
            var version = input.Versions[index];
            var file = input.Files[version.Id];
            return new(ids[printer], file.Sha256, file.Bytes, 10, version.DurationMinutes, version.Id, Guid.NewGuid());
        }
        var simulation = new PrintVisitSimulation(input.Window);
        var day = simulation.TryAppend([Job(0, 5), Job(1, 0)])!;
        var last = simulation.TryAppend([Job(0, 2), Job(1, 1)])!;
        var planner = new PrintVisitPlanner(input);
        var plan = planner.Evaluate([day, last]);
        var result = planner.AdvanceLastVisit(input.Window, null, plan);

        Assert.True(result.Visits[1].NotifyAt < last.NotifyAt);
        Assert.Equal(day.Cycles[0].Job, result.Visits[1].Cycles.Single(c => c.Job.PrinterId == ids[0]).Job);
        Assert.Equal(plan.ProjectedKits, result.ProjectedKits);
        Assert.Same(plan, planner.AdvanceLastVisit(input.Window, day, plan));
    }

    internal static PrintVisitInput Fixture(int n)
    {
        string[] names = ["Accord-L", "Accord-R", "BMW-L", "BMW-R", "Hyundai", "UAZ"];
        int[] duration = [181, 181, 128, 126, 163, 356];
        long[] bytes = [24_241_526, 24_320_725, 16_530_471, 16_030_337, 6_861_259, 30_179_604];
        var printers = Enumerable.Range(1, n).Select(i => Id(2, i)).ToArray();
        var parts = names.Select((name, i) => new PrintPartQuantityDto(Id(3, i), name, 1)).ToArray();
        var versions = parts.Select((p, i) => new PrintVersionCandidate(Id(4, i), p.PartName, 1,
            duration[i], [p with { Quantity = i == 5 ? 4 : 1 }],
            printers.Select((id, j) => new PrintDemandPrinter(id, $"C-{j + 1:D2}", duration[i] + 14)).ToArray())).ToArray();
        var recipes = new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>
        {
            [Products[0]] = [parts[0], parts[1]],
            [Products[1]] = [parts[2], parts[3]],
            [Products[2]] = [parts[4] with { Quantity = 2 }],
            [Products[3]] = [parts[5] with { Quantity = 2 }]
        };
        var files = versions.Select((v, i) => (v.Id, File: new PrintVisitFile(v.PlateName, bytes[i])))
            .ToDictionary(row => row.Id, row => row.File);
        return new(new(new(Start, Start.AddMinutes(500)), 5, 4, 8_000_000, Start, Start,
                printers.ToDictionary(id => id, _ => Start), []),
            printers.ToDictionary(id => id, _ => 10), files, versions, recipes, new Dictionary<Guid, long>(),
            [new(Products[0], 60), new(Products[1], 10), new(Products[2], 10), new(Products[3], 20)],
            new Dictionary<Guid, decimal>(), new(15, 12, 15));
    }

    private static Guid Id(short group, int index) => new(index, group, 0, new byte[8]);
}
