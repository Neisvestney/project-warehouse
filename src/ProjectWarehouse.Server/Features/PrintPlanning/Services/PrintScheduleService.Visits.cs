using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed class PrintVisitSnapshotException(string message) : InvalidOperationException(message);

internal sealed partial class PrintScheduleService
{
    internal static PrintVisitProfile VisitProfile(PrintShiftProfile profile, int reserve) => profile switch
    {
        PrintShiftProfile.Light => new(reserve, 12, 15),
        PrintShiftProfile.Normal => new(reserve, 55, 4),
        PrintShiftProfile.Busy => new(reserve, 115, 2, 2),
        PrintShiftProfile.Rush => new(reserve, 115, 2, 4),
        _ => throw new ArgumentOutOfRangeException(nameof(profile))
    };

    internal static bool CanReplanVisit(PrintRunDto run) => run is
        { StartedAt: null, Outcome: null, OperatorStartedAt: null, RemoteStartPending: false,
            RemoteNeedsReview: false, RemoteStartUnconfirmed: false, RemotePrinterError: false,
            TracksPrinterTelemetry: false };

    internal static void ApplyConfirmedOutput(IReadOnlyList<WarehousePrintMixItem> mix,
        IReadOnlyDictionary<Guid, int> confirmed, Dictionary<Guid, decimal> carry)
    {
        var total = mix.Where(p => p.Percent > 0).Sum(p => (long)confirmed.GetValueOrDefault(p.CatalogItemId));
        foreach (var product in mix.Where(p => p.Percent > 0))
        {
            var id = product.CatalogItemId;
            carry[id] = carry.GetValueOrDefault(id) + total * (decimal)product.Percent / 100
                - confirmed.GetValueOrDefault(id);
        }
    }

    private async Task<(PrintVisitAssignments, IReadOnlyList<PrintAutoPlanMixOutput>)> PlanVisitsAsync(
        ScheduleSource source, PrintSchedulePeriod shift, IReadOnlyList<PrintSchedulePlacement> anchored,
        IReadOnlyList<PrintScheduleRunInput> manual, IReadOnlyList<PrintScheduleRunInput> queue,
        IReadOnlyDictionary<Guid, MixHistory> history, PrintVisitAssignments? earlier, CancellationToken ct,
        bool allowConflict = false)
    {
        var carry = history.ToDictionary(row => row.Key, row => row.Value.Carry);
        var confirmed = await LoadMixQuantitiesAsync(source, MixItemsWithRecipes(source), shift,
            currentRevisionOnly: false, ct);
        ApplyConfirmedOutput(source.Mix, confirmed, carry);
        var jobs = anchored.ToList();
        foreach (var row in manual)
        {
            var run = row.Run;
            var slot = row.CompatiblePrinterIds.Contains(run.PrinterId)
                ? new PrintScheduleSlot(run.PrinterId, shift.Start, shift.Start.AddMinutes(run.DurationMinutes),
                    null, null, PrintSlotReason.Manual) : null;
            jobs.Add(new(row, slot, false, []));
        }
        var date = PrintSchedulePlanner.LocalDate(shift.Start, source.Zone);
        var profile = source.ProfileOverrides.GetValueOrDefault(date,
            source.OpenProfiles.GetValueOrDefault(date, source.Settings.DefaultProfile));
        var snapshot = await LoadVisitSnapshotAsync(source, shift, jobs, carry,
            VisitProfile(profile, source.Settings.ReserveMinutes), ct,
            manual.Select(row => row.Run.Id).ToHashSet(), earlier, prioritizeDemands: true);
        var planner = new PrintVisitPlanner(snapshot.Input);
        var ids = queue.Select(row => row.Run.Id).ToHashSet();
        var pending = SavedVisits(source, shift)
            .Select(v => v with { Cycles = v.Cycles.Where(c => c.Job.RunId is { } id && ids.Contains(id)).ToArray() })
            .Where(v => v.Cycles.Count > 0)
            .OrderBy(v => v.NotifyAt).ToArray();
        var called = pending.Length > 0 && pending[0].NotifyAt <= source.AsOf;
        var plan = source.StartVisit && source.AsOf >= shift.Start && source.AsOf < shift.End
            ? StartVisit(source, planner, pending)
            : planner.Replan(pending, called, resetFuture: source.ReplanDate == date);
        PrintVisitForecast? conflicted = null;
        if (plan is null && called && allowConflict)
        {
            conflicted = pending[0];
            plan = planner.ReplanAroundConflict(pending);
        }
        if (plan is null)
            throw new PrintVisitSnapshotException("Cannot preserve the called group or clear occupied beds.");
        var retained = plan.Visits.SelectMany(v => v.Cycles).Select(c => c.Job.RunId).OfType<Guid>().ToHashSet();
        if (called && conflicted is null && allowConflict)
        {
            var missing = pending[0].Cycles.Where(c => c.Job.RunId is { } id && !retained.Contains(id) &&
                !snapshot.Input.Window.ReadyAt.ContainsKey(c.Job.PrinterId)).ToArray();
            if (missing.Length > 0)
                conflicted = pending[0] with { Cycles = missing };
        }
        if (conflicted is not null)
            retained.UnionWith(conflicted.Cycles.Select(cycle => cycle.Job.RunId).OfType<Guid>());
        var reusable = queue.Where(row => !retained.Contains(row.Run.Id))
            .GroupBy(row => (row.Run.PlateVersionId, row.Run.AutoPlanMixCatalogItemId))
            .ToDictionary(g => g.Key, g => new Queue<Guid>(g.OrderBy(row => row.Run.PlannedStartAt)
                .ThenBy(row => row.Run.Id).Select(row => row.Run.Id)));
        var assignments = PrintVisitAssignments.Create(snapshot, plan, snapshot.OpeningBeds ?? snapshot.Input.BedRunIds,
            job => reusable.TryGetValue((job.VersionId, job.MixCatalogItemId), out var pool) &&
                pool.TryDequeue(out var id) ? id : Guid.NewGuid());
        var window = snapshot.Input.Window;
        var labor = plan.LaborMinutes + snapshot.ManualVisits.Sum(v =>
            window.LaborMinutes(v.Cycles.Count + v.ExtraPickups.Count, (decimal)(v.ArrivalAt - v.NotifyAt).TotalMinutes)) +
            snapshot.ManualPickups.Sum(p => window.LaborMinutes(p.Printers.Count, window.WalkMinutes));
        assignments = assignments with
        {
            Profile = profile, WalkMinutes = window.WalkMinutes, ProfileOverride = source.ProfileOverrides.ContainsKey(date),
            ConflictedVisit = conflicted,
            Metrics = new(plan.RemovedKits, plan.ProjectedKits, labor, carry, snapshot.Input.Profile,
                planner.Shortfall(plan))
        };
        if (source.AsOf >= shift.Start)
            return (assignments, []);
        var mix = await ToMixAsync(source.Mix.Where(row => row.Percent > 0).ToArray(), ct);
        var output = mix.Items.Select(row =>
        {
            var id = row.CatalogItemId;
            var actual = history.GetValueOrDefault(id);
            var quantity = checked((int)Math.Max(0, plan.ProjectedKits.GetValueOrDefault(id) -
                planner.OpeningKits.GetValueOrDefault(id)));
            var recipe = source.Demand.Recipes.GetValueOrDefault(id);
            PrintMixLimit? limit = quantity > 0 ? null : recipe is not { Count: > 0 } ? PrintMixLimit.MissingRecipe :
                snapshot.Input.Versions.Any(v => v.Printers.Count > 0 &&
                    v.Output.Any(part => recipe.Any(p => p.PartId == part.PartId)))
                    ? PrintMixLimit.NoSlot : PrintMixLimit.NoCompatiblePlate;
            return new PrintAutoPlanMixOutput(id, row.CatalogItemName, row.Percent, quantity,
                actual?.Quantity, actual?.Carry ?? 0, limit);
        }).ToArray();
        return (assignments, output);
    }

    private static IEnumerable<PrintVisitForecast> SavedVisits(ScheduleSource source, PrintSchedulePeriod shift) =>
        source.Assignments.SelectMany(assignment => assignment.ConflictedVisit is { } conflict
                ? assignment.Visits.Prepend(conflict) : assignment.Visits)
            .Where(visit => visit.NotifyAt >= shift.Start && visit.NotifyAt < shift.End);

    internal async Task<PrintVisitSnapshot> LoadVisitSnapshotAsync(ScheduleSource source, PrintSchedulePeriod shift,
        IReadOnlyList<PrintSchedulePlacement> anchored, IReadOnlyDictionary<Guid, decimal> carry,
        PrintVisitProfile profile, CancellationToken ct, IReadOnlySet<Guid> manual,
        PrintVisitAssignments? earlier = null, bool prioritizeDemands = false)
    {
        var demand = source.Demand;
        var ids = demand.Versions.Select(v => v.Id)
            .Concat(anchored.Where(p => (p.IsPinned || manual.Contains(p.Input.Run.Id)) && p.Input.Run.StartedAt is null)
                .Select(p => p.Input.Run.PlateVersionId).OfType<Guid>()).Distinct().ToArray();
        var files = await db.PrintPlateVersions.Where(v => ids.Contains(v.Id))
            .Select(v => new { v.Id, v.Sha256, v.File.SizeBytes })
            .ToDictionaryAsync(v => v.Id, v => new PrintVisitFile(v.Sha256, v.SizeBytes), ct);
        var rawIds = anchored.Where(p => p.Input.Run is { PlateVersionId: null, GCodeFileId: not null, StartedAt: null }
            && (p.IsPinned || manual.Contains(p.Input.Run.Id))).Select(p => p.Input.Run.Id).ToArray();
        if (rawIds.Length > 0)
        {
            var raw = await db.PrintRuns.Where(r => rawIds.Contains(r.Id) && r.GCodeFileId != null)
                .Select(r => new { r.GCodeFileId, r.GCodeSha256, r.GCodeFile!.SizeBytes }).ToListAsync(ct);
            foreach (var file in raw.Where(f => f.SizeBytes > 0 && !string.IsNullOrWhiteSpace(f.GCodeSha256)))
                files.TryAdd(file.GCodeFileId!.Value, new(file.GCodeSha256!, file.SizeBytes));
        }
        foreach (var id in ids)
            if (!files.TryGetValue(id, out var file) || file.Bytes <= 0 || string.IsNullOrWhiteSpace(file.Sha256))
                throw new PrintVisitSnapshotException($"Missing file metadata for plate version {id}.");

        var printerIds = source.LocalPrinters.Select(printer => printer.Id).ToArray();
        var hashes = files.Values.Select(file => file.Sha256).Distinct().ToArray();
        var cachedFiles = await (from file in db.PrinterGCodeFiles
            join printer in db.PrintPrinters on file.PrinterId equals printer.Id
            where printerIds.Contains(printer.Id) && hashes.Contains(file.Sha256) &&
                printer.GatewayId != null && printer.SerialNumber == file.PrinterSerialNumber
            select new { file.PrinterId, file.Sha256 }).ToListAsync(ct);
        var window = VisitWindow(shift, source.AsOf, source.Settings, source.LocalPrinters, source.External,
            source.LatestReleases, options.Value.GCodeTransferBytesPerMinute) with
        {
            Breaks = ShiftBreaks(source.Periods, shift),
            GatewayByPrinter = source.GatewayQueue.GatewayByPrinter,
            GatewayTimes = source.GatewayQueue.FreeAt,
            CachedFiles = cachedFiles.Select(file => (file.PrinterId, file.Sha256)).ToArray(),
            OccupiedBeds = anchored.Where(p => p.Input.Run is { StartedAt: not null, BedReleasedAt: null } &&
                    earlier?.ExistingReleases.ContainsKey(p.Input.Run.Id) != true)
                .Select(p => p.Input.Run.PrinterId).ToHashSet()
        };
        var preparation = source.LocalPrinters.ToDictionary(p => p.Id,
            p => PrintCycleTiming.Preparation(p.PreparationMinutes, source.Settings));
        var stock = demand.FreeParts.GroupBy(p => p.PartId).ToDictionary(g => g.Key, g => g.Sum(p => p.Quantity));
        var input = new PrintVisitInput(window, preparation, files, demand.Versions, demand.Recipes, stock,
            source.Mix, carry, profile)
        {
            NextShiftStart = DailyShifts(source.Periods, source.Zone).Where(p => p.Start >= shift.End)
                .Min(p => (DateTime?)p.Start),
            DemandSource = demand,
            ShiftMixRuns = anchored.Select(p => p.Input.Run).Where(r => r.AutoPlanMixCatalogItemId.HasValue &&
                r.AutoPlanShiftStartAt >= shift.Start && r.AutoPlanShiftStartAt < shift.End).Select(r => r.Id).ToHashSet()
        };
        var commitments = anchored.Where(p => !manual.Contains(p.Input.Run.Id) &&
            earlier?.ExistingReleases.ContainsKey(p.Input.Run.Id) != true).ToArray();
        var snapshot = PrintVisitSnapshot.TryCreate(input, source.AsOf, commitments);
        if (snapshot is null)
        {
            var pins = anchored.Where(p => p.IsPinned).Select(p => p.Input.Run.Id);
            throw new PrintVisitSnapshotException($"Invalid or conflicting pinned reservations: {string.Join(", ", pins)}.");
        }
        if (earlier is not null)
            snapshot = snapshot.CarryForward(earlier, anchored, source.Zone);
        var queue = anchored.Where(p => manual.Contains(p.Input.Run.Id)).ToArray();
        var after = queue.Where(p => prioritizeDemands &&
            p.Input.Run.ManualPriority == Domain.PrintRunManualPriority.AfterDemands).ToArray();
        var unavailable = source.LocalPrinters.Where(p => !p.IsAvailable).Select(p => p.Id).ToHashSet();
        var pickups = commitments.Select(p => p.Input.Run).Where(r =>
                unavailable.Contains(r.PrinterId) && r.StartedAt.HasValue && r.BedReleasedAt is null &&
                r.Outcome == Domain.PrintRunOutcome.Completed && r.EndedAt <= window.OperatorFreeAt &&
                !r.RemoteNeedsReview && !r.RemoteStartUnconfirmed && !r.RemotePrinterError)
            .ToDictionary(r => r.PrinterId);
        var extra = pickups.Keys.Order().ToArray();
        snapshot = ScheduleWithPickups(snapshot, queue.Except(after).ToArray());
        if (after.Length > 0)
            snapshot = ScheduleWithPickups(snapshot.ReserveDemands(source.Zone), after);
        return snapshot with
        {
            BlockedPrinterIds = snapshot.BlockedPrinterIds.Concat(source.LocalPrinters
                .Where(p => !window.ReadyAt.ContainsKey(p.Id)).Select(p => p.Id)).ToHashSet()
        };

        PrintVisitSnapshot ScheduleWithPickups(PrintVisitSnapshot current, PrintSchedulePlacement[] rows)
        {
            if (extra.Length == 0 || rows.Length == 0 || current.ManualVisits.Any(v => v.ExtraPickups.Count > 0))
                return current.ScheduleManual(rows, source.Zone);
            var original = current.Input.Window;
            var reduced = original with { OccupiedBeds = original.OccupiedBeds.Except(extra).ToArray() };
            var trial = current with { Input = current.Input with { Window = reduced } };
            var grouped = trial.ScheduleManual(rows, source.Zone, extra);
            if (grouped.ManualVisits.FirstOrDefault(v => v.ExtraPickups.Count > 0) is not { } visit)
                return current.ScheduleManual(rows, source.Zone);
            var beds = (grouped.OpeningBeds ?? grouped.Input.BedRunIds).ToDictionary();
            var lots = grouped.Input.ExpectedParts.ToList();
            var handled = original.HandledAt(visit.ServiceEnd);
            var day = PrintSchedulePlanner.LocalDate(handled, source.Zone);
            foreach (var run in pickups.Values)
            {
                beds.Add(run.PrinterId, run.Id);
                if (run.InspectedAt is null)
                    foreach (var part in run.ExpectedOutputs)
                        lots.Add(new(part.PartId, part.Quantity, day, run.Id, handled));
            }
            return grouped with { OpeningBeds = beds, Input = grouped.Input with { ExpectedParts = lots } };
        }
    }

    internal static PrintVisitWindow VisitWindow(PrintSchedulePeriod shift, DateTime asOf,
        WarehousePrintSettings settings, IReadOnlyList<PrintSchedulePrinter> printers,
        IReadOnlyList<PrintScheduleOccupancy> external, IReadOnlyDictionary<Guid, DateTime> releases,
        long gcodeTransferBytesPerMinute)
    {
        var start = asOf > shift.Start ? asOf : shift.Start;
        var occupied = external.Select(row => row.PrinterId).ToHashSet();
        var ready = printers.Where(p => p.IsAvailable && !occupied.Contains(p.Id)).ToDictionary(p => p.Id, p =>
        {
            var afterPause = releases.GetValueOrDefault(p.Id).AddMinutes(settings.BetweenRunsMinutes);
            return afterPause > shift.Start ? afterPause : shift.Start;
        });
        return new(shift, settings.WalkMinutes, settings.RemovalMinutes, gcodeTransferBytesPerMinute, start, start, ready, [])
        {
            BetweenRunsMinutes = settings.BetweenRunsMinutes, OperatorCount = settings.OperatorCount,
            AllowUnattendedPrinting = settings.AllowUnattendedPrinting,
            BedReleaseReadyAt = ready.Where(row => releases.ContainsKey(row.Key)).ToDictionary()
        };
    }
}
