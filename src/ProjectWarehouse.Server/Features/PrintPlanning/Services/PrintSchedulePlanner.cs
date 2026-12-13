using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintScheduleRunInput(
    PrintRunDto Run, IReadOnlyList<Guid> CompatiblePrinterIds, PrintDemandPriority Priority, DateOnly? DueDate,
    DateTime? ScheduleUpdatedAt, bool HasPrintOnlyDuration = false, DateTime? ObservedPrintingAt = null);

internal sealed record PrintScheduleOccupancy(
    Guid PrinterId, DateTime StartedAt, DateTime? EndedAt, int DurationMinutes,
    bool HasPrintOnlyDuration, DateTime? ObservedPrintingAt, bool TracksPrinterTelemetry, bool IsUnconfirmed);

internal sealed record PrintSchedulePlacement(
    PrintScheduleRunInput Input, PrintScheduleSlot? Slot, bool IsPinned, IReadOnlyList<PrintScheduleIssue> Issues);

internal sealed class PrintSchedulePlanner(
    IReadOnlyList<PrintSchedulePeriod> work, TimeZoneInfo zone, DateTime now, DateTime horizon,
    WarehousePrintSettings settings, IReadOnlyDictionary<Guid, int> preparationOverrides)
{
    private const int CombineWithinMinutes = 10;

    internal IReadOnlyList<PrintSchedulePlacement> Build(
        IReadOnlyList<PrintScheduleRunInput> inputs, IReadOnlyList<PrintScheduleOccupancy> external,
        bool propose, MovePrintScheduleRunRequest? move = null,
        IReadOnlyDictionary<Guid, DateTime>? latestReleases = null)
    {
        var placements = new Dictionary<Guid, PrintSchedulePlacement>();
        var busy = new Dictionary<Guid, List<PrintSchedulePeriod>>();
        var removals = new SortedSet<DateTime>();
        var overduePins = new List<PrintSchedulePlacement>();
        var overdueReservations = new HashSet<PrintSchedulePeriod>(ReferenceEqualityComparer.Instance);

        if (latestReleases is not null)
            foreach (var (printerId, releasedAt) in latestReleases)
                if (WithPause(releasedAt) > now)
                    Reserve(printerId, releasedAt, releasedAt, combineRemoval: false);

        foreach (var other in external)
        {
            if (other.IsUnconfirmed)
            {
                Reserve(other.PrinterId, other.StartedAt, horizon);
                continue;
            }
            var printStart = PrintCycleTiming.PrintingStartsAt(other.StartedAt,
                PreparationMinutes(other.PrinterId, other.HasPrintOnlyDuration), other.HasPrintOnlyDuration,
                other.TracksPrinterTelemetry, other.ObservedPrintingAt, now);
            var end = other.EndedAt ?? printStart.AddMinutes(other.DurationMinutes);
            Reserve(other.PrinterId, other.StartedAt, WorkEnd(Later(end, now), settings.RemovalMinutes) ?? horizon);
        }

        foreach (var input in inputs.Where(input => input.Run.StartedAt.HasValue))
        {
            var run = input.Run;
            var start = run.StartedAt!.Value;
            var unconfirmed = run.RemoteStartUnconfirmed || run.RemoteNeedsReview;
            var printStart = PrintCycleTiming.PrintingStartsAt(start,
                PreparationMinutes(run.PrinterId, input.HasPrintOnlyDuration), input.HasPrintOnlyDuration,
                run.TracksPrinterTelemetry && run.Outcome is null && !unconfirmed, input.ObservedPrintingAt, now);
            var end = run.EndedAt ?? printStart.AddMinutes(run.DurationMinutes);
            var release = unconfirmed ? null : run.BedReleasedAt ?? WorkEnd(Later(end, now), settings.RemovalMinutes);
            var availability = release is { } time && (run.Outcome is null or PrintRunOutcome.Completed)
                ? WorkEnd(Later(time, now), PrintCycleTiming.HandlingMinutes)
                : null;
            var reason = run.Outcome is null ? PrintSlotReason.InProgress : PrintSlotReason.AwaitingRemoval;
            placements.Add(run.Id, new(input, new(run.PrinterId, start, end, release, availability, reason,
                    run.EndedAt is { } actualEnd && actualEnd < printStart ? null : printStart),
                run.IsSchedulePinned, []));
            if (run.BedReleasedAt is null)
                Reserve(run.PrinterId, start, release ?? horizon);
        }

        var pending = inputs.Where(input => input.Run.StartedAt is null && input.Run.Outcome is null).ToList();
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
            var startNowSlot = FixedSlot(input, input.Run.PrinterId, now, PrintSlotReason.Pinned);
            var issues = FixedIssues(input, startNowSlot, overdueReservations);
            issues.Add(PrintScheduleIssue.StartOverdue);
            placements[input.Run.Id] = placement with { Issues = issues };
        }

        foreach (var input in pending.Where(input => !placements.ContainsKey(input.Run.Id))
                     .OrderByDescending(input => input.Priority).ThenBy(input => input.DueDate ?? DateOnly.MaxValue)
                     .ThenBy(input => propose ? null : input.Run.PlannedStartAt)
                     .ThenBy(input => input.Run.CreatedAt).ThenBy(input => input.Run.Id))
        {
            var run = input.Run;
            if (!propose && run.PlannedStartAt is null)
            {
                placements.Add(run.Id, new(input, null, false, [PrintScheduleIssue.NoSlot]));
                continue;
            }

            var compatible = propose ? input.CompatiblePrinterIds : input.CompatiblePrinterIds
                .Where(id => id == run.PrinterId).ToArray();
            var earliest = now;
            if (!propose && run.PlannedStartAt is { } planned &&
                (latestReleases?.TryGetValue(run.PrinterId, out var latestRelease) != true ||
                    latestRelease < (input.ScheduleUpdatedAt ?? run.CreatedAt)))
                earliest = Later(now, planned);

            var slot = compatible.Select(id => FindSlot(id, earliest, run.DurationMinutes,
                    PreparationMinutes(id, input.HasPrintOnlyDuration), input.DueDate, busy, removals))
                .OfType<PrintScheduleSlot>()
                .OrderBy(slot => slot.AvailableAt is null).ThenBy(slot => slot.AvailableAt)
                .ThenBy(slot => slot.StartAt).ThenBy(slot => slot.PrinterId != run.PrinterId)
                .ThenBy(slot => slot.PrinterId).FirstOrDefault();
            if (slot is null)
            {
                var issue = compatible.Count == 0 ? PrintScheduleIssue.PrinterUnavailable : PrintScheduleIssue.NoSlot;
                placements.Add(run.Id, new(input, null, false, [issue]));
                continue;
            }
            placements.Add(run.Id, new(input, slot, false, []));
            Reserve(slot.PrinterId, slot.StartAt, slot.ReleaseAt!.Value);
        }

        CombineRemovals(placements, busy, removals);
        return placements.Values.OrderBy(placement => placement.Slot?.StartAt ?? DateTime.MaxValue)
            .ThenBy(placement => placement.Input.Run.Id).ToList();

        void PlaceFixed(PrintScheduleRunInput input, Guid printerId, DateTime start, bool pinned, PrintSlotReason reason)
        {
            var slot = FixedSlot(input, printerId, start, reason);
            var overdue = reason == PrintSlotReason.Pinned && start < now;
            var issues = overdue ? [] : FixedIssues(input, slot);
            if (start < now)
                issues.Add(PrintScheduleIssue.StartOverdue);
            if (slot.ReleaseAt is { } release && issues.Count == 0)
                slot = slot with { AvailableAt = WorkEnd(release, PrintCycleTiming.HandlingMinutes) };

            var placement = new PrintSchedulePlacement(input, slot, pinned, issues);
            placements.Add(input.Run.Id, placement);
            var reservation = Reserve(printerId, start, slot.ReleaseAt ?? horizon);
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
                    period.Start <= slot.StartAt && slot.StartAt < period.End && slot.PrintStartAt <= period.End &&
                    (settings.AllowUnattendedPrinting || release <= period.End)))
                issues.Add(PrintScheduleIssue.OutsideWorkHours);
            if (Overlap(busy.GetValueOrDefault(slot.PrinterId), slot.StartAt, WithPause(slot.ReleaseAt ?? horizon),
                    ignoredReservations) is not null)
                issues.Add(PrintScheduleIssue.OverlappingBedUse);
            return issues;
        }

        PrintSchedulePeriod Reserve(Guid printerId, DateTime start, DateTime end, bool combineRemoval = true)
        {
            if (!busy.TryGetValue(printerId, out var periods))
                busy.Add(printerId, periods = []);
            var reservation = new PrintSchedulePeriod(start, WithPause(end));
            periods.Add(reservation);
            if (combineRemoval)
                removals.Add(end);
            return reservation;
        }
    }

    private PrintScheduleSlot FixedSlot(PrintScheduleRunInput input, Guid printerId, DateTime start, PrintSlotReason reason)
    {
        var printStart = start.AddMinutes(PreparationMinutes(printerId, input.HasPrintOnlyDuration));
        var end = printStart.AddMinutes(input.Run.DurationMinutes);
        return new(printerId, start, end, WorkEnd(end, settings.RemovalMinutes), null, reason, printStart);
    }

    private void CombineRemovals(Dictionary<Guid, PrintSchedulePlacement> placements,
        Dictionary<Guid, List<PrintSchedulePeriod>> busy, SortedSet<DateTime> removals)
    {
        var candidates = placements.Values.Where(row => row.Input.Run.StartedAt is null &&
                row.Slot is { ReleaseAt: not null, Reason: PrintSlotReason.DuringShift or PrintSlotReason.NextShiftRemoval })
            .OrderByDescending(row => row.Slot!.ReleaseAt).ToList();
        foreach (var row in candidates)
        {
            var slot = row.Slot!;
            var release = slot.ReleaseAt!.Value;
            var occupied = busy[slot.PrinterId];
            foreach (var combined in removals.GetViewBetween(release.AddTicks(1), release.AddMinutes(CombineWithinMinutes)))
            {
                if (!work.Any(period => period.Start <= release && combined <= period.End) ||
                    Overlap(occupied, WithPause(release), WithPause(combined)) is not null ||
                    WorkEnd(combined, PrintCycleTiming.HandlingMinutes) is not { } ready ||
                    (row.Input.DueDate is { } due && LocalDate(ready, zone) > due))
                    continue;

                placements[row.Input.Run.Id] = row with
                {
                    Slot = slot with { ReleaseAt = combined, AvailableAt = ready, Reason = PrintSlotReason.CombinedRemoval },
                };
                occupied.Add(new(WithPause(release), WithPause(combined)));
                break;
            }
        }
    }

    private PrintScheduleSlot? FindSlot(Guid printerId, DateTime earliest, int duration, int preparation, DateOnly? due,
        Dictionary<Guid, List<PrintSchedulePeriod>> busy, SortedSet<DateTime> removals)
    {
        var occupied = busy.GetValueOrDefault(printerId);
        foreach (var period in work.Where(period => period.End > earliest))
        {
            var start = Later(earliest, period.Start);
            while (start < period.End && start < horizon)
            {
                var printStart = start.AddMinutes(preparation);
                var end = printStart.AddMinutes(duration);
                var removal = WorkEnd(end, settings.RemovalMinutes);
                if (printStart > period.End || removal is not { } release ||
                    (!settings.AllowUnattendedPrinting && release > period.End))
                    break;
                if (Overlap(occupied, start, WithPause(release)) is { } conflict)
                {
                    start = conflict.End;
                    continue;
                }

                var availability = WorkEnd(release, PrintCycleTiming.HandlingMinutes);
                var reason = end >= period.End || release > period.End
                    ? PrintSlotReason.NextShiftRemoval
                    : PrintSlotReason.DuringShift;
                var latest = release.AddMinutes(CombineWithinMinutes);
                foreach (var combined in removals.GetViewBetween(release.AddTicks(1), latest))
                {
                    if (!work.Any(shift => shift.Start <= release && combined <= shift.End) ||
                        Overlap(occupied, start, WithPause(combined)) is not null ||
                        WorkEnd(combined, PrintCycleTiming.HandlingMinutes) is not { } ready ||
                        (due is { } date && LocalDate(ready, zone) > date))
                        continue;
                    release = combined;
                    availability = ready;
                    reason = PrintSlotReason.CombinedRemoval;
                    break;
                }
                return new(printerId, start, end, release, availability, reason, printStart);
            }
        }
        return null;
    }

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

    private int PreparationMinutes(Guid printerId, bool printOnly) => PrintCycleTiming.Preparation(printOnly,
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
}
