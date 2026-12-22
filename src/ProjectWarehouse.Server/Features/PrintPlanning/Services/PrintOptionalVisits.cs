using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintOptionalVisitCandidate(Guid SourceRunId, PrintVisitJob Job, DateTime ReadyAt,
    bool Failed, DateTime? ReservedAt = null, DateTime? ScheduledAt = null);

internal static class PrintOptionalVisits
{
    internal static IReadOnlyList<PrintOptionalVisit> Build(PrintScheduleBoard board,
        IReadOnlyList<PrintVisitAssignments> assignments, PrintVisitWindow window)
    {
        var rounds = board.MainVisits.Where(visit => !visit.Completed)
            .OrderBy(visit => visit.PlannedAt).ToArray();
        if (rounds.Length == 0)
            return [];

        var jobs = assignments.SelectMany(a => a.ConflictedVisit is { } conflict
                ? a.Visits.Prepend(conflict) : a.Visits)
            .SelectMany(v => v.Cycles).Where(c => c.Job.RunId.HasValue)
            .ToLookup(c => c.Job.RunId!.Value, c => c.Job);
        var late = rounds.SelectMany(v => v.DelayedPrinterIds.Select(printer => (printer, v)))
            .ToLookup(row => row.printer, row => row.v);
        var candidates = new List<(DateTime NextMain, PrintOptionalVisitCandidate Candidate)>();
        foreach (var group in board.Runs.ToLookup(row => row.Run.PrinterId))
        {
            if (!window.ReadyAt.ContainsKey(group.Key))
                continue;
            var occupants = group.Where(row => row.Run is { StartedAt: not null, BedReleasedAt: null }).ToArray();
            if (occupants.Length != 1)
                continue;
            var source = occupants[0];
            var run = source.Run;
            if (assignments.Any(a => a.SkippedRemovals.Contains(run.Id)))
                continue;
            if (source.Slot is not { } slot || run.RemoteStartPending || run.RemoteStartUnconfirmed ||
                run.RemoteNeedsReview || run.RemotePrinterError || run.IsPrinterPaused ||
                run.Outcome is null && run.TracksPrinterTelemetry &&
                (run.EstimatedPrintEndAt is null || run.IsPrinterActive && run.EstimatedPrintEndAt <= board.AsOf))
                continue;

            var failed = run.Outcome is PrintRunOutcome.Failed or PrintRunOutcome.Canceled;
            var missed = late[group.Key].Where(visit => visit.RunIds.Contains(run.Id))
                .Select(visit => (DateTime?)visit.PlannedAt)
                .Concat(assignments.Where(a => a.MissedRemovals.ContainsKey(run.Id))
                    .Select(a => (DateTime?)a.MissedRemovals[run.Id])).Min();
            if (!failed && missed is null)
                continue;
            var readyAt = run.EndedAt ?? slot.PrintEndAt;
            var earliest = readyAt > board.AsOf ? readyAt : board.AsOf;
            var nextMain = rounds.Select(v => v.PlannedAt)
                .FirstOrDefault(at => at > earliest && (missed is null || at > missed));
            if (nextMain == default)
                continue;

            var queue = group.Where(row => row.Run is { StartedAt: null, Outcome: null } &&
                    row.Slot?.PrinterId == group.Key)
                .OrderBy(row => row.Slot!.StartAt).ThenBy(row => row.Run.Id).ToArray();
            if (queue.FirstOrDefault() is not { IsPinned: false, Slot: { } scheduled } next ||
                !PrintScheduleService.CanReplanVisit(next.Run) ||
                next.Issues.Any(issue => issue != PrintScheduleIssue.StartOverdue) ||
                !next.CompatiblePrinterIds.Contains(group.Key) ||
                jobs[next.Run.Id].FirstOrDefault(j => j.PrinterId == group.Key) is not { } job)
                continue;

            var overdue = scheduled.StartAt < earliest && next.Issues.Contains(PrintScheduleIssue.StartOverdue);
            if (!overdue && scheduled.PrintEndAt <= nextMain)
                continue;
            var reserved = queue.Skip(1).Select(row => (DateTime?)row.Slot!.StartAt).FirstOrDefault();
            candidates.Add((nextMain, new(run.Id, job, readyAt, failed, reserved, overdue ? null : scheduled.StartAt)));
        }

        return candidates.GroupBy(row => row.NextMain).SelectMany(group =>
                Build(window, group.Key, group.Select(row => row.Candidate).ToArray(),
                    rounds.Where(v => v.PlannedAt == group.Key).SelectMany(v => v.PrinterIds).ToHashSet()))
            .OrderBy(visit => visit.EarliestAt).ThenBy(visit => visit.Id, StringComparer.Ordinal).ToArray();
    }

    internal static IReadOnlyList<PrintOptionalVisit> Build(PrintVisitWindow window, DateTime nextMainVisitAt,
        IReadOnlyList<PrintOptionalVisitCandidate> candidates, IReadOnlySet<Guid>? mainPrinters = null)
    {
        if (nextMainVisitAt > window.Shift.End)
            return [];

        var free = FreePeriods(window, nextMainVisitAt).ToArray();
        var groups = new List<(List<PrintOptionalVisitCandidate> Candidates, PrintSchedulePeriod Window)>();
        foreach (var candidate in candidates.OrderBy(c => c.ReadyAt).ThenBy(c => c.Job.PrinterId))
        {
            if (!window.ReadyAt.ContainsKey(candidate.Job.PrinterId) ||
                Fit([candidate]) is not { } single)
                continue;
            var grouped = false;
            for (var i = 0; i < groups.Count; i++)
            {
                var (members, _) = groups[i];
                if (members.Any(c => c.Job.PrinterId == candidate.Job.PrinterId) ||
                    Fit([.. members, candidate]) is not { } combined)
                    continue;
                members.Add(candidate);
                groups[i] = (members, combined);
                grouped = true;
                break;
            }
            if (!grouped)
                groups.Add(([candidate], single));
        }

        return groups.Select(group =>
        {
            var (members, period) = group;
            var runs = members.Select(c => c.SourceRunId).Order().ToArray();
            var failed = members.Any(c => c.Failed);
            var late = members.Any(c => !c.Failed);
            var reason = failed && late ? "Срыв и задержка печати" : failed ? "Срыв печати" : "Задержка печати";
            var benefit = members.Count == 1
                ? "Следующий прогон может завершиться к основному обходу."
                : "Следующие прогоны могут завершиться к основному обходу.";
            return new PrintOptionalVisit($"recovery-{string.Join("-", runs)}", period.Start, period.End,
                members.Select(c => c.Job.PrinterId).Order().ToArray(), runs, reason, benefit);
        }).OrderBy(visit => visit.EarliestAt).ThenBy(visit => visit.Id, StringComparer.Ordinal).ToArray();

        PrintSchedulePeriod? Fit(IReadOnlyList<PrintOptionalVisitCandidate> members)
        {
            var cleanup = window.GroupMinutes(members.Count);
            var combined = members.Select(c => c.Job.PrinterId).Union(mainPrinters ?? new HashSet<Guid>()).Count();
            var nextRemovalEnd = nextMainVisitAt.AddMinutes(window.WalkMinutes + window.GroupMinutes(combined));
            if (members.Any(c => c.ReservedAt is { } reserved &&
                reserved < nextRemovalEnd.AddMinutes(window.BetweenRunsMinutes)))
                return null;
            if (nextRemovalEnd > window.Shift.End ||
                window.Breaks.Any(b => b.Start < nextRemovalEnd && b.End > nextMainVisitAt) ||
                window.Reservations.Any(r => r.Start > nextMainVisitAt && r.Start < nextRemovalEnd))
                return null;

            var readyAt = members.Max(c => c.ReadyAt > window.ReadyAt[c.Job.PrinterId]
                ? c.ReadyAt : window.ReadyAt[c.Job.PrinterId]);
            var latestScheduled = members.Min(c => c.ScheduledAt?.AddTicks(-1) ?? nextMainVisitAt);
            var service = window.WalkMinutes + cleanup;
            var setup = service + window.BetweenRunsMinutes;
            var transfers = new Dictionary<Guid, long>();
            var uploads = members.OrderByDescending(c => c.Job.PreparationMinutes + c.Job.DurationMinutes).Select(c =>
            {
                var job = c.Job;
                var gateway = window.GatewayByPrinter.GetValueOrDefault(job.PrinterId);
                var transfer = window.CachedFiles.Any(file => file.PrinterId == job.PrinterId &&
                    string.Equals(file.Sha256, job.Sha256, StringComparison.OrdinalIgnoreCase))
                    ? 0 : PrintVisitSimulation.TransferMinutes(job.FileBytes, window.BytesPerMinute);
                var minutes = transfers[gateway] = transfers.GetValueOrDefault(gateway) + transfer;
                return (Minutes: minutes, FreeAt: window.GatewayTimes.GetValueOrDefault(gateway, window.GatewayFreeAt),
                    FinishBy: nextMainVisitAt.AddMinutes(-job.PreparationMinutes - job.DurationMinutes));
            }).ToArray();

            foreach (var period in free)
            {
                var earliest = period.Start > readyAt ? period.Start : readyAt;
                if (!window.AllowUnattendedPrinting &&
                    window.Breaks.Any(b => b.End > earliest && b.Start < nextRemovalEnd))
                    continue;
                var latestService = period.End.AddMinutes(-service);
                var latest = latestService < latestScheduled ? latestService : latestScheduled;
                foreach (var upload in uploads)
                {
                    var end = period.End < upload.FinishBy ? period.End : upload.FinishBy;
                    if (upload.Minutes > (end - upload.FreeAt).TotalMinutes ||
                        setup + upload.Minutes > (end - earliest).TotalMinutes)
                    {
                        latest = default;
                        break;
                    }
                    var latestUpload = end.AddMinutes(-setup - upload.Minutes);
                    if (latestUpload < latest)
                        latest = latestUpload;
                }
                if (earliest <= latest)
                    return new(earliest, latest);
            }
            return null;
        }
    }

    private static IEnumerable<PrintSchedulePeriod> FreePeriods(PrintVisitWindow window, DateTime end)
    {
        var start = window.OperatorFreeAt > window.Shift.Start ? window.OperatorFreeAt : window.Shift.Start;
        foreach (var reserved in window.Unavailable.OrderBy(period => period.Start))
        {
            if (reserved.Start >= end)
                break;
            if (reserved.Start > start)
                yield return new(start, reserved.Start);
            if (reserved.End > start)
                start = reserved.End;
        }
        if (start < end)
            yield return new(start, end);
    }
}
