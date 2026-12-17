using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintDemandInput(PrintDemandDto Demand, int OpeningStock, IReadOnlyList<PrintPartQuantityDto> Recipe);
internal sealed record PrintProductSupply(Guid CatalogItemId, long Quantity, DateOnly AvailableOn, bool IsAssembled);
internal sealed record PrintPartSupply(
    Guid PartId, long Quantity, DateOnly AvailableOn, Guid? RunId, DateTime? AvailableAt = null,
    bool IsUnconfirmed = false);
internal sealed record PrintDemandPrinter(Guid Id, string Name, int CycleMinutes);
internal sealed record PrintVersionCandidate(
    Guid Id, string PlateName, int Number, int DurationMinutes,
    IReadOnlyList<PrintPartQuantityDto> Output, IReadOnlyList<PrintDemandPrinter> Printers)
{
    internal Guid? MixCatalogItemId { get; init; }
}
internal sealed record PrintDemandRunAllocation(Guid RunId, Guid DemandId, Guid PartId, long Quantity);
internal sealed record PrintDemandCalculation(
    IReadOnlyList<PrintDemandCoverage> Demands, IReadOnlyList<PrintProposedBatch> Batches,
    IReadOnlyList<PrintDemandRunAllocation> RunAllocations, bool BatchLimitReached,
    IReadOnlyDictionary<Guid, DateTime> AssignedAvailability, IReadOnlyDictionary<Guid, long> UnallocatedGoodParts,
    IReadOnlyDictionary<Guid, long> UnallocatedParts);
internal sealed record PrintDemandCandidate(PrintVersionCandidate Version, PrintDemandPrinter Printer, decimal Benefit);

internal static class PrintDemandPlanner
{
    internal const int MaxProposedRuns = 100;

    internal static PrintDemandCalculation Calculate(
        IEnumerable<PrintDemandInput> demands, IReadOnlyDictionary<Guid, long> stock,
        IEnumerable<PrintProductSupply> incomingProducts, IEnumerable<PrintPartSupply> availableParts,
        IReadOnlyList<PrintVersionCandidate> versions, IReadOnlyDictionary<Guid, long> printerLoad, DateOnly today,
        Func<PrintDemandInput, IReadOnlyList<PrintDemandCandidate>, PrintDemandCandidate?>? choose = null,
        int maxProposedRuns = MaxProposedRuns, bool preferTimelySupply = false)
    {
        var productLots = incomingProducts.OrderBy(lot => lot.AvailableOn)
            .ToLookup(lot => lot.CatalogItemId, lot => new Lot<PrintProductSupply>(lot, lot.Quantity));
        var partLots = availableParts
            .OrderBy(lot => lot.RunId.HasValue)
            .ThenBy(lot => lot.AvailableOn)
            .ThenBy(lot => lot.AvailableAt)
            .ThenBy(lot => lot.RunId)
            .ToLookup(lot => lot.PartId, lot => new Lot<PrintPartSupply>(lot, lot.Quantity));
        var stockRanges = stock.ToDictionary(pair => pair.Key, pair => new StockRange(pair.Value));
        var allocatedRuns = new List<PrintDemandRunAllocation>();
        var assignedAvailability = new Dictionary<Guid, DateTime>();
        var rows = new List<WorkingDemand>();

        foreach (var input in demands.OrderByDescending(row => row.Demand.Priority)
                     .ThenBy(row => row.Demand.DueDate).ThenBy(row => row.Demand.CreatedAt).ThenBy(row => row.Demand.Id))
        {
            var demand = input.Demand;
            var due = demand.DueDate < today ? today : demand.DueDate;
            var stocked = stockRanges.GetValueOrDefault(demand.CatalogItemId)?.Take(input.OpeningStock, demand.Quantity) ?? 0;
            var inbound = (int)Take(productLots[demand.CatalogItemId].Where(lot =>
                !lot.Source.IsAssembled && lot.Source.AvailableOn <= due), demand.Quantity - stocked);
            var assembled = (int)Take(productLots[demand.CatalogItemId].Where(lot =>
                lot.Source.IsAssembled && lot.Source.AvailableOn <= due), demand.Quantity - stocked - inbound);
            var remaining = demand.Quantity - stocked - inbound - assembled;
            var good = CountKits(input.Recipe, remaining, part => partLots[part]
                .Where(lot => lot.Source.RunId is null).Sum(lot => lot.Quantity));
            remaining -= good;
            foreach (var component in input.Recipe)
                Take(partLots[component.PartId], (long)component.Quantity * good);

            var timely = CountKits(input.Recipe, remaining, part => partLots[part].Where(IsTimely)
                .Sum(lot => lot.Quantity));
            IEnumerable<Lot<PrintPartSupply>> Eligible(Guid part) => !preferTimelySupply ? partLots[part]
                : partLots[part].Where(lot => IsTimely(lot) || lot.Source.IsUnconfirmed);
            var assigned = CountKits(input.Recipe, remaining, part => Eligible(part).Sum(lot => lot.Quantity));
            var scheduled = CountKits(input.Recipe, remaining, part => partLots[part]
                .Where(lot => lot.Source.AvailableOn != DateOnly.MaxValue && (!preferTimelySupply || IsTimely(lot)))
                .Sum(lot => lot.Quantity));
            var missing = new Dictionary<Guid, long>();
            foreach (var component in input.Recipe)
            {
                var required = (long)remaining * component.Quantity;
                var kitParts = (long)scheduled * component.Quantity;
                var allocated = Take(Eligible(component.PartId), required,
                    (lot, quantity) =>
                    {
                        if (lot.RunId is { } runId)
                        {
                            allocatedRuns.Add(new PrintDemandRunAllocation(runId, demand.Id, lot.PartId, quantity));
                            if (kitParts > 0 && lot.AvailableAt is { } ready &&
                                ready > assignedAvailability.GetValueOrDefault(demand.Id))
                                assignedAvailability[demand.Id] = ready;
                        }
                        kitParts -= quantity;
                    });
                missing.Add(component.PartId, required - allocated);
            }

            rows.Add(new WorkingDemand(input, stocked, inbound, assembled, good, assigned, scheduled - timely,
                assigned - scheduled, remaining - assigned, missing));

            bool IsTimely(Lot<PrintPartSupply> lot) => lot.Source.RunId is null ||
                lot.Source.AvailableOn != DateOnly.MaxValue && lot.Source.AvailableOn <= demand.DueDate;
        }

        var batches = new List<PrintProposedBatch>();
        var possibleRuns = maxProposedRuns;
        var limitReached = false;
        var availableProposalParts = new Dictionary<Guid, long>();
        var loads = new Dictionary<Guid, long>(printerLoad);
        var compatibleVersions = versions.Where(candidate => candidate.Printers.Count > 0).ToList();
        var printableParts = compatibleVersions.SelectMany(candidate => candidate.Output)
            .Select(output => output.PartId).ToHashSet();
        foreach (var row in rows.Where(row => row.Remaining > 0 && row.Input.Recipe.Count != 0))
        {
            ApplyProposalParts(row.Missing, availableProposalParts);
            var printableComponents = row.Input.Recipe.Where(part => printableParts.Contains(part.PartId)).ToList();
            while (row.Missing.Values.Any(quantity => quantity > 0))
            {
                var kitDeficits = printableComponents.ToDictionary(part => part.PartId,
                    part => (row.Missing[part.PartId] + part.Quantity - 1) / part.Quantity);
                var largestDeficit = kitDeficits.Values.DefaultIfEmpty().Max();
                if (largestDeficit == 0)
                    break;

                var candidates = compatibleVersions
                    .Where(candidate => candidate.Output.Any(output =>
                        kitDeficits.GetValueOrDefault(output.PartId) == largestDeficit ||
                        choose is not null && kitDeficits.GetValueOrDefault(output.PartId) > 0));
                var options = candidates.SelectMany(version => (choose is null
                        ? version.Printers.OrderBy(printer => loads.GetValueOrDefault(printer.Id) + printer.CycleMinutes)
                            .ThenBy(printer => printer.Id).Take(1)
                        : version.Printers)
                    .Select(printer => new PrintDemandCandidate(version, printer, version.Output.Sum(output =>
                        (decimal)Math.Min(output.Quantity, row.Missing.GetValueOrDefault(output.PartId))))))
                    .OrderByDescending(candidate => candidate.Benefit / candidate.Printer.CycleMinutes)
                    .ThenByDescending(candidate => candidate.Benefit)
                    .ThenByDescending(candidate => candidate.Version.Number)
                    .ThenBy(candidate => candidate.Version.Id)
                    .ThenBy(candidate => candidate.Printer.Id);
                if (possibleRuns == 0)
                {
                    limitReached |= options.Any();
                    break;
                }
                var choice = choose is null ? options.FirstOrDefault() : choose(row.Input, options.ToList());
                if (choice is null)
                    break;

                var (version, printer, _) = choice;
                loads[printer.Id] = loads.GetValueOrDefault(printer.Id) + printer.CycleMinutes;
                foreach (var output in version.Output)
                    availableProposalParts[output.PartId] = availableProposalParts.GetValueOrDefault(output.PartId) + output.Quantity;
                ApplyProposalParts(row.Missing, availableProposalParts);
                var batch = new PrintProposedBatch(row.Input.Demand.Id, version.Id, version.PlateName, version.Number,
                    printer.Id, printer.Name, 1, version.DurationMinutes, version.Output);
                if (batches.LastOrDefault() is { } previous && previous.DemandId == batch.DemandId &&
                    previous.PlateVersionId == batch.PlateVersionId && previous.PrinterId == batch.PrinterId)
                    batches[^1] = previous with { RunCount = previous.RunCount + 1 };
                else
                    batches.Add(batch);
                possibleRuns--;
            }
        }

        return new PrintDemandCalculation(rows.Select(row => row.ToCoverage()).ToList(), batches, allocatedRuns,
            limitReached, assignedAvailability, partLots.ToDictionary(group => group.Key,
                group => group.Where(lot => lot.Source.RunId is null).Sum(lot => lot.Quantity)),
            partLots.ToDictionary(group => group.Key, group => group.Where(lot =>
                !lot.Source.IsUnconfirmed && lot.Source.AvailableOn != DateOnly.MaxValue).Sum(lot => lot.Quantity)));
    }

    private static int CountKits(IReadOnlyList<PrintPartQuantityDto> recipe, int limit, Func<Guid, long> count) =>
        recipe.Count == 0 ? 0 : (int)Math.Min(limit, recipe.Min(component => count(component.PartId) / component.Quantity));

    private static long Take<T>(IEnumerable<Lot<T>> lots, long requested, Action<T, long>? onTake = null)
    {
        var remaining = requested;
        foreach (var lot in lots)
        {
            if (remaining == 0)
                break;
            var used = Math.Min(remaining, lot.Quantity);
            if (used == 0)
                continue;
            remaining -= used;
            lot.Quantity -= used;
            onTake?.Invoke(lot.Source, used);
        }
        return requested - remaining;
    }

    private static void ApplyProposalParts(Dictionary<Guid, long> missing, Dictionary<Guid, long> parts)
    {
        foreach (var (part, quantity) in missing)
        {
            var used = Math.Min(quantity, parts.GetValueOrDefault(part));
            if (used == 0)
                continue;
            missing[part] -= used;
            parts[part] -= used;
        }
    }

    private sealed class Lot<T>(T source, long quantity)
    {
        internal T Source { get; } = source;
        internal long Quantity { get; set; } = quantity;
    }

    private sealed class StockRange(long total)
    {
        private readonly List<(long Start, long End)> ranges = [(0, total)];

        internal int Take(int baseline, int requested)
        {
            // Stock already on hand when a demand was opened cannot fill that demand again.
            var remaining = requested;
            for (var index = 0; index < ranges.Count && remaining > 0; index++)
            {
                var (start, end) = ranges[index];
                var first = Math.Max(start, baseline);
                if (first >= end)
                    continue;
                var used = (int)Math.Min(end - first, remaining);
                remaining -= used;
                if (first > start)
                {
                    ranges[index] = (start, first);
                    ranges.Insert(++index, (first + used, end));
                }
                else
                    ranges[index] = (first + used, end);
            }
            return requested - remaining;
        }
    }

    private sealed record WorkingDemand(
        PrintDemandInput Input, int Stocked, int Inbound, int Assembled, int Good, int Assigned, int LateAssigned,
        int UnscheduledAssigned, int Remaining,
        Dictionary<Guid, long> Missing)
    {
        internal PrintDemandCoverage ToCoverage()
        {
            var unsupplied = Input.Recipe.Count == 0 ? Remaining : (int)Input.Recipe.Max(part =>
                (Missing[part.PartId] + part.Quantity - 1) / part.Quantity);
            return new PrintDemandCoverage(Input.Demand, Stocked, Inbound, Assembled, Good, Assigned, LateAssigned,
                UnscheduledAssigned, Remaining + LateAssigned + UnscheduledAssigned, Remaining,
                Remaining - unsupplied, Input.Recipe.Where(part => Missing[part.PartId] > 0)
                    .Select(part => new PrintDemandMissingPart(part.PartId, part.PartName, Missing[part.PartId])).ToList());
        }
    }
}
