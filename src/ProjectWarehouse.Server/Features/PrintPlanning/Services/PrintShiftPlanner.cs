using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PlannedPrint(Guid VersionId, Guid? MixCatalogItemId, PrintScheduleSlot Slot);

internal sealed class PrintShiftPlanner(
    PrintSchedulePlanner planner, PrintSchedulePeriod range, PrintDemandService.ScheduleSource demand,
    IReadOnlyList<PrintSchedulePlacement> reserved, IReadOnlyList<PrintScheduleOccupancy> external,
    IReadOnlyDictionary<Guid, DateTime> releases, DateTime? earliestStart = null)
{
    private PrintSchedulePlanner.BookingCalendar calendar = planner.CalendarFrom(reserved, external, releases);
    private readonly PrintSchedulePeriod searchRange = earliestStart is { } start && start > range.Start
        ? new(start, range.End) : range;
    private readonly Dictionary<Guid, DateTime> availability = reserved
        .Where(row => row.Slot?.AvailableAt is not null)
        .ToDictionary(row => row.Input.Run.Id, row => row.Slot!.AvailableAt!.Value);
    private readonly List<PrintPartSupply> proposedParts = [];

    internal List<PlannedPrint> Prints { get; } = [];
    internal Dictionary<Guid, PrintScheduleSlot?> ManualSlots { get; } = [];

    internal void PlaceManual(IEnumerable<PrintScheduleRunInput> input)
    {
        foreach (var row in input.OrderBy(row => row.Run.CreatedAt).ThenBy(row => row.Run.Id))
        {
            var run = row.Run;
            var slot = row.CompatiblePrinterIds.Contains(run.PrinterId)
                ? calendar.Find(run.PrinterId, run.DurationMinutes, searchRange, row.DueDate)
                : null;
            ManualSlots[run.Id] = slot;
            if (slot is null)
                continue;
            calendar.Reserve(slot);
            if (slot.AvailableAt is { } ready)
                availability[run.Id] = ready;
        }
    }

    internal void ReserveManual(IEnumerable<KeyValuePair<Guid, PrintScheduleSlot?>> slots)
    {
        foreach (var (runId, slot) in slots)
        {
            ManualSlots[runId] = slot;
            if (slot is null)
                continue;
            calendar.Reserve(slot);
            if (slot.AvailableAt is { } ready)
                availability[runId] = ready;
        }
    }

    internal void ReserveEarlierPrints(IReadOnlyList<PlannedPrint> prints)
    {
        if (prints.Count == 0)
            return;

        var versions = demand.Versions.ToDictionary(version => version.Id);
        foreach (var print in prints)
            ReservePrint(versions[print.VersionId], print.Slot);
    }

    internal void CoverDemands(bool forecast = false)
    {
        PlaceDemandRuns(timelyOnly: true, forecast ? 5_000 : int.MaxValue);
        if (!forecast)
            PlaceDemandRuns(timelyOnly: false, int.MaxValue);
    }

    private void PlaceDemandRuns(bool timelyOnly, int limit)
    {
        demand.Calculate(availability, projected: proposedParts, choose: (row, candidates) =>
        {
            var choice = candidates.Select(candidate => (Candidate: candidate,
                    Slot: calendar.Find(candidate.Printer.Id, candidate.Version.DurationMinutes, searchRange,
                        row.Demand.DueDate)))
                .Where(pair => pair.Slot?.AvailableAt is { } ready &&
                    (!timelyOnly || PrintSchedulePlanner.LocalDate(ready, demand.Zone) <= row.Demand.DueDate))
                .OrderBy(pair => PrintSchedulePlanner.LocalDate(pair.Slot!.AvailableAt!.Value, demand.Zone) > row.Demand.DueDate)
                .ThenByDescending(pair => pair.Candidate.Benefit / pair.Candidate.Printer.CycleMinutes)
                .ThenBy(pair => pair.Slot!.AvailableAt)
                .FirstOrDefault();
            if (choice.Slot is not { } slot)
                return null;
            Book(choice.Candidate.Version, slot);
            return choice.Candidate;
        }, maxProposedRuns: limit, preferTimelySupply: timelyOnly);
    }

    internal PrintDemandCalculation Coverage(bool includeUnscheduled = false) =>
        demand.Calculate(availability, includeUnscheduled, proposedParts, maxProposedRuns: 0);

    internal IReadOnlyDictionary<Guid, MixPlacement> FillMix(
        WarehousePrintMixItem[] mix, IReadOnlyDictionary<Guid, decimal> carry, IReadOnlyDictionary<Guid, int>? confirmed = null)
    {
        if (mix.Length == 0)
            return new Dictionary<Guid, MixPlacement>();

        var original = calendar.Copy();
        var firstMixPrint = Prints.Count;
        var firstMixPart = proposedParts.Count;
        var baseline = FillMix(mix, carry, confirmed, groupRemovals: false);
        var baselineVisits = calendar.CountVisits(range);
        if (baselineVisits <= 1 || Prints.Count == firstMixPrint)
            return baseline;

        var baselineCalendar = calendar;
        var baselinePrints = Prints.Skip(firstMixPrint).ToArray();
        var baselineParts = proposedParts.Skip(firstMixPart).ToArray();
        calendar = original;
        Prints.RemoveRange(firstMixPrint, Prints.Count - firstMixPrint);
        proposedParts.RemoveRange(firstMixPart, proposedParts.Count - firstMixPart);
        var grouped = FillMix(mix, carry, confirmed, groupRemovals: true);
        if (calendar.CountVisits(range) < baselineVisits &&
            baseline.All(row => grouped.GetValueOrDefault(row.Key)?.Quantity >= row.Value.Quantity))
            return grouped;

        calendar = baselineCalendar;
        Prints.RemoveRange(firstMixPrint, Prints.Count - firstMixPrint);
        Prints.AddRange(baselinePrints);
        proposedParts.RemoveRange(firstMixPart, proposedParts.Count - firstMixPart);
        proposedParts.AddRange(baselineParts);
        return baseline;
    }

    private IReadOnlyDictionary<Guid, MixPlacement> FillMix(
        WarehousePrintMixItem[] mix, IReadOnlyDictionary<Guid, decimal> carry, IReadOnlyDictionary<Guid, int>? confirmed,
        bool groupRemovals)
    {
        var products = mix.Where(row => row.Percent > 0 && demand.Recipes.ContainsKey(row.CatalogItemId))
            .Select(row => new MixProduct(row, demand.Recipes[row.CatalogItemId]))
            .Where(product => product.Recipe.Count > 0).ToList();
        if (products.Count == 0)
            return new Dictionary<Guid, MixPlacement>();

        var futureRuns = reserved.Where(row => row.Slot?.StartAt >= range.End)
            .Select(row => row.Input.Run.Id).ToHashSet();
        var shiftAvailability = availability.Where(pair => !futureRuns.Contains(pair.Key)).ToDictionary();
        var coverage = demand.Calculate(shiftAvailability, projected: proposedParts, maxProposedRuns: 0);
        var parts = coverage.UnallocatedParts.ToDictionary();
        var productIds = products.Select(product => product.Row.CatalogItemId).ToHashSet();
        var mixRuns = reserved.Where(row => row.Slot is { AvailableAt: not null } slot &&
                slot.StartAt >= range.Start && slot.StartAt < range.End &&
                row.Input.Run.AutoPlanMixCatalogItemId is { } id && productIds.Contains(id))
            .ToDictionary(row => row.Input.Run.Id, row => row.Input.Run.AutoPlanMixCatalogItemId!.Value);
        var allocations = coverage.RunAllocations.ToLookup(row => (row.RunId, row.PartId));
        var mixParts = demand.EstimatedParts
            .Where(part => !part.IsUnconfirmed && part.RunId is { } runId && mixRuns.ContainsKey(runId))
            .Select(part => (Product: mixRuns[part.RunId!.Value], part.PartId,
                Quantity: part.Quantity - allocations[(part.RunId.Value, part.PartId)].Sum(row => row.Quantity)))
            .ToLookup(part => part.Product);
        foreach (var part in mixParts.SelectMany(group => group))
            parts[part.PartId] = parts.GetValueOrDefault(part.PartId) - part.Quantity;
        foreach (var product in products)
            Consume(product.Recipe, parts, CountKits(product.Recipe, parts));
        foreach (var product in products)
        {
            foreach (var part in mixParts[product.Row.CatalogItemId])
                parts[part.PartId] = parts.GetValueOrDefault(part.PartId) + part.Quantity;
            var kits = CountKits(product.Recipe, parts);
            product.Quantity = AddKits(confirmed?.GetValueOrDefault(product.Row.CatalogItemId) ?? 0, kits);
            Consume(product.Recipe, parts, kits);
        }

        while (products.Count > 0)
        {
            var total = products.Sum(product => (long)product.Quantity);
            var product = products.Where(row => row.Limit is null)
                .OrderByDescending(row => (total + 1) * (decimal)row.Row.Percent / 100 - row.Quantity
                    + carry.GetValueOrDefault(row.Row.CatalogItemId))
                .FirstOrDefault();
            if (product is null)
                break;

            var kits = CountKits(product.Recipe, parts);
            var limiting = product.Recipe.Where(part => parts.GetValueOrDefault(part.PartId) / part.Quantity == kits)
                .ToDictionary(part => part.PartId, part => part.Quantity);
            var versions = demand.Versions.Where(version => version.Output.Any(part => limiting.ContainsKey(part.PartId)))
                .ToArray();
            var choice = versions
                .SelectMany(version => version.Printers.Select(printer => (Version: version, Printer: printer,
                    Slot: calendar.Find(printer.Id, version.DurationMinutes, searchRange, null, groupRemovals),
                    Benefit: version.Output.Where(part => limiting.ContainsKey(part.PartId))
                        .Sum(part => (decimal)part.Quantity / limiting[part.PartId]) / printer.CycleMinutes)))
                .Where(pair => pair.Slot?.AvailableAt is not null)
                .OrderByDescending(pair => pair.Benefit)
                .ThenBy(pair => pair.Slot!.AvailableAt)
                .ThenBy(pair => pair.Version.Id).ThenBy(pair => pair.Printer.Id)
                .FirstOrDefault();
            if (choice.Slot is not { } slot)
            {
                product.Limit = versions.Length == 0 ? PrintMixLimit.NoCompatiblePlate : PrintMixLimit.NoSlot;
                continue;
            }

            Book(choice.Version, slot, product.Row.CatalogItemId);
            foreach (var output in choice.Version.Output)
                parts[output.PartId] = parts.GetValueOrDefault(output.PartId) + output.Quantity;
            var added = CountKits(product.Recipe, parts);
            Consume(product.Recipe, parts, added);
            product.Quantity = AddKits(product.Quantity, added);
        }
        return products.ToDictionary(row => row.Row.CatalogItemId, row => new MixPlacement(row.Quantity, row.Limit));
    }

    internal static int CountKits(IReadOnlyList<PrintPartQuantityDto> recipe, IReadOnlyDictionary<Guid, long> parts) =>
        (int)Math.Min(int.MaxValue, recipe.Min(part => parts.GetValueOrDefault(part.PartId) / part.Quantity));

    private static int AddKits(int existing, int added) => (int)Math.Min(int.MaxValue, (long)existing + added);

    private static void Consume(IReadOnlyList<PrintPartQuantityDto> recipe, Dictionary<Guid, long> parts, int quantity)
    {
        foreach (var component in recipe)
            parts[component.PartId] = parts.GetValueOrDefault(component.PartId) - (long)component.Quantity * quantity;
    }

    private void Book(PrintVersionCandidate version, PrintScheduleSlot slot, Guid? mixCatalogItemId = null)
    {
        Prints.Add(new(version.Id, mixCatalogItemId, slot));
        ReservePrint(version, slot);
    }

    private void ReservePrint(PrintVersionCandidate version, PrintScheduleSlot slot)
    {
        calendar.Reserve(slot);
        if (slot.AvailableAt is not { } ready)
            return;
        var id = Guid.NewGuid();
        proposedParts.AddRange(version.Output.Select(part => new PrintPartSupply(part.PartId,
            part.Quantity, PrintSchedulePlanner.LocalDate(ready, demand.Zone), id, ready)));
    }

    private sealed class MixProduct(WarehousePrintMixItem row, IReadOnlyList<PrintPartQuantityDto> recipe)
    {
        internal WarehousePrintMixItem Row { get; } = row;
        internal IReadOnlyList<PrintPartQuantityDto> Recipe { get; } = recipe;
        internal PrintMixLimit? Limit { get; set; }
        internal int Quantity { get; set; }
    }

    internal sealed record MixPlacement(int Quantity, PrintMixLimit? Limit);
}
