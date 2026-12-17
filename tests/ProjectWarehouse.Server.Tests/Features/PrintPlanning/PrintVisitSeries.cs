using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using Xunit;
using Xunit.Abstractions;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

internal static class PrintVisitSeries
{
    internal static void Run(PrintVisitInput input, ITestOutputHelper output)
    {
        if (input.DemandSource is not { Demands.Count: 0 } source || input.Window.Reservations.Count > 0 ||
            input.ExpectedParts.Any(p => p.IsUnconfirmed || p.AvailableOn > source.Today))
        {
            output.WriteLine("Five-shift simulation requires no orders, reservations or uncertain incoming output.");
            return;
        }

        Simulate("Normal", input with { Profile = new(15, 55, 4) }, output);
        Simulate("Busy", input with { Profile = new(15, 115, 2, 2) }, output);
    }

    private static void Simulate(string profile, PrintVisitInput input, ITestOutputHelper output)
    {
        var versions = input.Versions.ToDictionary(v => v.Id);
        var products = input.Mix.Where(p => p.Percent > 0 && input.Recipes.GetValueOrDefault(p.CatalogItemId)?.Count > 0)
            .OrderBy(p => p.CatalogItemId).ToArray();
        var accepted = products.ToDictionary(p => p.CatalogItemId, _ => 0L);
        var growth = products.ToDictionary(p => p.CatalogItemId, _ => 0L);
        var initial = new Dictionary<Guid, long>();
        var limits = products.ToDictionary(p => p.CatalogItemId, p =>
            input.Versions.SelectMany(v => v.Output)
                .SelectMany(part => input.Recipes[p.CatalogItemId].Where(r => r.PartId == part.PartId)
                    .Select(r => (decimal)part.Quantity / r.Quantity)).Append(1m).Max());
        var starts = 0;
        var visits = 0;
        var minutes = 0d;
        for (var day = 1; day <= 5; day++)
        {
            var planner = new PrintVisitPlanner(input);
            var opening = planner.Evaluate([]).ProjectedKits;
            var plan = planner.Build();
            var cycles = plan.Visits.SelectMany(v => v.Cycles).ToArray();
            starts += cycles.Length;
            visits += plan.Visits.Count;
            minutes += plan.Visits.Sum(v => (v.ServiceEnd - v.NotifyAt).TotalMinutes);
            var stock = plan.RemovedParts.ToDictionary();
            var inherited = input.Stock.ToDictionary();
            foreach (var product in products)
                PrintVisitMix.ConsumeKits(input.Recipes[product.CatalogItemId], inherited);
            foreach (var part in input.ExpectedParts)
            {
                stock[part.PartId] = stock.GetValueOrDefault(part.PartId) + part.Quantity;
                inherited[part.PartId] = inherited.GetValueOrDefault(part.PartId) + part.Quantity;
            }
            var assembled = 0L;
            foreach (var id in accepted.Keys)
            {
                var inspected = PrintVisitMix.ConsumeKits(input.Recipes[id], stock);
                var previous = PrintVisitMix.ConsumeKits(input.Recipes[id], inherited);
                if (day == 1)
                    initial[id] = opening[id] - previous;
                accepted[id] += plan.RemovedKits[id] + inspected - previous;
                assembled += inspected;
                growth[id] += plan.ProjectedKits[id] - opening[id];
                var pending = plan.ProjectedKits[id] - plan.RemovedKits[id] - inspected;
                Assert.Equal(initial[id] + growth[id], accepted[id] + pending);
            }

            var total = accepted.Values.Sum();
            if (day == 5)
            {
                output.WriteLine($"{profile} five shifts: starts={starts} visits={visits} minutes={minutes} " +
                    $"accepted={total} new={growth.Values.Sum()} pending={plan.ProjectedKits.Values.Sum() - plan.RemovedKits.Values.Sum() - assembled}");
                foreach (var product in products)
                {
                    var id = product.CatalogItemId;
                    var deficit = total * (decimal)product.Percent / 100 - accepted[id];
                    output.WriteLine($"{profile} {input.Recipes[id][0].PartName} ({id}) " +
                        $"accepted={accepted[id]} deficit={deficit:F2} new={growth[id]}");
                }
                break;
            }

            var carry = products.ToDictionary(p => p.CatalogItemId, p => products.Length < 2 ? 0m :
                Math.Clamp(total * (decimal)p.Percent / 100 - accepted[p.CatalogItemId], 0, limits[p.CatalogItemId]));
            var window = input.Window;
            var start = window.Shift.Start.AddDays(1);
            var ready = window.ReadyAt.ToDictionary(p => p.Key, p => p.Value > start ? p.Value : start);
            var cache = window.CachedFiles.ToHashSet();
            var beds = input.OnBeds.ToDictionary();
            var runs = input.BedRunIds.ToDictionary();
            foreach (var cycle in cycles)
            {
                var id = cycle.Job.PrinterId;
                cache.Add((id, cycle.Job.Sha256));
                beds[id] = versions[cycle.Job.VersionId].Output;
                runs[id] = Guid.NewGuid();
                ready[id] = cycle.FinishedAt > start ? cycle.FinishedAt : start;
            }
            input = input with
            {
                Window = window with
                {
                    Shift = new(start, window.Shift.End.AddDays(1)), OperatorFreeAt = start, GatewayFreeAt = start,
                    ReadyAt = ready, OccupiedBeds = beds.Keys.ToArray(), CachedFiles = cache.ToArray()
                },
                OnBeds = beds, BedRunIds = runs, Carry = carry, Stock = stock, ExpectedParts = [],
                ShiftMixRuns = new HashSet<Guid>()
            };
        }
    }
}
