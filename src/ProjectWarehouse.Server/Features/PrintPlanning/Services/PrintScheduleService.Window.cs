using System.Text.Json;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    private sealed record WindowSnapshot(PrintSchedulePeriod? Period, PrintSchedulePeriod[]? Breaks,
        WindowFlags? Assignments, PrintSchedulePeriod[]? DayBreaks);
    private sealed record WindowFlags(bool ProfileOverride);

    private static bool HasOverride(string? json) => json is not null &&
        JsonSerializer.Deserialize<WindowSnapshot>(json)?.Assignments?.ProfileOverride == true;

    private async Task<PrintSchedulePeriod?> ShiftDefaultsAsync(Guid warehouseId, DateOnly date,
        WarehousePrintSettings settings, CancellationToken ct)
    {
        if (date == DateOnly.MinValue || date >= DateOnly.MaxValue.AddDays(-2))
            return null;
        var day = await warehouseSchedule.GetDayAsync(warehouseId, date, ct);
        if (day is not { IsConfigured: true })
            return null;
        var raw = day.Periods.Select(p => new PrintSchedulePeriod(
            PrintSchedulePlanner.ToUtc(date, p.Start, day.TimeZone),
            PrintSchedulePlanner.ToUtc(date, p.End, day.TimeZone, isEnd: true))).ToArray();
        return DailyShifts(ServiceWindows(raw, day.TimeZone, settings, DateTime.MaxValue), day.TimeZone)
            .FirstOrDefault();
    }

    internal static void ReplaceDay(List<PrintSchedulePeriod> windows, DateOnly date, TimeZoneInfo zone,
        PrintSchedulePeriod period, IReadOnlyList<PrintSchedulePeriod> breaks)
    {
        windows.RemoveAll(p => PrintSchedulePlanner.LocalDate(p.Start, zone) == date);
        var start = period.Start;
        foreach (var gap in breaks)
        {
            if (gap.End <= start || gap.Start >= period.End)
                continue;
            if (gap.Start > start)
                windows.Add(new(start, gap.Start));
            start = gap.End;
        }
        if (start < period.End)
            windows.Add(new(start, period.End));
        windows.Sort((a, b) => a.Start.CompareTo(b.Start));
    }

    private static ScheduleSource? ConfigureShift(ScheduleSource source, ProfileChange change,
        PrintSchedulePeriod target, bool active)
    {
        if (change.Replan)
            return change.Profile is null && change.Start is null && change.End is null && !change.StartVisit
                ? source with { ReplanDate = change.Date } : null;

        var date = change.Date;
        var zone = source.Zone;
        var defaults = ServiceWindows(source.WarehousePeriods, zone, source.Settings, source.EndsAt);
        var reset = change.Profile is null;
        var standard = DailyShifts(defaults, zone).FirstOrDefault(p => PrintSchedulePlanner.LocalDate(p.Start, zone) == date);
        if (change.Start.HasValue != change.End.HasValue || reset && (change.Start.HasValue || standard is null))
            return null;
        var start = change.Start ?? (reset && !active ? standard!.Start : target.Start);
        var end = change.End ?? (reset ? standard!.End : target.End);
        var now = source.AsOf;
        if (start.Kind != DateTimeKind.Utc || end.Kind != DateTimeKind.Utc ||
            Minute(start) != start || Minute(end) != end || start >= end || end <= now ||
            start < source.StartsAt || end > source.EndsAt ||
            PrintSchedulePlanner.LocalDate(start, zone) != date ||
            PrintSchedulePlanner.LocalDate(end.AddTicks(-1), zone) != date ||
            (active ? start != target.Start : start < now))
            return null;
        if (change.StartVisit && (start > now || end != target.End ||
            change.Profile != source.ProfileOverrides.GetValueOrDefault(date,
                source.OpenProfiles.GetValueOrDefault(date, source.Settings.DefaultProfile))))
            return null;

        var saved = change.PreviousJson is null ? null :
            JsonSerializer.Deserialize<WindowSnapshot>(change.PreviousJson);
        var frozen = active || saved?.Assignments?.ProfileOverride == true;
        var gaps = reset ? ShiftBreaks(defaults, standard!) :
            frozen && saved?.DayBreaks is { } stored ? stored : ShiftBreaks(source.Periods, target);
        if (gaps.Any(g => start >= g.Start && start < g.End || end > g.Start && end <= g.End))
            return null;
        var windows = source.Periods.ToList();
        ReplaceDay(windows, date, zone, new(start, end), gaps);
        if (windows.Zip(windows.Skip(1)).Any(pair => pair.First.End > pair.Second.Start))
            return null;
        if (end < target.End || start > target.Start)
        {
            foreach (var row in source.Inputs)
            {
                var run = row.Run;
                if (run.Outcome is not null || !run.IsSchedulePinned && CanReplanVisit(run))
                    continue;
                if (run.StartedAt is { } printing)
                {
                    if (!source.Settings.AllowUnattendedPrinting && run.BedReleasedAt is null &&
                        printing.AddMinutes(run.DurationMinutes + source.Settings.RemovalMinutes) > end)
                        return null;
                    continue;
                }
                var preparing = run.OperatorStartedAt.HasValue || run.RemoteStartPending;
                var at = preparing && active ? now : run.PlannedStartAt;
                if (at is null || at < target.Start || at >= target.End)
                    continue;
                if (at < start || at >= end)
                    return null;
                var preparation = PrintCycleTiming.Preparation(source.LocalPrinters
                    .FirstOrDefault(p => p.Id == run.PrinterId)?.PreparationMinutes, source.Settings);
                var required = preparation + (source.Settings.AllowUnattendedPrinting
                    ? 0 : run.DurationMinutes + source.Settings.RemovalMinutes);
                if (preparing && at.Value.AddMinutes(required) > end)
                    return null;
            }
        }
        var profiles = source.ProfileOverrides.ToDictionary();
        var opened = source.OpenProfiles.ToDictionary();
        if (reset)
        {
            profiles.Remove(date);
            opened.Remove(date);
        }
        else if (!change.StartVisit)
            profiles[date] = change.Profile!.Value;
        return source with { Periods = windows, ProfileOverrides = profiles, OpenProfiles = opened,
            StartVisit = change.StartVisit, SelectedBreaks = gaps };
    }
}
