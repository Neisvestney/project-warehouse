using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintVisitJob(Guid PrinterId, string Sha256, long FileBytes,
    int PreparationMinutes, int DurationMinutes, Guid VersionId = default, Guid? RunId = null,
    Guid? MixCatalogItemId = null);

internal sealed record PrintVisitCycle(PrintVisitJob Job, TimeSpan GatewayWait, TimeSpan Transfer,
    DateTime PreparationAt, DateTime PrintingAt, DateTime FinishedAt);

internal sealed record PrintVisitForecast(DateTime ReadyAt, DateTime NotifyAt, DateTime ArrivalAt,
    DateTime ServiceEnd, IReadOnlyList<PrintVisitCycle> Cycles)
{
    internal PrintVisitPickup? BeforeBreak { get; init; }
    public IReadOnlyList<Guid> ExtraPickups { get; init; } = [];
}

internal sealed record PrintVisitWindow(PrintSchedulePeriod Shift, int WalkMinutes, int ServiceMinutes,
    long BytesPerMinute, DateTime OperatorFreeAt, DateTime GatewayFreeAt,
    IReadOnlyDictionary<Guid, DateTime> ReadyAt, IReadOnlyCollection<(Guid PrinterId, string Sha256)> CachedFiles)
{
    internal IReadOnlyList<PrintSchedulePeriod> Reservations { get; init; } = [];
    internal IReadOnlyDictionary<Guid, Guid> GatewayByPrinter { get; init; } = new Dictionary<Guid, Guid>();
    internal IReadOnlyDictionary<Guid, DateTime> GatewayTimes { get; init; } = new Dictionary<Guid, DateTime>();
    internal IReadOnlyList<PrintSchedulePeriod> Breaks { get; init; } = [];
    internal IEnumerable<PrintSchedulePeriod> Unavailable => Breaks.Count == 0 ? Reservations :
        Reservations.Concat(Breaks).OrderBy(r => r.Start);

    internal DateTime HandledAt(DateTime start) => HandledAt(start, Breaks);

    internal static DateTime HandledAt(DateTime start, IReadOnlyList<PrintSchedulePeriod> breaks)
    {
        var end = start.AddMinutes(PrintCycleTiming.HandlingMinutes);
        foreach (var gap in breaks)
            if (gap.End > start && gap.Start < end)
                end += gap.End - (start > gap.Start ? start : gap.Start);
        return end;
    }
    internal int BetweenRunsMinutes { get; init; }
    internal int OperatorCount { get; init; } = 1;
    internal bool AllowUnattendedPrinting { get; init; } = true;
    internal int GroupMinutes(int printers) => ServiceMinutes * ((printers + OperatorCount - 1) / OperatorCount);
    internal decimal LaborMinutes(int printers, decimal walk) =>
        Math.Min(printers, OperatorCount) * Math.Min(WalkMinutes, walk) + printers * (decimal)ServiceMinutes;
    internal IReadOnlyCollection<Guid> OccupiedBeds { get; init; } = [];
    internal IReadOnlyDictionary<Guid, DateTime> BedReleaseReadyAt { get; init; } =
        new Dictionary<Guid, DateTime>();

    internal bool CanClearBeds() => AllowUnattendedPrinting || OccupiedBeds.Count == 0 ||
        OccupiedBeds.All(ReadyAt.ContainsKey) && FinalRemoval(OccupiedBeds.Distinct()
            .ToDictionary(id => id, id => ReadyAt[id]), OperatorFreeAt) is not null;

    internal PrintVisitPickup? FinalRemoval(IReadOnlyDictionary<Guid, DateTime> beds, DateTime freeAt)
    {
        if (beds.Count == 0)
            return null;
        var call = beds.Values.Max();
        if (call < freeAt)
            call = freeAt;
        var duration = WalkMinutes + GroupMinutes(beds.Count);
        foreach (var reservation in Reservations)
            if (reservation.End > call && reservation.Start < call.AddMinutes(duration))
                call = reservation.End;
        var end = call.AddMinutes(duration);
        return end <= Shift.End && !Breaks.Any(b => b.End > freeAt && b.Start < end)
            ? new(call, end, beds.Keys.Order().ToArray()) : null;
    }
}

internal sealed class PrintVisitSimulation
{
    private readonly PrintVisitWindow window;
    private readonly Dictionary<Guid, DateTime> ready;
    private readonly HashSet<(Guid, string)> cache;
    private readonly HashSet<Guid> occupied;
    private DateTime available;
    private Dictionary<Guid, DateTime> gatewayTimes;

    internal PrintVisitSimulation(PrintVisitWindow window)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(window.WalkMinutes);
        ArgumentOutOfRangeException.ThrowIfNegative(window.ServiceMinutes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(window.OperatorCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(window.BytesPerMinute);
        this.window = window;
        ready = new(window.ReadyAt);
        occupied = new(window.OccupiedBeds);
        cache = window.CachedFiles.Select(file => (file.PrinterId, file.Sha256.ToUpperInvariant())).ToHashSet();
        available = Later(window.Shift.Start, window.OperatorFreeAt);
        gatewayTimes = window.GatewayTimes.ToDictionary();
    }

    internal DateTime ReadyAt(Guid printerId) => ready[printerId];
    internal DateTime AvailableAt => available;
    internal bool Cached(Guid printerId, string sha256) => cache.Contains((printerId, sha256.ToUpperInvariant()));

    internal static long TransferMinutes(long bytes, long bytesPerMinute)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerMinute);
        return 1 + (bytes - 1) / bytesPerMinute;
    }

    internal static IReadOnlyList<PrintVisitForecast>? TryBuild(
        PrintSchedulePeriod shift, int walkMinutes, int serviceMinutes, long bytesPerMinute,
        DateTime operatorFreeAt, DateTime gatewayFreeAt, IReadOnlyDictionary<Guid, DateTime> readyAt,
        IReadOnlyCollection<(Guid PrinterId, string Sha256)> cachedFiles,
        IReadOnlyList<IReadOnlyList<PrintVisitJob>> visits)
    {
        var simulation = new PrintVisitSimulation(new(shift, walkMinutes, serviceMinutes, bytesPerMinute,
            operatorFreeAt, gatewayFreeAt, readyAt, cachedFiles));
        var result = new List<PrintVisitForecast>(visits.Count);
        foreach (var group in visits)
        {
            if (simulation.TryAppend(group) is not { } visit)
                return null;
            result.Add(visit);
        }
        return result;
    }

    internal PrintVisitWindow RemainingWindow() => window with
    {
        ReadyAt = ready.ToDictionary(), CachedFiles = cache.ToArray(),
        OccupiedBeds = occupied.ToArray(),
        OperatorFreeAt = available, GatewayTimes = gatewayTimes.ToDictionary(),
        GatewayFreeAt = gatewayTimes.GetValueOrDefault(Guid.Empty, window.GatewayFreeAt)
    };

    internal PrintVisitForecast? TryAppend(IReadOnlyList<PrintVisitJob> group, DateTime? calledAt = null,
        bool alreadyPresent = false, bool resumeCalled = false, DateTime? notBefore = null, int extraTables = 0)
    {
        if (window.AllowUnattendedPrinting || window.Breaks.Count == 0)
            return AppendWithinWindow(group, calledAt, alreadyPresent, resumeCalled, notBefore, extraTables);
        var gap = window.Breaks.FirstOrDefault(b => b.End > available);
        if (gap is null)
            return AppendWithinWindow(group, calledAt, alreadyPresent, resumeCalled, notBefore, extraTables);
        if (available < gap.Start)
        {
            var morning = new PrintVisitSimulation(RemainingWindow() with
            {
                Shift = window.Shift with { End = gap.Start }
            });
            if (morning.AppendWithinWindow(group, calledAt, alreadyPresent, resumeCalled, notBefore, extraTables) is { } visit)
            {
                Adopt(morning);
                return visit;
            }
        }
        if (calledAt.HasValue || gap.End >= window.Shift.End || !occupied.All(ready.ContainsKey))
            return null;
        var pickup = window.FinalRemoval(occupied.ToDictionary(id => id, id => ready[id]), available);
        if (occupied.Count > 0 && pickup is null)
            return null;
        var after = RemainingWindow() with { OperatorFreeAt = gap.End, OccupiedBeds = [] };
        if (pickup is not null)
        {
            var times = ready.ToDictionary();
            foreach (var id in pickup.Printers)
                times[id] = pickup.ServiceEnd.AddMinutes(window.BetweenRunsMinutes);
            after = after with { ReadyAt = times };
        }
        var afternoon = new PrintVisitSimulation(after);
        if (afternoon.TryAppend(group, notBefore: notBefore, extraTables: extraTables) is not { } next)
            return null;
        Adopt(afternoon);
        return next with { BeforeBreak = pickup };
    }

    private void Adopt(PrintVisitSimulation simulation)
    {
        ready.Clear();
        foreach (var row in simulation.ready)
            ready.Add(row.Key, row.Value);
        occupied.Clear();
        occupied.UnionWith(simulation.occupied);
        cache.UnionWith(simulation.cache);
        available = simulation.available;
        gatewayTimes = simulation.gatewayTimes;
    }

    private PrintVisitForecast? AppendWithinWindow(IReadOnlyList<PrintVisitJob> group, DateTime? calledAt,
        bool alreadyPresent, bool resumeCalled, DateTime? notBefore, int extraTables)
    {
        if (group.Count == 0 || group.Select(job => job.PrinterId).Distinct().Count() != group.Count ||
            group.Any(job => !ready.ContainsKey(job.PrinterId)))
            throw new ArgumentException("Expected distinct available printers in each visit.", nameof(group));
        if (notBefore >= window.Shift.End)
            return null;

        var lastReady = group.Max(job => ready[job.PrinterId]);
        if (calledAt is { } call && (call < window.Shift.Start || call > available ||
            group.Any(job => ready[job.PrinterId] > call &&
                (!resumeCalled || occupied.Contains(job.PrinterId) || window.BedReleaseReadyAt.GetValueOrDefault(job.PrinterId) !=
                    ready[job.PrinterId]))))
            return null;
        var serviceReady = Later(available, lastReady);
        var notify = calledAt ?? Later(serviceReady, notBefore ?? serviceReady);
        var walk = alreadyPresent ? 0 : window.WalkMinutes;
        if (window.Reservations.Count > 0 || window.Breaks.Count > 0)
        {
            var transfers = group.GroupBy(job => window.GatewayByPrinter.GetValueOrDefault(job.PrinterId))
                .ToDictionary(g => g.Key, g => g.Sum(job => Cached(job.PrinterId, job.Sha256)
                    ? 0 : TransferMinutes(job.FileBytes, window.BytesPerMinute)));
            foreach (var period in window.Unavailable)
            {
                var serviceStart = Later(serviceReady, notify.AddMinutes(walk));
                if (period.End <= (resumeCalled ? serviceStart : notify))
                    continue;
                var service = serviceStart.AddMinutes(window.GroupMinutes(group.Count + extraTables));
                if (transfers.All(t => (period.Start - GatewayStart(service, t.Key)).TotalMinutes >= t.Value))
                    continue;
                if (calledAt.HasValue)
                    return null;
                notify = period.End;
            }
        }
        var arrival = Later(serviceReady, notify.AddMinutes(walk));
        var serviceEnd = arrival.AddMinutes(window.GroupMinutes(group.Count + extraTables));
        if (serviceEnd > window.Shift.End)
            return null;

        var next = gatewayTimes.ToDictionary();
        var cycles = new List<PrintVisitCycle>(group.Count);
        foreach (var job in group)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(job.Sha256);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(job.FileBytes);
            ArgumentOutOfRangeException.ThrowIfNegative(job.PreparationMinutes);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(job.DurationMinutes);

            var minutes = Cached(job.PrinterId, job.Sha256)
                ? 0 : TransferMinutes(job.FileBytes, window.BytesPerMinute);
            var id = window.GatewayByPrinter.GetValueOrDefault(job.PrinterId);
            var start = Later(GatewayStart(serviceEnd, id), next.GetValueOrDefault(id));
            if (minutes > (window.Shift.End - start).TotalMinutes)
                return null;

            var gateway = next[id] = start.AddMinutes(minutes);
            var printing = gateway.AddMinutes(job.PreparationMinutes);
            var finished = printing.AddMinutes(job.DurationMinutes);
            cycles.Add(new(job, start - serviceEnd, gateway - start, gateway, printing, finished));
        }

        if (!window.AllowUnattendedPrinting)
        {
            if (!occupied.All(ready.ContainsKey))
                return null;
            var beds = occupied.ToDictionary(id => id, id => ready[id]);
            foreach (var cycle in cycles)
                beds[cycle.Job.PrinterId] = cycle.FinishedAt;
            if (window.FinalRemoval(beds, serviceEnd) is null)
                return null;
        }
        available = serviceEnd;
        gatewayTimes = next;
        foreach (var cycle in cycles)
        {
            ready[cycle.Job.PrinterId] = cycle.FinishedAt;
            occupied.Add(cycle.Job.PrinterId);
            cache.Add((cycle.Job.PrinterId, cycle.Job.Sha256.ToUpperInvariant()));
        }
        return new(lastReady, notify, arrival, serviceEnd, cycles);

        DateTime GatewayStart(DateTime service, Guid id)
        {
            var earliest = Later(service, gatewayTimes.GetValueOrDefault(id, window.GatewayFreeAt));
            if (window.BetweenRunsMinutes > 0 && group.Any(job => occupied.Contains(job.PrinterId)))
                earliest = Later(earliest, service.AddMinutes(window.BetweenRunsMinutes));
            return earliest;
        }
    }

    private static DateTime Later(DateTime left, DateTime right) => left > right ? left : right;
}
