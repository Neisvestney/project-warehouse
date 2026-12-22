using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintRoundAnchor(string Id, DateTime PlannedAt, Guid[] Printers, Guid[] Starts,
    Guid[] Removals, string? ChangeReason, bool Completed);

internal sealed partial class PrintScheduleService
{
    public Task<AppProblemDetails?> SkipOptionalVisitAsync(Guid warehouseId, string visitId,
        ClaimsPrincipal user, Guid? authorId, CancellationToken ct) =>
        db.Database.ExecuteInTransactionAsync<AppProblemDetails?>("print.skip-visit", async () =>
        {
            await locks.LockKeyAsync("print.autoplan", warehouseId.ToString(), ct);
            await locks.LockAsync<Warehouse>(warehouseId, ct);
            var source = await LoadAsync(warehouseId, Minute(DateTime.UtcNow), ct);
            if (source is null || ActiveShift(source, NextShift(source)) is not { } period)
                return Changed();
            var date = PrintSchedulePlanner.LocalDate(period.Start, source.Zone);
            var shift = await db.PrintShifts.SingleOrDefaultAsync(s =>
                s.WarehouseId == warehouseId && s.Date == date, ct);
            if (shift?.CurrentPlanJson is not { } json || shift.Profile is not { } profile ||
                JsonNode.Parse(json) is not JsonObject snapshot || snapshot["Assignments"] is not JsonObject assignments)
                return Changed();
            var board = await BoardAsync(source, source.Build(false), user, ct);
            var visit = board.OptionalVisits.FirstOrDefault(v => v.Id == visitId);
            if (visit is null || visit.LatestAt < DateTime.UtcNow)
                return Changed();
            var skipped = assignments["SkippedRemovals"]?.Deserialize<Guid[]>() ?? [];
            assignments["SkippedRemovals"] = JsonSerializer.SerializeToNode(skipped.Union(visit.RunIds).Order());
            if (!shift.TryRevise(shift.Revision, profile, snapshot.ToJsonString(), "SkipOptionalVisit",
                    DateTime.UtcNow, authorId))
                return Changed();
            await db.SaveChangesAsync(ct);
            return null;
        }, ct);

    internal static IReadOnlyDictionary<Guid, DateTime> MissedRemovals(PrintVisitAssignments? previous,
        IReadOnlyDictionary<Guid, PrintRunDto> runs, DateTime now)
    {
        var missed = new Dictionary<Guid, DateTime>();
        if (previous is null)
            return missed;
        foreach (var (id, time) in previous.MissedRemovals)
            if (runs.GetValueOrDefault(id) is { BedReleasedAt: null })
                missed.Add(id, time);
        foreach (var round in previous.Rounds.Where(r => !r.Completed && r.PlannedAt <= now))
            foreach (var id in round.Removals)
                if (runs.GetValueOrDefault(id) is { StartedAt: not null, BedReleasedAt: null } run &&
                    (run.EndedAt is null || run.EndedAt > round.PlannedAt))
                    missed.TryAdd(id, round.PlannedAt);
        return missed;
    }

    internal static IReadOnlyList<PrintRoundAnchor> AnchorRounds(PrintVisitAssignments assignments,
        IReadOnlyList<PrintRoundAnchor> previous, IReadOnlyDictionary<Guid, PrintRunDto> runs,
        DateTime now, string? reason)
    {
        var remaining = previous.Where(r => !r.Completed).ToList();
        var result = previous.Where(r => r.Completed).ToList();
        var releases = PlannedGroupReleases([assignments]);
        var removals = releases.SelectMany(g => g.Select(time => (time, g.Key))).ToLookup(p => p.time, p => p.Key);
        foreach (var group in OperatorGroups([assignments], new HashSet<Guid>()).OrderBy(g => g.NotifyAt))
        {
            var starts = group.Starts.Order().ToArray();
            var outgoing = removals[group.ServiceEnd].Distinct().Order().ToArray();
            var match = remaining.Select(r => (Round: r,
                    Shared: r.Starts.Intersect(starts).Count() + r.Removals.Intersect(outgoing).Count()))
                .Where(x => x.Shared > 0 || x.Round.PlannedAt == group.NotifyAt &&
                    x.Round.Printers.Intersect(group.Printers).Any())
                .OrderByDescending(x => x.Shared).ThenBy(x => (x.Round.PlannedAt - group.NotifyAt).Duration())
                .FirstOrDefault().Round;
            if (match is not null)
                remaining.Remove(match);
            var changed = match is not null && match.PlannedAt != group.NotifyAt;
            result.Add(new(match?.Id ?? Guid.NewGuid().ToString("N"), group.NotifyAt,
                group.Printers.Distinct().Order().ToArray(), starts, outgoing,
                changed ? reason ?? "Изменился расчёт времени обслуживания" : match?.ChangeReason, false));
        }
        foreach (var round in remaining.Where(r => r.PlannedAt <= now))
        {
            if (round.Removals.Any(id => runs.GetValueOrDefault(id)?.BedReleasedAt is not null) ||
                round.Starts.Any(id => runs.GetValueOrDefault(id)?.StartedAt is not null))
                result.Add(round with { Completed = true });
        }
        return result.OrderBy(r => r.PlannedAt).ToArray();
    }

    private async Task<PrintScheduleBoard> WithVisitsAsync(PrintScheduleBoard board, ScheduleSource source,
        SchedulePlan plan, CancellationToken ct)
    {
        var next = NextShift(source);
        var active = ActiveShift(source, next);
        if ((active ?? next) is not { } shift)
            return board;
        var anchors = source.Assignments.SelectMany(a => a.Rounds)
            .Where(a => a.PlannedAt >= shift.Start && a.PlannedAt < shift.End).ToArray();
        var groups = OperatorGroups(source.Assignments, source.AutomaticStarts(plan))
            .Where(g => g.NotifyAt >= shift.Start && g.NotifyAt < shift.End).ToArray();
        board = SplitDueRounds(board with { MainVisits = MainRounds(board, anchors, shift) });
        if (active is null || board.MainVisits.Count == 0 ||
            !board.Runs.Any(r => r.Run is { StartedAt: not null, BedReleasedAt: null } &&
                (r.Run.Outcome is Domain.PrintRunOutcome.Failed or Domain.PrintRunOutcome.Canceled ||
                 source.Assignments.Any(a => a.MissedRemovals.ContainsKey(r.Run.Id)) ||
                 board.MainVisits.Any(v => v.DelayedPrinterIds.Contains(r.Run.PrinterId)))))
            return board;

        var ids = source.LocalPrinters.Select(p => p.Id).ToArray();
        var hashes = source.Assignments.SelectMany(a => a.Visits).SelectMany(v => v.Cycles)
            .Select(c => c.Job.Sha256).Distinct().ToArray();
        var cached = await (from f in db.PrinterGCodeFiles
            join p in db.PrintPrinters on f.PrinterId equals p.Id
            where ids.Contains(p.Id) && hashes.Contains(f.Sha256) && p.GatewayId != null &&
                p.SerialNumber == f.PrinterSerialNumber
            select new { f.PrinterId, f.Sha256 }).ToArrayAsync(ct);
        var window = VisitWindow(active, board.AsOf, board.Settings, source.LocalPrinters, source.External,
            source.LatestReleases, source.TransferRate) with
        {
            Breaks = ShiftBreaks(source.Periods, active),
            GatewayByPrinter = source.GatewayQueue.GatewayByPrinter,
            GatewayTimes = source.GatewayQueue.FreeAt,
            CachedFiles = cached.Select(f => (f.PrinterId, f.Sha256)).ToArray(),
            Reservations = groups.Select(g => new PrintSchedulePeriod(g.NotifyAt, g.ServiceEnd))
                .Concat(board.Runs.Where(r => r.IsPinned && r.Slot is not null)
                    .Select(r => new PrintSchedulePeriod(r.Slot!.StartAt,
                        r.Slot.OperatorStartEndsAt ?? r.Slot.StartAt.AddMinutes(board.Settings.RemovalMinutes))))
                .OrderBy(p => p.Start).ToArray()
        };
        return board with { OptionalVisits = PrintOptionalVisits.Build(board, source.Assignments, window) };
    }

    internal static PrintScheduleBoard SplitDueRounds(PrintScheduleBoard board)
    {
        var partial = board.MainVisits.Where(v => !v.Completed && v.PlannedAt <= board.AsOf &&
            v.DelayedPrinterIds.Count > 0 && v.ReadyPrinterIds.Count > 0).ToDictionary(v => v.PlannedAt);
        if (partial.Count == 0)
            return board;
        var rows = board.Runs.ToDictionary(r => r.Run.Id);
        var tasks = board.Tasks.Select(task =>
        {
            if (task.GroupNotifyAt is not { } at || !partial.TryGetValue(at, out var round) ||
                !rows.TryGetValue(task.Id, out var row))
                return task;
            if (round.DelayedPrinterIds.Contains(row.Slot?.PrinterId ?? row.Run.PrinterId))
                return task with { GroupId = null, GroupNotifyAt = null, IsGroupReady = false,
                    CanGroupStart = false, CanGroupConfirm = false };
            if (task.Kind == PrintOperatorTaskKind.Start && task.IsReady)
                return task with { IsGroupReady = true, CanGroupStart = task.CanAct && row.Run.CanStartRemotely };
            if (task.Kind != PrintOperatorTaskKind.ReleaseBed || !task.IsReady ||
                row.Run.Outcome != Domain.PrintRunOutcome.Completed)
                return task;
            var inspect = board.Tasks.Any(t => t.Id == task.Id && t.Kind == PrintOperatorTaskKind.Inspect && t.CanAct);
            return task with { IsGroupReady = true, CanGroupConfirm = task.CanAct &&
                (row.Run.PlateVersionId is null || inspect) };
        }).ToArray();
        return board with { Tasks = tasks };
    }

    internal static IReadOnlyList<PrintMainVisit> MainRounds(PrintScheduleBoard board,
        IReadOnlyList<PrintRoundAnchor> anchors, PrintSchedulePeriod shift)
    {
        var runs = board.Runs.ToDictionary(r => r.Run.Id);
        var rounds = anchors.Where(a => a.Completed).Select(a => new PrintMainVisit(a.Id, a.PlannedAt,
            null, a.Printers, [], [], [.. a.Starts, .. a.Removals], a.ChangeReason, true)).ToList();
        var available = anchors.Where(a => !a.Completed).ToList();
        var tasks = board.Tasks.Where(t => t.Kind is PrintOperatorTaskKind.Start or PrintOperatorTaskKind.ReleaseBed &&
            !(t.GroupId is null && t.Kind == PrintOperatorTaskKind.Start && t.IsReady && t.ExpectedAt <= board.AsOf) &&
            runs.ContainsKey(t.Id) && (t.GroupNotifyAt ?? t.ExpectedAt) is { } time &&
            time >= shift.Start && time < shift.End).ToArray();
        Guid Printer(PrintOperatorTask task) => runs[task.Id].Slot?.PrinterId ?? runs[task.Id].Run.PrinterId;
        var pickups = tasks.Where(t => t.Kind == PrintOperatorTaskKind.ReleaseBed)
            .ToLookup(Printer);
        DateTime PlannedAt(PrintOperatorTask task)
        {
            if (task.GroupNotifyAt is { } notify)
                return notify;
            var time = task.ExpectedAt!.Value;
            if (task.Kind != PrintOperatorTaskKind.Start || runs[task.Id].IsPinned)
                return time;
            var assigned = available.FirstOrDefault(a => a.Starts.Contains(task.Id) &&
                a.Printers.Contains(Printer(task)));
            if (assigned is not null)
                return assigned.PlannedAt;
            var pickup = pickups[Printer(task)].Where(t => t.Id != task.Id &&
                    runs[t.Id].Slot?.ReleaseAt is { } end && time >= (t.GroupNotifyAt ?? end) &&
                    time <= end.AddMinutes(board.Settings.BetweenRunsMinutes))
                .MaxBy(t => t.ExpectedAt);
            return pickup?.GroupNotifyAt ?? pickup?.ExpectedAt ?? time;
        }

        var calls = new List<(DateTime At, List<PrintOperatorTask> Tasks)>();
        var end = DateTime.MinValue;
        foreach (var batch in tasks.GroupBy(PlannedAt).OrderBy(g => g.Key))
        {
            var at = batch.Key;
            var count = batch.Select(Printer).Distinct().Count();
            var operators = Math.Max(1, board.Settings.OperatorCount);
            var service = board.Settings.RemovalMinutes * ((count + operators - 1) / operators);
            var until = at.AddMinutes(service + (batch.Any(t => t.GroupId is not null) ? board.Settings.WalkMinutes : 0));
            if (calls.Count == 0 || batch.Any(t => t.GroupId is not null) ||
                calls[^1].Tasks.Any(t => t.GroupId is not null) || at > end.AddMinutes(board.Settings.RemovalMinutes) ||
                batch.Any(t => runs[t.Id].IsPinned || !t.IsReady &&
                    (t.Kind == PrintOperatorTaskKind.ReleaseBed
                        ? calls[^1].At <= board.AsOf || !FinishedBy(runs[t.Id], calls[^1].At)
                        : !batch.Any(r => r.Kind == PrintOperatorTaskKind.ReleaseBed && Printer(t) == Printer(r)))) ||
                calls[^1].Tasks.Select(Printer).Intersect(batch.Select(Printer)).Any() ||
                board.WorkPeriods.Any(p => p.End > calls[^1].At && p.End <= at))
                calls.Add((at, []));
            calls[^1].Tasks.AddRange(batch);
            end = until > end ? until : end;
        }

        foreach (var (at, group) in calls)
        {
            var anchor = available.FirstOrDefault(a => a.PlannedAt == at);
            var printers = group.GroupBy(Printer).ToArray();
            var ready = new List<Guid>();
            var late = new List<Guid>();
            DateTime? forecast = null;
            var unknown = false;
            foreach (var printer in printers)
            {
                var removal = printer.FirstOrDefault(t => t.Kind == PrintOperatorTaskKind.ReleaseBed);
                if (removal?.IsReady ?? printer.All(t => t.IsReady))
                {
                    ready.Add(printer.Key);
                    continue;
                }
                if (removal is null)
                    continue;
                var row = runs[removal.Id];
                var estimate = row.Run.IsPrinterPaused || row.Run.RemoteNeedsReview ? null :
                    row.Run.EstimatedPrintEndAt ?? row.Slot?.PrintEndAt;
                if (estimate is null || estimate <= board.AsOf)
                    unknown = true;
                else if (forecast is null || estimate > forecast)
                    forecast = estimate;
                if (estimate > at || at <= board.AsOf || estimate is null)
                    late.Add(printer.Key);
            }
            rounds.Add(new(anchor?.Id ?? group.First().GroupId ?? $"manual-{at.Ticks}", at,
                unknown ? null : forecast ?? at, printers.Select(g => g.Key).ToArray(), ready, late,
                group.Select(t => t.Id).Distinct().ToArray(), anchor?.ChangeReason, false));
        }
        return rounds.OrderBy(r => r.PlannedAt).ToArray();

        static bool FinishedBy(PrintScheduleRun row, DateTime at) =>
            !row.Run.IsPrinterPaused && !row.Run.RemoteNeedsReview &&
            (row.Run.EstimatedPrintEndAt ?? row.Slot?.PrintEndAt) <= at;
    }
}
