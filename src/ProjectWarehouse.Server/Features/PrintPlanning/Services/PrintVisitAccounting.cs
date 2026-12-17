using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintVisitPickup(DateTime NotifyAt, DateTime ServiceEnd, IReadOnlyList<Guid> Printers);

internal sealed record PrintVisitAccounting(PrintDemandCalculation BeforePickup, PrintDemandCalculation Final,
    PrintVisitPickup? Pickup)
{
    internal static PrintVisitAccounting Evaluate(PrintVisitInput input, PrintVisitPlan plan)
    {
        var demand = input.DemandSource ?? throw new InvalidOperationException("Missing demand source.");
        var versions = input.Versions.ToDictionary(v => v.Id);
        var beds = input.OnBeds.ToDictionary();
        var owners = input.BedRunIds.ToDictionary();
        var parts = input.Stock.Select(p => new PrintPartSupply(p.Key, p.Value, demand.Today, null)).ToList();
        parts.AddRange(input.ExpectedParts);
        foreach (var visit in plan.Visits)
        {
            if (visit.BeforeBreak is { } removal)
                foreach (var id in removal.Printers)
                    Remove(id, removal.ServiceEnd);
            foreach (var cycle in visit.Cycles)
            {
                var id = cycle.Job.PrinterId;
                Remove(id, visit.ServiceEnd);
                beds[id] = versions[cycle.Job.VersionId].Output;
                owners[id] = cycle.Job.RunId ?? Guid.NewGuid();
            }
        }

        var before = Calculate();
        if (plan.Pickup is not { } pickup)
            return new(before, before, null);
        foreach (var id in pickup.Printers)
            Remove(id, pickup.ServiceEnd);
        return new(before, Calculate(), pickup);

        void Remove(Guid id, DateTime serviceEnd)
        {
            if (!beds.Remove(id, out var output))
                return;
            var at = input.Window.HandledAt(serviceEnd);
            var date = PrintSchedulePlanner.LocalDate(at, demand.Zone);
            var runId = owners.Remove(id, out var owner) ? owner : Guid.NewGuid();
            foreach (var part in output)
                parts.Add(new(part.PartId, part.Quantity, date, runId, at));
        }

        PrintDemandCalculation Calculate() => PrintDemandPlanner.Calculate(demand.Demands, demand.Stock,
            demand.Incoming, parts, [], demand.PrinterLoad, demand.Today, maxProposedRuns: 0);
    }
}
