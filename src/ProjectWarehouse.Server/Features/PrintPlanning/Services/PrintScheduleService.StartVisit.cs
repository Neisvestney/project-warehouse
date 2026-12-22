namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    private static PrintVisitPlan? StartVisit(ScheduleSource source, PrintVisitPlanner planner,
        PrintVisitForecast[] pending)
    {
        if (pending.Length == 0)
            return null;
        var first = pending[0];
        var waiting = source.Inputs.Where(row => row.Run is { StartedAt: null, Outcome: null })
            .Select(row => row.Run.Id).ToHashSet();
        var original = source.Assignments.SelectMany(a => a.Visits)
            .Where(v => v.Cycles.Any(c => c.Job.RunId is { } id && waiting.Contains(id)))
            .MinBy(v => v.NotifyAt);
        if (original is null || original.NotifyAt != first.NotifyAt ||
            original.Cycles.Any(c => c.Job.RunId is { } id && waiting.Contains(id) &&
                !first.Cycles.Any(current => current.Job.RunId == id)) ||
            original.ArrivalAt <= source.AsOf)
            return null;

        var occupants = source.Inputs.Select(row => row.Run)
            .Where(run => run.StartedAt.HasValue && run.BedReleasedAt is null)
            .ToLookup(run => run.PrinterId);
        var ready = source.LocalPrinters.Where(p => p.IsAvailable &&
                occupants[p.Id].All(run => run.Outcome.HasValue))
            .Select(p => p.Id).ToHashSet();
        return planner.StartReadyGroup(pending, source.AsOf, ready);
    }
}
