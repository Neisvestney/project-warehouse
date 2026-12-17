using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    private const int MinimumReassignmentGainMinutes = 30;

    internal static PrintSchedulePeriod? ActiveShift(ScheduleSource source, PrintSchedulePeriod? upcoming)
    {
        var period = DailyShifts(source.Periods, source.Zone)
            .FirstOrDefault(period => period.Start <= source.AsOf && source.AsOf < period.End);
        if (period is not null && upcoming is not null && upcoming.Start < period.End)
            return new(source.StartsAt, upcoming.Start);
        return period;
    }

    internal static (IReadOnlyList<PrintSchedulePlacement> Placements, IReadOnlyDictionary<Guid, PrintScheduleSlot> Slots)
        ReassignDisruptedRuns(PrintSchedulePlanner planner, PrintSchedulePeriod shift, DateTime now, TimeZoneInfo zone,
            IReadOnlyList<PrintSchedulePlacement> baseline, IReadOnlyList<PrintScheduleOccupancy> external,
            IReadOnlyDictionary<Guid, DateTime> releases)
    {
        var placements = baseline;
        var updated = new Dictionary<Guid, PrintScheduleSlot>();
        var inputs = baseline.Select(row => row.Input).ToDictionary(row => row.Run.Id);
        var candidates = baseline.Where(row => IsReassignable(row.Input.Run, shift, now) &&
                row.Input.CompatiblePrinterIds.Any(printer => printer != row.Input.Run.PrinterId))
            .OrderByDescending(row => row.Input.Priority)
            .ThenBy(row => row.Input.DueDate ?? DateOnly.MaxValue)
            .ThenBy(row => row.Input.Run.PlannedStartAt).ThenBy(row => row.Input.Run.Id);
        foreach (var candidate in candidates)
        {
            var input = candidate.Input;
            var run = input.Run;
            var original = placements.First(row => row.Input.Run.Id == run.Id).Slot;
            var stranded = original is null || original.StartAt >= shift.End;
            var risksDueDate = input.DueDate is { } due && !ReadyBy(original, due, zone);
            var delayed = original?.StartAt >= run.PlannedStartAt?.AddMinutes(MinimumReassignmentGainMinutes);
            if (!stranded && !risksDueDate && !delayed)
                continue;

            var earliest = run.PlannedStartAt is { } planned && planned > now ? planned : now;
            var range = new PrintSchedulePeriod(earliest, shift.End);
            var calendar = planner.CalendarFrom(placements.Where(row => row.Input.Run.Id != run.Id).ToArray(),
                external, releases);
            var alternatives = input.CompatiblePrinterIds.Where(id => id != run.PrinterId)
                .Select(id => calendar.Find(id, run.DurationMinutes, range, input.DueDate))
                .OfType<PrintScheduleSlot>()
                .OrderBy(slot => slot.AvailableAt is null).ThenBy(slot => slot.AvailableAt)
                .ThenBy(slot => slot.StartAt).ThenBy(slot => slot.PrinterId);
            foreach (var slot in alternatives)
            {
                if (!Improves(slot))
                    continue;

                inputs[run.Id] = input with
                {
                    Run = run with { PrinterId = slot.PrinterId, PlannedStartAt = slot.StartAt },
                    ScheduleUpdatedAt = now,
                    PlannedReleaseAt = slot.ReleaseAt,
                };
                var proposed = planner.Build(inputs.Values.ToList(), external, propose: false,
                    latestReleases: releases).ToDictionary(row => row.Input.Run.Id);
                var assigned = proposed[run.Id].Slot;
                if (assigned is not null && assigned.StartAt == slot.StartAt && assigned.ReleaseAt == slot.ReleaseAt &&
                    Improves(assigned) &&
                    KeepsCommitments(placements, proposed, run.Id))
                {
                    placements = proposed.Values.ToArray();
                    updated.Add(run.Id, assigned);
                    break;
                }
                inputs[run.Id] = input;
            }

            bool Improves(PrintScheduleSlot choice) => choice.AvailableAt is { } available &&
                ((stranded && (original?.AvailableAt is not { } previous || available <= previous)) ||
                    (risksDueDate && input.DueDate is { } date && ReadyBy(choice, date, zone)) ||
                    (delayed && original?.AvailableAt is { } ready &&
                        available <= ready.AddMinutes(-MinimumReassignmentGainMinutes)));
        }
        return (placements, updated);
    }

    private static bool IsReassignable(PrintRunDto run, PrintSchedulePeriod shift, DateTime now) =>
        run.AutoPlanShiftStartAt is { } planShift && shift.Start <= planShift && planShift <= now &&
        run.PlannedStartAt < shift.End && run is
        {
            StartedAt: null, Outcome: null, OperatorStartedAt: null, IsSchedulePinned: false,
            RemoteStartPending: false, RemoteNeedsReview: false, RemoteStartUnconfirmed: false,
        };

    private static bool ReadyBy(PrintScheduleSlot? slot, DateOnly due, TimeZoneInfo zone) =>
        slot?.AvailableAt is { } ready && PrintSchedulePlanner.LocalDate(ready, zone) <= due;

    private static bool KeepsCommitments(IReadOnlyList<PrintSchedulePlacement> previous,
        IReadOnlyDictionary<Guid, PrintSchedulePlacement> proposed, Guid movedRun) =>
        previous.Where(row => row.Input.Run.Id != movedRun).All(row =>
        {
            var after = proposed[row.Input.Run.Id];
            return !after.Issues.Except(row.Issues).Any() &&
                (row.Slot is null || (after.Slot is { } slot && slot.StartAt <= row.Slot.StartAt &&
                    (row.Slot.AvailableAt is null || slot.AvailableAt <= row.Slot.AvailableAt)));
        });
}
