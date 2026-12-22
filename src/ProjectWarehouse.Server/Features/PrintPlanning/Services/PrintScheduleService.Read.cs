using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    private const int HistoryDays = 7;

    public async Task<AppProblemDetails?> CheckStartDuringReplanAsync(Guid warehouseId, CancellationToken ct)
    {
        var status = autoPlanState.Read(warehouseId).Status;
        if (!status.HasError && !status.IsRunning &&
            await LoadAsync(warehouseId, Minute(DateTime.UtcNow), ct) is { } source)
            status = AutoPlanStatus(source);
        return status is { IsRunning: true } or { IsPending: true }
            ? AppProblems.Conflict(ErrorCode.PrintScheduleReplanning, "Wait for the print schedule to update.")
            : null;
    }

    internal async Task<ScheduleSource?> LoadAsync(Guid warehouseId, DateTime asOf, CancellationToken ct,
        IReadOnlyCollection<Guid>? lockedPrinters = null, bool forForecast = false, bool includeMix = false,
        bool loadAssignments = true)
    {
        var warehouse = await db.Warehouses.Where(row => row.Id == warehouseId)
            .Select(row => new { row.TimeZoneId, row.PrintSettings, row.PrintMix, row.PrintMixRevision }).SingleOrDefaultAsync(ct);
        if (warehouse is null)
            return null;

        var zone = WarehouseWorkSchedule.ResolveTimeZone(warehouse.TimeZoneId);
        var today = PrintSchedulePlanner.LocalDate(asOf, zone);
        var startsAt = PrintSchedulePlanner.ToUtc(today, TimeSpan.Zero, zone);
        var daysCount = HorizonDays;
        if (forForecast)
        {
            var lastDue = await db.PrintDemands.Where(row => row.WarehouseId == warehouseId && row.ClosedAt == null)
                .MaxAsync(row => (DateOnly?)row.DueDate, ct);
            if (lastDue is { } due)
                daysCount = Math.Clamp(due.DayNumber - today.DayNumber + 2, HorizonDays, ForecastHorizonDays);
        }
        var endsAt = PrintSchedulePlanner.ToUtc(today.AddDays(daysCount), TimeSpan.Zero, zone);
        var settings = warehouse.PrintSettings ?? WarehousePrintSettings.Default(options.Value.AllowUnattendedPrinting);
        var (configured, periods, warehousePeriods) = await LoadPeriodsAsync(warehouseId, today, daysCount, endsAt, settings, ct);

        var devices = await db.PrintPrinters.Where(printer => printer.WarehouseId == warehouseId)
            .OrderBy(printer => printer.Name).ThenBy(printer => printer.Id)
            .Select(printer => new
            {
                Printer = new PrintSchedulePrinter(printer.Id, printer.Name, printer.Type, printer.IsActive,
                    printer.PreparationMinutes),
                printer.GatewayId, printer.ObservedConnection, printer.ObservedActivity, printer.StatusObservedAt,
                printer.ReadyUntil
            })
            .ToListAsync(ct);
        var printers = devices.Select(d => d.Printer).ToList();
        var connected = devices.Select(d => d.GatewayId).OfType<Guid>().Distinct()
            .ToDictionary(id => id, id => sessions?.Find(warehouseId, id)?.ReadStatus().ConnectedAt);
        var remotePrinters = devices.Where(d => d.Printer.IsActive && d.GatewayId is { } gateway &&
                AllowsRemoteStart(d.ObservedConnection, d.ObservedActivity, d.StatusObservedAt, connected[gateway]))
            .Select(d => d.Printer.Id).ToHashSet();
        var localPrinterIds = printers.Select(printer => printer.Id).ToList();
        var runs = db.PrintRuns.Where(run => run.WarehouseId == warehouseId &&
            ((run.StartedAt == null && run.Outcome == null) ||
             (run.StartedAt != null && (run.BedReleasedAt == null || run.InspectedAt == null ||
                 run.BedReleasedAt >= startsAt))));
        var snapshots = await runs.AsSplitQuery().OrderBy(run => run.Id).Select(PrintRunDto.Projection).ToListAsync(ct);
        var updates = await runs.Where(run => run.ScheduleUpdatedAt != null || run.PlannedReleaseAt != null)
            .ToDictionaryAsync(run => run.Id, run => new { run.ScheduleUpdatedAt, run.PlannedReleaseAt }, ct);
        var versionIds = snapshots.Select(run => run.PlateVersionId).OfType<Guid>().Distinct().ToList();
        var versions = await db.PrintPlateVersions.Where(version => versionIds.Contains(version.Id)).AsSplitQuery()
            .Select(version => new
            {
                version.Id, version.AnyPrinter,
                Compatible = version.CompatiblePrinters.Select(link => link.PrinterId).ToList(),
            }).ToDictionaryAsync(version => version.Id, ct);
        var external = await db.PrintRuns.Where(run => run.WarehouseId != warehouseId &&
                localPrinterIds.Contains(run.PrinterId) && run.StartedAt != null && run.BedReleasedAt == null)
            .OrderBy(run => run.PrinterId)
            .Select(run => new PrintScheduleOccupancy(run.PrinterId, run.StartedAt!.Value, run.EndedAt,
                run.DurationMinutes, run.ObservedPrintingAt,
                run.RemoteFileName != null, run.RemoteStartUnconfirmed || run.RemoteNeedsReview) { RunId = run.Id })
            .ToListAsync(ct);
        var latestReleases = await db.PrintRuns.Where(run => localPrinterIds.Contains(run.PrinterId) &&
                run.BedReleasedAt != null)
            .GroupBy(run => run.PrinterId)
            .Select(group => new { PrinterId = group.Key, At = group.Max(run => run.BedReleasedAt!.Value) })
            .OrderBy(release => release.PrinterId)
            .ToDictionaryAsync(group => group.PrinterId, group => group.At, ct);
        var outcomes = await db.PrintRuns.Where(run => run.WarehouseId == warehouseId && run.Outcome != null &&
                (run.EndedAt >= startsAt || run.BedReleasedAt >= startsAt || run.InspectedAt >= startsAt))
            .OrderBy(run => run.Id)
            .Select(run => new PrintScheduleOutcome(run.Id, run.Outcome!.Value, run.EndedAt, run.InspectedAt))
            .ToListAsync(ct);
        var pauseThreshold = asOf.AddMinutes(-settings.BetweenRunsMinutes);
        var recentReleases = latestReleases.Where(release => release.Value > pauseThreshold).ToDictionary();
        var mix = includeMix ? warehouse.PrintMix ?? [] : [];
        var usablePrinters = printers.Where(printer => printer.IsAvailable &&
            (lockedPrinters is null || lockedPrinters.Contains(printer.Id))).Select(printer => printer.Id).ToArray();
        var demand = await demandService.LoadScheduleSourceAsync(warehouseId, usablePrinters, asOf, zone, settings,
            recentReleases, ct, mix);
        var estimated = demand.Calculate();
        var demandById = estimated.Demands.ToDictionary(row => row.Demand.Id, row => row.Demand);
        var priority = estimated.RunAllocations.GroupBy(allocation => allocation.RunId)
            .ToDictionary(group => group.Key, group => group.Select(link => demandById[link.DemandId])
                .OrderByDescending(row => row.Priority).ThenBy(row => row.DueDate).First());
        // Schedule time is rounded down to a minute and may precede the latest observation.
        var observedThrough = DateTime.UtcNow;
        var inputs = snapshots.Select(run =>
        {
            if (run.StartedAt is not null && run.Outcome is null && run.TracksPrinterTelemetry)
            {
                var progress = PrintProgressForecast.Read(run.Id, run.RemoteFileName, observedThrough, run.DurationMinutes);
                run = run with
                {
                    IsPrinterActive = progress.Active,
                    IsPrinterPaused = progress.Paused,
                    EstimatedPrintEndAt = progress.EstimatedEndAt,
                };
            }
            var compatible = printers.Where(printer => printer.IsAvailable &&
                    (run.PlateVersionId is { } id && versions.TryGetValue(id, out var version)
                        ? version.AnyPrinter || version.Compatible.Contains(printer.Id)
                        : printer.Id == run.PrinterId))
                .Select(printer => printer.Id).Order().ToList();
            var demandForRun = priority.GetValueOrDefault(run.Id);
            var schedule = updates.GetValueOrDefault(run.Id);
            return new PrintScheduleRunInput(run, compatible, demandForRun?.Priority ?? PrintDemandPriority.Normal,
                demandForRun?.DueDate, schedule?.ScheduleUpdatedAt, run.ObservedPrintingAt, schedule?.PlannedReleaseAt);
        }).ToList();

        var source = new ScheduleSource(warehouseId, zone, startsAt, endsAt, asOf, configured, periods, warehousePeriods, printers, inputs,
            external, demand, settings, latestReleases, outcomes, mix, warehouse.PrintMixRevision, warehouse.PrintMix is not null)
        {
            RemotePrinters = remotePrinters, RemoteStartAsOf = observedThrough
        };
        if (!loadAssignments)
            return source;

        var next = NextShift(source);
        var active = ActiveShift(source, next);
        var approved = active is null ? [] : await db.PrintPrinters.Where(p => p.WarehouseId == warehouseId &&
                p.IsActive && p.ReadyUntil == active.End && p.ReadyUntil > observedThrough &&
                p.ObservedConnection == PrinterConnectionStatus.Online && p.ObservedActivity == "ready" &&
                p.StatusObservedAt >= observedThrough.AddMinutes(-2))
            .Select(p => p.Id).ToArrayAsync(ct);
        source = source with
        {
            ArmedPrinters = devices.Where(d => active is not null && d.Printer.IsActive && d.ReadyUntil == active.End)
                .Select(d => d.Printer.Id).ToHashSet(),
            ApprovedPrinters = approved.Where(remotePrinters.Contains).ToHashSet(),
            GatewayQueue = await PrintGatewayQueue.LoadAsync(db, warehouseId, asOf,
                options.Value.GCodeTransferBytesPerMinute, ct),
            TransferRate = options.Value.GCodeTransferBytesPerMinute,
        };
        var shifts = new[] { ActiveShift(source, next), next }.OfType<PrintSchedulePeriod>()
            .ToDictionary(period => PrintSchedulePlanner.LocalDate(period.Start, zone));
        if (shifts.Count == 0)
            return source;
        var dates = shifts.Keys.ToArray();
        var plans = await db.PrintShifts.Where(s => s.WarehouseId == warehouseId && dates.Contains(s.Date) &&
                s.CurrentPlanJson != null)
            .OrderBy(s => s.Date).Select(s => new { s.Date, s.CurrentPlanJson, s.Revision, s.Profile }).ToListAsync(ct);
        var assignments = new List<PrintVisitAssignments>();
        var overrides = new Dictionary<DateOnly, PrintShiftProfile>();
        foreach (var plan in plans)
        {
            var snapshot = JsonSerializer.Deserialize<ScheduleSnapshot>(plan.CurrentPlanJson!);
            if (snapshot?.Assignments is { } saved && snapshot.Period == shifts[plan.Date])
            {
                assignments.Add(saved);
                if (saved.ProfileOverride)
                    overrides[plan.Date] = saved.Profile;
            }
        }
        return source with
        {
            Assignments = assignments,
            ProfileOverrides = overrides,
            PlanVersions = plans.ToDictionary(p => p.Date, p => p.Revision),
            OpenProfiles = plans.Where(p => p.Revision > 0 && p.Profile.HasValue)
                .ToDictionary(p => p.Date, p => p.Profile!.Value)
        };
    }

    private sealed record ScheduleSnapshot(PrintSchedulePeriod? Period, PrintVisitAssignments? Assignments);

    private async Task<(bool Configured, IReadOnlyList<PrintSchedulePeriod> Periods,
        IReadOnlyList<PrintSchedulePeriod> WarehousePeriods)> LoadPeriodsAsync(
        Guid warehouseId, DateOnly startDate, int count, DateTime endsAt, WarehousePrintSettings settings,
        CancellationToken ct)
    {
        var firstDate = startDate.AddDays(-1);
        var days = await warehouseSchedule.GetDaysAsync(warehouseId, firstDate, count + 2, ct);
        if (days is null)
            return (false, [], []);
        var periods = new List<PrintSchedulePeriod>();
        for (var index = 0; index < days.Count; index++)
        {
            var date = firstDate.AddDays(index);
            var day = days[index];
            foreach (var period in day.Periods)
            {
                var start = PrintSchedulePlanner.ToUtc(date, period.Start, day.TimeZone);
                var end = PrintSchedulePlanner.ToUtc(date, period.End, day.TimeZone, isEnd: true);
                if (end <= start)
                    continue;
                if (periods.LastOrDefault() is { } previous && previous.End >= start &&
                    PrintSchedulePlanner.LocalDate(previous.Start, day.TimeZone) == date)
                    periods[^1] = previous with { End = previous.End > end ? previous.End : end };
                else
                    periods.Add(new(start, end));
            }
        }
        var zone = days[0].TimeZone;
        var windows = ServiceWindows(periods, zone, settings, endsAt);
        var until = startDate.AddDays(count);
        var saved = await db.PrintShifts.Where(s => s.WarehouseId == warehouseId && s.Date >= firstDate &&
                s.Date < until && s.CurrentPlanJson != null)
            .Select(s => new { s.Date, s.Revision, s.CurrentPlanJson }).ToArrayAsync(ct);
        foreach (var row in saved)
        {
            var snapshot = JsonSerializer.Deserialize<WindowSnapshot>(row.CurrentPlanJson!);
            if (snapshot?.Period is { } period && PrintSchedulePlanner.LocalDate(period.Start, zone) == row.Date &&
                period.End <= PrintSchedulePlanner.ToUtc(row.Date.AddDays(1), TimeSpan.Zero, zone) &&
                (row.Revision > 0 || snapshot.Assignments?.ProfileOverride == true))
                ReplaceDay(windows, row.Date, zone, period, snapshot.Breaks ?? []);
        }
        return (days[0].IsConfigured || windows.Count > 0, windows, periods);
    }

    internal static List<PrintSchedulePeriod> ServiceWindows(IReadOnlyList<PrintSchedulePeriod> periods,
        TimeZoneInfo zone, WarehousePrintSettings settings, DateTime endsAt)
    {
        var windows = new List<PrintSchedulePeriod>();
        foreach (var day in periods.GroupBy(period => PrintSchedulePlanner.LocalDate(period.Start, zone)))
        {
            var start = day.First().Start.AddMinutes(settings.ShiftStartOffsetMinutes);
            var end = day.Last().End.AddMinutes(-settings.ShiftEndOffsetMinutes);
            if (end > endsAt)
                end = endsAt;
            foreach (var period in day)
            {
                var from = period.Start > start ? period.Start : start;
                var to = period.End < end ? period.End : end;
                if (from < to)
                    windows.Add(new(from, to));
            }
        }
        return windows;
    }

    internal static bool AllowsRemoteStart(PrinterConnectionStatus? connection, string? activity,
        DateTime? observedAt, DateTime? connectedAt) =>
        connection == PrinterConnectionStatus.Online && activity != "error" && observedAt >= connectedAt;

    private async Task<PrintScheduleBoard> BoardAsync(
        ScheduleSource source, SchedulePlan plan, ClaimsPrincipal user, CancellationToken ct)
    {
        var firstDate = PrintSchedulePlanner.LocalDate(source.AsOf, source.Zone).AddDays(-HistoryDays);
        var days = Enumerable.Range(0, HistoryDays + HorizonDays + 1)
            .Select(index => PrintSchedulePlanner.ToUtc(firstDate.AddDays(index), TimeSpan.Zero, source.Zone)).ToList();
        var (configured, periods, _) = await LoadPeriodsAsync(source.WarehouseId, firstDate, HistoryDays + HorizonDays,
            source.EndsAt, source.Settings, ct);
        var history = await db.PrintRuns.Where(run => run.WarehouseId == source.WarehouseId &&
                run.StartedAt != null && run.InspectedAt != null &&
                run.BedReleasedAt > days[0] && run.BedReleasedAt < source.StartsAt)
            .AsSplitQuery().Select(PrintRunDto.Projection).ToListAsync(ct);
        var historyInputs = history.Select(run => new PrintScheduleRunInput(run, [], PrintDemandPriority.Normal,
            null, null, run.ObservedPrintingAt)).ToList();
        var runs = plan.Runs.Concat(source.Planner().Build(historyInputs, [], propose: false)
                .Select(row => new PrintScheduleRun(row.Input.Run, row.Slot, row.IsPinned, [], row.Issues, [])))
            .DistinctBy(row => row.Run.Id).OrderBy(row => row.Slot?.StartAt ?? DateTime.MaxValue)
            .ThenBy(row => row.Run.Id).ToList();
        var rows = source.LocalPrinters.Concat(runs.Select(row => row.Run)
                .Where(run => source.LocalPrinters.All(printer => printer.Id != run.PrinterId))
                .DistinctBy(run => run.PrinterId)
                .Select(run => new PrintSchedulePrinter(run.PrinterId, run.PrinterName, run.PrinterType, false)))
            .ToList();
        var tasks = await TasksAsync(source, plan, user, ct);
        var board = new PrintScheduleBoard(source.Zone.IanaId(), days[0], source.EndsAt, source.AsOf, configured,
            source.Settings.AllowUnattendedPrinting, days, periods, rows, runs, plan.Demands, tasks,
            source.Settings)
        {
            RemotePrinters = source.RemotePrinters,
            AutoPlan = AutoPlanStatus(source),
        };
        board = await WithVisitsAsync(board, source, plan, ct);
        var manualOnly = board.Runs.Where(r => r.Run.CanStartRemotely &&
                !source.RemotePrinters.Contains(r.Run.PrinterId)).Select(r => r.Run.Id).ToHashSet();
        return board with
        {
            Runs = board.Runs.Select(r => manualOnly.Contains(r.Run.Id)
                ? r with { Run = r.Run with { CanStartRemotely = false } } : r).ToArray(),
            Tasks = board.Tasks.Select(t => t.CanGroupStart && manualOnly.Contains(t.Id)
                ? t with { CanGroupStart = false } : t).ToArray()
        };
    }

    private PrintAutoPlanStatus AutoPlanStatus(ScheduleSource source)
    {
        var entry = autoPlanState.Read(source.WarehouseId);
        var hasPlanningInputs = source.HasMix || source.LocalPrinters.Count != 0 || source.Demand.Demands.Count != 0 ||
            source.Inputs.Any(row => row.Run is { AutoPlanShiftStartAt: not null, StartedAt: null, Outcome: null });
        return entry.Status with
        {
            HasError = entry.Status.HasError || source.Assignments.Any(plan => plan.ConflictedVisit is not null),
            IsPending = hasPlanningInputs && !entry.Status.IsRunning && !entry.Status.HasError &&
                entry.InputsFingerprint != AutoPlanInputsFingerprint(source, NextShift(source)),
            Mix = entry.MixRevision == source.MixRevision ? entry.Status.Mix : [],
        };
    }

    internal sealed record PrintScheduleOutcome(Guid Id, PrintRunOutcome Outcome, DateTime? EndedAt, DateTime? InspectedAt);

    internal sealed record ScheduleSource(
        Guid WarehouseId, TimeZoneInfo Zone, DateTime StartsAt, DateTime EndsAt, DateTime AsOf, bool Configured,
        IReadOnlyList<PrintSchedulePeriod> Periods, IReadOnlyList<PrintSchedulePeriod> WarehousePeriods,
        IReadOnlyList<PrintSchedulePrinter> LocalPrinters,
        IReadOnlyList<PrintScheduleRunInput> Inputs, IReadOnlyList<PrintScheduleOccupancy> External,
        PrintDemandService.ScheduleSource Demand, WarehousePrintSettings Settings,
        IReadOnlyDictionary<Guid, DateTime> LatestReleases, IReadOnlyList<PrintScheduleOutcome> Outcomes,
        WarehousePrintMixItem[] Mix, Guid? MixRevision, bool HasMix)
    {
        internal bool StartVisit { get; init; }
        internal DateOnly? ReplanDate { get; init; }
        internal IReadOnlySet<Guid> ArmedPrinters { get; init; } = new HashSet<Guid>();
        internal IReadOnlySet<Guid> RemotePrinters { get; init; } = new HashSet<Guid>();
        internal IReadOnlySet<Guid> ApprovedPrinters { get; init; } = new HashSet<Guid>();
        internal PrintGatewayQueue GatewayQueue { get; init; } = PrintGatewayQueue.Empty;
        internal long TransferRate { get; init; } = 12_000_000;
        internal DateTime? RemoteStartAsOf { get; init; }

        internal IReadOnlySet<Guid> AutomaticStarts(SchedulePlan plan) =>
            plan.Placements.Where(row => row.Automatic || row.Input.Run.AutomaticallyQueued)
                .Select(row => row.Input.Run.Id).ToHashSet();
        internal IReadOnlyList<PrintSchedulePeriod>? SelectedBreaks { get; init; }
        internal IReadOnlyList<PrintVisitAssignments> Assignments { get; init; } = [];
        internal IReadOnlyDictionary<DateOnly, int> PlanVersions { get; init; } = new Dictionary<DateOnly, int>();
        internal IReadOnlyDictionary<DateOnly, PrintShiftProfile> ProfileOverrides { get; init; } =
            new Dictionary<DateOnly, PrintShiftProfile>();
        internal IReadOnlyDictionary<DateOnly, PrintShiftProfile> OpenProfiles { get; init; } =
            new Dictionary<DateOnly, PrintShiftProfile>();

        internal PrintSchedulePlanner Planner() => new(Periods, Zone, AsOf, EndsAt, Settings,
            LocalPrinters.Where(printer => printer.PreparationMinutes.HasValue)
                .ToDictionary(printer => printer.Id, printer => printer.PreparationMinutes!.Value))
        {
            ApprovedPrinters = ApprovedPrinters, GatewayQueue = GatewayQueue, TransferRate = TransferRate,
            ActiveEnd = ActiveShift(this, NextShift(this))?.End, RemoteStartAsOf = RemoteStartAsOf ?? AsOf,
        };

        internal SchedulePlan Build(bool propose, MovePrintScheduleRunRequest? move = null)
        {
            var placements = Planner().Build(Inputs, External, propose, move, LatestReleases, snapshots: Assignments);
            var readyByRun = placements.Where(row => row.Slot?.AvailableAt is not null)
                .ToDictionary(row => row.Input.Run.Id, row => row.Slot!.AvailableAt!.Value);
            foreach (var part in Demand.EstimatedParts.Where(part => part.IsUnconfirmed))
                readyByRun.Remove(part.RunId!.Value);
            var coverage = Demand.Calculate(readyByRun);
            var demands = coverage.Demands.Select(row => new PrintScheduleDemand(row.Demand, row.RemainingQuantity,
                row.LateAssignedQuantity, coverage.AssignedAvailability.TryGetValue(row.Demand.Id, out var ready)
                    ? ready : null, row.UnscheduledAssignedQuantity)).ToList();
            var demandById = demands.ToDictionary(row => row.Demand.Id);
            var runAllocations = coverage.RunAllocations.ToLookup(allocation => allocation.RunId);
            var display = placements.Select(row =>
            {
                var run = row.Input.Run;
                var partNames = run.ExpectedOutputs.ToDictionary(part => part.PartId, part => part.PartName);
                var allocations = runAllocations[run.Id].Select(link =>
                {
                    var demand = demandById[link.DemandId].Demand;
                    return new PrintScheduleAllocation(demand.Id, demand.CatalogItemName, demand.Priority, demand.DueDate,
                        link.PartId, partNames[link.PartId], link.Quantity,
                        readyByRun.TryGetValue(run.Id, out var ready) &&
                        PrintSchedulePlanner.LocalDate(ready, Zone) > demand.DueDate);
                }).ToList();
                return new PrintScheduleRun(run, row.Slot, row.IsPinned, row.Input.CompatiblePrinterIds, row.Issues,
                    allocations);
            }).ToList();
            return new SchedulePlan(placements, demands, display, readyByRun, coverage);
        }
    }

    internal sealed record SchedulePlan(
        IReadOnlyList<PrintSchedulePlacement> Placements, IReadOnlyList<PrintScheduleDemand> Demands,
        IReadOnlyList<PrintScheduleRun> Runs, IReadOnlyDictionary<Guid, DateTime> Availability,
        PrintDemandCalculation Coverage);
}
