using System.Diagnostics;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using static ProjectWarehouse.Server.Features.PrintPlanning.Services.PrintScheduleService;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintVisitComparison(DateTime AsOf, PrintSchedulePeriod Shift, int MovableCount,
    IReadOnlyList<PlannedPrint> Baseline, TimeSpan BaselineTime, PrintVisitInput? Input,
    PrintVisitPlan? Plan, TimeSpan VisitTime, string? Error, int BaselineShortfall = 0,
    int OverdueRuns = 0, int OverduePrinters = 0, long BaselineOverdueUnits = 0,
    int Replanned = 0, int Carried = 0)
{
    internal IReadOnlyList<PrintVisitForecast> ManualVisits { get; init; } = [];
    internal IReadOnlyList<PrintVisitPickup> ManualPickups { get; init; } = [];
    internal IReadOnlyList<Guid> Waiting { get; init; } = [];
    internal IReadOnlyList<PrintSchedulePlacement> SavedQueue { get; init; } = [];
    internal IReadOnlyDictionary<Guid, decimal> HistoryCarry { get; init; } = new Dictionary<Guid, decimal>();
    internal IReadOnlyDictionary<Guid, int> Confirmed { get; init; } = new Dictionary<Guid, int>();
}

internal static class PrintScheduleComparison
{
    internal static async Task<PrintVisitComparison> CompareVisitsAsync(this PrintScheduleService service,
        Guid warehouseId, DateTime asOf, CancellationToken ct,
        PrintDemandDto? scenarioDemand = null, int earlyMinutes = 0)
    {
        var source = await service.LoadAsync(warehouseId, Minute(asOf), ct, includeMix: true, loadAssignments: false)
            ?? throw new InvalidOperationException("Warehouse not found.");
        var shift = NextShift(source) ?? throw new InvalidOperationException("No upcoming shift.");
        if (ActiveShift(source, shift) is not null)
            throw new InvalidOperationException("Select a time before the shift opens.");

        if (scenarioDemand is { } order)
        {
            var demand = source.Demand;
            source = source with { Demand = demand with
            {
                Demands = [.. demand.Demands, new(order, checked((int)demand.Stock.GetValueOrDefault(order.CatalogItemId)),
                    demand.Recipes[order.CatalogItemId])]
            } };
        }
        var (_, manual, excluded) = MovableQueue(source, shift);
        var commitments = source.Inputs.Where(row => !excluded.Contains(row.Run.Id)).ToList();
        var anchored = source.Planner().Build(commitments, source.External, propose: false,
            latestReleases: source.LatestReleases);
        var history = await service.LoadMixHistoryAsync(source, shift, ct);
        var carry = history.ToDictionary(row => row.Key, row => row.Value.Carry);
        var confirmed = await service.LoadMixQuantitiesAsync(source, MixItemsWithRecipes(source), shift,
            currentRevisionOnly: false, ct);
        var timer = Stopwatch.StartNew();
        var baseline = PlanShift(source, shift, anchored, manual, forecast: false);
        baseline.FillMix(source.Mix, carry, confirmed);
        var elapsed = timer.Elapsed;

        PrintVisitComparison Refused(string error) =>
            new(source.AsOf, shift, excluded.Count, baseline.Prints, elapsed, null, null, TimeSpan.Zero, error);

        ApplyConfirmedOutput(source.Mix, confirmed, carry);
        var overdue = anchored.Select(p => p.Input.Run).Where(r =>
            r.StartedAt is null && r.Outcome is null && r.PlannedStartAt < source.AsOf)
            .ToDictionary(r => r.Id, r => r.PrinterId);
        var movable = anchored.Where(p => overdue.ContainsKey(p.Input.Run.Id) && CanReplanVisit(p.Input.Run))
            .Select(p => p.Input).ToArray();
        var replanned = movable.Where(p => p.Run.AutoPlanShiftStartAt.HasValue && !p.Run.IsSchedulePinned)
            .Select(p => p.Run.Id).ToHashSet();
        var carried = movable.Where(p => !replanned.Contains(p.Run.Id)).ToArray();
        var visitManual = manual.Concat(carried).Where(p => CanReplanVisit(p.Run)).ToArray();
        var released = movable.Select(p => p.Run.Id).Concat(visitManual.Select(p => p.Run.Id)).ToHashSet();
        var retained = source.Inputs.Where(p => !released.Contains(p.Run.Id) &&
            (!excluded.Contains(p.Run.Id) || !CanReplanVisit(p.Run))).ToList();
        var fixedJobs = source.Planner().Build(retained, source.External, propose: false,
            latestReleases: source.LatestReleases).ToList();
        if (visitManual.Length > 0)
        {
            var schedule = PlanShift(source, shift, fixedJobs, visitManual, forecast: false);
            foreach (var row in visitManual)
            {
                var slot = schedule.ManualSlots.GetValueOrDefault(row.Run.Id);
                fixedJobs.Add(new(row, slot, false, []));
            }
        }

        PrintVisitSnapshot snapshot;
        try
        {
            ArgumentOutOfRangeException.ThrowIfNegative(earlyMinutes);
            var window = shift with { Start = shift.Start.AddMinutes(-earlyMinutes) };
            if (window.Start < source.AsOf)
                return Refused("Early window starts before the snapshot.");
            snapshot = await service.LoadVisitSnapshotAsync(source, window, fixedJobs, carry, new(15, 55, 4), ct,
                visitManual.Select(p => p.Run.Id).ToHashSet());
        }
        catch (PrintVisitSnapshotException exception)
        {
            return Refused(exception.Message);
        }

        if (!snapshot.Input.Window.CanClearBeds())
            return Refused("Occupied beds cannot be cleared within the attended shift.");
        timer.Restart();
        var plan = new PrintVisitPlanner(snapshot.Input).Build();
        var visitTime = timer.Elapsed;
        var coverage = baseline.Coverage();
        return new(source.AsOf, shift, excluded.Count, baseline.Prints, elapsed, snapshot.Input, plan,
            visitTime, null, coverage.Demands.Sum(d => d.ShortfallByDue), overdue.Count,
            overdue.Values.Distinct().Count(), coverage.RunAllocations.Where(a => overdue.ContainsKey(a.RunId))
                .Sum(a => a.Quantity), replanned.Count, carried.Length)
        {
            ManualVisits = snapshot.ManualVisits, ManualPickups = snapshot.ManualPickups, Waiting = snapshot.Waiting,
            SavedQueue = anchored.Where(p => replanned.Contains(p.Input.Run.Id)).ToArray(),
            HistoryCarry = history.ToDictionary(p => p.Key, p => p.Value.Carry), Confirmed = confirmed
        };
    }

    private static PrintShiftPlanner PlanShift(ScheduleSource source, PrintSchedulePeriod range,
        IReadOnlyList<PrintSchedulePlacement> anchored, IReadOnlyList<PrintScheduleRunInput> manual, bool forecast,
        IReadOnlyList<PlannedPrint>? earlierPrints = null)
    {
        var before = manual.Where(row => row.Run.ManualPriority == PrintRunManualPriority.BeforeDemands).ToArray();
        var after = manual.Where(row => row.Run.ManualPriority == PrintRunManualPriority.AfterDemands).ToArray();
        PrintShiftPlanner Start()
        {
            var plan = new PrintShiftPlanner(source.Planner(), range, source.Demand, anchored, source.External,
                source.LatestReleases);
            if (earlierPrints is not null)
                plan.ReserveEarlierPrints(earlierPrints);
            plan.PlaceManual(before);
            return plan;
        }

        var result = Start();
        result.CoverDemands(forecast);
        result.PlaceManual(after);
        var hasManualSupply = after.Any(row => row.Run.ExpectedOutputs.Count > 0 &&
            result.ManualSlots.GetValueOrDefault(row.Run.Id)?.AvailableAt is not null);
        if (!hasManualSupply)
            return result;

        var revised = Start();
        revised.ReserveManual(after.Select(row => KeyValuePair.Create(row.Run.Id,
            result.ManualSlots.GetValueOrDefault(row.Run.Id))));
        revised.CoverDemands(forecast);
        var originalCoverage = result.Coverage().Demands;
        return revised.Coverage().Demands.Zip(originalCoverage).All(pair =>
            pair.First.ShortfallByDue <= pair.Second.ShortfallByDue &&
            pair.First.RemainingQuantity <= pair.Second.RemainingQuantity) ? revised : result;
    }
}
