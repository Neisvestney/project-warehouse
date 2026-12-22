using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintScheduleRunInput(
    PrintRunDto Run, IReadOnlyList<Guid> CompatiblePrinterIds, PrintDemandPriority Priority, DateOnly? DueDate,
    DateTime? ScheduleUpdatedAt, DateTime? ObservedPrintingAt = null, DateTime? PlannedReleaseAt = null);

internal sealed record PrintScheduleOccupancy(
    Guid PrinterId, DateTime StartedAt, DateTime? EndedAt, int DurationMinutes,
    DateTime? ObservedPrintingAt, bool TracksPrinterTelemetry, bool IsUnconfirmed)
{
    internal Guid? RunId { get; init; }
}

internal sealed record PrintSchedulePlacement(
    PrintScheduleRunInput Input, PrintScheduleSlot? Slot, bool IsPinned, IReadOnlyList<PrintScheduleIssue> Issues)
{
    internal bool HasUnknownLiveRelease { get; init; }
    internal bool HasRemoteStartForecast { get; init; }
    internal bool Automatic { get; init; }
    internal string? NoSlotReason { get; init; }
    internal Guid? BlockingRunId { get; init; }
}

internal sealed class PrintSchedulePlanner(
    IReadOnlyList<PrintSchedulePeriod> work, TimeZoneInfo zone, DateTime now, DateTime horizon,
    WarehousePrintSettings settings, IReadOnlyDictionary<Guid, int> preparationOverrides)
{
    private const int GroupWithinMinutes = 45;
    internal IReadOnlySet<Guid> ApprovedPrinters { get; init; } = new HashSet<Guid>();
    internal PrintGatewayQueue GatewayQueue { get; init; } = PrintGatewayQueue.Empty;
    internal long TransferRate { get; init; }
    internal DateTime? ActiveEnd { get; init; }
    internal DateTime RemoteStartAsOf { get; init; } = now;

    internal IReadOnlyList<PrintSchedulePlacement> Build(
        IReadOnlyList<PrintScheduleRunInput> inputs, IReadOnlyList<PrintScheduleOccupancy> external,
        bool propose, MovePrintScheduleRunRequest? move = null,
        IReadOnlyDictionary<Guid, DateTime>? latestReleases = null,
        PrintVisitAssignments? assignments = null, IReadOnlyList<PrintVisitAssignments>? snapshots = null)
    {
        var placements = new Dictionary<Guid, PrintSchedulePlacement>();
        var savedPlans = !propose && move is null ? snapshots ?? (assignments is null ? [] : [assignments]) : [];
        var conflicted = savedPlans.SelectMany(plan => plan.ConflictedVisit?.Cycles ?? [])
            .Select(cycle => cycle.Job.RunId).OfType<Guid>().ToHashSet();
        var groupReleases = savedPlans.SelectMany(plan => plan.ExistingReleases)
            .Select(pair => (pair.Key, pair.Value)).ToHashSet();
        var calendar = new BookingCalendar(this);
        var reservations = new Dictionary<PrintSchedulePeriod, (Guid? RunId, string Reason)>(ReferenceEqualityComparer.Instance);
        var overduePins = new List<PrintSchedulePlacement>();
        var overdueReservations = new HashSet<PrintSchedulePeriod>(ReferenceEqualityComparer.Instance);
        var upcomingPins = inputs.Where(input => input.Run is
                { StartedAt: null, Outcome: null, IsSchedulePinned: true } && input.Run.PlannedStartAt >= now &&
                input.Run.Id != move?.RunId)
            .GroupBy(input => input.Run.PrinterId)
            .ToDictionary(group => group.Key, group => group.Min(row => row.Run.PlannedStartAt!.Value));

        if (latestReleases is not null)
            foreach (var (printerId, releasedAt) in latestReleases)
                if (WithPause(releasedAt) > now)
                    calendar.ReserveReleasedBed(printerId, releasedAt);

        foreach (var other in external.OrderBy(row => row.EndedAt ?? row.StartedAt.AddMinutes(row.DurationMinutes))
                     .ThenBy(row => row.PrinterId))
            reservations[calendar.ReserveExternal(other)] = (other.RunId,
                other.IsUnconfirmed ? "ExternalUnconfirmedStart" : "ExternalBedOccupied");

        foreach (var input in inputs.Where(input => input.Run.StartedAt.HasValue)
                     .OrderBy(row => row.Run.EndedAt ?? row.Run.StartedAt!.Value.AddMinutes(row.Run.DurationMinutes))
                     .ThenBy(row => row.Run.PrinterId).ThenBy(row => row.Run.Id))
        {
            var run = input.Run;
            var start = run.StartedAt!.Value;
            var awaitingRemoteStart = run.RemoteStartPending || run.RemoteStartUnconfirmed;
            var remoteStartForecast = run.Outcome is null && run.EndedAt is null && run.BedReleasedAt is null &&
                run.RemoteStartError is null && !run.RemoteNeedsReview && !run.RemotePrinterError &&
                (run.RemoteStartPending ||
                    run.RemoteStartUnconfirmed && RemoteStartAsOf - start < FlashForgeRunService.DispatchGrace);
            var unconfirmed = run.RemoteNeedsReview || awaitingRemoteStart && !remoteStartForecast;
            var printStart = PrintCycleTiming.PrintingStartsAt(start,
                PreparationMinutes(run.PrinterId),
                run.TracksPrinterTelemetry && run.Outcome is null && !awaitingRemoteStart &&
                !run.RemoteNeedsReview, input.ObservedPrintingAt, now);
            if (run.RemoteStartPending && remoteStartForecast)
                printStart = GatewayQueue.PreparedAt.GetValueOrDefault(run.Id, Later(start, now))
                    .AddMinutes(PreparationMinutes(run.PrinterId));
            var live = run.IsPrinterActive && run.Outcome is null && run.EndedAt is null;
            var end = run.EndedAt ?? (live ? run.EstimatedPrintEndAt : null) ?? printStart.AddMinutes(run.DurationMinutes);
            var unknownRelease = live && run.BedReleasedAt is null && (run.IsPrinterPaused || end <= now);
            var preferredRelease = run.Outcome is null or PrintRunOutcome.Completed &&
                input.PlannedReleaseAt is { } saved &&
                (input.DueDate is null || WorkEnd(saved, PrintCycleTiming.HandlingMinutes) is { } ready &&
                    LocalDate(ready, zone) <= input.DueDate) &&
                (!upcomingPins.TryGetValue(run.PrinterId, out var nextPin) || WithPause(saved) <= nextPin)
                    ? saved : (DateTime?)null;
            var grouped = preferredRelease is { } timeAtBed && timeAtBed >= Later(end, now) &&
                (!live && !remoteStartForecast || timeAtBed.AddMinutes(-settings.RemovalMinutes) >= end) &&
                groupReleases.Contains((run.Id, timeAtBed));
            var release = unconfirmed || unknownRelease ? null : run.BedReleasedAt ??
                (grouped ? preferredRelease : calendar.FindRemoval(Later(end, now), preferredRelease));
            var availability = release is { } time && !awaitingRemoteStart &&
                (run.Outcome is null or PrintRunOutcome.Completed)
                ? WorkEnd(Later(time, now), PrintCycleTiming.HandlingMinutes)
                : null;
            var reason = run.Outcome is null ? PrintSlotReason.InProgress : PrintSlotReason.AwaitingRemoval;
            placements.Add(run.Id, new(input, new(run.PrinterId, start, end, release, availability, reason,
                    run.EndedAt is { } actualEnd && actualEnd < printStart ? null : printStart),
                run.IsSchedulePinned, [])
            {
                HasUnknownLiveRelease = unknownRelease, HasRemoteStartForecast = remoteStartForecast
            });
            if (run.BedReleasedAt is null)
                reservations[calendar.Reserve(placements[run.Id].Slot!)] = (run.Id,
                    unconfirmed ? "UnconfirmedStart" : unknownRelease ? "UnknownLiveRelease" : "BedOccupied");
        }

        var pending = inputs.Where(input => input.Run.StartedAt is null && input.Run.Outcome is null).ToList();
        if (!propose && move is null && ApprovedPrinters.Count > 0 && ActiveEnd is { } shiftEnd &&
            work.FirstOrDefault(period => period.Start <= now && now < period.End) is { } period)
        {
            var free = GatewayQueue.FreeAt.ToDictionary();
            var heads = pending.Where(row => ApprovedPrinters.Contains(row.Run.PrinterId) &&
                    row.Run.PlannedStartAt.HasValue)
                .OrderBy(row => row.Run.PlannedStartAt).ThenBy(row => row.Run.Id)
                .DistinctBy(row => row.Run.PrinterId).ToArray();
            var batch = heads.Where(row => GatewayQueue.TransferBytes.ContainsKey(row.Run.Id) &&
                    GatewayQueue.GatewayByPrinter.ContainsKey(row.Run.PrinterId))
                .Select((row, i) => new PrintGatewayQueue.Transfer(row.Run.Id,
                    GatewayQueue.GatewayByPrinter[row.Run.PrinterId], GatewayQueue.TransferBytes[row.Run.Id],
                    now.AddTicks(i), null));
            var order = PrintGatewayQueue.Forecast(batch, now, TransferRate).PreparedAt;
            foreach (var row in heads.OrderBy(row => order.GetValueOrDefault(row.Run.Id)))
            {
                var run = row.Run;
                var printer = run.PrinterId;
                if (!run.CanStartRemotely || run.RemoteNeedsReview || run.RemoteStartPending ||
                    run.RemoteStartUnconfirmed || run.RemotePrinterError || run.AutoPlanShiftStartAt > now ||
                    run.PlannedStartAt >= shiftEnd || run.IsSchedulePinned && run.PlannedStartAt > now ||
                    conflicted.Contains(run.Id) || !row.CompatiblePrinterIds.Contains(printer) ||
                    !GatewayQueue.GatewayByPrinter.TryGetValue(printer, out var gateway) ||
                    !GatewayQueue.TransferBytes.TryGetValue(run.Id, out var bytes) ||
                    Overlap(calendar.Busy.GetValueOrDefault(printer), now, now.AddTicks(1)) is not null)
                    continue;
                var upload = Later(now, free.GetValueOrDefault(gateway));
                var minutes = bytes == 0 ? 0 : PrintVisitSimulation.TransferMinutes(bytes, TransferRate);
                if (minutes >= (period.End - upload).TotalMinutes)
                    continue;
                var prepared = upload.AddMinutes(minutes);
                var printing = prepared.AddMinutes(PreparationMinutes(printer));
                var finish = printing.AddMinutes(run.DurationMinutes);
                var removal = calendar.FindRemoval(finish);
                if (removal is not { } release || !AllowsUnattended && release > shiftEnd ||
                    pending.Any(other => other.Run.PrinterId == printer && other.Run.Id != run.Id &&
                        other.Run.IsSchedulePinned && other.Run.PlannedStartAt >= now &&
                        other.Run.PlannedStartAt < WithPause(release)))
                    continue;
                var slot = new PrintScheduleSlot(printer, now, finish, release,
                    WorkEnd(release, PrintCycleTiming.HandlingMinutes),
                    release > shiftEnd ? PrintSlotReason.NextShiftRemoval : PrintSlotReason.DuringShift, printing);
                placements.Add(run.Id, new(row, slot, run.IsSchedulePinned, []) { Automatic = true });
                reservations[calendar.Reserve(slot)] = (run.Id, "BedOccupied");
                free[gateway] = prepared;
            }
            pending.RemoveAll(row => placements.ContainsKey(row.Run.Id));
        }
        if (savedPlans.Count > 0)
        {
            var liveBeds = placements.Values.Where(p => p.Automatic || p.Input.Run is
                { Outcome: null, EndedAt: null, BedReleasedAt: null } run &&
                (run.IsPrinterActive || run.RemoteStartPending || run.RemoteStartUnconfirmed))
                .ToLookup(p => p.Input.Run.PrinterId);
            var liveRemovals = liveBeds.SelectMany(beds => beds).Where(bed => bed.Slot!.ReleaseAt.HasValue).ToArray();
            var candidates = inputs.Where(row => !row.Run.IsSchedulePinned &&
                (row.Run.StartedAt is not null || row.Run.Outcome is null)).ToDictionary(row => row.Run.Id);
            foreach (var snapshot in savedPlans)
            {
                foreach (var visit in snapshot.Visits)
                {
                    if (visit.ServiceEnd < now || !visit.Cycles.All(cycle => Matches(cycle, visit)) ||
                        !CanKeepOperatorStart(visit))
                        continue;
                    foreach (var cycle in visit.Cycles)
                    {
                        var id = cycle.Job.RunId!.Value;
                        if (placements.ContainsKey(id))
                            continue;
                        var saved = SavedSlot(id)!;
                        placements.Add(id, new(candidates[id], saved, false, []));
                        reservations[calendar.Reserve(saved)] = (id, "BedOccupied");
                    }
                }

                PrintScheduleSlot? SavedSlot(Guid id) =>
                    snapshot.Prints.GetValueOrDefault(id)?.Slot ?? snapshot.ManualSlots.GetValueOrDefault(id);

                bool CanKeepOperatorStart(PrintVisitForecast visit)
                {
                    if (!visit.Cycles.Any(cycle => candidates[cycle.Job.RunId!.Value].Run.StartedAt is null))
                        return true;

                    var start = Later(visit.NotifyAt, now);
                    var end = visit.ServiceEnd;
                    if (visit.Cycles.Any(cycle => liveBeds[cycle.Job.PrinterId].Any(bed =>
                            SharesVisitRemoval(bed, visit))))
                        end = end.AddMinutes(-settings.RemovalMinutes);

                    return end <= start || !liveRemovals.Any(bed => bed.Slot!.ReleaseAt is { } release &&
                        start < release && release.AddMinutes(-settings.RemovalMinutes) < end) ||
                        calendar.CanReserveOperator(start, end);
                }

                bool SharesVisitRemoval(PrintSchedulePlacement bed, PrintVisitForecast visit) =>
                    bed.Slot!.ReleaseAt == visit.ServiceEnd && bed.Slot.PrintEndAt <= visit.NotifyAt &&
                    snapshot.ExistingReleases.GetValueOrDefault(bed.Input.Run.Id) == visit.ServiceEnd;

                bool Matches(PrintVisitCycle cycle, PrintVisitForecast visit) =>
                    cycle.Job.RunId is { } id && candidates.TryGetValue(id, out var input) &&
                    SavedSlot(id) is { } saved && saved.PrinterId == input.Run.PrinterId &&
                    saved.StartAt == input.Run.PlannedStartAt && saved.ReleaseAt == input.PlannedReleaseAt &&
                    cycle.Job.VersionId == (input.Run.PlateVersionId ?? input.Run.GCodeFileId) &&
                    (cycle.Job.DurationMinutes == input.Run.DurationMinutes ||
                        input.Run.AutoPlanShiftStartAt.HasValue && snapshot.Prints.ContainsKey(id) &&
                        saved.PrintStartAt == cycle.PrintingAt && saved.PrintEndAt == cycle.FinishedAt &&
                        cycle.FinishedAt - cycle.PrintingAt == TimeSpan.FromMinutes(cycle.Job.DurationMinutes)) &&
                    (input.Run.StartedAt is not null || placements.GetValueOrDefault(id)?.Automatic == true ||
                        !placements.ContainsKey(id) && input.CompatiblePrinterIds.Contains(saved.PrinterId) &&
                        liveBeds[saved.PrinterId].All(bed => bed.Slot!.ReleaseAt is { } released &&
                            (WithPause(released) <= saved.StartAt || SharesVisitRemoval(bed, visit))));
            }
        }
        foreach (var input in pending.Where(input => input.Run.IsSchedulePinned &&
                     input.Run.PlannedStartAt.HasValue && input.Run.Id != move?.RunId)
                     .OrderBy(input => input.Run.PlannedStartAt).ThenBy(input => input.Run.Id))
            PlaceFixed(input, input.Run.PrinterId, input.Run.PlannedStartAt!.Value, true, PrintSlotReason.Pinned);

        if (move is not null && pending.Find(input => input.Run.Id == move.RunId) is { } target)
        {
            if (move.StartAt is { } start)
                PlaceFixed(target, move.PrinterId, start.UtcDateTime, move.IsPinned, PrintSlotReason.Manual);
            else
                placements.Add(target.Run.Id, new(target, null, false, [PrintScheduleIssue.NoSlot]));
        }

        foreach (var placement in overduePins)
        {
            var input = placement.Input;
            var startNowSlot = FixedSlot(input, input.Run.PrinterId, now, PrintSlotReason.Pinned, calendar);
            var issues = FixedIssues(input, startNowSlot, overdueReservations);
            issues.Add(PrintScheduleIssue.StartOverdue);
            placements[input.Run.Id] = placement with { Issues = issues };
        }

        foreach (var input in pending.Where(input => !placements.ContainsKey(input.Run.Id))
                     .OrderBy(input => propose ? null : input.Run.PlannedStartAt)
                     .ThenBy(input => input.Run.ManualPriority == PrintRunManualPriority.BeforeDemands ? 0
                         : input.DueDate.HasValue ? 1 : 2)
                     .ThenByDescending(input => input.Run.ManualPriority == PrintRunManualPriority.BeforeDemands
                         ? PrintDemandPriority.Normal : input.Priority)
                     .ThenBy(input => input.Run.ManualPriority == PrintRunManualPriority.BeforeDemands
                         ? DateOnly.MaxValue : input.DueDate ?? DateOnly.MaxValue)
                     .ThenBy(input => propose ? null : input.Run.PlannedStartAt)
                     .ThenBy(input => input.Run.CreatedAt).ThenBy(input => input.Run.Id))
        {
            var run = input.Run;
            if (conflicted.Contains(run.Id) || !propose && run.PlannedStartAt is null)
            {
                placements.Add(run.Id, new(input, null, false, [PrintScheduleIssue.NoSlot])
                {
                    NoSlotReason = conflicted.Contains(run.Id) ? "VisitConflict" : "MissingPlannedStart"
                });
                continue;
            }

            var compatible = propose ? input.CompatiblePrinterIds : input.CompatiblePrinterIds
                .Where(id => id == run.PrinterId).ToArray();
            var earliest = now;
            if (!propose && run.PlannedStartAt is { } planned &&
                (run.AutoPlanShiftStartAt > now ||
                    latestReleases?.TryGetValue(run.PrinterId, out var latestRelease) != true ||
                    latestRelease < (input.ScheduleUpdatedAt ?? run.CreatedAt)))
                earliest = Later(now, planned);

            (string? Reason, PrintSchedulePeriod? Bed) rejection = default;
            var slot = compatible.Select(id => calendar.Find(id, run.DurationMinutes, new(earliest, horizon),
                    input.DueDate, out rejection, plannedRelease: !propose && earliest == run.PlannedStartAt
                        ? input.PlannedReleaseAt : null))
                .OfType<PrintScheduleSlot>()
                .OrderBy(slot => slot.AvailableAt is null).ThenBy(slot => slot.AvailableAt)
                .ThenBy(slot => slot.StartAt).ThenBy(slot => slot.PrinterId != run.PrinterId)
                .ThenBy(slot => slot.PrinterId).FirstOrDefault();
            if (slot is null)
            {
                var issue = compatible.Count == 0 ? PrintScheduleIssue.PrinterUnavailable : PrintScheduleIssue.NoSlot;
                var blocker = rejection.Bed is { } bed ? reservations.GetValueOrDefault(bed) : default;
                placements.Add(run.Id, new(input, null, false, [issue])
                {
                    NoSlotReason = compatible.Count == 0 ? "PrinterUnavailable" : blocker.Reason ?? rejection.Reason,
                    BlockingRunId = blocker.RunId
                });
                continue;
            }
            placements.Add(run.Id, new(input, slot, false, []));
            reservations[calendar.Reserve(slot)] = (run.Id, "BedOccupied");
        }

        return placements.Values.OrderBy(placement => placement.Slot?.StartAt ?? DateTime.MaxValue)
            .ThenBy(placement => placement.Input.Run.Id).ToList();

        void PlaceFixed(PrintScheduleRunInput input, Guid printerId, DateTime start, bool pinned, PrintSlotReason reason)
        {
            var slot = FixedSlot(input, printerId, start, reason, calendar);
            var overdue = reason == PrintSlotReason.Pinned && start < now;
            var issues = overdue ? [] : FixedIssues(input, slot);
            if (start < now)
                issues.Add(PrintScheduleIssue.StartOverdue);
            if (slot.ReleaseAt is { } release && issues.Count == 0)
                slot = slot with { AvailableAt = WorkEnd(release, PrintCycleTiming.HandlingMinutes) };

            var placement = new PrintSchedulePlacement(input, slot, pinned, issues);
            placements.Add(input.Run.Id, placement);
            var reservation = calendar.Reserve(slot, reserveOperator: !overdue && issues.Count == 0);
            reservations[reservation] = (input.Run.Id, "BedOccupied");
            if (overdue)
            {
                overduePins.Add(placement);
                overdueReservations.Add(reservation);
            }
        }

        List<PrintScheduleIssue> FixedIssues(PrintScheduleRunInput input, PrintScheduleSlot slot,
            IReadOnlySet<PrintSchedulePeriod>? ignoredReservations = null)
        {
            var issues = new List<PrintScheduleIssue>();
            if (!input.CompatiblePrinterIds.Contains(slot.PrinterId))
                issues.Add(PrintScheduleIssue.PrinterUnavailable);
            if (slot.ReleaseAt is not { } release || !work.Any(period =>
                    period.Start <= slot.StartAt && slot.StartAt < period.End &&
                    (slot.OperatorStartEndsAt ?? slot.StartAt) <= period.End &&
                    (settings.AllowUnattendedPrinting || release <= period.End)))
                issues.Add(PrintScheduleIssue.OutsideWorkHours);
            if (Overlap(calendar.Busy.GetValueOrDefault(slot.PrinterId), slot.StartAt, WithPause(slot.ReleaseAt ?? horizon),
                    ignoredReservations) is not null)
                issues.Add(PrintScheduleIssue.OverlappingBedUse);
            if (slot.OperatorStartEndsAt is not null && calendar.FindOperatorStart(slot.StartAt) > slot.StartAt)
                issues.Add(PrintScheduleIssue.OperatorUnavailable);
            return issues;
        }
    }

    private PrintScheduleSlot FixedSlot(PrintScheduleRunInput input, Guid printerId, DateTime start, PrintSlotReason reason,
        BookingCalendar calendar)
    {
        var operatorEnd = calendar.FollowsRemoval(printerId, start) ? null : (DateTime?)start.AddMinutes(settings.RemovalMinutes);
        var printStart = (operatorEnd ?? start).AddMinutes(PreparationMinutes(printerId));
        var end = printStart.AddMinutes(input.Run.DurationMinutes);
        return new(printerId, start, end, calendar.FindRemoval(end), null, reason, printStart)
        {
            OperatorStartEndsAt = operatorEnd,
        };
    }

    private DateTime ExternalPrintEnd(PrintScheduleOccupancy other)
    {
        var printStart = PrintCycleTiming.PrintingStartsAt(other.StartedAt, PreparationMinutes(other.PrinterId),
            other.TracksPrinterTelemetry, other.ObservedPrintingAt, now);
        return other.EndedAt ?? printStart.AddMinutes(other.DurationMinutes);
    }

    internal BookingCalendar CalendarFrom(IReadOnlyList<PrintSchedulePlacement> placements,
        IReadOnlyList<PrintScheduleOccupancy> external, IReadOnlyDictionary<Guid, DateTime> latestReleases)
    {
        var calendar = new BookingCalendar(this);
        foreach (var (printerId, release) in latestReleases)
            if (WithPause(release) > now)
                calendar.ReserveReleasedBed(printerId, release);
        foreach (var other in external.OrderBy(row => row.EndedAt ?? row.StartedAt.AddMinutes(row.DurationMinutes))
                     .ThenBy(row => row.PrinterId))
            calendar.ReserveExternal(other);
        foreach (var placement in placements.Where(row => row.Slot is not null && row.Input.Run.BedReleasedAt is null))
            calendar.Reserve(placement.Slot!, reserveOperator: placement.Issues.Count == 0);
        return calendar;
    }

    internal IReadOnlySet<Guid> FindEarlyStarts(IReadOnlyList<PrintSchedulePlacement> placements,
        IReadOnlyList<PrintScheduleOccupancy> external, IReadOnlyDictionary<Guid, DateTime> latestReleases,
        IReadOnlySet<Guid> occupied, IReadOnlyList<PrintSchedulePeriod>? warehousePeriods = null)
    {
        var ready = new HashSet<Guid>();
        var inWork = work.Any(period => period.Start <= now && now < period.End);
        var upcoming = inWork ? null : work.FirstOrDefault(period => period.Start > now);
        var warehouseWindow = upcoming is null ? null : (warehousePeriods ?? work).FirstOrDefault(period =>
            period.Start <= upcoming.Start && upcoming.Start < period.End);
        if (!inWork && warehouseWindow is null)
            return ready;

        var today = LocalDate(now, zone);
        var openingDate = warehouseWindow is null ? today : LocalDate(warehouseWindow.Start, zone);
        var overnight = openingDate > today;
        if (overnight && (!settings.AllowUnattendedPrinting || openingDate != today.AddDays(1)))
            return ready;

        var nextByPrinter = placements.Where(row => row.Input.Run.StartedAt is null && row.Slot is not null)
            .GroupBy(row => row.Slot!.PrinterId)
            .Select(group => group.OrderBy(row => row.Slot!.StartAt).ThenBy(row => row.Input.Run.Id).First());
        foreach (var next in nextByPrinter)
        {
            var slot = next.Slot!;
            var run = next.Input.Run;
            if (next.IsPinned || next.Issues.Count != 0 || slot.StartAt <= now || occupied.Contains(slot.PrinterId) ||
                run.AutoPlanShiftStartAt > (upcoming?.Start ?? now) ||
                (upcoming is not null && (slot.StartAt < upcoming.Start || slot.StartAt >= upcoming.End)))
                continue;

            var calendar = CalendarFrom(placements.Where(row => row.Input.Run.Id != run.Id).ToArray(),
                external, latestReleases);
            var canStart = upcoming is not null && warehouseWindow is not null
                ? calendar.CanStartBeforeWork(slot.PrinterId, run.DurationMinutes, now, warehouseWindow.Start,
                    upcoming.End, overnight)
                : calendar.Find(slot.PrinterId, run.DurationMinutes, new(now, horizon), next.Input.DueDate)?.StartAt == now;
            if (canStart)
                ready.Add(run.Id);
        }

        return ready;
    }

    internal sealed class BookingCalendar(PrintSchedulePlanner planner)
    {
        internal Dictionary<Guid, List<PrintSchedulePeriod>> Busy { get; } = [];
        private readonly Dictionary<Guid, HashSet<DateTime>> turnarounds = [];
        private PrintOperatorCalendar operators = new(planner.OperatorCount);

        internal BookingCalendar Copy()
        {
            var copy = new BookingCalendar(planner) { operators = operators.Copy() };
            foreach (var (printerId, periods) in Busy)
                copy.Busy.Add(printerId, [.. periods]);
            foreach (var (printerId, times) in turnarounds)
                copy.turnarounds.Add(printerId, [.. times]);
            return copy;
        }

        internal int CountVisits(PrintSchedulePeriod range) =>
            operators.CountVisits(range.Start, range.End, planner.ServiceMinutes);

        internal PrintScheduleSlot? Find(Guid printerId, int duration, PrintSchedulePeriod range, DateOnly? due,
            bool groupRemovals = false, DateTime? plannedRelease = null) =>
            Find(printerId, duration, range, due, out _, groupRemovals, plannedRelease);

        internal PrintScheduleSlot? Find(Guid printerId, int duration, PrintSchedulePeriod range, DateOnly? due,
            out (string? Reason, PrintSchedulePeriod? Bed) rejection, bool groupRemovals = false, DateTime? plannedRelease = null)
        {
            rejection = ("NoWorkWindow", null);
            var preparation = planner.PreparationMinutes(printerId);
            var occupied = Busy.GetValueOrDefault(printerId);
            foreach (var period in planner.Work.Where(period => period.End > range.Start))
            {
                var start = Later(range.Start, period.Start);
                while (start < period.End && start < range.End)
                {
                    if (Overlap(occupied, start, start.AddTicks(1)) is { } current)
                    {
                        rejection = ("BedOccupied", current);
                        start = current.End;
                        continue;
                    }

                    DateTime? operatorEnd = null;
                    if (!FollowsRemoval(printerId, start))
                    {
                        var free = FindOperatorStart(start);
                        if (free > start)
                        {
                            rejection = ("OperatorBusy", null);
                            start = free;
                            continue;
                        }
                        operatorEnd = start.AddMinutes(planner.ServiceMinutes);
                    }

                    var printStart = (operatorEnd ?? start).AddMinutes(preparation);
                    var end = printStart.AddMinutes(duration);
                    var shiftEnd = Earlier(period.End, range.End);
                    if ((operatorEnd ?? start) > shiftEnd)
                    {
                        rejection = ("ServiceOutsideShift", null);
                        break;
                    }
                    if (FindRemoval(end) is not { } release)
                    {
                        rejection = ("NoRemovalWindow", null);
                        break;
                    }
                    if (!planner.AllowsUnattended && (printStart > shiftEnd || release > period.End))
                    {
                        rejection = ("UnattendedNotAllowed", null);
                        break;
                    }

                    if (Overlap(occupied, start, planner.WithPause(release)) is { } conflict)
                    {
                        rejection = ("BedOccupied", conflict);
                        start = conflict.End;
                        continue;
                    }

                    var removalPeriod = planner.Work.First(shift => shift.Start <= release.AddMinutes(-planner.ServiceMinutes) &&
                        release <= shift.End);
                    var latest = removalPeriod.End;
                    var nextRun = occupied?.Where(slot => slot.Start > start).MinBy(slot => slot.Start);
                    if (nextRun is not null && nextRun.Start.AddMinutes(-planner.PauseMinutes) < latest)
                        latest = nextRun.Start.AddMinutes(-planner.PauseMinutes);
                    var grouped = plannedRelease is { } saved && start == range.Start && release <= saved && saved <= latest &&
                        FindOperatorStart(saved.AddMinutes(-planner.ServiceMinutes)) == saved.AddMinutes(-planner.ServiceMinutes)
                            ? saved
                            : groupRemovals && planner.ServiceMinutes > 0
                                ? operators.NextVisit(release.AddMinutes(-planner.ServiceMinutes),
                                    Earlier(latest.AddMinutes(-planner.ServiceMinutes),
                                        release.AddMinutes(GroupWithinMinutes - planner.ServiceMinutes)),
                                    planner.ServiceMinutes)?.AddMinutes(planner.ServiceMinutes)
                                : null;
                    var availability = planner.WorkEnd(release, PrintCycleTiming.HandlingMinutes);
                    var reason = release > period.End || end >= period.End
                        ? PrintSlotReason.NextShiftRemoval : PrintSlotReason.DuringShift;
                    if (grouped is { } combined && combined > release &&
                        planner.WorkEnd(combined, PrintCycleTiming.HandlingMinutes) is { } ready &&
                        (due is null || LocalDate(ready, planner.Zone) <= due))
                    {
                        release = combined;
                        availability = ready;
                        reason = PrintSlotReason.CombinedRemoval;
                    }
                    rejection = default;
                    return new(printerId, start, end, release, availability, reason, printStart)
                    {
                        OperatorStartEndsAt = operatorEnd,
                    };
                }
            }
            return null;
        }

        internal DateTime FindOperatorStart(DateTime earliest) => operators.FindStart(earliest, planner.ServiceMinutes);

        internal bool CanReserveOperator(DateTime start, DateTime end) =>
            operators.FindStart(start, (int)Math.Ceiling((end - start).TotalMinutes), start) == start;

        internal bool CanStartBeforeWork(Guid printerId, int duration, DateTime start, DateTime warehouseOpening,
            DateTime shiftEnd, bool requireRemovalInShift)
        {
            var operatorEnd = FollowsRemoval(printerId, start) ? start : start.AddMinutes(planner.ServiceMinutes);
            if (operatorEnd > start && FindOperatorStart(start) != start)
                return false;

            var preparation = planner.PreparationMinutes(printerId);
            var printStart = operatorEnd.AddMinutes(preparation);
            if (operatorEnd > shiftEnd || (!planner.AllowsUnattended &&
                    start.AddMinutes(preparation) < warehouseOpening))
                return false;

            return FindRemoval(printStart.AddMinutes(duration)) is { } release &&
                ((planner.AllowsUnattended && !requireRemovalInShift) || release <= shiftEnd) &&
                Overlap(Busy.GetValueOrDefault(printerId), start, planner.WithPause(release)) is null;
        }

        internal DateTime? FindRemoval(DateTime earliest, DateTime? preferredRelease = null)
        {
            for (var index = 0; index < planner.Work.Count; index++)
            {
                var period = planner.Work[index];
                var lastStart = period.End.AddMinutes(-planner.ServiceMinutes);
                var start = Later(earliest, period.Start);
                if (start > lastStart)
                    continue;
                var free = operators.FindStart(start, planner.ServiceMinutes, lastStart);
                if (free > lastStart)
                    continue;

                var release = free.AddMinutes(planner.ServiceMinutes);
                if (preferredRelease is { } preferred && preferred > release)
                {
                    var preferredStart = preferred.AddMinutes(-planner.ServiceMinutes);
                    var sameVisit = preferred <= period.End && preferred <= release.AddMinutes(GroupWithinMinutes);
                    var nextWindow = planner.AllowsUnattended && index + 1 < planner.Work.Count &&
                        planner.Work[index + 1] is { } next && next.Start <= preferredStart && preferred <= next.End;
                    if ((sameVisit || nextWindow) && FindOperatorStart(preferredStart) == preferredStart)
                        return preferred;
                }
                return release;
            }
            return null;
        }

        internal bool FollowsRemoval(Guid printerId, DateTime start) =>
            turnarounds.GetValueOrDefault(printerId)?.Contains(start) == true;

        internal PrintSchedulePeriod Reserve(PrintScheduleSlot slot, bool reserveOperator = true)
        {
            if (reserveOperator)
            {
                if (slot.OperatorStartEndsAt is { } startEnd)
                    operators.Reserve(slot.StartAt, startEnd);
                if (slot.ReleaseAt is { } release)
                    ReserveRemoval(slot.PrinterId, release);
            }
            return ReserveBed(slot.PrinterId, slot.StartAt, slot.ReleaseAt ?? planner.Horizon);
        }

        internal PrintSchedulePeriod ReserveExternal(PrintScheduleOccupancy other)
        {
            var release = other.IsUnconfirmed ? null : FindRemoval(Later(planner.Now, planner.ExternalPrintEnd(other)));
            if (release is { } end)
                ReserveRemoval(other.PrinterId, end);
            return ReserveBed(other.PrinterId, other.StartedAt, release ?? planner.Horizon);
        }

        internal void ReserveReleasedBed(Guid printerId, DateTime release)
        {
            TrackTurnaround(printerId, release);
            ReserveBed(printerId, release, release);
        }

        private void ReserveRemoval(Guid printerId, DateTime release)
        {
            operators.Reserve(release.AddMinutes(-planner.ServiceMinutes), release);
            TrackTurnaround(printerId, release);
        }

        private void TrackTurnaround(Guid printerId, DateTime release)
        {
            if (!turnarounds.TryGetValue(printerId, out var times))
                turnarounds.Add(printerId, times = []);
            times.Add(planner.WithPause(release));
        }

        private PrintSchedulePeriod ReserveBed(Guid printerId, DateTime start, DateTime end)
        {
            if (!Busy.TryGetValue(printerId, out var periods))
                Busy.Add(printerId, periods = []);
            var reservation = new PrintSchedulePeriod(start, planner.WithPause(end));
            periods.Add(reservation);
            return reservation;
        }
    }

    private DateTime Horizon => horizon;
    private DateTime Now => now;
    private TimeZoneInfo Zone => zone;
    internal PrintSchedulePeriod? NextWorkWindow(DateTime from)
    {
        var period = work.FirstOrDefault(period => period.End > from);
        if (period is null || period.Start >= from)
            return period;

        var midnight = ToUtc(LocalDate(from, zone).AddDays(1), TimeSpan.Zero, zone);
        return new(from, Earlier(period.End, midnight));
    }

    private IReadOnlyList<PrintSchedulePeriod> Work => work;
    private int ServiceMinutes => settings.RemovalMinutes;
    private int PauseMinutes => settings.BetweenRunsMinutes;
    private int OperatorCount => settings.OperatorCount;
    private bool AllowsUnattended => settings.AllowUnattendedPrinting;

    private DateTime? WorkEnd(DateTime earliest, int minutes)
    {
        foreach (var period in work)
        {
            var end = Later(earliest, period.Start).AddMinutes(minutes);
            if (end <= period.End)
                return end;
        }
        return null;
    }

    private static PrintSchedulePeriod? Overlap(List<PrintSchedulePeriod>? occupied, DateTime start, DateTime end,
        IReadOnlySet<PrintSchedulePeriod>? ignoredReservations = null) =>
        occupied?.Where(period => period.End > start && period.Start < end &&
            ignoredReservations?.Contains(period) != true).MaxBy(period => period.End);

    private int PreparationMinutes(Guid printerId) => PrintCycleTiming.Preparation(
        preparationOverrides.TryGetValue(printerId, out var value) ? value : null, settings);

    private DateTime WithPause(DateTime release) => release.AddMinutes(settings.BetweenRunsMinutes);

    internal static DateOnly LocalDate(DateTime utc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));

    internal static DateTime ToUtc(DateOnly date, TimeSpan offset, TimeZoneInfo zone, bool isEnd = false)
    {
        var local = date.ToDateTime(TimeOnly.MinValue).Add(offset);
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(1);
        if (!zone.IsAmbiguousTime(local))
            return TimeZoneInfo.ConvertTimeToUtc(local, zone);

        var offsets = zone.GetAmbiguousTimeOffsets(local);
        return new DateTimeOffset(local, isEnd ? offsets.Min() : offsets.Max()).UtcDateTime;
    }

    private static DateTime Later(DateTime left, DateTime right) => left > right ? left : right;
    private static DateTime Earlier(DateTime left, DateTime right) => left < right ? left : right;
}
