using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintShiftPlanner
{
    private IReadOnlyDictionary<Guid, MixPlacement> OptimizeMix(MixFill mix,
        PrintSchedulePlanner.BookingCalendar beforeMix, int firstPrint, int firstPart,
        IReadOnlyDictionary<Guid, decimal> carry)
    {
        var demandParts = demand.Demands.SelectMany(row => row.Recipe).Select(part => part.PartId).ToHashSet();
        var versions = demand.Versions.ToDictionary(version => version.Id);
        var pendingMix = Prints.Skip(firstPrint).ToList();
        var pairs = pendingMix.GroupBy(print => print.Slot.PrinterId)
            .Select(printer => printer.OrderBy(print => print.Slot.StartAt).TakeLast(2).ToArray())
            .Where(chain => chain.Length == 2 && chain[0].Slot.ReleaseAt < range.End &&
                chain[1].Slot.ReleaseAt >= range.End)
            .ToArray();
        var visits = calendar.CountVisits(range);
        var changed = false;
        var nextShiftComplements = new List<PrintScheduleSlot>();
        foreach (var pair in pairs)
        {
            var day = pair[0];
            var night = pair[1];
            var longVersion = versions[day.VersionId];
            var shortVersion = versions[night.VersionId];
            if (longVersion.DurationMinutes <= shortVersion.DurationMinutes ||
                longVersion.Output.Any(part => demandParts.Contains(part.PartId)))
                continue;

            var otherPrints = pendingMix.Where(print => print != day && print != night).ToList();
            var fixedCalendar = beforeMix.Copy();
            foreach (var other in otherPrints)
                fixedCalendar.Reserve(other.Slot);

            var product = mix.Products.Single(row => row.Row.CatalogItemId == night.MixCatalogItemId);
            var deficit = MixDeficit(product, mix.Products.Sum(row => (long)row.Quantity), carry);
            var extraVersions = deficit <= 0 ? [] : demand.Versions
                .Where(version => version.DurationMinutes < longVersion.DurationMinutes &&
                    version.Printers.Any(printer => printer.Id == night.Slot.PrinterId) &&
                    version.Output.Any(part => product.Recipe.Any(component => component.PartId == part.PartId)))
                .OrderBy(version => version.DurationMinutes).ThenBy(version => version.Id)
                .ToArray();

            var best = FindMixPermutation(fixedCalendar, day, night, longVersion, shortVersion, product,
                mix, extraVersions, deficit, visits, nextShiftComplements);
            if (best is null)
                continue;

            changed = true;
            calendar = best.Calendar;
            visits = best.Visits;
            nextShiftComplements.AddRange(best.Complements);
            pendingMix = [.. otherPrints, .. best.Prints];
            if (best.ExtraParts is { } parts)
            {
                product.Quantity = AddKits(product.Quantity, best.AddedKits);
                Consume(product.Recipe, parts, best.AddedKits);
                mix = mix with { RemainingParts = parts };
                foreach (var output in versions[best.Prints[1].VersionId].Output)
                    mix.WarehouseParts[output.PartId] = mix.WarehouseParts.GetValueOrDefault(output.PartId) + output.Quantity;
            }
        }

        if (!changed)
            return mix.Output;

        Prints.RemoveRange(firstPrint, Prints.Count - firstPrint);
        proposedParts.RemoveRange(firstPart, proposedParts.Count - firstPart);
        foreach (var print in pendingMix.OrderBy(print => print.Slot.StartAt))
        {
            Prints.Add(print);
            RecordSupply(versions[print.VersionId], print.Slot);
        }
        return mix.Output;
    }

    private MixPermutation? FindMixPermutation(PrintSchedulePlanner.BookingCalendar fixedCalendar,
        PlannedPrint day, PlannedPrint night, PrintVersionCandidate longVersion, PrintVersionCandidate shortVersion,
        MixProduct product, MixFill mix, PrintVersionCandidate[] extraVersions,
        decimal deficit, int visits, IReadOnlyList<PrintScheduleSlot> nextShiftComplements)
    {
        MixPermutation? best = null;
        var availableKits = CountKits(product.Recipe, mix.RemainingParts);
        var printer = day.Slot.PrinterId;
        var window = new PrintSchedulePeriod(day.Slot.StartAt, searchRange.End);
        foreach (var groupRemovals in new[] { false, true })
        {
            var firstCalendar = fixedCalendar.Copy();
            var shortSlot = firstCalendar.Find(printer, shortVersion.DurationMinutes, window, null, groupRemovals);
            if (shortSlot?.AvailableAt is null || shortSlot.ReleaseAt is not { } release || release >= range.End)
                continue;

            firstCalendar.Reserve(shortSlot);
            PlannedPrint first = night with { Slot = shortSlot };
            TryLast(firstCalendar.Copy(), release, extra: null, extraParts: null, added: 0);

            foreach (var version in extraVersions)
            {
                var parts = mix.RemainingParts.ToDictionary();
                foreach (var output in version.Output)
                    parts[output.PartId] = parts.GetValueOrDefault(output.PartId) + output.Quantity;
                var added = CountKits(product.Recipe, parts) - availableKits;
                if (added > decimal.Ceiling(deficit) ||
                    added == 0 && !CanHoldSpare(product, mix, version))
                    continue;

                var turnaround = release - shortSlot.StartAt - TimeSpan.FromMinutes(shortVersion.DurationMinutes);
                var aligned = night.Slot.StartAt.AddMinutes(-version.DurationMinutes) - turnaround;
                foreach (var earliest in new[] { release, aligned }.Where(start => start >= release).Distinct())
                {
                    var trial = firstCalendar.Copy();
                    var extraSlot = trial.Find(printer, version.DurationMinutes, new(earliest, window.End),
                        null, groupRemovals);
                    if (extraSlot?.AvailableAt is null || extraSlot.ReleaseAt is not { } extraRelease ||
                        extraRelease >= range.End)
                        continue;

                    trial.Reserve(extraSlot);
                    TryLast(trial, extraRelease, new(version.Id, product.Row.CatalogItemId, extraSlot), parts, added);
                }
            }

            void TryLast(PrintSchedulePlanner.BookingCalendar trial, DateTime earliest, PlannedPrint? extra,
                Dictionary<Guid, long>? extraParts, int added)
            {
                var last = trial.Find(printer, longVersion.DurationMinutes, new(earliest, window.End), null);
                if (last is null)
                    return;
                if (last.ReleaseAt != night.Slot.ReleaseAt)
                    last = trial.Find(printer, longVersion.DurationMinutes,
                        new(last.StartAt, window.End), null, plannedRelease: night.Slot.ReleaseAt);
                if (last?.AvailableAt is null || last.ReleaseAt != night.Slot.ReleaseAt ||
                    last.PrintEndAt < range.End)
                    return;

                trial.Reserve(last);
                var candidateVisits = trial.CountVisits(range);
                var extraCount = extra is null ? 0 : 1;
                var bestExtraCount = (best?.Prints.Length ?? 2) - 2;
                if (candidateVisits > visits ||
                    best is not null && (added < best.AddedKits ||
                        added == best.AddedKits && (extraCount < bestExtraCount ||
                            extraCount == bestExtraCount && candidateVisits >= best.Visits)))
                    return;
                var complements = added == 0 && extraParts is not null
                    ? PlanSpareComplements(product, extraParts, trial, nextShiftComplements)
                    : [];
                if (complements is null)
                    return;

                var final = day with { Slot = last };
                best = new(trial, extra is null ? [first, final] : [first, extra, final],
                    candidateVisits, added, extraParts, complements);
            }
        }
        return best;
    }

    private static bool CanHoldSpare(MixProduct product, MixFill mix, PrintVersionCandidate version)
    {
        var completeStock = CountKits(product.Recipe, mix.WarehouseParts);
        return product.Recipe.Count > 1 &&
            product.Recipe.All(part => mix.RemainingParts.GetValueOrDefault(part.PartId) <= 0 &&
                mix.WarehouseParts.GetValueOrDefault(part.PartId) <= (long)part.Quantity * completeStock &&
                !mix.UncertainParts.Contains(part.PartId)) &&
            !mix.Products.Where(other => other != product).Any(other =>
                other.Recipe.Any(part => version.Output.Any(output => output.PartId == part.PartId)));
    }

    private IReadOnlyList<PrintScheduleSlot>? PlanSpareComplements(MixProduct product, Dictionary<Guid, long> parts,
        PrintSchedulePlanner.BookingCalendar trial, IReadOnlyList<PrintScheduleSlot> nextShiftComplements)
    {
        if (planner.NextWorkWindow(range.End) is not { } next)
            return null;

        var nextCalendar = trial.Copy();
        foreach (var completion in nextShiftComplements)
            nextCalendar.Reserve(completion);
        var kit = PlanMixKit(product, parts, nextCalendar, next, groupRemovals: false, finishInWindow: true);
        return kit.Quantity > 0 && product.Recipe.Any(part => parts.GetValueOrDefault(part.PartId) > 0 &&
            kit.Parts.GetValueOrDefault(part.PartId) - (long)part.Quantity * kit.Quantity < parts[part.PartId])
            ? kit.Prints.Select(row => row.Slot).ToArray()
            : null;
    }

    private sealed record MixPermutation(PrintSchedulePlanner.BookingCalendar Calendar, PlannedPrint[] Prints,
        int Visits, int AddedKits, Dictionary<Guid, long>? ExtraParts, IReadOnlyList<PrintScheduleSlot> Complements);
}
