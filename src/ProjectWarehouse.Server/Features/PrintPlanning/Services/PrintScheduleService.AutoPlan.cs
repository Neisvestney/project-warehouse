using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Observability;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    private const int MixHistoryDays = 14;

    internal Task<PrintAutoPlanState.Entry?> UpdateAutoPlanAsync(
        Guid warehouseId, PrintAutoPlanState.Entry previous, CancellationToken ct) =>
        db.Database.ExecuteInTransactionAsync<PrintAutoPlanState.Entry?>("print.autoplan", async () =>
        {
            await locks.LockKeyAsync("print.autoplan", warehouseId.ToString(), ct);
            var pending = await db.PrintRuns.Where(run => run.WarehouseId == warehouseId &&
                    run.StartedAt == null && run.Outcome == null)
                .Select(run => new { run.Id, run.PrinterId }).ToListAsync(ct);
            var pendingIds = pending.Select(run => run.Id).ToHashSet();
            var printerIds = await db.PrintPrinters.Where(printer => printer.WarehouseId == warehouseId)
                .Select(printer => printer.Id).ToListAsync(ct);
            var lockedPrinterIds = printerIds.Concat(pending.Select(run => run.PrinterId)).ToHashSet();
            await locks.LockManyAsync<PrintRun>(pendingIds, ct);
            await locks.LockManyAsync<Printer>(lockedPrinterIds, ct);
            await locks.LockAsync<Warehouse>(warehouseId, ct);

            var source = await LoadAsync(warehouseId, Minute(DateTime.UtcNow), ct, printerIds, includeMix: true);
            if (source is null || !pendingIds.SetEquals(source.Inputs.Where(row =>
                    row.Run is { StartedAt: null, Outcome: null }).Select(row => row.Run.Id)) ||
                source.Inputs.Any(row => pendingIds.Contains(row.Run.Id) && !lockedPrinterIds.Contains(row.Run.PrinterId)) ||
                !printerIds.ToHashSet().SetEquals(source.LocalPrinters.Select(printer => printer.Id)))
                return null;

            var shift = NextShift(source);
            var removable = source.Inputs.Where(row => CanReplace(row.Run, source.AsOf)).ToArray();
            var manual = source.Inputs.Where(row => IsMovableManual(row.Run, source.AsOf, shift)).ToArray();
            var excluded = removable.Concat(manual).Select(row => row.Run.Id).ToHashSet();
            var planner = source.Planner();
            var activeShift = ActiveShift(source, shift);
            var commitments = activeShift is null
                ? source.Inputs.Where(row => !excluded.Contains(row.Run.Id)).ToList()
                : source.Inputs;
            var current = planner.Build(commitments, source.External, propose: false, latestReleases: source.LatestReleases);
            IReadOnlyDictionary<Guid, PrintScheduleSlot> reassignments = new Dictionary<Guid, PrintScheduleSlot>();
            if (activeShift is not null)
                (current, reassignments) = ReassignDisruptedRuns(planner, activeShift, source.AsOf, source.Zone,
                    current, source.External, source.LatestReleases);
            var anchored = current.Where(row => !excluded.Contains(row.Input.Run.Id)).ToArray();
            var history = shift is null ? new Dictionary<Guid, MixHistory>() : await LoadMixHistoryAsync(source, shift, ct);
            var inputsFingerprint = AutoPlanInputsFingerprint(source, shift);
            var signature = AutoPlanFingerprint(source, shift, inputsFingerprint, anchored, manual, removable, history);
            if (reassignments.Count == 0 && previous.Fingerprint == signature && !previous.Status.HasError)
                return null;

            autoPlanState.Update(warehouseId, previous with { Status = previous.Status with { IsRunning = true } });
            IReadOnlyList<PlannedPrint> activePrints = [];
            if (activeShift is not null)
            {
                var activePlan = new PrintShiftPlanner(planner, activeShift, source.Demand, current, source.External,
                    source.LatestReleases, earliestStart: source.AsOf);
                activePlan.CoverDemands();
                var activeHistory = await LoadMixHistoryAsync(source, activeShift, ct);
                var confirmed = await LoadMixQuantitiesAsync(source, MixItemsWithRecipes(source), activeShift,
                    currentRevisionOnly: false, ct);
                activePlan.FillMix(source.Mix, activeHistory.ToDictionary(row => row.Key, row => row.Value.Carry), confirmed);
                activePrints = activePlan.Prints;
            }

            IReadOnlyList<PrintAutoPlanMixOutput> output = [];
            IReadOnlyList<PlannedPrint> prints = [];
            IReadOnlyDictionary<Guid, PrintScheduleSlot?> manualSlots = new Dictionary<Guid, PrintScheduleSlot?>();
            if (shift is not null)
            {
                var plan = PlanShift(source, shift, anchored, manual, forecast: false, earlierPrints: activePrints);
                var confirmed = await LoadMixQuantitiesAsync(source, MixItemsWithRecipes(source), shift,
                    currentRevisionOnly: false, ct);
                var placed = plan.FillMix(source.Mix, history.ToDictionary(row => row.Key, row => row.Value.Carry), confirmed);
                var activeMix = await ToMixAsync(source.Mix.Where(row => row.Percent > 0).ToArray(), ct);
                output = activeMix.Items.Select(row =>
                {
                    var placement = placed.GetValueOrDefault(row.CatalogItemId);
                    var actual = history.GetValueOrDefault(row.CatalogItemId);
                    return new PrintAutoPlanMixOutput(row.CatalogItemId, row.CatalogItemName, row.Percent,
                        placement?.Quantity ?? 0, actual?.Quantity, actual?.Carry ?? 0,
                        placement is null ? PrintMixLimit.MissingRecipe : placement.Limit);
                }).ToList();
                prints = plan.Prints;
                manualSlots = plan.ManualSlots;
            }

            if (!await LockActiveVersionsAsync([.. activePrints, .. prints], ct) ||
                (shift is not null && DateTime.UtcNow >= shift.Start) ||
                ((activePrints.Count != 0 || reassignments.Count != 0) && DateTime.UtcNow >= activeShift!.End) ||
                !await SaveAutoPlanAsync(source, shift, removable, prints, activeShift, activePrints,
                    manualSlots, reassignments, ct))
            {
                autoPlanState.Update(warehouseId, previous);
                return null;
            }
            var updated = AutoPlanFingerprint(source, shift, inputsFingerprint, anchored, manual, removable, history,
                prints: prints, manualSlots: manualSlots);
            return new(updated, new(shift?.Start, shift?.End, DateTime.UtcNow, false, false, output),
                source.MixRevision, inputsFingerprint);
        }, ct);

    private static PrintSchedulePeriod? NextShift(ScheduleSource source) =>
        NextShift(source.Periods, source.AsOf, source.EndsAt, source.Zone);

    internal static PrintSchedulePeriod? NextShift(IReadOnlyList<PrintSchedulePeriod> periods, DateTime asOf,
        DateTime endsAt, TimeZoneInfo zone)
    {
        var upcoming = periods.FirstOrDefault(period => period.Start > asOf);
        if (upcoming is not null)
            return upcoming;
        if (!periods.Any(period => period.Start <= asOf && period.End == endsAt))
            return null;

        var tomorrow = PrintSchedulePlanner.LocalDate(asOf, zone).AddDays(1);
        return new(PrintSchedulePlanner.ToUtc(tomorrow, TimeSpan.Zero, zone),
            PrintSchedulePlanner.ToUtc(tomorrow.AddDays(1), TimeSpan.Zero, zone));
    }

    internal static bool CanReplace(PrintRunDto run, DateTime asOf) =>
        run.AutoPlanShiftStartAt > asOf && run is
            { StartedAt: null, Outcome: null, OperatorStartedAt: null, IsSchedulePinned: false,
                RemoteStartPending: false, RemoteNeedsReview: false, RemoteStartUnconfirmed: false };

    private static bool IsMovableManual(PrintRunDto run, DateTime asOf, PrintSchedulePeriod? shift) =>
        run is { StartedAt: null, Outcome: null, IsSchedulePinned: false, RemoteStartPending: false,
            RemoteNeedsReview: false, RemoteStartUnconfirmed: false } &&
        (run.AutoPlanShiftStartAt is null || run.OperatorStartedAt is not null) &&
        (run.PlannedStartAt is null || (shift is null ? run.PlannedStartAt >= asOf : run.PlannedStartAt >= shift.Start));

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

    private static PrintDemandCalculation AddDemandForecast(
        ScheduleSource source, SchedulePlan current, PrintDemandCalculation calculation)
    {
        if (calculation.Demands.Count == 0)
            return calculation;
        var projected = current.Coverage;
        var bounded = false;
        if (NextShift(source) is { } next)
        {
            var anchored = current.Placements.Where(row => row.Slot is not null).ToArray();
            var manual = current.Placements.Where(row => row.Slot is null && IsMovableManual(row.Input.Run, source.AsOf, next))
                .Select(row => row.Input).ToArray();
            var future = PlanShift(source, new(next.Start, source.EndsAt), anchored, manual, forecast: true);
            projected = future.Coverage();
            bounded = future.Prints.Count >= 5_000;
        }
        var shortfalls = projected.Demands.ToDictionary(row => row.Demand.Id, row => row.ShortfallByDue);
        var through = PrintSchedulePlanner.LocalDate(source.EndsAt.AddTicks(-1), source.Zone);
        return calculation with
        {
            Demands = calculation.Demands.Select(row =>
            {
                var shortfall = shortfalls[row.Demand.Id];
                return row with
                {
                    ForecastShortfallByDue = shortfall > 0 && (bounded || row.Demand.DueDate > through)
                        ? null : shortfall,
                };
            }).ToList(),
        };
    }

    private async Task<Dictionary<Guid, MixHistory>> LoadMixHistoryAsync(
        ScheduleSource source, PrintSchedulePeriod shift, CancellationToken ct)
    {
        var valid = MixItemsWithRecipes(source);
        if (valid.Length == 0)
            return [];

        var quantities = await LoadMixQuantitiesAsync(source, valid, new(shift.Start.AddDays(-MixHistoryDays), shift.Start),
            currentRevisionOnly: true, ct);
        var total = quantities.Values.Sum(qty => (long)qty);
        return valid.ToDictionary(row => row.CatalogItemId,
            row =>
            {
                var recipe = source.Demand.Recipes[row.CatalogItemId];
                var largestBatch = source.Demand.Versions.SelectMany(version => version.Output)
                    .Select(output => recipe.Where(part => part.PartId == output.PartId)
                        .Select(part => (decimal)output.Quantity / part.Quantity).DefaultIfEmpty().Max())
                    .DefaultIfEmpty().Max();
                var quantity = quantities[row.CatalogItemId];
                var carry = valid.Length < 2 ? 0 :
                    Math.Clamp(total * (decimal)row.Percent / 100 - quantity, 0, Math.Max(1, largestBatch));
                return new MixHistory(quantity, carry);
            });
    }

    private static WarehousePrintMixItem[] MixItemsWithRecipes(ScheduleSource source) =>
        source.Mix.Where(row => row.Percent > 0 &&
            source.Demand.Recipes.GetValueOrDefault(row.CatalogItemId) is { Count: > 0 }).ToArray();

    private async Task<Dictionary<Guid, int>> LoadMixQuantitiesAsync(ScheduleSource source,
        WarehousePrintMixItem[] mix, PrintSchedulePeriod range, bool currentRevisionOnly, CancellationToken ct)
    {
        if (mix.Length == 0)
            return [];

        var items = mix.Select(row => row.CatalogItemId).ToArray();
        var firstShift = currentRevisionOnly ? range.Start : range.Start.AddDays(-MixHistoryDays);
        var runs = db.PrintRuns.Where(run => run.WarehouseId == source.WarehouseId &&
            run.AutoPlanShiftStartAt >= firstShift && run.AutoPlanShiftStartAt < range.End &&
            run.AutoPlanMixCatalogItemId.HasValue && items.Contains(run.AutoPlanMixCatalogItemId.Value));
        if (currentRevisionOnly)
            runs = runs.Where(run => run.AutoPlanMixRevision == source.MixRevision);
        else
        {
            // Inspection can commit after the demand snapshot has counted the run as expected output.
            var estimatedRuns = source.Demand.EstimatedParts.Select(part => part.RunId).OfType<Guid>().Distinct().ToArray();
            runs = runs.Where(run => !estimatedRuns.Contains(run.Id) &&
                (run.AutoPlanShiftStartAt >= range.Start || run.AutoPlanMixRevision == source.MixRevision));
        }

        var confirmed = await runs.SelectMany(run => run.ActualOutputs.Select(part => new
            {
                CatalogItemId = run.AutoPlanMixCatalogItemId!.Value, part.PartId, part.GoodCount,
                Earlier = run.AutoPlanShiftStartAt < range.Start,
                run.InspectedAt,
            }))
            .GroupBy(row => new { row.CatalogItemId, row.PartId, row.Earlier })
            .Select(group => new
            {
                group.Key.CatalogItemId, group.Key.PartId, group.Key.Earlier,
                Quantity = group.Sum(part => (long)part.GoodCount),
                FirstInspection = group.Min(part => part.InspectedAt),
            })
            .ToListAsync(ct);
        var byItem = confirmed.ToLookup(part => part.CatalogItemId);
        var firstInspectionByItem = byItem.Where(item => item.Any(part => part.Earlier) && item.Any(part => !part.Earlier))
            .ToDictionary(item => item.Key, item => item.Where(part => !part.Earlier).Min(part => part.FirstInspection));
        var pairedItems = firstInspectionByItem.Keys.ToArray();
        var stock = source.Demand.FreeParts.GroupBy(part => part.PartId)
            .ToDictionary(group => group.Key, group => group.Sum(part => (long)part.Quantity));
        var firstInspection = firstInspectionByItem.Values.Min();
        var assembled = pairedItems.Length == 0 || firstInspection is null ? [] :
            await db.PrintAssemblyReleases.Where(row => row.WarehouseId == source.WarehouseId &&
                    row.AssembledAt >= firstInspection && pairedItems.Contains(row.CatalogItemId))
                .SelectMany(row => row.Components.Select(part => new
                {
                    row.CatalogItemId, row.AssembledAt, part.PartId, part.Quantity,
                }))
                .ToListAsync(ct);
        var assembledByItem = assembled.Where(row => row.AssembledAt >= firstInspectionByItem[row.CatalogItemId])
            .ToLookup(row => row.CatalogItemId);
        return mix.ToDictionary(row => row.CatalogItemId, row => CountKitsFinishedInShift(
            source.Demand.Recipes[row.CatalogItemId],
            byItem[row.CatalogItemId].Where(part => part.Earlier).ToDictionary(part => part.PartId, part => part.Quantity),
            byItem[row.CatalogItemId].Where(part => !part.Earlier).ToDictionary(part => part.PartId, part => part.Quantity),
            stock, assembledByItem[row.CatalogItemId].GroupBy(part => part.PartId)
                .ToDictionary(group => group.Key, group => group.Sum(part => (long)part.Quantity))));
    }

    internal static int CountKitsFinishedInShift(IReadOnlyList<PrintPartQuantityDto> recipe,
        IReadOnlyDictionary<Guid, long> earlier, IReadOnlyDictionary<Guid, long> current,
        IReadOnlyDictionary<Guid, long> stock, IReadOnlyDictionary<Guid, long> assembled)
    {
        var previouslyFinished = PrintShiftPlanner.CountKits(recipe, earlier);
        var parts = recipe.ToDictionary(part => part.PartId, part =>
        {
            var today = current.GetValueOrDefault(part.PartId);
            var unmatched = earlier.GetValueOrDefault(part.PartId) - (long)previouslyFinished * part.Quantity;
            // Same-product assembly can consume the carried parts before the next replan.
            var remaining = Math.Max(0, stock.GetValueOrDefault(part.PartId) + assembled.GetValueOrDefault(part.PartId) - today);
            return today + Math.Min(unmatched, remaining);
        });
        return PrintShiftPlanner.CountKits(recipe, parts);
    }

    private sealed record MixHistory(int Quantity, decimal Carry);

    private async Task<bool> LockActiveVersionsAsync(IReadOnlyList<PlannedPrint> prints, CancellationToken ct)
    {
        if (prints.Count == 0)
            return true;
        var versionIds = prints.Select(print => print.VersionId).Distinct().ToList();
        var versions = db.PrintPlateVersions.Where(version => versionIds.Contains(version.Id));
        var plates = await versions.Select(version => version.PlateId).Distinct().ToListAsync(ct);
        await locks.LockManyAsync<PrintPlate>(plates, ct);
        return await versions.ActivePrintVersions().CountAsync(ct) == versionIds.Count;
    }

    private async Task<bool> SaveAutoPlanAsync(ScheduleSource source, PrintSchedulePeriod? shift,
        IReadOnlyList<PrintScheduleRunInput> removable, IReadOnlyList<PlannedPrint> prints,
        PrintSchedulePeriod? activeShift, IReadOnlyList<PlannedPrint> activePrints,
        IReadOnlyDictionary<Guid, PrintScheduleSlot?> manual,
        IReadOnlyDictionary<Guid, PrintScheduleSlot> reassignments, CancellationToken ct)
    {
        var ids = removable.Select(row => row.Run.Id).Concat(manual.Keys).Concat(reassignments.Keys).ToArray();
        var rows = await db.PrintRuns.Where(run => ids.Contains(run.Id)).ToDictionaryAsync(run => run.Id, ct);
        if (rows.Count != ids.Length || rows.Values.Any(run => run.StartedAt != null || run.Outcome != null ||
                run.IsSchedulePinned || run.RemoteStartPending || run.RemoteNeedsReview || run.RemoteStartUnconfirmed) ||
            removable.Any(row => rows[row.Run.Id].OperatorStartedAt is not null) ||
            reassignments.Keys.Any(id => rows[id].OperatorStartedAt is not null))
            return false;

        var unused = removable.GroupBy(row => (row.Run.PlateVersionId, row.Run.AutoPlanMixCatalogItemId))
            .ToDictionary(group => group.Key, group => new Queue<PrintScheduleRunInput>(group
                .OrderBy(row => row.Run.PlannedStartAt).ThenBy(row => row.Run.Id)));
        var changed = new HashSet<Guid>();
        var now = DateTime.UtcNow;
        foreach (var print in prints)
            SavePrint(print, shift!.Start, allowReuse: true);
        foreach (var print in activePrints)
            SavePrint(print, activeShift!.Start, allowReuse: false);
        foreach (var (id, slot) in manual)
            Assign(rows[id], slot);
        foreach (var (id, slot) in reassignments)
            Assign(rows[id], slot);

        var deleted = unused.Values.SelectMany(queue => queue).Select(row => row.Run).ToList();
        db.PrintRuns.RemoveRange(deleted.Select(run => rows[run.Id]));
        if (changed.Count == 0 && deleted.Count == 0)
            return true;
        await db.SaveChangesAsync(ct);
        var snapshots = await db.PrintRuns.Where(run => changed.Contains(run.Id)).AsSplitQuery()
            .Select(PrintRunDto.Projection).ToListAsync(ct);
        var before = source.Inputs.ToDictionary(row => row.Run.Id, row => row.Run);
        await runLog.CompareAndSaveBatchToChangelog(snapshots.Select(run =>
            new ChangeLogChange<PrintRunDto>(before.GetValueOrDefault(run.Id), run))
            .Concat(deleted.Select(run => new ChangeLogChange<PrintRunDto>(run, null))), ct);
        return true;

        void SavePrint(PlannedPrint print, DateTime shiftStart, bool allowReuse)
        {
            PrintRun run;
            if (allowReuse && unused.TryGetValue((print.VersionId, print.MixCatalogItemId), out var queue) &&
                queue.TryDequeue(out var current))
                run = rows[current.Run.Id];
            else
            {
                run = new PrintRun
                {
                    Id = Guid.NewGuid(), WarehouseId = source.WarehouseId, PlateVersionId = print.VersionId,
                    AutoPlanMixCatalogItemId = print.MixCatalogItemId, CreatedAt = now.AddTicks(changed.Count * 10L),
                };
                db.PrintRuns.Add(run);
            }
            if (run.AutoPlanShiftStartAt != shiftStart)
            {
                run.AutoPlanShiftStartAt = shiftStart;
                changed.Add(run.Id);
            }
            if (print.MixCatalogItemId is not null && run.AutoPlanMixRevision != source.MixRevision)
            {
                run.AutoPlanMixRevision = source.MixRevision;
                changed.Add(run.Id);
            }
            Assign(run, print.Slot);
        }
        void Assign(PrintRun run, PrintScheduleSlot? slot)
        {
            var printerId = slot?.PrinterId ?? run.PrinterId;
            if (run.PlannedStartAt == slot?.StartAt && run.PlannedReleaseAt == slot?.ReleaseAt && run.PrinterId == printerId)
                return;
            run.PlannedStartAt = slot?.StartAt;
            run.PlannedReleaseAt = slot?.ReleaseAt;
            run.PrinterId = printerId;
            run.ScheduleUpdatedAt = now;
            changed.Add(run.Id);
        }
    }

    private static string AutoPlanInputsFingerprint(ScheduleSource source, PrintSchedulePeriod? shift) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Shift = shift, source.Demand.Today, source.Settings, source.Periods, source.LocalPrinters, source.External,
            source.MixRevision, Demands = source.Demand.Demands.OrderBy(row => row.Demand.Id),
            Releases = source.LatestReleases.OrderBy(row => row.Key),
            source.Outcomes,
        })));

    private static string AutoPlanFingerprint(ScheduleSource source, PrintSchedulePeriod? shift, string inputsFingerprint,
        IReadOnlyList<PrintSchedulePlacement> anchored, IReadOnlyList<PrintScheduleRunInput> manual,
        IReadOnlyList<PrintScheduleRunInput> existing, IReadOnlyDictionary<Guid, MixHistory> history,
        IReadOnlyList<PlannedPrint>? prints = null, IReadOnlyDictionary<Guid, PrintScheduleSlot?>? manualSlots = null)
    {
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Inputs = inputsFingerprint, CurrentShift = ActiveShift(source, shift), source.Mix,
            History = history.OrderBy(row => row.Key),
            MixRecipes = source.Mix.Where(row => row.Percent > 0)
                .Select(row => source.Demand.Recipes.GetValueOrDefault(row.CatalogItemId)),
            Incoming = source.Demand.Incoming.OrderBy(row => row.CatalogItemId).ThenBy(row => row.AvailableOn).ThenBy(row => row.Quantity),
            Stock = source.Demand.Stock.OrderBy(row => row.Key),
            Parts = source.Demand.FreeParts.OrderBy(row => row.PartId),
            Versions = source.Demand.Versions.OrderBy(row => row.Id),
            Anchored = anchored.OrderBy(row => row.Input.Run.Id).Select(row => new
            {
                row.Input.Run, StartAt = row.Slot?.StartAt,
                ReleaseAt = row.Slot?.ReleaseAt >= shift?.Start ? row.Slot?.ReleaseAt : null,
                ReadyOn = row.Slot?.AvailableAt is { } ready ? PrintSchedulePlanner.LocalDate(ready, source.Zone) : (DateOnly?)null,
            }),
            Manual = manual.OrderBy(row => row.Run.Id).Select(row => new
            {
                row.Run.Id, row.Run.PrinterId, row.Run.PlateVersionId, row.Run.GCodeFileId, row.Run.DurationMinutes,
                row.Run.ManualPriority, row.CompatiblePrinterIds, row.Run.CreatedAt,
                PlannedStartAt = manualSlots is null ? row.Run.PlannedStartAt : manualSlots.GetValueOrDefault(row.Run.Id)?.StartAt,
                PlannedReleaseAt = manualSlots is null ? row.PlannedReleaseAt : manualSlots.GetValueOrDefault(row.Run.Id)?.ReleaseAt,
            }),
            Existing = (prints is null
                ? existing.Select(row => (row.Run.PlateVersionId, row.Run.AutoPlanMixCatalogItemId,
                    row.Run.PrinterId, row.Run.PlannedStartAt, row.Run.AutoPlanShiftStartAt, row.PlannedReleaseAt))
                : prints.Select(row => ((Guid?)row.VersionId, row.MixCatalogItemId, row.Slot.PrinterId,
                    (DateTime?)row.Slot.StartAt, (DateTime?)shift?.Start, row.Slot.ReleaseAt)))
                .OrderBy(row => row.Item4).ThenBy(row => row.Item3).ThenBy(row => row.Item1).ThenBy(row => row.Item2)
                .Select(row => new { VersionId = row.Item1, MixId = row.Item2, PrinterId = row.Item3, Start = row.Item4,
                    Shift = row.Item5, Release = row.Item6 }),
        })));
    }
}
