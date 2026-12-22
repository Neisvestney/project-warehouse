using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintVisitMetrics(IReadOnlyDictionary<Guid, long> RemovedKits,
    IReadOnlyDictionary<Guid, long> ProjectedKits, decimal LaborMinutes, IReadOnlyDictionary<Guid, decimal> Carry,
    PrintVisitProfile Profile, long? Shortfall = null);

internal sealed record PrintVisitAssignments(
    IReadOnlyList<PrintVisitForecast> Visits, IReadOnlyList<PrintVisitPickup> ManualPickups,
    PrintVisitPickup? Pickup, IReadOnlyDictionary<Guid, PlannedPrint> Prints,
    IReadOnlyDictionary<Guid, PrintScheduleSlot?> ManualSlots,
    IReadOnlyDictionary<Guid, DateTime> ExistingReleases)
{
    public PrintVisitMetrics? Metrics { get; init; }
    public IReadOnlyList<PrintRoundAnchor> Rounds { get; init; } = [];
    public IReadOnlyDictionary<Guid, DateTime> MissedRemovals { get; init; } = new Dictionary<Guid, DateTime>();
    public IReadOnlyList<Guid> SkippedRemovals { get; init; } = [];
    public PrintShiftProfile Profile { get; init; } = PrintShiftProfile.Normal;
    public int WalkMinutes { get; init; } = 5;
    public bool ProfileOverride { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrintVisitForecast? ConflictedVisit { get; init; }

    internal PrintVisitAssignments WithReleases(IReadOnlyDictionary<Guid, DateTime> releases,
        IReadOnlyList<PrintSchedulePeriod> breaks)
    {
        var prints = Prints.ToDictionary();
        foreach (var (id, release) in releases)
            if (prints.TryGetValue(id, out var print))
                prints[id] = print with { Slot = print.Slot with
                {
                    ReleaseAt = release, AvailableAt = PrintVisitWindow.HandledAt(release, breaks)
                } };
        return this with { Prints = prints };
    }

    internal static PrintVisitAssignments Create(PrintVisitSnapshot snapshot, PrintVisitPlan plan,
        IReadOnlyDictionary<Guid, Guid> openingBeds, Func<PrintVisitJob, Guid> assignRun)
    {
        var beds = openingBeds.ToDictionary();
        var releases = new Dictionary<Guid, DateTime>();
        var prints = new Dictionary<Guid, PlannedPrint>();
        var manual = snapshot.Waiting.ToDictionary(id => id, _ => (PrintScheduleSlot?)null);
        var visits = new List<PrintVisitForecast>();
        var pickups = new Queue<PrintVisitPickup>(snapshot.ManualPickups);
        foreach (var visit in snapshot.ManualVisits)
        {
            while (pickups.TryPeek(out var pickup) && pickup.ServiceEnd <= visit.NotifyAt)
                Collect(pickups.Dequeue());
            Place(visit, !snapshot.DemandRuns.Contains(visit.Cycles[0].Job.RunId!.Value));
        }
        foreach (var pickup in pickups)
            Collect(pickup);
        foreach (var visit in plan.Visits)
        {
            if (visit.BeforeBreak is { } removal)
                Collect(removal);
            Place(visit, false);
        }
        if (plan.Pickup is { } final)
            Collect(final);
        return new(visits, snapshot.ManualPickups, plan.Pickup, prints, manual, releases);

        void Collect(PrintVisitPickup pickup)
        {
            foreach (var printer in pickup.Printers)
                Release(printer, pickup.ServiceEnd);
        }

        void Release(Guid printer, DateTime end)
        {
            if (!beds.Remove(printer, out var id))
                return;
            if (prints.TryGetValue(id, out var print))
                prints[id] = print with { Slot = Finish(print.Slot) };
            else if (manual.GetValueOrDefault(id) is { } slot)
                manual[id] = Finish(slot);
            else
                releases.Add(id, end);

            PrintScheduleSlot Finish(PrintScheduleSlot value) => value with
            {
                ReleaseAt = end, AvailableAt = snapshot.Input.Window.HandledAt(end),
                Reason = PrintSlotReason.DuringShift
            };
        }

        void Place(PrintVisitForecast visit, bool isManual)
        {
            foreach (var printer in visit.ExtraPickups)
                Release(printer, visit.ServiceEnd);
            var cycles = new List<PrintVisitCycle>();
            foreach (var cycle in visit.Cycles)
            {
                var job = cycle.Job;
                var id = job.RunId is { } saved && !snapshot.DemandRuns.Contains(saved) ? saved : assignRun(job);
                Release(job.PrinterId, visit.ServiceEnd);
                beds.Add(job.PrinterId, id);
                var slot = new PrintScheduleSlot(job.PrinterId, visit.NotifyAt, cycle.FinishedAt,
                    null, null, PrintSlotReason.NextShiftRemoval, cycle.PrintingAt)
                {
                    OperatorStartEndsAt = visit.ServiceEnd
                };
                if (isManual)
                    manual.Add(id, slot);
                else
                    prints.Add(id, new(job.VersionId, job.MixCatalogItemId, slot));
                cycles.Add(cycle with { Job = job with { RunId = id } });
            }
            visits.Add(visit with { Cycles = cycles });
        }
    }
}
