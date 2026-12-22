using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using Xunit.Abstractions;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintVisitRhythmTests(ITestOutputHelper output)
{
    [Fact]
    public void ShortPrintersCanRunAgainWhileLongPrintersAreBusy()
    {
        var fixture = PrintVisitPlannerTests.Fixture(18);
        var window = fixture.Window with { CachedFiles = [], ServiceMinutes = 1, WalkMinutes = 5 };
        var simulation = new PrintVisitSimulation(window);
        var jobs = window.ReadyAt.Keys.Select((id, i) =>
            new PrintVisitJob(id, "file", 1, 0, i < 9 ? 90 : 210)).ToArray();
        var first = simulation.TryAppend(jobs)!;
        var middle = simulation.TryAppend(jobs[..9])!;
        Assert.Equal(9, middle.Cycles.Count);
        Assert.True(middle.NotifyAt >= first.Cycles.Take(9).Max(c => c.FinishedAt));
        Assert.True(middle.NotifyAt < first.Cycles.Skip(9).Min(c => c.FinishedAt));
    }

    [Fact]
    public void EighteenPrintersServeShortAndLongJobsInPartialGroups()
    {
        var fixture = PrintVisitPlannerTests.Fixture(18);
        var version = fixture.Versions[4];
        var shortJob = version with { DurationMinutes = 90, Printers = version.Printers.Take(9).ToArray() };
        var longJob = fixture.Versions[5] with
        {
            DurationMinutes = 210, Printers = version.Printers.Skip(9).ToArray(),
            Output = [fixture.Versions[5].Output[0] with { Quantity = 2 }]
        };
        var input = fixture with
        {
            Versions = [shortJob, longJob],
            Mix = [fixture.Mix[2] with { Percent = 50 }, fixture.Mix[3] with { Percent = 50 }],
            Profile = new(15, 55, 4)
        };

        var plan = new PrintVisitPlanner(input).Build();

        output.WriteLine($"{plan.Visits.Count} visits, {plan.Visits.Sum(v => v.Cycles.Count)} starts, " +
            $"{plan.RemovedKits.Values.Sum()}/{plan.ProjectedKits.Values.Sum()} kits, {plan.LaborMinutes} operator min");
        foreach (var visit in plan.Visits)
            output.WriteLine($"{visit.NotifyAt:HH:mm}: {visit.Cycles.Count(c => c.Job.DurationMinutes == 90)} short, " +
                $"{visit.Cycles.Count(c => c.Job.DurationMinutes == 210)} long");
        Assert.Contains(plan.Visits, v => v.Cycles.Any(c => c.Job.DurationMinutes == 90) &&
            v.Cycles.Any(c => c.Job.DurationMinutes == 210));
        Assert.Contains(plan.Visits.Skip(1), v => v.Cycles.Count < 18);
        Assert.True(plan.Visits.Count <= 3);
        Assert.True(plan.RemovedKits.Values.Sum() >= 10);
        Assert.True(plan.ProjectedKits.Values.Sum() >= 24);
        Assert.All(plan.Visits, v => Assert.True(v.NotifyAt >= v.ReadyAt));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    public void MixedShiftKeepsUsefulCadenceWithUnevenBedReadiness(int delay)
    {
        var fixture = PrintVisitPlannerTests.Fixture(12);
        var window = fixture.Window with
        {
            ReadyAt = fixture.Window.ReadyAt.Keys.Select((id, i) => (id, At: fixture.Window.Shift.Start.AddMinutes(i % 4 * delay)))
                .ToDictionary(row => row.id, row => row.At)
        };
        var input = fixture with { Window = window };
        var planner = new PrintVisitPlanner(input);
        var plan = planner.Build();
        var asap = new PrintVisitSimulation(window);
        var baseline = planner.Evaluate(plan.Visits.Select(v => asap.TryAppend(v.Cycles.Select(c => c.Job).ToArray())!).ToArray());

        Assert.True(plan.Visits.Count >= 3);
        Assert.True(plan.Visits.SelectMany(v => v.Cycles).Select(c => c.Job.DurationMinutes).Distinct().Count() > 1);
        Assert.Equal(baseline.ProjectedKits, plan.ProjectedKits);
        Assert.Equal(baseline.RemovedKits, plan.RemovedKits);
        Assert.Equal(baseline.LaborMinutes, plan.LaborMinutes);
        var before = PrintVisitPlanner.CadenceDeviation(baseline.Visits);
        var after = PrintVisitPlanner.CadenceDeviation(plan.Visits);
        Assert.True(after <= before);
        if (delay > 0)
            Assert.True(after < before);
        Assert.All(plan.Visits, v => Assert.True(v.NotifyAt >= v.ReadyAt));
        output.WriteLine($"Delay {delay} min: {plan.Visits.Count} visits, {plan.Visits.Sum(v => v.Cycles.Count)} starts, " +
            $"{plan.RemovedKits.Values.Sum()}/{plan.ProjectedKits.Values.Sum()} kits, {plan.LaborMinutes} operator min, " +
            $"mean cadence deviation {before:F2} -> {after:F2} min");

        var replay = planner.Replan(plan.Visits, false)!;
        Assert.Equal(plan.Visits.Select(v => v.NotifyAt), replay.Visits.Select(v => v.NotifyAt));
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(120, false)]
    public void AFeasiblePriorVisitWinsOnlyASmallScoreTradeoff(int delaySeconds, bool retain)
    {
        var fixture = PrintVisitPlannerTests.Fixture(1);
        var version = fixture.Versions.MaxBy(v => v.DurationMinutes)!;
        var product = fixture.Mix.Single(row => fixture.Recipes[row.CatalogItemId]
            .Any(p => p.PartId == version.Output[0].PartId));
        var window = fixture.Window with
        {
            Shift = fixture.Window.Shift with { End = fixture.Window.Shift.Start.AddMinutes(120) }
        };
        var input = fixture with
        {
            Window = window, Versions = [version], Mix = [product with { Percent = 100 }],
            Profile = new(107, 12, 15)
        };
        var planner = new PrintVisitPlanner(input);
        var fresh = planner.Build();
        var initial = Assert.Single(fresh.Visits);
        var prior = initial with { NotifyAt = initial.NotifyAt.AddSeconds(delaySeconds) };

        var revised = planner.Replan([prior], false)!;

        Assert.Equal(retain ? prior.NotifyAt : initial.NotifyAt, Assert.Single(revised.Visits).NotifyAt);
        Assert.Equal(fresh.ProjectedKits, revised.ProjectedKits);
        Assert.Equal(retain ? 2.5m : 0m, fresh.Score - revised.Score);
    }

    [Fact]
    public void EarlyArrivalServicesReadyPrintersAndDefersTheDelayedPrinter()
    {
        var fixture = PrintVisitPlannerTests.Fixture(3);
        var plan = new PrintVisitPlanner(fixture).Build();
        var first = plan.Visits[0];
        Assert.True(first.Cycles.Count > 1);
        var delayed = first.Cycles[0].Job.PrinterId;
        var now = first.NotifyAt.AddMinutes(1);
        var ready = fixture.Window.ReadyAt.ToDictionary();
        ready[delayed] = now.AddMinutes(30);
        var window = fixture.Window with { OperatorFreeAt = now, ReadyAt = ready };
        var planner = new PrintVisitPlanner(fixture with { Window = window });

        var revised = planner.StartReadyGroup(plan.Visits, now, ready.Keys.Where(id => id != delayed).ToHashSet());

        Assert.NotNull(revised);
        Assert.Equal(now, revised.Visits[0].ArrivalAt);
        Assert.Equal(first.Cycles.Skip(1).Select(c => c.Job), revised.Visits[0].Cycles.Select(c => c.Job));
        Assert.True(revised.Visits.First(v => v.Cycles.Any(c => c.Job.PrinterId == delayed)).NotifyAt >= ready[delayed]);
    }
}
