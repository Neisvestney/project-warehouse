using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintVisitSnapshot(PrintVisitInput Input, IReadOnlySet<Guid> BlockedPrinterIds)
{
    internal IReadOnlyList<PrintVisitForecast> ManualVisits { get; init; } = [];
    internal IReadOnlyList<PrintVisitPickup> ManualPickups { get; init; } = [];
    internal IReadOnlyList<Guid> Waiting { get; init; } = [];
    internal IReadOnlyDictionary<Guid, Guid>? OpeningBeds { get; init; }
    internal IReadOnlySet<Guid> DemandRuns { get; init; } = new HashSet<Guid>();

    internal PrintVisitSnapshot ReserveDemands(TimeZoneInfo zone)
    {
        if (Input.DemandSource is not { Demands.Count: > 0 })
            return this;
        var plan = new PrintVisitPlanner(Input with { Mix = [] }).Build();
        if (plan.Visits.Count == 0)
            return this;
        var assigned = PrintVisitAssignments.Create(new(Input, BlockedPrinterIds), plan, Input.BedRunIds,
            _ => Guid.NewGuid());
        var lots = Input.ExpectedParts.ToList();
        var beds = Input.OnBeds.ToDictionary();
        var owners = Input.BedRunIds.ToDictionary();
        var ready = Input.Window.ReadyAt.ToDictionary();
        var occupied = Input.Window.OccupiedBeds.ToHashSet();
        var reservations = Input.Window.Reservations.ToList();
        var pickups = ManualPickups.ToList();
        var versions = Input.Versions.ToDictionary(v => v.Id);
        foreach (var visit in assigned.Visits)
        {
            if (visit.BeforeBreak is { } before)
                Collect(before);
            reservations.Add(new(visit.NotifyAt, visit.Cycles.Max(c => c.PreparationAt)));
            foreach (var cycle in visit.Cycles)
            {
                var printer = cycle.Job.PrinterId;
                Remove(printer, visit.ServiceEnd);
                beds[printer] = versions[cycle.Job.VersionId].Output;
                owners[printer] = cycle.Job.RunId!.Value;
                occupied.Add(printer);
                ready[printer] = cycle.FinishedAt;
            }
        }
        if (assigned.Pickup is { } final)
            Collect(final);
        var window = Input.Window with
        {
            Reservations = reservations.OrderBy(r => r.Start).ToArray(), ReadyAt = ready, OccupiedBeds = occupied
        };
        return this with
        {
            Input = Input with { ExpectedParts = lots, OnBeds = beds, BedRunIds = owners, Window = window },
            OpeningBeds = OpeningBeds ?? Input.BedRunIds, ManualVisits = [.. ManualVisits, .. assigned.Visits],
            ManualPickups = pickups, DemandRuns = assigned.Prints.Keys.ToHashSet()
        };

        void Collect(PrintVisitPickup pickup)
        {
            pickups.Add(pickup);
            reservations.Add(new(pickup.NotifyAt, pickup.ServiceEnd));
            foreach (var printer in pickup.Printers)
            {
                Remove(printer, pickup.ServiceEnd);
                occupied.Remove(printer);
                ready[printer] = pickup.ServiceEnd.AddMinutes(Input.Window.BetweenRunsMinutes);
            }
        }

        void Remove(Guid printer, DateTime end)
        {
            if (!beds.Remove(printer, out var output))
                return;
            var at = Input.Window.HandledAt(end);
            foreach (var part in output)
                lots.Add(new(part.PartId, part.Quantity, PrintSchedulePlanner.LocalDate(at, zone), owners[printer], at));
            owners.Remove(printer);
        }
    }

    internal PrintVisitSnapshot CarryForward(PrintVisitAssignments earlier,
        IReadOnlyList<PrintSchedulePlacement> anchored, TimeZoneInfo zone)
    {
        var ready = Input.Window.ReadyAt.ToDictionary();
        var occupied = Input.Window.OccupiedBeds.ToHashSet();
        var owners = Input.BedRunIds.ToDictionary();
        var beds = Input.OnBeds.ToDictionary();
        var lots = Input.ExpectedParts.ToList();
        var versions = Input.Versions.ToDictionary(v => v.Id);
        var runs = anchored.ToDictionary(p => p.Input.Run.Id, p => p.Input.Run);
        foreach (var (id, release) in earlier.ExistingReleases)
        {
            var run = runs[id];
            var unconfirmed = run.RemoteStartPending || run.RemoteStartUnconfirmed;
            Include(id, run.PrinterId, unconfirmed ? [] : run.ExpectedOutputs, release, Input.Window.HandledAt(release));
            if (unconfirmed)
                foreach (var part in run.ExpectedOutputs)
                    lots.Add(new(part.PartId, part.Quantity, DateOnly.MaxValue, id, IsUnconfirmed: true));
        }
        foreach (var (id, print) in earlier.Prints)
        {
            var slot = print.Slot;
            var parts = versions[print.VersionId].Output;
            if (slot.ReleaseAt is { } release)
                Include(id, slot.PrinterId, parts, release, slot.AvailableAt!.Value);
            else
            {
                var printer = slot.PrinterId;
                if (!ready.ContainsKey(printer) || !occupied.Add(printer))
                    throw new PrintVisitSnapshotException($"Conflicting overnight bed on printer {printer}.");
                owners.Add(printer, id);
                beds.Add(printer, parts);
                if (ready[printer] < slot.PrintEndAt)
                    ready[printer] = slot.PrintEndAt;
            }
        }
        return this with { Input = Input with
        {
            Window = Input.Window with { ReadyAt = ready, OccupiedBeds = occupied },
            BedRunIds = owners, OnBeds = beds, ExpectedParts = lots
        } };

        void Include(Guid id, Guid printer, IReadOnlyList<PrintPartQuantityDto> parts, DateTime release, DateTime at)
        {
            var after = release.AddMinutes(Input.Window.BetweenRunsMinutes);
            if (ready.TryGetValue(printer, out var start) && after > start)
                ready[printer] = after;
            foreach (var part in parts)
                lots.Add(new(part.PartId, part.Quantity, PrintSchedulePlanner.LocalDate(at, zone), id, at));
        }
    }

    internal PrintVisitSnapshot ScheduleManual(IReadOnlyList<PrintSchedulePlacement> manual,
        TimeZoneInfo zone, IReadOnlyList<Guid>? extraPickups = null)
    {
        if (manual.Count == 0)
            return this;

        var window = Input.Window;
        var visits = new List<PrintVisitForecast>();
        var pickups = new List<PrintVisitPickup>();
        var waiting = new List<Guid>();
        var blocked = BlockedPrinterIds.ToHashSet();
        var beds = Input.OnBeds.ToDictionary();
        var lots = Input.ExpectedParts.ToList();
        var owners = Input.BedRunIds.ToDictionary();
        var queue = manual.OrderBy(p => p.Slot?.StartAt ?? DateTime.MaxValue)
            .ThenBy(p => p.Input.Run.CreatedAt).ThenBy(p => p.Input.Run.Id).ToArray();
        for (var index = 0; index < queue.Length; index++)
        {
            var placement = queue[index];
            if (placement.Slot is not { } slot || GetJob(placement) is not { } job)
            {
                Wait(placement);
                continue;
            }
            var earliest = slot.StartAt.AddMinutes(-window.WalkMinutes);
            if (!window.AllowUnattendedPrinting && window.Breaks.Any(b =>
                    b.Start >= window.OperatorFreeAt && b.End <= slot.StartAt))
                ClearOccupied();
            var visitWindow = window with
            {
                OperatorFreeAt = earliest > window.OperatorFreeAt ? earliest : window.OperatorFreeAt
            };
            var simulation = new PrintVisitSimulation(visitWindow);
            var group = new List<PrintVisitJob> { job };
            if (simulation.TryAppend(group) is not { } visit)
            {
                Wait(placement);
                continue;
            }

            IReadOnlyList<Guid> extras = [];
            if (visits.Count == 0 && extraPickups is { Count: > 0 })
            {
                var pickupTrial = new PrintVisitSimulation(visitWindow);
                if (pickupTrial.TryAppend(group, extraTables: extraPickups.Count) is { } withPickup &&
                    withPickup.NotifyAt == visit.NotifyAt)
                {
                    simulation = pickupTrial;
                    visit = withPickup;
                    extras = extraPickups;
                }
            }

            var first = index;
            var printers = new HashSet<Guid> { job.PrinterId };
            while (index + 1 < queue.Length)
            {
                var next = queue[index + 1];
                // Legacy slots account for the earlier tables' service rounds.
                var roundStart = visit.ArrivalAt.AddMinutes(window.GroupMinutes(group.Count + 1) - window.ServiceMinutes);
                if (next.Slot is not { } nextSlot || nextSlot.StartAt > roundStart ||
                    GetJob(next) is not { } candidate || printers.Contains(candidate.PrinterId) ||
                    window.ReadyAt[candidate.PrinterId] > visit.NotifyAt)
                    break;

                group.Add(candidate);
                var trial = new PrintVisitSimulation(visitWindow);
                if (trial.TryAppend(group, extraTables: extras.Count) is not { } expanded ||
                    expanded.NotifyAt != visit.NotifyAt)
                    break;

                simulation = trial;
                visit = expanded;
                printers.Add(candidate.PrinterId);
                index++;
            }

            visits.Add(visit with { ExtraPickups = extras });
            window = simulation.RemainingWindow();
            if (visit.BeforeBreak is { } pickup)
                Collect(pickup);
            for (var placed = first; placed <= index; placed++)
            {
                var run = queue[placed].Input.Run;
                Remove(run.PrinterId, visit.ServiceEnd);
                beds[run.PrinterId] = run.ExpectedOutputs;
                owners[run.PrinterId] = run.Id;
            }
        }
        if (!window.AllowUnattendedPrinting && visits.Count > 0)
            ClearOccupied();
        var reservations = visits.Select(v => new PrintSchedulePeriod(v.NotifyAt, v.Cycles.Max(c => c.PreparationAt)))
            .Concat(pickups.Select(p => new PrintSchedulePeriod(p.NotifyAt, p.ServiceEnd)));
        window = window with
        {
            OperatorFreeAt = Input.Window.OperatorFreeAt,
            GatewayFreeAt = Input.Window.GatewayFreeAt,
            GatewayTimes = Input.Window.GatewayTimes,
            Reservations = window.Reservations.Concat(reservations).OrderBy(r => r.Start).ToArray()
        };
        var versions = Input.Versions.Select(v => v with
        {
            Printers = v.Printers.Where(p => !blocked.Contains(p.Id)).ToArray()
        }).ToArray();
        return new(Input with { Window = window, OnBeds = beds, BedRunIds = owners, ExpectedParts = lots, Versions = versions }, blocked)
        {
            ManualVisits = [.. ManualVisits, .. visits], ManualPickups = [.. ManualPickups, .. pickups],
            Waiting = [.. Waiting, .. waiting], OpeningBeds = OpeningBeds ?? Input.BedRunIds, DemandRuns = DemandRuns
        };

        PrintVisitJob? GetJob(PrintSchedulePlacement placement)
        {
            var run = placement.Input.Run;
            var id = run.PrinterId;
            return blocked.Contains(id) || !window.ReadyAt.ContainsKey(id) ||
                   (run.PlateVersionId ?? run.GCodeFileId) is not { } version || !Input.Files.TryGetValue(version, out var file)
                ? null
                : new(id, file.Sha256, file.Bytes, Input.PreparationMinutes[id], run.DurationMinutes, version, run.Id);
        }

        void Wait(PrintSchedulePlacement placement)
        {
            waiting.Add(placement.Input.Run.Id);
            blocked.Add(placement.Input.Run.PrinterId);
        }

        void ClearOccupied()
        {
            if (window.OccupiedBeds.Count == 0)
                return;
            if (!window.CanClearBeds())
                throw new PrintVisitSnapshotException("Cannot clear occupied beds before the break.");
            var ready = window.ReadyAt.ToDictionary();
            var pickup = window.FinalRemoval(window.OccupiedBeds.Distinct().ToDictionary(id => id, id => ready[id]),
                window.OperatorFreeAt)!;
            Collect(pickup);
            foreach (var id in pickup.Printers)
                ready[id] = pickup.ServiceEnd.AddMinutes(window.BetweenRunsMinutes);
            window = window with { ReadyAt = ready, OccupiedBeds = [], OperatorFreeAt = pickup.ServiceEnd };
        }

        void Collect(PrintVisitPickup pickup)
        {
            pickups.Add(pickup);
            foreach (var id in pickup.Printers)
                Remove(id, pickup.ServiceEnd);
        }

        void Remove(Guid id, DateTime end)
        {
            if (!beds.Remove(id, out var previous))
                return;
            var at = window.HandledAt(end);
            var owner = owners[id];
            owners.Remove(id);
            foreach (var part in previous)
                lots.Add(new(part.PartId, part.Quantity, PrintSchedulePlanner.LocalDate(at, zone), owner, at));
        }
    }

    internal static PrintVisitSnapshot? TryCreate(PrintVisitInput source, DateTime asOf,
        IReadOnlyList<PrintSchedulePlacement> commitments)
    {
        var ready = source.Window.ReadyAt.ToDictionary();
        var beds = new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>();
        var blocked = new HashSet<Guid>();
        var occupied = new HashSet<Guid>();
        var reservations = source.Window.Reservations.ToList();
        var pins = new HashSet<Guid>();
        var expected = new List<PrintPartSupply>();
        foreach (var placement in commitments)
        {
            var run = placement.Input.Run;
            var id = run.PrinterId;
            if (run.BedReleasedAt is not null)
            {
                if (run.Outcome == PrintRunOutcome.Completed)
                    IncludeExpected(placement);
                continue;
            }
            if (run.Outcome is null && (run.RemoteStartPending || run.RemoteStartUnconfirmed || run.RemoteNeedsReview ||
                run.StartedAt is null && !PrintScheduleService.CanReplanVisit(run)))
            {
                foreach (var part in run.ExpectedOutputs)
                    expected.Add(new(part.PartId, part.Quantity, DateOnly.MaxValue, run.Id, IsUnconfirmed: true));
                if (!placement.HasRemoteStartForecast)
                {
                    blocked.Add(id);
                    continue;
                }
            }
            if (run.StartedAt is null && run.Outcome is null && run.PlannedStartAt < asOf)
            {
                blocked.Add(id);
                continue;
            }
            if (run.StartedAt is null && run.Outcome is null && placement.IsPinned)
            {
                if (placement.Slot is { } prior && prior.StartAt < source.Window.Shift.Start &&
                    run.PlannedStartAt >= asOf && prior.ReleaseAt is { } released)
                {
                    IncludeExpected(placement);
                    var after = released.AddMinutes(source.Window.BetweenRunsMinutes);
                    if (ready.TryGetValue(id, out var start) && after > start)
                        ready[id] = after;
                    if (released >= source.Window.Shift.Start)
                        reservations.Add(new(released.AddMinutes(-source.Window.ServiceMinutes - source.Window.WalkMinutes), released));
                    continue;
                }
                if (!ready.ContainsKey(id) || !pins.Add(id) || !ReservePin(source, asOf, placement, reservations))
                    return null;
                IncludeExpected(placement);
                continue;
            }
            if (!ready.ContainsKey(id))
                continue;
            if (run.RemoteNeedsReview || run.RemotePrinterError || run.Outcome == PrintRunOutcome.Failed)
            {
                blocked.Add(id);
                continue;
            }
            if (run.StartedAt is null)
            {
                if (run.Outcome is null)
                    blocked.Add(id);
                continue;
            }

            var end = run.EndedAt ?? placement.Slot?.PrintEndAt;
            if (!occupied.Add(id) || end is null || placement.HasUnknownLiveRelease ||
                run.Outcome == PrintRunOutcome.Canceled || run.Outcome is null && end <= asOf)
            {
                blocked.Add(id);
                continue;
            }
            if (end > ready[id])
                ready[id] = end.Value;
            if (run.InspectedAt is null)
                beds[id] = placement.HasRemoteStartForecast ? [] : run.ExpectedOutputs;
        }

        if (pins.Overlaps(occupied) || pins.Overlaps(blocked))
            return null;
        blocked.UnionWith(pins);
        reservations.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (var i = 1; i < reservations.Count; i++)
            if (reservations[i - 1].End > reservations[i].Start)
                return null;
        foreach (var id in blocked)
        {
            ready.Remove(id);
            beds.Remove(id);
        }
        var window = source.Window with
        {
            ReadyAt = ready,
            OccupiedBeds = source.Window.OccupiedBeds.Union(occupied).ToArray(),
            Reservations = reservations,
            OperatorFreeAt = source.Window.OperatorFreeAt < asOf ? asOf : source.Window.OperatorFreeAt
        };
        var owners = commitments.Where(p => p.Input.Run is { StartedAt: not null, BedReleasedAt: null } &&
                beds.ContainsKey(p.Input.Run.PrinterId))
            .ToDictionary(p => p.Input.Run.PrinterId, p => p.Input.Run.Id);
        return new(source with { Window = window, OnBeds = beds, BedRunIds = owners, ExpectedParts = expected }, blocked);

        void IncludeExpected(PrintSchedulePlacement placement)
        {
            var run = placement.Input.Run;
            if (run.InspectedAt is not null || placement.Slot?.AvailableAt is not { } at ||
                run.RemoteStartPending || run.RemoteStartUnconfirmed || run.RemoteNeedsReview || run.RemotePrinterError ||
                source.DemandSource is not { } demand)
                return;
            var date = PrintSchedulePlanner.LocalDate(at, demand.Zone);
            foreach (var part in run.ExpectedOutputs)
                expected.Add(new(part.PartId, part.Quantity, date, run.Id, at));
        }
    }

    private static bool ReservePin(PrintVisitInput source, DateTime asOf, PrintSchedulePlacement placement,
        List<PrintSchedulePeriod> reservations)
    {
        var window = source.Window;
        var run = placement.Input.Run;
        if (placement.Issues.Count != 0 || placement.Slot is not { } slot ||
            slot.PrinterId != run.PrinterId || slot.StartAt != run.PlannedStartAt ||
            run.RemoteStartPending || run.RemoteStartUnconfirmed || run.RemoteNeedsReview || run.RemotePrinterError)
            return false;

        var call = slot.StartAt.AddMinutes(-window.WalkMinutes);
        if (call < window.ReadyAt[run.PrinterId])
            return false;
        if (call >= window.Shift.End)
            return true;
        if (call < window.Shift.Start || call < asOf || call < window.OperatorFreeAt ||
            slot.OperatorStartEndsAt is not { } serviced || serviced < window.GatewayFreeAt ||
            serviced < window.GatewayTimes.GetValueOrDefault(window.GatewayByPrinter.GetValueOrDefault(run.PrinterId)) ||
            (run.PlateVersionId ?? run.GCodeFileId) is not { } version || !source.Files.TryGetValue(version, out var file) ||
            slot.ReleaseAt is not { } release)
            return false;

        var cached = window.CachedFiles.Any(f => f.PrinterId == run.PrinterId &&
            string.Equals(f.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase));
        var transfer = cached ? 0 : PrintVisitSimulation.TransferMinutes(file.Bytes, window.BytesPerMinute);
        if (transfer > (window.Shift.End - serviced).TotalMinutes)
            return false;
        var prepared = serviced.AddMinutes(transfer);
        var completed = prepared.AddMinutes(source.PreparationMinutes[run.PrinterId]).AddMinutes(run.DurationMinutes);
        var removalCall = release.AddMinutes(-window.ServiceMinutes - window.WalkMinutes);
        if (completed > removalCall || !window.AllowUnattendedPrinting && release > window.Shift.End ||
            window.Breaks.Any(gap => gap.End > call && gap.Start < prepared ||
                gap.End > removalCall && gap.Start < release ||
                !window.AllowUnattendedPrinting && gap.End > call && gap.Start < release))
            return false;

        reservations.Add(new(call, prepared));
        if (removalCall < window.Shift.End)
            reservations.Add(new(removalCall, release));
        return true;
    }
}
