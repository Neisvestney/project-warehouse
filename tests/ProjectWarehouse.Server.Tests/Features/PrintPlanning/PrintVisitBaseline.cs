using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

internal static class PrintVisitBaseline
{
    internal static PrintVisitPlan Build(PrintVisitInput input, int maxGroup)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxGroup);
        var window = input.Window;
        var shift = window.Shift;
        if (window.ReadyAt.Values.Any(time => time != shift.Start))
            throw new ArgumentException("Expected all printers ready at shift start.", nameof(input));

        var next = new PrintSchedulePeriod(shift.Start.AddDays(1), shift.End.AddDays(1));
        var settings = WarehousePrintSettings.Default(true) with
        {
            OperatorCount = 1,
            RemovalMinutes = window.ServiceMinutes,
        };
        var planner = new PrintSchedulePlanner([shift, next], TimeZoneInfo.Utc, shift.Start, next.End,
            settings, input.PreparationMinutes);
        var date = DateOnly.FromDateTime(shift.Start);
        var evaluator = new PrintVisitPlanner(input);
        var opening = evaluator.Evaluate([]);
        var stock = opening.LeftoverParts.Where(pair => pair.Value > 0)
            .Select(pair => new PrintPartSupply(pair.Key, pair.Value, date, null)).ToArray();
        var versions = input.Versions.Where(v => input.Files.ContainsKey(v.Id))
            .Select(v => v with { Printers = v.Printers.Where(p => window.ReadyAt.ContainsKey(p.Id)).ToArray() })
            .Where(v => v.Printers.Count > 0).ToDictionary(v => v.Id);
        var source = new PrintDemandService.ScheduleSource([], [], new Dictionary<Guid, long>(), stock,
            versions.Values.ToArray(), new Dictionary<Guid, long>(), [], [], date, TimeZoneInfo.Utc, input.Recipes);
        var baseline = new PrintShiftPlanner(planner, shift, source, [], [], new Dictionary<Guid, DateTime>());
        var committed = opening.ProjectedKits.Values.Sum();
        var carry = input.Mix.ToDictionary(p => p.CatalogItemId, p =>
            input.Carry.GetValueOrDefault(p.CatalogItemId) + committed * (decimal)p.Percent / 100
            - opening.ProjectedKits.GetValueOrDefault(p.CatalogItemId));
        baseline.FillMix(input.Mix.ToArray(), carry);

        return Replay(input, [], baseline.Prints, maxGroup, stopAtFirstMiss: true).Plan;
    }

    internal sealed record Assignment(Guid? RunId, Guid PrinterId, Guid? VersionId, DateTime? Start,
        int? DurationMinutes = null);
    internal sealed record Deferred(Assignment Assignment, string Reason);
    internal sealed record Result(PrintVisitPlan Plan, IReadOnlyList<Deferred> Deferred);

    internal static Result Replay(PrintVisitInput input, IReadOnlyList<PrintSchedulePlacement> saved,
        IReadOnlyList<PlannedPrint> added, int maxGroup = 6, bool stopAtFirstMiss = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxGroup);
        var queue = saved.Select(p => new Assignment(p.Input.Run.Id, p.Input.Run.PrinterId,
                p.Input.Run.PlateVersionId, p.Slot?.StartAt, p.Input.Run.DurationMinutes))
            .Concat(added.Select(p => new Assignment(null, p.Slot.PrinterId, p.VersionId, p.Slot.StartAt)))
            .OrderBy(p => p.Start ?? DateTime.MaxValue).ThenBy(p => p.PrinterId).ThenBy(p => p.RunId).ToArray();
        var versions = input.Versions.ToDictionary(v => v.Id);
        var simulation = new PrintVisitSimulation(input.Window);
        var visits = new List<PrintVisitForecast>();
        var deferred = new List<Deferred>();
        var blocked = new HashSet<Guid>();
        var offset = 0;
        while (offset < queue.Length)
        {
            var group = new List<PrintVisitJob>();
            var reason = "Outside service window";
            while (group.Count < maxGroup && offset + group.Count < queue.Length)
            {
                var row = queue[offset + group.Count];
                var id = row.PrinterId;
                if (group.Any(job => job.PrinterId == id))
                    break;
                if (row.Start is null || row.Start >= input.Window.Shift.End)
                {
                    reason = row.Start is null ? "No slot" : "Later shift";
                    break;
                }
                if (blocked.Contains(id) || !input.Window.ReadyAt.ContainsKey(id))
                {
                    reason = blocked.Contains(id) ? "Earlier job deferred" : "Printer unavailable";
                    break;
                }
                if (row.VersionId is not { } version || !versions.TryGetValue(version, out var candidate) ||
                    !input.Files.TryGetValue(version, out var file) || !candidate.Printers.Any(p => p.Id == id))
                {
                    reason = "Missing or incompatible version";
                    break;
                }
                group.Add(new(id, file.Sha256, file.Bytes, input.PreparationMinutes[id],
                    row.DurationMinutes ?? candidate.DurationMinutes, version, row.RunId));
            }

            while (group.Count > 0)
            {
                if (simulation.TryAppend(group) is { } visit)
                {
                    visits.Add(visit);
                    break;
                }
                reason = "Outside service window";
                group.RemoveAt(group.Count - 1);
            }
            if (group.Count > 0)
            {
                offset += group.Count;
                continue;
            }
            if (stopAtFirstMiss)
            {
                deferred.AddRange(queue.Skip(offset).Select(row => new Deferred(row, "Queue stopped")));
                break;
            }
            blocked.Add(queue[offset].PrinterId);
            deferred.Add(new(queue[offset++], reason));
        }
        return new(new PrintVisitPlanner(input).Evaluate(visits), deferred);
    }
}
