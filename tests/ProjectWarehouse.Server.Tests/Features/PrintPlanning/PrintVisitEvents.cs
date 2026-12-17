using System.Diagnostics;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using Xunit.Abstractions;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintVisitEvents(ITestOutputHelper output)
{
    private static readonly PrintVisitProfile Normal = new(15, 55, 4);
    private static readonly PrintVisitProfile Busy = new(15, 115, 2, 2);

    [Fact]
    public void MissingCalledGroupCannotBeReplacedByNewJobs()
    {
        Assert.Null(new PrintVisitPlanner(PrintVisitPlannerTests.Fixture(1)).Replan([], true));
    }

    [Fact]
    public void ProfileChangeKeepsOriginalPlanAndCalledVisit()
    {
        var input = PrintVisitPlannerTests.Fixture(6) with { Profile = Normal };
        var original = new PrintVisitPlanner(input).Build();
        var jobs = original.Visits.SelectMany(v => v.Cycles).Select(c => c.Job).ToArray();
        var carry = input.Carry.ToDictionary();
        var changed = input with { Profile = Busy };
        var revised = new PrintVisitPlanner(changed).Replan(original.Visits, true)!;
        Assert.Equal(original.Visits[0].Cycles, revised.Visits[0].Cycles);
        Assert.Equal(jobs, original.Visits.SelectMany(v => v.Cycles).Select(c => c.Job));
        Assert.Equal(carry, changed.Carry);
        Assert.Equal(Normal, input.Profile);
        Check(changed, revised);
    }

    internal void Run(PrintVisitInput input, PrintVisitInput early, Guid warehouseId, IReadOnlyDictionary<Guid, string> names)
    {
        var source = input.DemandSource!;
        var accord = names.FirstOrDefault(p => p.Value.Contains("Accord", StringComparison.OrdinalIgnoreCase)).Key;
        var uaz = names.FirstOrDefault(p => p.Value.Contains("УАЗ", StringComparison.OrdinalIgnoreCase)).Key;
        if (input.Window.Reservations.Count > 0 || !input.Recipes.ContainsKey(uaz) ||
            input.Recipes.GetValueOrDefault(accord)?.FirstOrDefault(p =>
                p.PartName.Contains("прав", StringComparison.OrdinalIgnoreCase)) is not { } right)
        {
            output.WriteLine("Events require Accord right parts, UAZ and no reserved service intervals.");
            return;
        }
        var items = input.Mix.Where(p => p.Percent > 0).Select(p => p.CatalogItemId).Order().ToArray();
        output.WriteLine($"Events order={string.Join("/", items.Select(id => names[id]))}");
        RunProfile("Normal", input with { Profile = Normal }, Busy);
        RunProfile("Busy", input with { Profile = Busy }, Normal);

        void RunProfile(string label, PrintVisitInput initial, PrintVisitProfile alternate)
        {
            var original = new PrintVisitPlanner(initial).Build();
            Report("original", initial, original, TimeSpan.Zero);
            var earlier = early with { Profile = initial.Profile };
            Assert.Equal(initial.Window.Shift.Start.AddMinutes(-20), earlier.Window.Shift.Start);
            Assert.Equal(initial.Window.Shift.End, earlier.Window.Shift.End);
            if (original.Visits.Count == 0)
            {
                output.WriteLine($"Events {label}: no launch visits to reschedule.");
                return;
            }
            var first = original.Visits.First();
            Recalculate("early", earlier, original, false);
            var called = initial with { Window = initial.Window with { OperatorFreeAt = first.NotifyAt } };
            var extended = called.Window.Shift with { End = called.Window.Shift.End.AddMinutes(20) };
            Recalculate("extend", called with { Window = called.Window with { Shift = extended } }, original);
            var late = called with { Window = called.Window with { OperatorFreeAt = first.ArrivalAt.AddMinutes(15) } };
            var delayed = Recalculate("late", late, original);
            Assert.Equal(first.ServiceEnd.AddMinutes(15), delayed.Visits[0].ServiceEnd);
            Recalculate("switch", called with { Profile = alternate }, original);

            var ready = initial.Window.ReadyAt.ToDictionary();
            var printer = first.Cycles.First().Job.PrinterId;
            ready[printer] = first.NotifyAt.AddMinutes(45);
            var slowdown = initial with { Window = initial.Window with { ReadyAt = ready } };
            var rescheduled = Recalculate("printer", slowdown, original, false);
            Assert.All(rescheduled.Visits.Where(v => v.Cycles.Any(c => c.Job.PrinterId == printer)),
                v => Assert.True(v.NotifyAt >= ready[printer]));

            var stock = initial.Stock.ToDictionary();
            stock[right.PartId] = stock.GetValueOrDefault(right.PartId) + 3;
            var extra = Recalculate("stock", called with { Stock = stock }, original);
            Recalculate("reject", called, extra);

            var due = PrintSchedulePlanner.LocalDate(first.NotifyAt, source.Zone);
            var incoming = initial.ExpectedParts.Where(p => !p.IsUnconfirmed && p.AvailableOn <= due)
                .GroupBy(p => p.PartId).ToDictionary(g => g.Key, g => g.Sum(p => p.Quantity));
            var kits = PrintShiftPlanner.CountKits(input.Recipes[uaz], incoming);
            foreach (var extraKits in new[] { 2, 4, 6, 8 })
            {
                var order = new PrintDemandDto(Guid.NewGuid(), warehouseId, uaz, names[uaz], checked(kits + extraKits), due,
                    PrintDemandPriority.Urgent, first.NotifyAt, null);
                var change = source with
                {
                    Demands = [.. source.Demands, new(order, checked((int)source.Stock.GetValueOrDefault(uaz)), input.Recipes[uaz])]
                };
                var urgent = called with { DemandSource = change };
                var revised = Recalculate($"urgent+{extraKits}", urgent, original);
                var coverage = PrintVisitAccounting.Evaluate(urgent, revised);
                var before = coverage.BeforePickup.Demands.Single(d => d.Demand.Id == order.Id);
                var final = coverage.Final.Demands.Single(d => d.Demand.Id == order.Id);
                output.WriteLine($"Events {label} urgent quantity={order.Quantity} expected={kits} missingBeforePickup={before.ShortfallByDue} missingByDue={final.ShortfallByDue}");
                if (extraKits == 2 && initial.ExpectedParts.FirstOrDefault(p => p.RunId.HasValue &&
                        input.Recipes[uaz].Any(part => part.PartId == p.PartId)) is { } rejected)
                {
                    var remaining = initial.ExpectedParts.Where(p => p.RunId != rejected.RunId).ToArray();
                    Recalculate("reject-lot", urgent with { ExpectedParts = remaining }, revised);
                }
            }

            PrintVisitPlan Recalculate(string scenario, PrintVisitInput changed, PrintVisitPlan prior, bool locked = true)
            {
                var timer = Stopwatch.StartNew();
                var plan = new PrintVisitPlanner(changed).Replan(prior.Visits, locked);
                timer.Stop();
                Assert.NotNull(plan);
                if (locked)
                {
                    Assert.Equal(first.NotifyAt, plan.Visits[0].NotifyAt);
                    Assert.Equal(first.Cycles.Select(c => c.Job), plan.Visits[0].Cycles.Select(c => c.Job));
                }
                Report(scenario, changed, plan, timer.Elapsed);
                return plan;
            }

            void Report(string scenario, PrintVisitInput changed, PrintVisitPlan plan, TimeSpan elapsed)
            {
                Check(changed, plan);
                var accounting = PrintVisitAccounting.Evaluate(changed, plan);
                var opening = new PrintVisitPlanner(changed).Evaluate([]).ProjectedKits;
                var growth = items.Select(id => plan.ProjectedKits[id] - opening[id]);
                var removed = items.Select(id => plan.RemovedKits[id]);
                var count = plan.Visits.Count + plan.Visits.Count(v => v.BeforeBreak is not null)
                    + (plan.Pickup is null ? 0 : 1);
                var labor = plan.LaborMinutes;
                output.WriteLine($"Events {label} {scenario} visits={count} labor={labor} removed={string.Join("/", removed)} " +
                    $"new={string.Join("/", growth)} short={accounting.Final.Demands.Sum(d => d.ShortfallByDue)} " +
                    $"pickup={plan.Pickup?.Printers.Count ?? 0} ms={elapsed.TotalMilliseconds:F1}");
            }
        }
    }

    private static void Check(PrintVisitInput input, PrintVisitPlan plan)
    {
        var ready = input.Window.ReadyAt.ToDictionary();
        var free = input.Window.Shift.Start;
        foreach (var visit in plan.Visits)
        {
            Assert.True(visit.NotifyAt >= free);
            Assert.True(visit.ServiceEnd <= input.Window.Shift.End);
            foreach (var cycle in visit.Cycles)
            {
                Assert.True(visit.NotifyAt >= ready[cycle.Job.PrinterId]);
                Assert.True(cycle.PreparationAt <= input.Window.Shift.End);
                ready[cycle.Job.PrinterId] = cycle.FinishedAt;
            }
            free = visit.ServiceEnd;
        }
        if (plan.Pickup is { } pickup)
        {
            Assert.True(pickup.NotifyAt >= free);
            Assert.All(pickup.Printers, id => Assert.True(pickup.NotifyAt >= ready[id]));
            Assert.True(pickup.ServiceEnd.AddMinutes(PrintCycleTiming.HandlingMinutes) <= input.Window.Shift.End);
        }
    }
}
