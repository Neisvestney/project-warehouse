using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PlannedPrint(Guid VersionId, Guid? MixCatalogItemId, PrintScheduleSlot Slot);

internal static class PrintVisitMix
{
    internal static int CountKits(IReadOnlyList<PrintPartQuantityDto> recipe, IReadOnlyDictionary<Guid, long> parts) =>
        (int)Math.Min(int.MaxValue, recipe.Min(part => parts.GetValueOrDefault(part.PartId) / part.Quantity));

    internal static IReadOnlyDictionary<Guid, long> OpeningKits(PrintVisitInput input)
    {
        var kits = new Dictionary<Guid, long>();
        if (input.ExpectedParts.Count == 0 && input.BedRunIds.Count == 0)
            return kits;

        var products = input.Mix.Where(p => p.Percent > 0 && input.Recipes.GetValueOrDefault(p.CatalogItemId)?.Count > 0)
            .OrderBy(p => p.CatalogItemId).ToArray();
        var expected = input.ExpectedParts.Where(p => p.RunId is not { } id || !input.ShiftMixRuns.Contains(id)).ToArray();
        var demand = input.DemandSource is { Demands.Count: > 0 } source
            ? new PrintVisitDemand(source, input.Stock, expected) : null;
        var parts = (demand?.FreeParts ?? input.Stock).ToDictionary();
        foreach (var product in products)
            ConsumeKits(input.Recipes[product.CatalogItemId], parts);
        foreach (var (printer, run) in input.BedRunIds)
            if (!input.ShiftMixRuns.Contains(run) && input.OnBeds.TryGetValue(printer, out var output))
                foreach (var part in output)
                    parts[part.PartId] = parts.GetValueOrDefault(part.PartId) + part.Quantity;
        demand?.CreateLedger().Allocate(parts);
        var surplus = demand?.RemainingExpected ?? expected
            .Where(p => !p.IsUnconfirmed && p.AvailableOn != DateOnly.MaxValue)
            .GroupBy(p => p.PartId).ToDictionary(g => g.Key, g => g.Sum(p => p.Quantity));
        foreach (var (id, quantity) in surplus)
            parts[id] = parts.GetValueOrDefault(id) + quantity;
        foreach (var product in products)
            kits[product.CatalogItemId] = ConsumeKits(input.Recipes[product.CatalogItemId], parts);
        return kits;
    }

    internal static IReadOnlyList<PrintVersionCandidate> Build(IReadOnlyList<PrintVersionCandidate> versions,
        IReadOnlyDictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> recipes,
        IReadOnlyDictionary<Guid, long> stock, IReadOnlyList<WarehousePrintMixItem> mix,
        IReadOnlyDictionary<Guid, decimal> carry, int limit)
    {
        var products = mix.Where(row => row.Percent > 0 && recipes.GetValueOrDefault(row.CatalogItemId)?.Count > 0)
            .OrderBy(row => row.CatalogItemId).ToArray();
        var plates = versions.Where(version => version.Printers.Count > 0)
            .Select(version => (Version: version, Cycle: version.Printers.Min(printer => printer.CycleMinutes)))
            .ToArray();
        var parts = stock.ToDictionary();
        var completed = products.ToDictionary(row => row.CatalogItemId, _ => 0L);
        foreach (var row in products)
            ConsumeKits(recipes[row.CatalogItemId], parts);

        var jobs = new List<PrintVersionCandidate>();
        long total = 0;
        while (jobs.Count < limit)
        {
            var progressed = false;
            foreach (var row in products.OrderByDescending(row =>
                         (total + 1) * (decimal)row.Percent / 100 + carry.GetValueOrDefault(row.CatalogItemId)
                         - completed[row.CatalogItemId]))
            {
                var recipe = recipes[row.CatalogItemId];
                var kits = ConsumeKits(recipe, parts);
                if (kits > 0)
                {
                    completed[row.CatalogItemId] += kits;
                    total += kits;
                    progressed = true;
                    break;
                }

                var missing = recipe.Where(part => parts.GetValueOrDefault(part.PartId) < part.Quantity)
                    .ToDictionary(part => part.PartId, part => part.Quantity);
                var stocked = recipe.Where(part => !missing.ContainsKey(part.PartId))
                    .Select(part => part.PartId).ToHashSet();
                var choice = plates.Where(plate => plate.Version.Output.Any(part => missing.ContainsKey(part.PartId)))
                    .OrderBy(plate => plate.Version.Output.Any(part => stocked.Contains(part.PartId)))
                    .ThenByDescending(plate => plate.Version.Output.Where(part => missing.ContainsKey(part.PartId))
                        .Sum(part => (decimal)part.Quantity / missing[part.PartId]) / plate.Cycle)
                    .ThenBy(plate => plate.Version.Id)
                    .Select(plate => plate.Version).FirstOrDefault();
                if (choice is null)
                    continue;

                jobs.Add(choice with { MixCatalogItemId = row.CatalogItemId });
                foreach (var part in choice.Output)
                    parts[part.PartId] = parts.GetValueOrDefault(part.PartId) + part.Quantity;
                progressed = true;
                break;
            }
            if (!progressed)
                break;
        }
        return jobs;
    }

    internal static long ConsumeKits(IReadOnlyList<PrintPartQuantityDto> recipe, Dictionary<Guid, long> parts)
    {
        var kits = recipe.Min(part => parts.GetValueOrDefault(part.PartId) / part.Quantity);
        if (kits > 0)
            foreach (var part in recipe)
                parts[part.PartId] -= kits * part.Quantity;
        return kits;
    }
}
