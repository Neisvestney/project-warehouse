using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintVisitFile(string Sha256, long Bytes);
internal sealed record PrintVisitProfile(int ReserveMinutes, int VisitCost, int MixDeviationCost,
    int OperatorMinuteCost = 0);

internal sealed record PrintVisitInput(PrintVisitWindow Window,
    IReadOnlyDictionary<Guid, int> PreparationMinutes,
    IReadOnlyDictionary<Guid, PrintVisitFile> Files,
    IReadOnlyList<PrintVersionCandidate> Versions,
    IReadOnlyDictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> Recipes,
    IReadOnlyDictionary<Guid, long> Stock, IReadOnlyList<WarehousePrintMixItem> Mix,
    IReadOnlyDictionary<Guid, decimal> Carry, PrintVisitProfile Profile)
{
    internal IReadOnlyDictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> OnBeds { get; init; } =
        new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>();
    internal DateTime? NextShiftStart { get; init; }
    internal PrintDemandService.ScheduleSource? DemandSource { get; init; }
    internal IReadOnlyList<PrintPartSupply> ExpectedParts { get; init; } = [];
    internal IReadOnlyDictionary<Guid, Guid> BedRunIds { get; init; } = new Dictionary<Guid, Guid>();
    internal IReadOnlySet<Guid> ShiftMixRuns { get; init; } = new HashSet<Guid>();
}

internal sealed record PrintVisitCoverage(IReadOnlyDictionary<Guid, int> HandledInShift,
    IReadOnlyDictionary<Guid, int> Projected, long AllocatedUnits);

internal sealed record PrintVisitPlan(IReadOnlyList<PrintVisitForecast> Visits,
    IReadOnlyDictionary<Guid, long> RemovedKits, IReadOnlyDictionary<Guid, long> ProjectedKits,
    IReadOnlyDictionary<Guid, long> LeftoverParts, IReadOnlyDictionary<Guid, long> RemovedParts,
    TimeSpan Slack, decimal Score, PrintVisitCoverage? DemandCoverage)
{
    internal PrintVisitPickup? Pickup { get; init; }
    internal decimal LaborMinutes { get; init; }
}

internal sealed class PrintVisitPlanner(PrintVisitInput input)
{
    private const decimal RetainedVisitValue = 5m;
    internal IReadOnlyDictionary<Guid, long> OpeningKits { get; } = PrintVisitMix.OpeningKits(input);
    private readonly Dictionary<Guid, PrintVersionCandidate> versions = input.Versions
        .Where(v => input.Files.ContainsKey(v.Id))
        .Select(v => v with { Printers = v.Printers.Where(p => input.Window.ReadyAt.ContainsKey(p.Id))
            .OrderBy(p => p.Id).ToArray() })
        .Where(v => v.Printers.Count > 0).ToDictionary(v => v.Id);
    private readonly WarehousePrintMixItem[] products = input.Mix
        .Where(row => row.Percent > 0 && input.Recipes.GetValueOrDefault(row.CatalogItemId)?.Count > 0)
        .OrderBy(row => row.CatalogItemId).ToArray();
    private readonly PrintVisitDemand? demand = input.DemandSource is { Demands.Count: > 0 } source
        ? new(source, input.Stock, input.ExpectedParts) : null;
    private readonly Dictionary<Guid, long> expectedParts = input.ExpectedParts
        .Where(p => !p.IsUnconfirmed && p.AvailableOn != DateOnly.MaxValue)
        .GroupBy(p => p.PartId).ToDictionary(g => g.Key, g => g.Sum(p => p.Quantity));
    private readonly PrintDemandDto[] priorities = input.DemandSource?.Demands.Select(d => d.Demand)
        .OrderByDescending(d => d.Priority).ThenBy(d => d.DueDate).ThenBy(d => d.CreatedAt).ThenBy(d => d.Id)
        .ToArray() ?? [];

    internal long Shortfall(PrintVisitPlan plan) => demand?.OpeningCoverage.Sum(row =>
        Math.Max(0L, row.ShortfallByDue -
            (plan.DemandCoverage?.HandledInShift.GetValueOrDefault(row.Demand.Id) ?? 0))) ?? 0;

    internal PrintVisitPlan Build()
    {
        if (!input.Window.CanClearBeds())
            throw new PrintVisitSnapshotException("Occupied beds cannot be cleared within the attended shift.");
        return Search(input.Window, null, []);
    }

    internal PrintVisitPlan? StartReadyGroup(IReadOnlyList<PrintVisitForecast> pending, DateTime now,
        IReadOnlySet<Guid> confirmedReady)
    {
        var window = input.Window;
        if (pending.Count == 0 || now < window.Shift.Start || now >= window.Shift.End ||
            now < window.OperatorFreeAt)
            return null;

        var (ready, deferred) = SplitFirst(pending, id => confirmedReady.Contains(id) &&
            window.ReadyAt.TryGetValue(id, out var time) && time <= now);
        var jobs = Refresh(ready);
        var simulation = new PrintVisitSimulation(window with { OperatorFreeAt = now });
        if (jobs is not { Length: > 0 } || simulation.TryAppend(jobs, now, alreadyPresent: true) is not { } started)
            return null;
        return Search(simulation.RemainingWindow(), started, deferred);
    }

    internal PrintVisitPlan? ChangeEnd(IReadOnlyList<PrintVisitForecast> pending, bool firstCalled,
        DateTime now, DateTime end)
    {
        var window = input.Window;
        if (end <= now || end <= window.Shift.Start || end < window.OperatorFreeAt ||
            end < window.GatewayFreeAt || window.GatewayTimes.Values.Any(at => at > end) ||
            window.Reservations.Any(r => r.End > end))
            return null;
        var updated = window with
        {
            Shift = window.Shift with { End = end },
            OperatorFreeAt = now > window.OperatorFreeAt ? now : window.OperatorFreeAt
        };
        return new PrintVisitPlanner(input with { Window = updated }).Replan(pending, firstCalled);
    }

    internal PrintVisitPlan? Replan(IReadOnlyList<PrintVisitForecast> pending, bool firstCalled, bool resetFuture = false)
    {
        if (!input.Window.CanClearBeds())
            return null;
        if (!firstCalled)
            return Search(input.Window, null, resetFuture ? [] : pending);
        if (pending.Count == 0)
            return null;

        var window = input.Window;
        var first = pending[0];
        var (ready, deferred) = SplitFirst(resetFuture ? [first] : pending, id => window.ReadyAt.TryGetValue(id, out var time) &&
            (time <= first.NotifyAt || !window.OccupiedBeds.Contains(id) &&
                window.BedReleaseReadyAt.GetValueOrDefault(id) == time));
        var simulation = new PrintVisitSimulation(window);
        var jobs = Refresh(ready);
        if (jobs is not { Length: > 0 } || simulation.TryAppend(jobs, ready.NotifyAt,
                alreadyPresent: ready.ArrivalAt == ready.NotifyAt, resumeCalled: true) is not { } locked)
            return null;
        return Search(simulation.RemainingWindow(), locked, deferred);
    }

    private (PrintVisitForecast Ready, PrintVisitForecast[] Deferred) SplitFirst(
        IReadOnlyList<PrintVisitForecast> pending, Func<Guid, bool> isReady)
    {
        var first = pending[0];
        var ready = new List<PrintVisitCycle>();
        var deferred = new List<PrintVisitCycle>();
        foreach (var cycle in first.Cycles)
            (isReady(cycle.Job.PrinterId) ? ready : deferred).Add(cycle);
        var rest = pending.Skip(1).ToList();
        if (deferred.Count > 0)
        {
            var notify = deferred.Min(c => input.Window.ReadyAt.GetValueOrDefault(c.Job.PrinterId, DateTime.MaxValue));
            rest.Add(first with { NotifyAt = notify > first.NotifyAt ? notify : first.NotifyAt, Cycles = deferred });
        }
        return (first with { Cycles = ready }, rest.OrderBy(visit => visit.NotifyAt).ToArray());
    }

    internal PrintVisitPlan? ReplanAroundConflict(IReadOnlyList<PrintVisitForecast> pending)
    {
        var blocked = pending[0].Cycles.Select(cycle => cycle.Job.PrinterId).ToHashSet();
        var versions = input.Versions.Select(version => version with
        {
            Printers = version.Printers.Where(printer => !blocked.Contains(printer.Id)).ToArray()
        }).ToArray();
        return new PrintVisitPlanner(input with { Versions = versions }).Replan(pending.Skip(1).ToArray(), false);
    }

    private PrintVisitJob[]? Refresh(PrintVisitForecast visit)
    {
        var jobs = new List<PrintVisitJob>();
        foreach (var cycle in visit.Cycles)
        {
            var job = cycle.Job;
            if (!versions.TryGetValue(job.VersionId, out var version) ||
                !version.Printers.Any(printer => printer.Id == job.PrinterId))
                return null;
            var file = input.Files[version.Id];
            jobs.Add(new(job.PrinterId, file.Sha256, file.Bytes, input.PreparationMinutes[job.PrinterId],
                version.DurationMinutes, version.Id, job.RunId, job.MixCatalogItemId));
        }
        return jobs.ToArray();
    }

    private PrintVisitPlan Search(PrintVisitWindow window, PrintVisitForecast? locked,
        IReadOnlyList<PrintVisitForecast> pending)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(window.ServiceMinutes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(window.OperatorCount);
        ArgumentOutOfRangeException.ThrowIfNegative(input.Profile.ReserveMinutes);
        ArgumentOutOfRangeException.ThrowIfNegative(input.Profile.VisitCost);
        ArgumentOutOfRangeException.ThrowIfNegative(input.Profile.MixDeviationCost);
        ArgumentOutOfRangeException.ThrowIfNegative(input.Profile.OperatorMinuteCost);
        var best = Evaluate(locked is null ? [] : [locked]);
        if (versions.Count == 0 || products.Length == 0 && demand is null)
            return best;

        var candidates = versions.Values.Select(v => v with
        {
            Printers = v.Printers.Where(p => CanStart(window, v, p.Id)).ToArray()
        }).Where(v => v.Printers.Count > 0).ToArray();
        if (candidates.Length == 0)
            return best;
        var printers = candidates.SelectMany(v => v.Printers).Select(p => p.Id).Distinct().Count();
        var minutes = (window.Shift.End - (window.OperatorFreeAt > window.Shift.Start
            ? window.OperatorFreeAt : window.Shift.Start)).TotalMinutes;
        if (minutes <= 0)
            return best;
        var serviceCapacity = window.ServiceMinutes == 0 ? double.PositiveInfinity :
            Math.Floor(minutes / window.ServiceMinutes) * Math.Min(window.OperatorCount, printers);
        var limit = (int)Math.Min(serviceCapacity,
            printers * (1 + minutes / candidates.Min(v => v.DurationMinutes)));
        var committed = best.ProjectedKits.Values.Sum() - OpeningKits.Values.Sum();
        var carry = products.ToDictionary(p => p.CatalogItemId, p =>
            input.Carry.GetValueOrDefault(p.CatalogItemId) + committed * (decimal)p.Percent / 100
            - best.ProjectedKits[p.CatalogItemId] + OpeningKits.GetValueOrDefault(p.CatalogItemId));
        var fixedJobs = locked?.Cycles.Select(c => versions[c.Job.VersionId]).ToArray() ?? [];
        var expected = input.OnBeds.Values.Concat(fixedJobs.Select(v => v.Output)).SelectMany(parts => parts).ToArray();
        var priority = demand?.Propose(candidates, expected, limit) ?? [];
        var stock = best.LeftoverParts.ToDictionary();
        if (priority.Count > 0)
        {
            var ledger = demand!.CreateLedger();
            var incoming = expected.GroupBy(p => p.PartId).ToDictionary(g => g.Key, g => g.Sum(p => (long)p.Quantity));
            ledger.Allocate(incoming);
            var output = priority.SelectMany(v => v.Output).GroupBy(p => p.PartId)
                .ToDictionary(g => g.Key, g => g.Sum(p => (long)p.Quantity));
            ledger.Allocate(output);
            foreach (var (id, value) in output)
                stock[id] = stock.GetValueOrDefault(id) + value;
            var extra = products.ToDictionary(p => p.CatalogItemId,
                p => PrintVisitMix.ConsumeKits(input.Recipes[p.CatalogItemId], stock));
            var total = extra.Values.Sum();
            foreach (var product in products)
                carry[product.CatalogItemId] += total * (decimal)product.Percent / 100 - extra[product.CatalogItemId];
        }
        var pool = priority.Concat(PrintVisitMix.Build(candidates, input.Recipes, stock, products,
            carry, limit - priority.Count)).ToList();
        if (pending.Count > 0)
        {
            var replay = new PrintVisitSimulation(window);
            var kept = best.Visits.ToList();
            var allowed = pool.CountBy(v => (v.Id, v.MixCatalogItemId)).ToDictionary();
            var queue = new PriorityQueue<PrintVisitJob[], (DateTime NotifyAt, int Order)>();
            var order = 0;
            foreach (var visit in pending)
                if (Refresh(visit) is { } jobs)
                    queue.Enqueue(jobs, (visit.NotifyAt, order++));
            while (queue.TryDequeue(out var group, out var time))
            {
                var target = time.NotifyAt > replay.AvailableAt ? time.NotifyAt : replay.AvailableAt;
                var available = group.Where(job => replay.ReadyAt(job.PrinterId) <= target).ToArray();
                if (available.Length < group.Length)
                {
                    var delayed = group.Where(job => replay.ReadyAt(job.PrinterId) > target).ToArray();
                    var nextReady = delayed.Min(job => replay.ReadyAt(job.PrinterId));
                    if (nextReady < window.Shift.End)
                        queue.Enqueue(delayed, (nextReady, order++));
                }
                if (available.Length == 0)
                    continue;
                var required = available.CountBy(job => (job.VersionId, job.MixCatalogItemId)).ToArray();
                if (required.Any(row => allowed.GetValueOrDefault(row.Key) < row.Value))
                    continue;
                var next = replay.TryAppend(available, notBefore: target) ?? replay.TryAppend(available);
                if (next is null)
                    continue;
                foreach (var row in required)
                    allowed[row.Key] -= row.Value;
                kept.Add(next);
            }
            var existing = Evaluate(kept);
            if (Better(existing, best, pending))
                best = existing;
        }
        for (var count = pool.Count; count > 0; count--)
        {
            var sorted = pool.Take(count).OrderBy(v => v.DurationMinutes).ToArray();
            var day = Math.Max(0, count - printers);
            if (sorted.Take(day).Sum(v => (long)v.DurationMinutes) > minutes * printers)
                continue;
            if (demand is null && UpperBound([.. sorted, .. fixedJobs]) + pending.Count * RetainedVisitValue < best.Score)
                break;
            if (priority.Count > 0)
                sorted = pool.Take(count).ToArray();
            else
                Array.Reverse(sorted, day, count - day);
            var candidate = Optimize(window, locked, sorted, printers, pending);
            if (candidate is not null && (Better(candidate, best, pending) || best.Visits.Count == 0 && best.Pickup is null))
                best = candidate;
        }
        best = PolishTiming(window, locked, best, pending);
        best = AdvanceLastVisit(window, locked, best);
        return CompactOpeningVisits(window, locked, best);
    }

    internal PrintVisitPlan AdvanceLastVisit(PrintVisitWindow window, PrintVisitForecast? locked, PrintVisitPlan plan)
    {
        var visits = plan.Visits;
        if (!window.AllowUnattendedPrinting || visits.Count < (locked is null ? 2 : 3) || plan.Pickup is not null)
            return plan;

        var day = visits[^2];
        var last = visits[^1];
        var night = last.Cycles.ToDictionary(c => c.Job.PrinterId, c => c.Job);
        var finishes = last.Cycles.ToDictionary(c => c.Job.PrinterId, c => c.FinishedAt);
        var swaps = new Dictionary<Guid, PrintVisitJob>();
        var best = plan;
        var idle = Idle(day, last);
        foreach (var cycle in day.Cycles.OrderByDescending(c => c.FinishedAt))
        {
            var job = cycle.Job;
            if (!night.TryGetValue(job.PrinterId, out var shorter))
                continue;
            if (shorter.DurationMinutes >= job.DurationMinutes)
                break;
            swaps.Add(job.PrinterId, job);
            var simulation = new PrintVisitSimulation(window);
            for (var i = locked is null ? 0 : 1; i < visits.Count - 2; i++)
                if (simulation.TryAppend(visits[i].Cycles.Select(c => c.Job).ToArray(),
                        notBefore: visits[i].NotifyAt) is not { } replay || replay.NotifyAt != visits[i].NotifyAt)
                    return best;
            var earlier = simulation.TryAppend(day.Cycles.Select(c => swaps.ContainsKey(c.Job.PrinterId)
                ? night[c.Job.PrinterId] : c.Job).ToArray(), notBefore: day.NotifyAt);
            if (earlier is null || earlier.NotifyAt != day.NotifyAt)
                continue;
            var final = simulation.TryAppend(last.Cycles.Select(c => swaps.GetValueOrDefault(c.Job.PrinterId, c.Job)).ToArray());
            if (final is null || final.NotifyAt >= best.Visits[^1].NotifyAt || Idle(earlier, final) >= idle)
                continue;
            if (final.Cycles.Any(c => c.FinishedAt > finishes[c.Job.PrinterId] &&
                    c.FinishedAt > (input.NextShiftStart ?? window.Shift.End)))
                continue;
            var candidate = Evaluate([.. visits.Take(visits.Count - 2), earlier, final]);
            if (candidate.Pickup is not null || candidate.LaborMinutes > plan.LaborMinutes ||
                candidate.Slack < plan.Slack || !SameCounts(candidate.ProjectedKits, plan.ProjectedKits) ||
                !SameCounts(candidate.LeftoverParts, plan.LeftoverParts))
                continue;
            if (plan.DemandCoverage is { } previous && candidate.DemandCoverage is { } next &&
                (next.AllocatedUnits < previous.AllocatedUnits ||
                 previous.HandledInShift.Any(p => next.HandledInShift.GetValueOrDefault(p.Key) < p.Value) ||
                 previous.Projected.Any(p => next.Projected.GetValueOrDefault(p.Key) < p.Value)))
                continue;
            best = candidate;
            idle = Idle(earlier, final);
        }
        return best;

        long Idle(PrintVisitForecast first, PrintVisitForecast second) =>
            first.Cycles.Where(c => night.ContainsKey(c.Job.PrinterId)).Sum(c => (second.NotifyAt - c.FinishedAt).Ticks);
    }

    private PrintVisitPlan CompactOpeningVisits(PrintVisitWindow window, PrintVisitForecast? locked, PrintVisitPlan plan)
    {
        var ranks = versions.Values.SelectMany(v => v.Printers)
            .DistinctBy(p => p.Id).OrderBy(p => p.Name, SortExtensions.InventoryNumberComparer).ThenBy(p => p.Id)
            .Select((printer, rank) => (printer.Id, rank)).ToDictionary(p => p.Id, p => p.rank);
        var opening = window.OperatorFreeAt > window.Shift.Start ? window.OperatorFreeAt : window.Shift.Start;
        var prefix = locked is null ? 0 : 1;
        var seen = new HashSet<Guid>();
        var openingVisits = plan.Visits.Skip(prefix).TakeWhile(visit => visit.BeforeBreak is null &&
            visit.Cycles.All(c => window.ReadyAt[c.Job.PrinterId] <= opening && seen.Add(c.Job.PrinterId))).Count();
        if (openingVisits == 0)
            return plan;

        var occupied = window.OccupiedBeds.Concat(input.OnBeds.Keys).ToHashSet();
        var fixedPrinters = plan.Visits.Take(prefix).SelectMany(v => v.Cycles)
            .Select(c => c.Job.PrinterId).ToHashSet();
        var movable = ranks.Keys.Where(id => window.ReadyAt[id] <= opening && !fixedPrinters.Contains(id)).ToArray();
        var cost = Spread(plan.Visits);
        while (cost != (0L, 0L))
        {
            PrintVisitPlan? improvement = null;
            for (var i = 0; i < movable.Length; i++)
                for (var j = i + 1; j < movable.Length; j++)
                {
                    var left = movable[i];
                    var right = movable[j];
                    if (occupied.Contains(left) != occupied.Contains(right))
                        continue;
                    var next = Spread(plan.Visits, left, right);
                    if (next.CompareTo(cost) >= 0 || Swap(left, right) is not { } candidate)
                        continue;
                    improvement = candidate;
                    cost = next;
                }
            if (improvement is null)
                break;
            plan = improvement;
        }
        return plan;

        (long Gaps, long Distance) Spread(IReadOnlyList<PrintVisitForecast> visits, Guid? left = null, Guid? right = null)
        {
            long gaps = 0;
            long distance = 0;
            foreach (var visit in visits.Skip(prefix).Take(openingVisits))
            {
                var indices = visit.Cycles.Select(c => ranks[Target(c.Job.PrinterId, left, right)]).Order().ToArray();
                gaps += indices[^1] - indices[0] + 1 - indices.Length;
                for (var i = 1; i < indices.Length; i++)
                    distance += (long)(indices[i] - indices[i - 1] - 1) * i * (indices.Length - i);
            }
            return (gaps, distance);
        }

        PrintVisitPlan? Swap(Guid left, Guid right)
        {
            var simulation = new PrintVisitSimulation(window);
            var visits = plan.Visits.Take(prefix).ToList();
            foreach (var visit in plan.Visits.Skip(prefix))
            {
                var jobs = new List<PrintVisitJob>(visit.Cycles.Count);
                foreach (var cycle in visit.Cycles)
                {
                    var job = cycle.Job;
                    var id = Target(job.PrinterId, left, right);
                    if (id != job.PrinterId && !versions[job.VersionId].Printers.Any(p => p.Id == id))
                        return null;
                    jobs.Add(job with { PrinterId = id, PreparationMinutes = input.PreparationMinutes[id] });
                }
                if (simulation.TryAppend(jobs, notBefore: visit.NotifyAt) is not { } next || next.NotifyAt != visit.NotifyAt ||
                    next.ServiceEnd != visit.ServiceEnd || !SamePickup(next.BeforeBreak, visit.BeforeBreak) ||
                    !next.Cycles.Zip(visit.Cycles).All(pair => pair.First == pair.Second with { Job = pair.First.Job }))
                    return null;
                visits.Add(next);
            }
            var candidate = Evaluate(visits);
            return candidate.Score == plan.Score && candidate.LaborMinutes == plan.LaborMinutes &&
                SamePickup(candidate.Pickup, plan.Pickup) &&
                SameCounts(candidate.RemovedKits, plan.RemovedKits) && SameCounts(candidate.ProjectedKits, plan.ProjectedKits) &&
                SameCounts(candidate.RemovedParts, plan.RemovedParts) && SameCounts(candidate.LeftoverParts, plan.LeftoverParts) &&
                !Better(plan, candidate) ? candidate : null;
        }

        static Guid Target(Guid id, Guid? left, Guid? right) => id == left ? right!.Value : id == right ? left!.Value : id;

        static bool SamePickup(PrintVisitPickup? left, PrintVisitPickup? right) => left is null ? right is null :
            right is not null && left.NotifyAt == right.NotifyAt && left.ServiceEnd == right.ServiceEnd &&
            left.Printers.Count == right.Printers.Count;

    }

    private static bool SameCounts(IReadOnlyDictionary<Guid, long> left, IReadOnlyDictionary<Guid, long> right) =>
        left.Count == right.Count && left.All(row => right.TryGetValue(row.Key, out var value) && row.Value == value);

    private bool Better(PrintVisitPlan candidate, PrintVisitPlan current,
        IReadOnlyList<PrintVisitForecast>? pending = null)
    {
        if (candidate.DemandCoverage is { } next && current.DemandCoverage is { } previous)
        {
            var date = PrintSchedulePlanner.LocalDate(input.Window.Shift.End, input.DemandSource!.Zone);
            foreach (var row in priorities)
            {
                if (row.DueDate <= date)
                {
                    var ready = next.HandledInShift.GetValueOrDefault(row.Id)
                        .CompareTo(previous.HandledInShift.GetValueOrDefault(row.Id));
                    if (ready != 0)
                        return ready > 0;
                }
                var projected = next.Projected.GetValueOrDefault(row.Id)
                    .CompareTo(previous.Projected.GetValueOrDefault(row.Id));
                if (projected != 0)
                    return projected > 0;
            }
            if (next.AllocatedUnits != previous.AllocatedUnits)
                return next.AllocatedUnits > previous.AllocatedUnits;
        }
        var comparison = candidate.Score - current.Score;
        if (pending is { Count: > 0 })
        {
            var retained = RetainedTimes(candidate.Visits, pending) - RetainedTimes(current.Visits, pending);
            if (retained != 0)
            {
                if (comparison == 0 || SameCounts(candidate.RemovedKits, current.RemovedKits) &&
                    SameCounts(candidate.ProjectedKits, current.ProjectedKits) &&
                    SameCounts(candidate.RemovedParts, current.RemovedParts) &&
                    SameCounts(candidate.LeftoverParts, current.LeftoverParts))
                {
                    var adjusted = comparison + retained * RetainedVisitValue;
                    return adjusted == 0 ? retained > 0 : adjusted > 0;
                }
            }
        }
        if (comparison != 0)
            return comparison > 0;
        return CadenceDeviation(candidate.Visits) < CadenceDeviation(current.Visits);
    }

    private static int RetainedTimes(IReadOnlyList<PrintVisitForecast> visits, IReadOnlyList<PrintVisitForecast> pending)
    {
        var index = 0;
        var retained = 0;
        foreach (var visit in visits)
        {
            while (index < pending.Count && pending[index].NotifyAt < visit.NotifyAt)
                index++;
            if (index < pending.Count && pending[index].NotifyAt == visit.NotifyAt)
            {
                retained++;
                index++;
            }
        }
        return retained;
    }

    internal static double CadenceDeviation(IReadOnlyList<PrintVisitForecast> visits)
    {
        if (visits.Count < 3)
            return 0;
        var target = (visits[^1].NotifyAt - visits[0].NotifyAt).TotalMinutes / (visits.Count - 1);
        var deviation = 0d;
        for (var index = 1; index < visits.Count; index++)
            deviation += Math.Abs((visits[index].NotifyAt - visits[index - 1].NotifyAt).TotalMinutes - target);
        return deviation / (visits.Count - 1);
    }

    private PrintVisitPlan PolishTiming(PrintVisitWindow window, PrintVisitForecast? locked,
        PrintVisitPlan plan, IReadOnlyList<PrintVisitForecast> pending)
    {
        if (CadenceDeviation(plan.Visits) == 0)
            return plan;

        var savedTimes = pending.Select(visit => visit.NotifyAt).ToHashSet();
        for (var index = 1; index < plan.Visits.Count - 1; index++)
        {
            var current = plan.Visits[index].NotifyAt;
            if (savedTimes.Contains(current))
                continue;
            var previous = plan.Visits[index - 1].NotifyAt;
            var next = plan.Visits[index + 1].NotifyAt;
            var change = previous + (next - previous) / 2 - current;
            while (change.Duration() >= TimeSpan.FromMinutes(1))
            {
                var adjusted = MoveVisit(index, current + change);
                if (adjusted is not null && Better(adjusted, plan, pending))
                {
                    plan = adjusted;
                    break;
                }
                change /= 2;
            }
        }
        return plan;

        PrintVisitPlan? MoveVisit(int moved, DateTime target)
        {
            var prefix = locked is null ? 0 : 1;
            var simulation = new PrintVisitSimulation(window);
            var visits = plan.Visits.Take(prefix).ToList();
            for (var index = prefix; index < plan.Visits.Count; index++)
            {
                var old = plan.Visits[index];
                var preferred = index == moved ? target : old.NotifyAt;
                var visit = simulation.TryAppend(old.Cycles.Select(c => c.Job).ToArray(), notBefore: preferred);
                if (visit is null || index != moved && visit.NotifyAt != preferred)
                    return null;
                visits.Add(visit);
            }
            return Evaluate(visits);
        }
    }

    private PrintVisitPlan? Optimize(PrintVisitWindow window, PrintVisitForecast? locked,
        PrintVersionCandidate[] sorted, int printers, IReadOnlyList<PrintVisitForecast> pending)
    {
        var count = sorted.Length;
        var random = new Random(count);
        PrintVisitPlan? local = null;
        var order = sorted;
        int[] sizes = [];
        for (var width = Math.Min(printers, count); width > 0; width--)
        {
            var groups = Enumerable.Range(0, (count + width - 1) / width)
                .Select(i => Math.Min(width, count - i * width)).ToArray();
            TryCandidate(sorted, groups);
            if (count > printers && printers % width != 0)
            {
                var waves = new List<int>();
                for (var left = count; left > 0; left -= printers)
                {
                    var wave = Math.Min(printers, left);
                    while (wave > width)
                    {
                        waves.Add(width);
                        wave -= width;
                    }
                    waves.Add(wave);
                }
                TryCandidate(sorted, waves.ToArray());
            }
        }

        if (local is null)
            return null;
        for (var i = sizes.Length - 1; i > 0; i--)
        {
            if (sizes[i - 1] + sizes[i] > printers)
                continue;
            var merged = sizes.ToList();
            merged[i - 1] += merged[i];
            merged.RemoveAt(i);
            TryCandidate(order, merged.ToArray());
        }
        for (var step = 0; step < 96; step++)
        {
            var jobs = order.ToArray();
            var groups = sizes.ToList();
            var index = random.Next(groups.Count);
            if (step % 3 == 0 && groups.Count > 1)
            {
                index = Math.Min(index, groups.Count - 2);
                var total = groups[index] + groups[index + 1];
                var first = random.Next(Math.Max(1, total - printers), Math.Min(printers, total) + 1);
                groups[index] = first;
                if (first == total)
                    groups.RemoveAt(index + 1);
                else
                    groups[index + 1] = total - first;
            }
            else if (step % 3 == 1 && groups[index] > 1)
            {
                var split = random.Next(1, groups[index]);
                groups[index] -= split;
                groups.Insert(index, split);
            }
            else
            {
                var a = random.Next(count);
                var b = random.Next(count);
                (jobs[a], jobs[b]) = (jobs[b], jobs[a]);
            }
            TryCandidate(jobs, groups.ToArray());
        }
        for (var i = 1; i < sizes.Length; i++)
        {
            var pair = sizes[i - 1] + sizes[i];
            for (var left = Math.Max(1, pair - printers); left < pair && left <= printers; left++)
            {
                if (left == sizes[i - 1])
                    continue;
                var adjusted = sizes.ToArray();
                adjusted[i - 1] = left;
                adjusted[i] = pair - left;
                TryCandidate(order, adjusted);
            }
            if (pair <= printers)
            {
                var merged = sizes.ToList();
                merged[i - 1] = pair;
                merged.RemoveAt(i);
                TryCandidate(order, merged.ToArray());
            }
        }

        void TryCandidate(PrintVersionCandidate[] jobs, int[] groups)
        {
            var visits = Schedule(window, jobs, groups);
            if (visits is null)
                return;
            if (locked is not null)
                visits.Insert(0, locked);
            var plan = Evaluate(visits);
            if (local is not null && !Better(plan, local, pending))
                return;
            local = plan;
            order = jobs;
            sizes = groups;
        }
        return local;
    }

    private bool CanStart(PrintVisitWindow window, PrintVersionCandidate version, Guid printerId)
    {
        var file = input.Files[version.Id];
        var job = new PrintVisitJob(printerId, file.Sha256, file.Bytes,
            input.PreparationMinutes[printerId], version.DurationMinutes, version.Id);
        return new PrintVisitSimulation(window).TryAppend([job]) is not null;
    }

    private decimal UpperBound(PrintVersionCandidate[] jobs)
    {
        var parts = input.Stock.ToDictionary();
        foreach (var (id, quantity) in expectedParts)
            parts[id] = parts.GetValueOrDefault(id) + quantity;
        foreach (var output in jobs.Select(job => job.Output).Concat(input.OnBeds.Values))
            foreach (var part in output)
                parts[part.PartId] = parts.GetValueOrDefault(part.PartId) + part.Quantity;
        var kits = products.Sum(p => (decimal)PrintVisitMix.CountKits(input.Recipes[p.CatalogItemId], parts));
        return kits * 120 + jobs.Length * 5m + jobs.Sum(job => (decimal)job.DurationMinutes) / 100;
    }

    private List<PrintVisitForecast>? Schedule(PrintVisitWindow window, PrintVersionCandidate[] jobs, int[] sizes)
    {
        var simulation = new PrintVisitSimulation(window);
        var visits = new List<PrintVisitForecast>(sizes.Length);
        var offset = 0;
        var used = new HashSet<Guid>();
        foreach (var size in sizes)
        {
            used.Clear();
            var group = new PrintVisitJob[size];
            for (var i = 0; i < size; i++)
            {
                var version = jobs[offset++];
                var file = input.Files[version.Id];
                Guid? selected = null;
                foreach (var printer in version.Printers)
                {
                    if (used.Contains(printer.Id))
                        continue;
                    if (selected is not { } current || simulation.ReadyAt(printer.Id) < simulation.ReadyAt(current) ||
                        simulation.ReadyAt(printer.Id) == simulation.ReadyAt(current) &&
                        simulation.Cached(printer.Id, file.Sha256) && !simulation.Cached(current, file.Sha256))
                        selected = printer.Id;
                }
                if (selected is not { } id)
                    return null;
                used.Add(id);
                group[i] = new(id, file.Sha256, file.Bytes, input.PreparationMinutes[id],
                    version.DurationMinutes, version.Id, MixCatalogItemId: version.MixCatalogItemId);
            }
            if (simulation.TryAppend(group) is not { } visit)
                return null;
            visits.Add(visit);
        }
        return visits;
    }

    private PrintVisitPickup? FindPickup(IReadOnlyList<PrintVisitForecast> visits,
        Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> beds, Dictionary<Guid, long> missing)
    {
        if (missing.Count == 0 || beds.Count == 0)
            return null;
        var window = input.Window;
        var ready = window.ReadyAt.ToDictionary();
        foreach (var visit in visits)
            foreach (var cycle in visit.Cycles)
                ready[cycle.Job.PrinterId] = cycle.FinishedAt;
        var selected = new List<Guid>();
        var notify = visits.Count == 0 ? window.OperatorFreeAt : visits[^1].ServiceEnd;
        var end = notify;
        foreach (var id in beds.Keys.OrderBy(id => ready[id]).ThenBy(id => id))
        {
            if (!beds[id].Any(p => missing.GetValueOrDefault(p.PartId) > 0))
                continue;
            var call = ready[id] > notify ? ready[id] : notify;
            var duration = window.WalkMinutes + window.GroupMinutes(selected.Count + 1);
            foreach (var reservation in window.Unavailable)
                if (reservation.End > call && reservation.Start < call.AddMinutes(duration))
                    call = reservation.End;
            var finish = call.AddMinutes(duration);
            var handled = window.HandledAt(finish);
            if (handled > window.Shift.End)
                break;
            if (selected.Count > 0 && PrintSchedulePlanner.LocalDate(handled, input.DemandSource!.Zone) >
                PrintSchedulePlanner.LocalDate(window.HandledAt(end), input.DemandSource.Zone))
                break;
            selected.Add(id);
            foreach (var part in beds[id])
                if (missing.ContainsKey(part.PartId))
                    missing[part.PartId] -= part.Quantity;
            notify = call;
            end = finish;
        }
        return selected.Count == 0 ? null : new(notify, end, selected);
    }

    internal PrintVisitPlan Evaluate(IReadOnlyList<PrintVisitForecast> visits)
    {
        var parts = (demand?.FreeParts ?? input.Stock).ToDictionary();
        var ledger = demand?.CreateLedger();
        var handled = ledger?.Covered();
        var beds = input.OnBeds.ToDictionary();
        var finalDurations = new Dictionary<Guid, int>();
        var kits = products.ToDictionary(p => p.CatalogItemId, _ => 0L);
        Assemble();
        foreach (var product in products)
            kits[product.CatalogItemId] = 0;
        var runs = 0;
        var extraVisits = 0;
        var extraLabor = 0m;
        foreach (var visit in visits)
        {
            if (visit.BeforeBreak is { } removal)
            {
                Collect(removal);
                extraVisits++;
                extraLabor += input.Window.LaborMinutes(removal.Printers.Count, input.Window.WalkMinutes);
            }
            foreach (var cycle in visit.Cycles)
            {
                if (beds.TryGetValue(cycle.Job.PrinterId, out var previous))
                    Add(previous);
                beds[cycle.Job.PrinterId] = versions[cycle.Job.VersionId].Output;
                finalDurations[cycle.Job.PrinterId] = cycle.Job.DurationMinutes;
                runs++;
            }
            Assemble();
            RecordHandled(visit.ServiceEnd);
        }
        PrintVisitPickup? pickup;
        if (input.Window.AllowUnattendedPrinting)
            pickup = ledger is null ? null : FindPickup(visits, beds, ledger.Missing());
        else
        {
            var window = input.Window;
            var ready = window.OccupiedBeds.Where(window.ReadyAt.ContainsKey)
                .ToDictionary(id => id, id => window.ReadyAt[id]);
            foreach (var visit in visits)
            {
                if (visit.BeforeBreak is not null)
                    ready.Clear();
                foreach (var cycle in visit.Cycles)
                    ready[cycle.Job.PrinterId] = cycle.FinishedAt;
            }
            pickup = window.FinalRemoval(ready, visits.Count == 0 ? window.OperatorFreeAt : visits[^1].ServiceEnd);
        }
        if (pickup is not null)
            Collect(pickup);

        void Collect(PrintVisitPickup removal)
        {
            foreach (var id in removal.Printers)
            {
                if (beds.Remove(id, out var output))
                    Add(output);
                finalDurations.Remove(id);
            }
            Assemble();
            RecordHandled(removal.ServiceEnd);
        }
        var removed = kits.ToDictionary();
        var removedParts = parts.ToDictionary();
        foreach (var job in beds.Values)
            Add(job);
        Assemble(includeExpected: true);
        var total = kits.Values.Sum();
        var shiftTotal = total - OpeningKits.Values.Sum();
        var deviation = products.Sum(p => Math.Abs(kits[p.CatalogItemId] - OpeningKits.GetValueOrDefault(p.CatalogItemId) -
            shiftTotal * (decimal)p.Percent / 100 - input.Carry.GetValueOrDefault(p.CatalogItemId)));
        var end = visits.Count == 0 ? input.Window.OperatorFreeAt :
            visits.Max(v => v.Cycles.Max(c => c.PreparationAt));
        foreach (var time in input.Window.GatewayTimes.Values)
            if (time > end)
                end = time;
        if (end < input.Window.Shift.Start)
            end = input.Window.Shift.Start;
        if (end < input.Window.GatewayFreeAt)
            end = input.Window.GatewayFreeAt;
        foreach (var reservation in input.Window.Reservations)
            if (reservation.End > end)
                end = reservation.End;
        if (pickup is not null && pickup.ServiceEnd > end)
            end = pickup.ServiceEnd;
        var slack = input.Window.Shift.End - end;
        foreach (var gap in input.Window.Breaks)
            if (end < gap.End && gap.Start < input.Window.Shift.End)
                slack -= (gap.End < input.Window.Shift.End ? gap.End : input.Window.Shift.End) -
                    (gap.Start > end ? gap.Start : end);
        var reserveUsed = Math.Max(0, input.Profile.ReserveMinutes - (decimal)slack.TotalMinutes);
        var count = extraVisits + visits.Count + (pickup is null ? 0 : 1);
        var labor = extraLabor + visits.Sum(v => input.Window.LaborMinutes(v.Cycles.Count, (decimal)(v.ArrivalAt - v.NotifyAt).TotalMinutes))
            + (pickup is null ? 0 : input.Window.LaborMinutes(pickup.Printers.Count, input.Window.WalkMinutes));
        var score = total * 100m + removed.Values.Sum() * 20m + runs * 5m
            + finalDurations.Values.Sum(minutes => (decimal)minutes) / 100
            - count * (decimal)input.Profile.VisitCost - deviation * input.Profile.MixDeviationCost
            - reserveUsed * 10m - labor * input.Profile.OperatorMinuteCost;
        var coverage = ledger is null ? null : new PrintVisitCoverage(handled!, ledger.Covered(), ledger.AllocatedUnits);
        return new(visits, removed, kits, parts, removedParts, slack, score, coverage)
        {
            Pickup = pickup, LaborMinutes = labor
        };

        void RecordHandled(DateTime endAt)
        {
            if (ledger is null)
                return;
            var at = input.Window.HandledAt(endAt);
            if (at > input.Window.Shift.End)
                return;
            var date = PrintSchedulePlanner.LocalDate(at, input.DemandSource!.Zone);
            var covered = ledger.Covered();
            handled = priorities.ToDictionary(d => d.Id, d =>
                (d.DueDate >= date ? covered : handled!).GetValueOrDefault(d.Id));
        }

        void Add(IReadOnlyList<PrintPartQuantityDto> output)
        {
            foreach (var part in output)
                parts[part.PartId] = parts.GetValueOrDefault(part.PartId) + part.Quantity;
        }

        void Assemble(bool includeExpected = false)
        {
            ledger?.Allocate(parts);
            if (includeExpected)
                foreach (var (id, quantity) in demand?.RemainingExpected ?? expectedParts)
                    parts[id] = parts.GetValueOrDefault(id) + quantity;
            foreach (var product in products)
            {
                var recipe = input.Recipes[product.CatalogItemId];
                var count = PrintVisitMix.CountKits(recipe, parts);
                if (count == 0)
                    continue;
                kits[product.CatalogItemId] += count;
                foreach (var part in recipe)
                    parts[part.PartId] -= (long)count * part.Quantity;
            }
        }
    }
}
