using System.Text.Json;
using System.Text.Json.Nodes;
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

    private DateTime AutoPlanNow() => (autoPlanTime ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    internal Task<PrintAutoPlanState.Entry?> UpdateAutoPlanAsync(
        Guid warehouseId, PrintAutoPlanState.Entry previous, CancellationToken ct) =>
        CalculateAutoPlanAsync(warehouseId, previous, null, ct);

    private async Task<PrintAutoPlanState.Entry?> CalculateAutoPlanAsync(Guid warehouseId,
        PrintAutoPlanState.Entry previous, ProfileChange? change, CancellationToken ct)
    {
        var approvals = change is null ? autoPlanState.ReadApprovals(warehouseId) : [];
        var consumeApprovals = false;
        var logDiagnostics = logger?.IsEnabled(LogLevel.Information) == true && (change is null || change.Token is not null);
        AutoPlanRunChanges? runChanges = null;
        var result = await db.Database.ExecuteInTransactionAsync<PrintAutoPlanState.Entry?>("print.autoplan", async () =>
        {
            consumeApprovals = false;
            runChanges = null;
            await locks.LockKeyAsync("print.autoplan", warehouseId.ToString(), ct);
            var pending = await db.PrintRuns.Where(run => run.WarehouseId == warehouseId &&
                    (run.StartedAt == null && run.Outcome == null || run.StartedAt != null && run.BedReleasedAt == null))
                .Select(run => new { run.Id, run.PrinterId, run.StartedAt }).ToListAsync(ct);
            var pendingIds = pending.Where(run => run.StartedAt == null).Select(run => run.Id).ToHashSet();
            var printerIds = await db.PrintPrinters.Where(printer => printer.WarehouseId == warehouseId)
                .Select(printer => printer.Id).ToListAsync(ct);
            var lockedPrinterIds = printerIds.Concat(pending.Select(run => run.PrinterId)).ToHashSet();
            await locks.LockManyAsync<PrintRun>(pending.Select(run => run.Id).ToHashSet(), ct);
            await locks.LockManyAsync<Printer>(lockedPrinterIds, ct);
            await locks.LockAsync<Warehouse>(warehouseId, ct);

            var source = await LoadAsync(warehouseId, Minute(AutoPlanNow()), ct, printerIds, includeMix: true);
            if (source is null || !pendingIds.SetEquals(source.Inputs.Where(row =>
                    row.Run is { StartedAt: null, Outcome: null }).Select(row => row.Run.Id)) ||
                !pending.Where(run => run.StartedAt != null).Select(run => run.Id).ToHashSet().SetEquals(
                    source.Inputs.Where(row => row.Run is { StartedAt: not null, BedReleasedAt: null }).Select(row => row.Run.Id)) ||
                source.Inputs.Any(row => pendingIds.Contains(row.Run.Id) && !lockedPrinterIds.Contains(row.Run.PrinterId)) ||
                !printerIds.ToHashSet().SetEquals(source.LocalPrinters.Select(printer => printer.Id)))
                return null;

            var shift = NextShift(source);
            var activeShift = ActiveShift(source, shift);
            if (change is not null)
            {
                var target = new[] { activeShift, shift }.OfType<PrintSchedulePeriod>()
                    .FirstOrDefault(p => PrintSchedulePlanner.LocalDate(p.Start, source.Zone) == change.Date);
                if (target is null || target == activeShift && source.PlanVersions.GetValueOrDefault(change.Date) == 0)
                    return null;
                change.PreviousJson = await db.PrintShifts.Where(s => s.WarehouseId == warehouseId && s.Date == change.Date)
                    .Select(s => s.CurrentPlanJson).SingleOrDefaultAsync(ct);
                var configured = ConfigureShift(source, change, target, target == activeShift);
                if (configured is null)
                {
                    change.Invalid = true;
                    return null;
                }
                source = configured;
                shift = NextShift(source);
                activeShift = ActiveShift(source, shift);
                change.OpeningEarly = target.Start > source.AsOf && activeShift?.Start == source.AsOf &&
                    PrintSchedulePlanner.LocalDate(activeShift.Start, source.Zone) == change.Date;
                if (change.OpeningEarly && change.PreviousJson is null)
                    return null;
            }
            var (futureQueue, manual, excluded) = MovableQueue(source, shift);
            var activeQueue = source.Inputs.Where(row => !excluded.Contains(row.Run.Id) &&
                row.Run.AutoPlanShiftStartAt <= source.AsOf && !row.Run.IsSchedulePinned && CanReplanVisit(row.Run))
                .ToArray();
            var removable = futureQueue.Concat(activeQueue).ToArray();
            if (change?.OpeningEarly == true)
            {
                var opening = futureQueue.Where(row => row.Run.AutoPlanShiftStartAt is { } at &&
                    PrintSchedulePlanner.LocalDate(at, source.Zone) == change.Date).ToArray();
                activeQueue = [.. activeQueue, .. opening];
                futureQueue = futureQueue.Except(opening).ToArray();
            }
            excluded.UnionWith(activeQueue.Select(row => row.Run.Id));
            var anchored = source.Planner().Build(source.Inputs.Where(row => !excluded.Contains(row.Run.Id)).ToList(),
                source.External, propose: false, latestReleases: source.LatestReleases, snapshots: source.Assignments);
            var history = shift is null ? new Dictionary<Guid, MixHistory>() : await LoadMixHistoryAsync(source, shift, ct);
            var inputs = SerializeAutoPlanInputs(source, shift);
            var inputsFingerprint = AutoPlanHash(inputs);
            var signatureData = SerializeAutoPlan(source, shift, inputsFingerprint, anchored, manual, removable, history,
                conflictRetry: source.Assignments.Any(plan => plan.ConflictedVisit is not null));
            var signature = AutoPlanHash(signatureData);
            var unchanged = previous.Fingerprint == signature && !previous.Status.HasError;
            var (resumedVisit, readinessReplan) = activeShift is not null && (!unchanged || approvals.Length > 0)
                ? ObserveVisitAction(source, activeShift, activeQueue, approvals, previous.ResumedVisitNotifyAt)
                : (previous.ResumedVisitNotifyAt, false);
            if (change is null && unchanged && !readinessReplan)
            {
                consumeApprovals = true;
                return resumedVisit == previous.ResumedVisitNotifyAt ? null :
                    previous with { ResumedVisitNotifyAt = resumedVisit };
            }

            if (shift is null && (futureQueue.Length > 0 || activeShift is null))
            {
                consumeApprovals = activeShift is null;
                return null;
            }
            if (logDiagnostics)
            {
                runChanges = new(AutoPlanTrigger(previous, change, readinessReplan));
                var sections = AutoPlanInputSections(inputs, signatureData);
                var changedInputs = previous.InputSections is { } baseline
                    ? sections.Where(section => baseline.GetValueOrDefault(section.Key) != section.Value)
                        .Select(section => section.Key).ToArray()
                    : [];
                logger?.LogInformation(
                    "Recalculating print auto-plan {AutoPlanCalculationId} for warehouse {WarehouseId} at {AsOf} from {Trigger} with changed inputs {@ChangedInputs}, active shift {ActiveShiftStartAt}, upcoming shift {UpcomingShiftStartAt}",
                    runChanges.CalculationId, warehouseId, source.AsOf, runChanges.Trigger, changedInputs,
                    activeShift?.Start, shift?.Start);
            }
            if (change is null)
                autoPlanState.Update(warehouseId, previous with { Status = previous.Status with { IsRunning = true } });
            PrintVisitAssignments? active = null;
            if (activeShift is not null)
            {
                var activeHistory = await LoadMixHistoryAsync(source, activeShift, ct);
                (active, _) = await PlanVisitsAsync(source, activeShift, anchored, [], activeQueue, activeHistory, null, ct,
                    allowConflict: change is null);
            }

            IReadOnlyList<PrintAutoPlanMixOutput> output = [];
            PrintVisitAssignments? upcoming = null;
            if (shift is not null)
            {
                var queue = activeShift is null ? removable : futureQueue;
                (upcoming, output) = await PlanVisitsAsync(source, shift, anchored, manual, queue, history, active, ct);
                if (active is not null)
                    active = active.WithReleases(upcoming.ExistingReleases, ShiftBreaks(source.Periods, shift));
            }

            if (change is not null)
            {
                var isActive = activeShift is not null && PrintSchedulePlanner.LocalDate(activeShift.Start, source.Zone) == change.Date;
                var period = isActive ? activeShift! : shift!;
                var proposed = isActive ? active! : upcoming!;
                var token = ProfileToken(source, signature, change, proposed);
                if (change.Token is null)
                {
                    var json = JsonSerializer.Serialize(new { Period = period, proposed.Profile, Assignments = proposed,
                        Breaks = ShiftBreaks(source.Periods, period), source.Mix });
                    var preview = ReadShiftPlan(json, source.AsOf)!;
                    var current = ReadShiftPlan(change.PreviousJson, source.AsOf);
                    var names = await db.CatalogItems.Where(item => source.Demand.Recipes.Keys.ToArray().Contains(item.Id))
                        .ToDictionaryAsync(item => item.Id, item => item.FullName, ct);
                    PrintShiftQuantity Named(PrintShiftQuantity row) => row with
                        { CatalogItemName = names.GetValueOrDefault(row.CatalogItemId) };
                    PrintShiftPlanSummary WithNames(PrintShiftPlanSummary plan) => plan with
                    {
                        RemovedKits = plan.RemovedKits.Select(Named).ToArray(),
                        ProjectedKits = plan.ProjectedKits.Select(Named).ToArray()
                    };
                    change.Preview = new(token, WithNames(preview), source.Settings.ReserveMinutes,
                        current is null ? null : WithNames(current));
                    return null;
                }
                if (token != change.Token)
                    return null;
            }
            var prints = upcoming?.Prints.Values.ToArray() ?? [];
            var activePrints = active?.Prints.Values.ToArray() ?? [];
            var manualSlots = upcoming?.ManualSlots ?? new Dictionary<Guid, PrintScheduleSlot?>();
            if (!await LockActiveVersionsAsync([.. activePrints, .. prints], ct) ||
                (shift is not null && AutoPlanNow() >= shift.Start) ||
                (activeShift is not null && AutoPlanNow() >= activeShift.End) ||
                !await SaveAutoPlanAsync(source, shift, removable, upcoming, activeShift, active, runChanges, ct))
            {
                if (change is null)
                    autoPlanState.Update(warehouseId, previous);
                return null;
            }
            if (activeShift is not null)
                await SaveShiftSnapshotAsync(source, activeShift, active!, ct, change);
            if (shift is not null)
                await SaveShiftSnapshotAsync(source, shift, upcoming!, ct, change);
            await db.SaveChangesAsync(ct);
            var conflictIds = active?.ConflictedVisit?.Cycles.Select(cycle => cycle.Job.RunId).OfType<Guid>().ToHashSet();
            var held = conflictIds is null ? [] : removable.Where(row => conflictIds.Contains(row.Run.Id)).ToArray();
            var updated = SerializeAutoPlan(source, shift, inputsFingerprint, anchored, manual, held, history,
                prints: prints, manualSlots: manualSlots, activePrints: activePrints, conflictRetry: conflictIds is not null);
            consumeApprovals = true;
            return new(AutoPlanHash(updated), new(shift?.Start, shift?.End, AutoPlanNow(), false, false, output),
                source.MixRevision, inputsFingerprint, resumedVisit, logDiagnostics ? AutoPlanInputSections(inputs, updated) : null);
        }, ct);
        if (consumeApprovals)
            autoPlanState.ConsumeApprovals(warehouseId, approvals);
        if (result is not null && runChanges is not null)
            LogAutoPlanChanges(warehouseId, runChanges);
        return result;
    }

    private static (DateTime? ResumedVisit, bool Replan) ObserveVisitAction(ScheduleSource source,
        PrintSchedulePeriod shift, IReadOnlyList<PrintScheduleRunInput> queue,
        IReadOnlyList<KeyValuePair<Guid, DateTime>> approvals, DateTime? previous)
    {
        var pendingIds = queue.Select(row => row.Run.Id).ToHashSet();
        var first = SavedVisits(source, shift)
            .Where(visit => visit.Cycles.Any(cycle => cycle.Job.RunId is { } id && pendingIds.Contains(id)))
            .MinBy(visit => visit.NotifyAt);
        if (first is null || first.NotifyAt > source.AsOf || first.NotifyAt == previous)
            return (previous, false);

        var starts = first.Cycles.Select(cycle => cycle.Job.RunId).OfType<Guid>().ToHashSet();
        var removals = source.Assignments.SelectMany(assignment => assignment.Rounds)
            .Where(round => !round.Completed && round.PlannedAt == first.NotifyAt && round.Starts.Any(starts.Contains))
            .SelectMany(round => round.Removals).ToHashSet();
        if (source.Inputs.Any(row => starts.Contains(row.Run.Id) && row.Run.StartedAt >= first.NotifyAt ||
                removals.Contains(row.Run.Id) && row.Run.BedReleasedAt >= first.NotifyAt))
            return (first.NotifyAt, false);

        var printers = first.Cycles.Where(cycle => cycle.Job.RunId is { } id && pendingIds.Contains(id))
            .Select(cycle => cycle.Job.PrinterId).ToHashSet();
        var firstApproval = approvals.Where(approval => approval.Value >= first.NotifyAt &&
                printers.Contains(approval.Key) && source.ArmedPrinters.Contains(approval.Key))
            .Min(approval => (DateTime?)Minute(approval.Value));
        return firstApproval is null ? (previous, false) :
            (first.NotifyAt, firstApproval > Minute(first.ArrivalAt) && first.ArrivalAt < source.AsOf);
    }

    private async Task SaveShiftSnapshotAsync(ScheduleSource source, PrintSchedulePeriod period,
        PrintVisitAssignments assignments, CancellationToken ct, ProfileChange? change = null)
    {
        var date = PrintSchedulePlanner.LocalDate(period.Start, source.Zone);
        var shift = await db.PrintShifts.SingleOrDefaultAsync(s =>
            s.WarehouseId == source.WarehouseId && s.Date == date, ct);
        var upcoming = source.AsOf < period.Start;
        if (upcoming && shift is { Revision: > 0 })
            return;
        var runs = await db.PrintRuns.AsNoTracking().Where(run => run.WarehouseId == source.WarehouseId &&
                (run.AutoPlanShiftStartAt >= period.Start && run.AutoPlanShiftStartAt < period.End ||
                 run.PlannedStartAt >= period.Start && run.PlannedStartAt < period.End ||
                 run.StartedAt < period.End && (run.BedReleasedAt == null || run.BedReleasedAt > period.Start)))
            .OrderBy(run => run.Id).Select(run => new
            {
                run.Id, run.PrinterId, run.PlateVersionId, run.AutoPlanMixCatalogItemId, run.IsSchedulePinned,
                run.PlannedStartAt, run.PlannedReleaseAt, run.DurationMinutes, run.StartedAt, run.BedReleasedAt
            }).ToArrayAsync(ct);
        var profile = assignments.Profile;
        var previousPlan = shift?.CurrentPlanJson is { } previousJson
            ? JsonSerializer.Deserialize<ScheduleSnapshot>(previousJson)?.Assignments : null;
        var knownRuns = source.Inputs.Select(row => row.Run).ToDictionary(run => run.Id);
        assignments = assignments with
        {
            Rounds = AnchorRounds(assignments, previousPlan?.Rounds ?? [], knownRuns, source.AsOf,
                change?.Date != date ? null : change.Replan ? "Перепланирование смены" :
                    change.StartVisit ? "Досрочное начало обхода" : "Изменены настройки смены"),
            MissedRemovals = MissedRemovals(previousPlan, knownRuns, source.AsOf),
            SkippedRemovals = previousPlan?.SkippedRemovals
                .Where(id => knownRuns.GetValueOrDefault(id) is { BedReleasedAt: null }).ToArray() ?? []
        };
        var breaks = ShiftBreaks(source.Periods, period);
        var dayBreaks = change?.Date == date && !change.Replan ? source.SelectedBreaks :
            shift?.CurrentPlanJson is { } saved && (shift.Revision > 0 || assignments.ProfileOverride)
                ? JsonSerializer.Deserialize<WindowSnapshot>(saved)?.DayBreaks : null;
        var json = JsonSerializer.Serialize(new
        {
            Schema = 2, Period = period, Breaks = breaks, DayBreaks = dayBreaks ?? breaks, Zone = source.Zone.Id,
            Assignments = assignments,
            Profile = profile, source.Settings, source.Mix, source.MixRevision,
            Printers = source.LocalPrinters.OrderBy(p => p.Id),
            Demands = source.Demand.Demands.OrderBy(d => d.Demand.Id), source.Demand.Stock,
            Parts = source.Demand.FreeParts.OrderBy(p => p.PartId), Runs = runs
        });
        var now = AutoPlanNow();
        if (upcoming && now >= period.Start)
            throw new InvalidOperationException("The shift opened while saving the preliminary schedule.");
        if (shift is null)
        {
            shift = new(source.WarehouseId, date);
            db.PrintShifts.Add(shift);
        }
        if (upcoming)
        {
            var previous = shift.Profile;
            if (shift.TrySavePreliminary(period.Start, profile, json, now) && change?.Date == date)
            {
                var last = await db.PrintShiftRevisions.Where(r => r.ShiftId == shift.Id)
                    .MinAsync(r => (int?)r.Number, ct) ?? 0;
                shift.RecordPreliminaryChange(last - 1, previous, change.AuthorId, change.Reason);
            }
            return;
        }
        if (shift.Revision == 0 && change?.Date == date && change.OpeningEarly)
            shift.TryCaptureInitialPlan(shift.Profile!.Value, change.PreviousJson!, now);
        if (shift.Revision == 0)
        {
            if (source.AsOf == period.Start)
                shift.TryCaptureInitialPlan(profile, json, now);
            else
                shift.TryRecover(period.Start, profile, json, now);
        }
        else if (!JsonNode.DeepEquals(JsonNode.Parse(shift.CurrentPlanJson!), JsonNode.Parse(json)))
            shift.TryRevise(shift.Revision, profile, json, change?.Date != date ? "Recalculate" : change.Reason,
                now, change?.Date == date ? change.AuthorId : null);
    }

    internal static PrintSchedulePeriod? NextShift(ScheduleSource source) =>
        NextShift(source.Periods, source.AsOf, source.EndsAt, source.Zone);

    internal static PrintSchedulePeriod? NextShift(IReadOnlyList<PrintSchedulePeriod> periods, DateTime asOf,
        DateTime endsAt, TimeZoneInfo zone)
    {
        var upcoming = DailyShifts(periods, zone).FirstOrDefault(period => period.Start > asOf);
        if (upcoming is not null)
            return upcoming;
        if (!periods.Any(period => period.Start <= asOf && period.End == endsAt))
            return null;

        var tomorrow = PrintSchedulePlanner.LocalDate(asOf, zone).AddDays(1);
        return new(PrintSchedulePlanner.ToUtc(tomorrow, TimeSpan.Zero, zone),
            PrintSchedulePlanner.ToUtc(tomorrow.AddDays(1), TimeSpan.Zero, zone));
    }

    internal static IEnumerable<PrintSchedulePeriod> DailyShifts(IReadOnlyList<PrintSchedulePeriod> periods,
        TimeZoneInfo zone) => periods.GroupBy(period => PrintSchedulePlanner.LocalDate(period.Start, zone))
        .Select(day => new PrintSchedulePeriod(day.First().Start, day.Last().End));

    internal static PrintSchedulePeriod[] ShiftBreaks(IReadOnlyList<PrintSchedulePeriod> periods,
        PrintSchedulePeriod shift) => periods.Zip(periods.Skip(1), (left, right) =>
            new PrintSchedulePeriod(left.End, right.Start)).Where(gap =>
                gap.Start > shift.Start && gap.End < shift.End && gap.Start < gap.End).ToArray();

    internal static (PrintScheduleRunInput[] Removable, PrintScheduleRunInput[] Manual, HashSet<Guid> Excluded)
        MovableQueue(ScheduleSource source, PrintSchedulePeriod? shift)
    {
        var removable = source.Inputs.Where(row => CanReplace(row.Run, source.AsOf) && CanReplanVisit(row.Run)).ToArray();
        var active = ActiveShift(source, shift);
        var manual = source.Inputs.Where(row => IsMovableManual(row.Run, active, shift)).ToArray();
        return (removable, manual, removable.Concat(manual).Select(row => row.Run.Id).ToHashSet());
    }

    internal static bool CanReplace(PrintRunDto run, DateTime asOf) =>
        run.AutoPlanShiftStartAt > asOf && run is
            { StartedAt: null, Outcome: null, OperatorStartedAt: null, IsSchedulePinned: false,
                RemoteStartPending: false, RemoteNeedsReview: false, RemoteStartUnconfirmed: false };

    private static bool IsMovableManual(PrintRunDto run, PrintSchedulePeriod? active, PrintSchedulePeriod? shift) =>
        !run.IsSchedulePinned && run.AutoPlanShiftStartAt is null && CanReplanVisit(run) &&
        (active is null || run.PlannedStartAt is null || run.PlannedStartAt < active.Start ||
            run.PlannedStartAt >= shift?.Start);

    private async Task<PrintDemandCalculation> AddDemandForecastAsync(
        ScheduleSource source, SchedulePlan current, PrintDemandCalculation calculation, CancellationToken ct)
    {
        if (calculation.Demands.Count == 0)
            return calculation;
        var projected = current.Coverage;
        var bounded = false;
        if (NextShift(source) is { } next && projected.Demands.Any(row => row.ShortfallByDue > 0))
        {
            try
            {
                var snapshot = await LoadVisitSnapshotAsync(source, next, [], new Dictionary<Guid, decimal>(),
                    VisitProfile(source.Settings.DefaultProfile, source.Settings.ReserveMinutes), ct, new HashSet<Guid>());
                var shifts = DailyShifts(source.Periods, source.Zone).Where(period => period.Start > next.Start)
                    .Prepend(next);
                (projected, bounded) = ForecastVisits(snapshot.Input with { Mix = [] }, current.Placements,
                    shifts, source.Periods, current.Availability, ct);
            }
            catch (PrintVisitSnapshotException)
            {
                bounded = true;
            }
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

    internal async Task<Dictionary<Guid, MixHistory>> LoadMixHistoryAsync(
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

    internal static WarehousePrintMixItem[] MixItemsWithRecipes(ScheduleSource source) =>
        source.Mix.Where(row => row.Percent > 0 &&
            source.Demand.Recipes.GetValueOrDefault(row.CatalogItemId) is { Count: > 0 }).ToArray();

    internal async Task<Dictionary<Guid, int>> LoadMixQuantitiesAsync(ScheduleSource source,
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
        var previouslyFinished = PrintVisitMix.CountKits(recipe, earlier);
        var parts = recipe.ToDictionary(part => part.PartId, part =>
        {
            var today = current.GetValueOrDefault(part.PartId);
            var unmatched = earlier.GetValueOrDefault(part.PartId) - (long)previouslyFinished * part.Quantity;
            // Same-product assembly can consume the carried parts before the next replan.
            var remaining = Math.Max(0, stock.GetValueOrDefault(part.PartId) + assembled.GetValueOrDefault(part.PartId) - today);
            return today + Math.Min(unmatched, remaining);
        });
        return PrintVisitMix.CountKits(recipe, parts);
    }

    internal sealed record MixHistory(int Quantity, decimal Carry);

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
        IReadOnlyList<PrintScheduleRunInput> removable, PrintVisitAssignments? upcoming,
        PrintSchedulePeriod? activeShift, PrintVisitAssignments? active,
        AutoPlanRunChanges? runChanges, CancellationToken ct)
    {
        var manual = upcoming?.ManualSlots ?? new Dictionary<Guid, PrintScheduleSlot?>();
        var ids = removable.Select(row => row.Run.Id).Concat(manual.Keys).ToArray();
        var rows = await db.PrintRuns.Where(run => ids.Contains(run.Id)).ToDictionaryAsync(run => run.Id, ct);
        if (rows.Count != ids.Length || rows.Values.Any(run => run.StartedAt != null || run.Outcome != null ||
                run.IsSchedulePinned || run.RemoteStartPending || run.RemoteNeedsReview || run.RemoteStartUnconfirmed ||
                run.OperatorStartedAt != null))
            return false;

        var changed = new HashSet<Guid>();
        var now = AutoPlanNow();
        var unused = removable.Select(row => row.Run.Id).ToHashSet();
        var releases = new Dictionary<Guid, DateTime>();
        foreach (var (plan, period) in new[] { (active, activeShift), (upcoming, shift) })
        {
            if (plan is null)
                continue;
            foreach (var (id, print) in plan.Prints)
                SavePrint(id, print, period!.Start);
            if (plan.ConflictedVisit is { } conflict)
                unused.ExceptWith(conflict.Cycles.Select(cycle => cycle.Job.RunId).OfType<Guid>());
            foreach (var (id, release) in plan.ExistingReleases)
                if (active?.Prints.ContainsKey(id) != true)
                    releases.Add(id, release);
        }
        foreach (var (id, slot) in manual)
            Assign(rows[id], slot);
        var occupiedIds = releases.Keys.ToArray();
        var occupied = await db.PrintRuns.Where(run => occupiedIds.Contains(run.Id) &&
            run.WarehouseId == source.WarehouseId && run.StartedAt != null && run.BedReleasedAt == null).ToListAsync(ct);
        if (occupied.Count != releases.Count)
            throw new PrintVisitSnapshotException("Bed occupancy changed during planning.");
        foreach (var run in occupied)
        {
            if (run.PlannedReleaseAt == releases[run.Id])
                continue;
            run.PlannedReleaseAt = releases[run.Id];
            run.ScheduleUpdatedAt = now;
            changed.Add(run.Id);
        }

        var deleted = removable.Where(row => unused.Contains(row.Run.Id)).Select(row => row.Run).ToList();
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
        runChanges?.Capture(before, snapshots, deleted, now);
        return true;

        void SavePrint(Guid id, PlannedPrint print, DateTime shiftStart)
        {
            PrintRun run;
            if (unused.Remove(id))
            {
                run = rows[id];
                if (run.PlateVersionId != print.VersionId || run.AutoPlanMixCatalogItemId != print.MixCatalogItemId)
                    throw new PrintVisitSnapshotException("Reused run does not match the visit.");
            }
            else
            {
                run = new PrintRun
                {
                    Id = id, WarehouseId = source.WarehouseId, PlateVersionId = print.VersionId,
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
        AutoPlanHash(SerializeAutoPlanInputs(source, shift));

    private static byte[] SerializeAutoPlanInputs(ScheduleSource source, PrintSchedulePeriod? shift) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            Shift = shift, source.Demand.Today, source.Settings, source.Periods, source.LocalPrinters, source.External,
            source.MixRevision, Demands = source.Demand.Demands.OrderBy(row => row.Demand.Id),
            Releases = source.LatestReleases.OrderBy(row => row.Key),
            source.Outcomes,
        });

    private static byte[] SerializeAutoPlan(ScheduleSource source, PrintSchedulePeriod? shift, string inputsFingerprint,
        IReadOnlyList<PrintSchedulePlacement> anchored, IReadOnlyList<PrintScheduleRunInput> manual,
        IReadOnlyList<PrintScheduleRunInput> existing, IReadOnlyDictionary<Guid, MixHistory> history,
        IReadOnlyList<PlannedPrint>? prints = null, IReadOnlyDictionary<Guid, PrintScheduleSlot?>? manualSlots = null,
        IReadOnlyList<PlannedPrint>? activePrints = null, bool conflictRetry = false)
    {
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            Inputs = inputsFingerprint, CurrentShift = ActiveShift(source, shift), source.Mix,
            RetryMinute = conflictRetry ? (DateTime?)source.AsOf : null,
            History = history.OrderBy(row => row.Key),
            MixRecipes = source.Mix.Where(row => row.Percent > 0)
                .Select(row => source.Demand.Recipes.GetValueOrDefault(row.CatalogItemId)),
            Incoming = source.Demand.Incoming.OrderBy(row => row.CatalogItemId).ThenBy(row => row.AvailableOn).ThenBy(row => row.Quantity),
            Stock = source.Demand.Stock.OrderBy(row => row.Key),
            Parts = source.Demand.FreeParts.OrderBy(row => row.PartId),
            Versions = source.Demand.Versions.OrderBy(row => row.Id),
            Anchored = anchored.OrderBy(row => row.Input.Run.Id).Select(row => new
            {
                Run = row.Input.Run.RemoteStartUnconfirmed ? row.Input.Run with
                {
                    RemoteStartPending = false, RemoteUploadPending = false,
                    StartedAt = row.Input.Run.OperatorStartedAt ?? row.Input.Run.StartedAt,
                } : row.Input.Run,
                row.Input.CompatiblePrinterIds,
                row.Input.Run.IsPrinterPaused,
                UnknownRelease = row.HasUnknownLiveRelease,
                row.HasRemoteStartForecast,
                EndBucket = (row.HasRemoteStartForecast ? row.Slot?.PrintEndAt : row.Input.Run.EstimatedPrintEndAt)
                    ?.Ticks / TimeSpan.TicksPerMinute / 5,
                FixedRelease = row.Input.Run.StartedAt is null ? row.Input.PlannedReleaseAt : null,
                Overdue = row.Input.Run.StartedAt is null
                    ? row.Input.Run.PlannedStartAt < source.AsOf
                    : !row.Input.Run.RemoteStartUnconfirmed && row.Input.Run.Outcome is null &&
                        row.Slot?.PrintEndAt <= source.AsOf,
            }),
            Manual = manual.OrderBy(row => row.Run.Id).Select(row => new
            {
                row.Run.Id, row.Run.PrinterId, row.Run.PlateVersionId, row.Run.GCodeFileId, row.Run.DurationMinutes,
                row.Run.ManualPriority, row.CompatiblePrinterIds, row.Run.CreatedAt,
                PlannedStartAt = manualSlots is null ? row.Run.PlannedStartAt : manualSlots.GetValueOrDefault(row.Run.Id)?.StartAt,
                PlannedReleaseAt = manualSlots is null ? row.PlannedReleaseAt : manualSlots.GetValueOrDefault(row.Run.Id)?.ReleaseAt,
            }),
            Existing = existing.Select(row => (row.Run.PlateVersionId, row.Run.AutoPlanMixCatalogItemId,
                    row.Run.PrinterId, row.Run.PlannedStartAt, row.Run.AutoPlanShiftStartAt, row.PlannedReleaseAt))
                .Concat((prints ?? []).Select(row => ((Guid?)row.VersionId, row.MixCatalogItemId, row.Slot.PrinterId,
                    (DateTime?)row.Slot.StartAt, shift?.Start, row.Slot.ReleaseAt)))
                .Concat((activePrints ?? []).Select(row => ((Guid?)row.VersionId, row.MixCatalogItemId,
                        row.Slot.PrinterId, (DateTime?)row.Slot.StartAt, ActiveShift(source, shift)?.Start, row.Slot.ReleaseAt)))
                .OrderBy(row => row.Item4).ThenBy(row => row.Item3).ThenBy(row => row.Item1).ThenBy(row => row.Item2)
                .Select(row => new { VersionId = row.Item1, MixId = row.Item2, PrinterId = row.Item3, Start = row.Item4,
                    Shift = row.Item5, Release = row.Item6 }),
        });
    }
}
