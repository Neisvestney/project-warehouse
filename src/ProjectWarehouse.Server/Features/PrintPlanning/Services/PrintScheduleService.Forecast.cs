using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    internal static (PrintDemandCalculation Coverage, bool Bounded) ForecastVisits(PrintVisitInput input,
        IReadOnlyList<PrintSchedulePlacement> placements, IEnumerable<PrintSchedulePeriod> shifts,
        IReadOnlyList<PrintSchedulePeriod> periods, IReadOnlyDictionary<Guid, DateTime> availability,
        CancellationToken ct)
    {
        var demand = input.DemandSource!;
        var ready = input.Window.ReadyAt.ToDictionary();
        var beds = new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>();
        var owners = new Dictionary<Guid, Guid>();
        var reservations = new List<PrintSchedulePeriod>();
        var commitments = new Queue<PrintSchedulePlacement>();
        var expected = demand.EstimatedParts.Where(part => part.IsUnconfirmed ||
                part.RunId is { } id && availability.ContainsKey(id))
            .Select(part => part.IsUnconfirmed ? part : part with
            {
                AvailableAt = availability[part.RunId!.Value],
                AvailableOn = PrintSchedulePlanner.LocalDate(availability[part.RunId.Value], demand.Zone)
            }).ToList();
        foreach (var row in placements.OrderBy(p => p.Slot?.StartAt))
        {
            var run = row.Input.Run;
            if (run.BedReleasedAt.HasValue)
                continue;
            if (row.Slot is not { } slot)
            {
                if (run.Outcome is null && (!CanReplanVisit(run) || run.IsSchedulePinned ||
                        run.ManualPriority == Domain.PrintRunManualPriority.BeforeDemands))
                    ready.Remove(run.PrinterId);
                continue;
            }
            if (slot.OperatorStartEndsAt is { } end)
                reservations.Add(new(slot.StartAt, end));
            if (slot.ReleaseAt is { } release)
                reservations.Add(new(release.AddMinutes(-input.Window.ServiceMinutes - input.Window.WalkMinutes), release));
            commitments.Enqueue(row);
        }

        var versions = input.Versions.ToDictionary(v => v.Id);
        var count = 0;
        var coverage = demand.Calculate(availability, maxProposedRuns: 0);
        foreach (var shift in shifts)
        {
            ct.ThrowIfCancellationRequested();
            if (!coverage.Demands.Any(row => row.ShortfallByDue > 0 &&
                    row.Demand.DueDate >= PrintSchedulePlanner.LocalDate(shift.Start, demand.Zone)))
                break;
            while (commitments.TryPeek(out var row) && row.Slot is { } slot && slot.StartAt < shift.End)
            {
                commitments.Dequeue();
                var run = row.Input.Run;
                var printer = slot.PrinterId;
                if (!ready.ContainsKey(printer))
                    continue;
                // Discard hypothetical overnight output if no pickup preceded this commitment.
                if (beds.Remove(printer))
                {
                    owners.Remove(printer);
                    ready[printer] = shift.Start;
                }
                if (slot.ReleaseAt is { } release)
                    Delay(printer, release.AddMinutes(input.Window.BetweenRunsMinutes));
                else if (!row.HasUnknownLiveRelease &&
                         (row.HasRemoteStartForecast || !run.RemoteStartPending && !run.RemoteStartUnconfirmed) &&
                         !run.RemoteNeedsReview &&
                         !run.RemotePrinterError &&
                         run.Outcome is null or Domain.PrintRunOutcome.Completed &&
                         (run.StartedAt is null || run.EndedAt.HasValue || slot.PrintEndAt > input.Window.Shift.Start))
                {
                    Delay(printer, slot.PrintEndAt);
                    beds[printer] = row.HasRemoteStartForecast ? [] : run.ExpectedOutputs;
                    owners[printer] = run.Id;
                }
                else
                    ready.Remove(printer);
            }
            foreach (var printer in ready.Keys.ToArray())
                Delay(printer, shift.Start);
            var window = input.Window with
            {
                Shift = shift, OperatorFreeAt = shift.Start, GatewayFreeAt = shift.Start,
                ReadyAt = ready, OccupiedBeds = beds.Keys.ToArray(), Breaks = ShiftBreaks(periods, shift),
                Reservations = reservations.Where(r => r.End > shift.Start && r.Start < shift.End)
                    .OrderBy(r => r.Start).ToArray()
            };
            var day = input with { Window = window, ExpectedParts = expected, OnBeds = beds, BedRunIds = owners };
            var plan = new PrintVisitPlanner(day).Build();
            coverage = PrintVisitAccounting.Evaluate(day, plan).Final;
            var assignments = PrintVisitAssignments.Create(new(day, new HashSet<Guid>()), plan, owners, _ => Guid.NewGuid());
            count += assignments.Prints.Count;
            if (count >= 5_000)
                return (coverage, true);
            foreach (var (printer, id) in owners.ToArray())
                if (assignments.ExistingReleases.TryGetValue(id, out var release))
                {
                    Include(printer, id, beds[printer], release);
                    owners.Remove(printer);
                    beds.Remove(printer);
                }
            foreach (var (id, print) in assignments.Prints)
            {
                var printer = print.Slot.PrinterId;
                var output = versions[print.VersionId].Output;
                if (print.Slot.ReleaseAt is { } release)
                    Include(printer, id, output, release);
                else
                {
                    Delay(printer, print.Slot.PrintEndAt);
                    owners.Add(printer, id);
                    beds.Add(printer, output);
                }
            }

            void Include(Guid printer, Guid id, IReadOnlyList<PrintPartQuantityDto> parts, DateTime release)
            {
                Delay(printer, release.AddMinutes(window.BetweenRunsMinutes));
                var at = window.HandledAt(release);
                foreach (var part in parts)
                    expected.Add(new(part.PartId, part.Quantity, PrintSchedulePlanner.LocalDate(at, demand.Zone), id, at));
            }
        }
        return (coverage, false);

        void Delay(Guid printer, DateTime at)
        {
            if (ready.TryGetValue(printer, out var start) && at > start)
                ready[printer] = at;
        }
    }
}
