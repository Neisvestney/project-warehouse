using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed class PrintVisitDemand
{
    internal sealed record Deficit(Guid DemandId, int Kits, Guid PartId, int PerKit, long Missing);

    private readonly PrintDemandService.ScheduleSource _source;
    private readonly PrintPartSupply[] _supply;
    private readonly Deficit[] _deficits;

    internal IReadOnlyDictionary<Guid, long> FreeParts { get; }
    internal IReadOnlyDictionary<Guid, long> RemainingExpected { get; }
    internal IReadOnlyList<PrintDemandCoverage> OpeningCoverage { get; }

    internal PrintVisitDemand(PrintDemandService.ScheduleSource source, IReadOnlyDictionary<Guid, long> physicalStock,
        IReadOnlyList<PrintPartSupply>? expectedParts = null)
    {
        _source = source;
        _supply = physicalStock.Select(pair => new PrintPartSupply(pair.Key, pair.Value, source.Today, null))
            .Concat(expectedParts ?? []).ToArray();
        var opening = Calculate([], [], 0);
        OpeningCoverage = opening.Demands;
        FreeParts = opening.UnallocatedGoodParts;
        RemainingExpected = opening.UnallocatedParts
            .Where(pair => pair.Value > FreeParts.GetValueOrDefault(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value - FreeParts.GetValueOrDefault(pair.Key));
        var recipes = source.Demands.ToDictionary(input => input.Demand.Id, input => input.Recipe);
        _deficits = opening.Demands.SelectMany(row => row.MissingParts.Select(part =>
            new Deficit(row.Demand.Id, row.RemainingQuantity, part.PartId,
                recipes[row.Demand.Id].Single(component => component.PartId == part.PartId).Quantity,
                part.Quantity))).ToArray();
    }

    internal PrintVisitDemandLedger CreateLedger() => new(_deficits);

    internal IReadOnlyList<PrintVersionCandidate> Propose(IReadOnlyList<PrintVersionCandidate> candidates,
        IReadOnlyList<PrintPartQuantityDto> expected, int limit)
    {
        if (limit <= 0 || candidates.Count == 0 || _deficits.Length == 0)
            return [];

        var plan = Calculate(candidates, expected, limit);
        var versions = candidates.ToDictionary(version => version.Id);
        return plan.Batches.SelectMany(batch =>
            Enumerable.Repeat(versions[batch.PlateVersionId], batch.RunCount)).ToArray();
    }

    private PrintDemandCalculation Calculate(IReadOnlyList<PrintVersionCandidate> candidates,
        IReadOnlyList<PrintPartQuantityDto> expected, int limit) =>
        PrintDemandPlanner.Calculate(_source.Demands, _source.Stock, _source.Incoming,
            _supply.Concat(expected.Select(part => new PrintPartSupply(part.PartId, part.Quantity, _source.Today, null))),
            candidates, _source.PrinterLoad, _source.Today, maxProposedRuns: limit, preferTimelySupply: true);
}

internal sealed class PrintVisitDemandLedger(PrintVisitDemand.Deficit[] deficits)
{
    private readonly long[] _missing = deficits.Select(part => part.Missing).ToArray();

    internal long AllocatedUnits { get; private set; }

    internal Dictionary<Guid, long> Missing()
    {
        var result = new Dictionary<Guid, long>();
        for (var i = 0; i < deficits.Length; i++)
            if (_missing[i] > 0)
            {
                var id = deficits[i].PartId;
                result[id] = result.GetValueOrDefault(id) + _missing[i];
            }
        return result;
    }

    internal void Allocate(Dictionary<Guid, long> parts)
    {
        for (var i = 0; i < deficits.Length; i++)
        {
            var id = deficits[i].PartId;
            if (_missing[i] == 0 || !parts.TryGetValue(id, out var available) || available <= 0)
                continue;

            var used = Math.Min(available, _missing[i]);
            _missing[i] -= used;
            AllocatedUnits += used;
            if (used == available)
                parts.Remove(id);
            else
                parts[id] = available - used;
        }
    }

    internal IReadOnlyDictionary<Guid, int> Covered()
    {
        var covered = new Dictionary<Guid, int>();
        for (var i = 0; i < deficits.Length; i++)
        {
            var part = deficits[i];
            var incomplete = (int)((_missing[i] + part.PerKit - 1) / part.PerKit);
            covered[part.DemandId] = Math.Min(covered.GetValueOrDefault(part.DemandId, part.Kits),
                part.Kits - incomplete);
        }
        return covered;
    }
}
