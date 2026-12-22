using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure.Access;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    public async Task<bool> IsGroupMemberAsync(PrintRun run, string groupId, bool start, CancellationToken ct)
    {
        if (!start && run.ReleaseGroupId is not null)
            return run.ReleaseGroupId == groupId;
        var source = await LoadAsync(run.WarehouseId, Minute(DateTime.UtcNow), ct);
        if (source is null)
            return false;
        var groups = OperatorGroups(source.Assignments, source.AutomaticStarts(source.Build(false)))
            .Where(group => group.Id == groupId);
        if (start)
            return groups.Any(group => group.Starts.Contains(run.Id));
        var releases = PlannedGroupReleases(source.Assignments)[run.Id];
        return groups.Any(group => group.Printers.Contains(run.PrinterId) && releases.Contains(group.ServiceEnd));
    }

    private async Task<IReadOnlyList<PrintOperatorTask>> TasksAsync(
        ScheduleSource source, SchedulePlan plan, ClaimsPrincipal user, CancellationToken ct)
    {
        var warehouseId = source.WarehouseId;
        var canManage = (await access.For<PrintRun>().CheckWarehouseAsync(user, AccessLevel.Edit, warehouseId, ct))
            .Allowed;
        var canConfirm = (await access.For<PrintPartStock>()
            .CheckWarehouseAsync(user, AccessLevel.Edit, warehouseId, ct)).Allowed;
        var tasks = RunTasks(source, plan, canManage, canConfirm);
        return await AppendOutputTasksAsync(tasks, warehouseId, plan, canConfirm, user, ct);
    }

    internal static List<PrintOperatorTask> RunTasks(ScheduleSource source, SchedulePlan plan,
        bool canManage, bool canConfirm)
    {
        var occupied = source.External.Select(row => row.PrinterId).Concat(plan.Runs
                .Where(row => row.Run.StartedAt is not null && row.Run.BedReleasedAt is null)
                .Select(row => row.Run.PrinterId))
            .ToHashSet();
        if (source.Settings.BetweenRunsMinutes > 0)
            occupied.UnionWith(source.LatestReleases.Where(row =>
                row.Value.AddMinutes(source.Settings.BetweenRunsMinutes) > source.AsOf).Select(row => row.Key));
        var earlyStarts = source.Planner().FindEarlyStarts(plan.Placements, source.External, source.LatestReleases,
            occupied, source.WarehousePeriods);
        var outsideWarehouseHours = !source.WarehousePeriods.Any(period =>
            period.Start <= source.AsOf && source.AsOf < period.End);
        var tasks = new List<PrintOperatorTask>();
        var automatic = source.AutomaticStarts(plan);
        var groups = OperatorGroups(source.Assignments, automatic);
        var starts = groups.SelectMany(group => group.Starts.Select(id => (id, group)))
            .ToLookup(pair => pair.id, pair => pair.group);
        var calls = groups.SelectMany(group => group.Printers.Select(id => (id, group)))
            .ToLookup(pair => (pair.id, pair.group.ServiceEnd), pair => pair.group);
        var plannedReleases = PlannedGroupReleases(source.Assignments);
        var occupants = plan.Runs.Where(row => row.Run.StartedAt is not null && row.Run.BedReleasedAt is null)
            .ToLookup(row => row.Run.PrinterId, row => row.Run);
        var external = source.External.Select(row => row.PrinterId).ToHashSet();
        var readiness = groups.ToDictionary(group => group, group => EvaluateGroupReadiness(
            group.Printers.Any(external.Contains), group.Printers.SelectMany(id => occupants[id]), group.Starts));
        foreach (var row in plan.Runs)
        {
            var (run, slot) = (row.Run, row.Slot);
            var removalStartsAt = slot?.ReleaseAt?.AddMinutes(-source.Settings.RemovalMinutes);
            var removalGroup = plannedReleases[run.Id].Select(time => (DateTime?)time).Append(slot?.ReleaseAt)
                .OfType<DateTime>().SelectMany(release => calls[(slot?.PrinterId ?? run.PrinterId, release)])
                .OrderBy(group => group.NotifyAt).FirstOrDefault();
            if (removalGroup is not null)
                removalStartsAt = removalGroup.NotifyAt;
            if (run.BedReleasedAt is not null && run.ReleaseGroupId is not null)
                removalGroup = groups.FirstOrDefault(group => group.Id == run.ReleaseGroupId);
            var inspection = ResolveInspectionGroup(run, removalGroup?.Id, removalGroup?.NotifyAt,
                removalGroup is null ? null : readiness[removalGroup].OutcomesKnown);
            var printer = slot is null ? run.PrinterName : source.LocalPrinters
                .FirstOrDefault(printer => printer.Id == slot.PrinterId)?.Name ?? run.PrinterName;
            if (run.StartedAt is null)
            {
                if (!automatic.Contains(run.Id) && BuildStartTask(row, printer, source.AsOf, occupied, canManage,
                        earlyStarts.Contains(run.Id), outsideWarehouseHours) is { } startTask)
                {
                    var group = starts[run.Id].FirstOrDefault(v => v.NotifyAt == slot?.StartAt);
                    var state = group is null ? default : readiness[group];
                    tasks.Add(startTask with
                    {
                        IsReady = startTask.IsReady,
                        GroupId = group?.Id,
                        GroupNotifyAt = group?.NotifyAt,
                        IsGroupReady = state.OutcomesKnown,
                        CanGroupStart = state.BedsClear && startTask.IsReady && canManage && run.CanStartRemotely,
                    });
                }
                if (slot is null || row.Issues.Count != 0)
                    continue;
                tasks.Add(RemovalTask(PrintOperatorTaskKind.ReleaseBed, printer, removalStartsAt, false, canManage));
                tasks.Add(RemovalTask(PrintOperatorTaskKind.Inspect, run.PlateName, slot.ReleaseAt, false, canConfirm));
                continue;
            }
            if (run.RemoteNeedsReview)
                tasks.Add(RemovalTask(PrintOperatorTaskKind.ReconcileRun, printer, null, true, canManage));
            else if (run.Outcome is null && !run.RemoteStartPending && !run.IsPrinterActive)
                tasks.Add(RemovalTask(PrintOperatorTaskKind.RecordOutcome, printer, removalStartsAt ?? slot?.PrintEndAt,
                    !run.TracksPrinterTelemetry || slot?.PrintEndAt <= source.AsOf, canManage));
            if (run.BedReleasedAt is null)
                tasks.Add(RemovalTask(PrintOperatorTaskKind.ReleaseBed, printer, removalStartsAt,
                    run.Outcome is not null, canManage));
            if (run.InspectedAt is null)
                tasks.Add(RemovalTask(PrintOperatorTaskKind.Inspect, run.PlateName, slot?.ReleaseAt,
                    run.BedReleasedAt is not null, canConfirm));

            PrintOperatorTask RemovalTask(PrintOperatorTaskKind kind, string subject, DateTime? time,
                bool ready, bool canAct) =>
                new(kind, run.Id, subject, time, ready, canAct)
                {
                    GroupId = inspection.Id,
                    GroupNotifyAt = inspection.NotifyAt,
                    IsGroupReady = inspection.Ready,
                    CanGroupConfirm = inspection.Ready &&
                        run.StartedAt is not null &&
                        run.Outcome == PrintRunOutcome.Completed && run.InspectedAt is null &&
                        (kind == PrintOperatorTaskKind.ReleaseBed || kind == PrintOperatorTaskKind.Inspect && ready) &&
                        (run.BedReleasedAt is not null || canManage) && (run.PlateVersionId is null || canConfirm),
                };
        }

        return tasks;
    }

    private async Task<IReadOnlyList<PrintOperatorTask>> AppendOutputTasksAsync(List<PrintOperatorTask> tasks,
        Guid warehouseId, SchedulePlan plan, bool canConfirm, ClaimsPrincipal user, CancellationToken ct)
    {
        var assembly = await output.QueryAssemblyOptions(warehouseId, onlyAvailable: true).ToListAsync(ct);
        tasks.AddRange(BuildAssemblyTasks(plan.Coverage, assembly, canConfirm));

        var visibleReceipts = await access.For<Receipt>().QueryAsync(user, AccessLevel.View, ct);
        var canProcess = (await receipts.CheckProcessAccessAsync(user, warehouseId, ct)).Allowed;
        var openReceipts = await visibleReceipts.Where(receipt => receipt.WarehouseId == warehouseId &&
                receipt.Status == ReceiptStatus.Processing && receipt.Items.Any(line => line.IsProductionOutput))
            .OrderBy(receipt => receipt.Number)
            .Select(receipt => new { receipt.Id, receipt.Number, receipt.Name }).ToListAsync(ct);
        tasks.AddRange(openReceipts.Select(row => new PrintOperatorTask(PrintOperatorTaskKind.FinishReceipt, row.Id,
            row.Name ?? $"ПРХ-{row.Number:D5}", null, true, canProcess)));
        return tasks.OrderByDescending(task => task.IsReady)
            .ThenBy(task => task.Kind == PrintOperatorTaskKind.Assemble || task.ExpectedAt is null)
            .ThenBy(task => task.Kind == PrintOperatorTaskKind.Assemble ? null : task.ExpectedAt)
            .ThenBy(task => task.Kind).ThenBy(task => task.Kind == PrintOperatorTaskKind.Assemble ? null : (Guid?)task.Id)
            .ToList();
    }

    internal static (string? Id, DateTime? NotifyAt, bool Ready) ResolveInspectionGroup(
        PrintRunDto run, string? plannedGroupId, DateTime? plannedNotifyAt, bool? outcomesKnown)
    {
        if (run.BedReleasedAt is null)
            return (plannedGroupId, plannedNotifyAt, outcomesKnown == true);
        if (run.ReleaseGroupId is { } saved)
            return (saved, run.ReleaseGroupNotifyAt, saved != plannedGroupId || outcomesKnown != false);
        return (plannedGroupId ?? $"released-{run.Id}", plannedNotifyAt, outcomesKnown != false);
    }

    private static ILookup<Guid, DateTime> PlannedGroupReleases(IReadOnlyList<PrintVisitAssignments> assignments) =>
        assignments.SelectMany(a => a.ExistingReleases
                .Concat(a.Prints.Where(pair => pair.Value.Slot.ReleaseAt.HasValue)
                    .Select(pair => KeyValuePair.Create(pair.Key, pair.Value.Slot.ReleaseAt!.Value)))
                .Concat(a.ManualSlots.Where(pair => pair.Value?.ReleaseAt is not null)
                    .Select(pair => KeyValuePair.Create(pair.Key, pair.Value!.ReleaseAt!.Value))))
            .ToLookup(pair => pair.Key, pair => pair.Value);

    internal static (bool OutcomesKnown, bool BedsClear) EvaluateGroupReadiness(bool externallyOccupied,
        IEnumerable<PrintRunDto> occupants, IReadOnlySet<Guid> groupStarts)
    {
        if (externallyOccupied)
            return (false, false);

        var outgoing = occupants.Where(run => !groupStarts.Contains(run.Id)).ToArray();
        return (outgoing.All(run => run.Outcome is not null), outgoing.Length == 0);
    }

    private static PrintOperatorGroup[] OperatorGroups(IReadOnlyList<PrintVisitAssignments> assignments,
        IReadOnlySet<Guid> automatic) =>
        assignments.SelectMany(a => a.Visits.Select(v => v with
            {
                Cycles = v.Cycles.Where(c => c.Job.RunId is not { } id || !automatic.Contains(id)).ToArray()
            }).Where(v => v.Cycles.Count > 0 || v.ExtraPickups.Count > 0).Select(v => new PrintOperatorGroup(
                FormattableString.Invariant($"visit-{v.NotifyAt.Ticks}"), v.NotifyAt, v.ServiceEnd,
                v.Cycles.Select(c => c.Job.PrinterId).Concat(v.ExtraPickups).ToArray(),
                v.Cycles.Select(c => c.Job.RunId).OfType<Guid>().ToHashSet()))
            .Concat(a.ManualPickups.Concat(a.Visits.Select(v => v.BeforeBreak).Append(a.Pickup)
                .OfType<PrintVisitPickup>()).Select(p => new PrintOperatorGroup(
                    FormattableString.Invariant($"pickup-{p.NotifyAt.Ticks}"), p.NotifyAt, p.ServiceEnd,
                    p.Printers, new HashSet<Guid>())))).ToArray();

    private sealed record PrintOperatorGroup(string Id, DateTime NotifyAt, DateTime ServiceEnd,
        IReadOnlyList<Guid> Printers, IReadOnlySet<Guid> Starts);

    internal static IReadOnlyList<PrintOperatorTask> BuildAssemblyTasks(
        PrintDemandCalculation coverage, IEnumerable<PrintAssemblyOptionDto> options, bool canConfirm)
    {
        var tasks = new List<PrintOperatorTask>();
        foreach (var row in coverage.Demands)
        {
            var demand = row.Demand;
            if (row.GoodPartsQuantity > 0)
                tasks.Add(new(PrintOperatorTaskKind.Assemble, demand.CatalogItemId, demand.CatalogItemName,
                    null, true, canConfirm, row.GoodPartsQuantity, demand.Id));
            else if (coverage.AssignedAvailability.TryGetValue(demand.Id, out var ready))
                tasks.Add(new(PrintOperatorTaskKind.Assemble, demand.CatalogItemId, demand.CatalogItemName,
                    ready, false, canConfirm, DemandId: demand.Id));
        }

        var remaining = new Dictionary<Guid, long>(coverage.UnallocatedGoodParts);
        var plannedProducts = tasks.Select(task => task.Id).ToHashSet();
        foreach (var option in options.Where(option => !plannedProducts.Contains(option.Id)))
        {
            var quantity = Math.Min(option.AvailableCount,
                (int)option.Components.Min(part => remaining.GetValueOrDefault(part.PartId) / part.Quantity));
            if (quantity == 0)
                continue;
            tasks.Add(new(PrintOperatorTaskKind.Assemble, option.Id, option.CatalogItemName, null, true, canConfirm, quantity));
            foreach (var part in option.Components)
                remaining[part.PartId] -= (long)part.Quantity * quantity;
        }

        return tasks;
    }

    internal static PrintOperatorTask? BuildStartTask(PrintScheduleRun row, string printer, DateTime asOf,
        IReadOnlySet<Guid> occupied, bool canManage, bool canStartEarly = false, bool outsideWarehouseHours = false)
    {
        if (row.Slot is not { } slot)
            return null;

        var blocked = row.Issues.Any(issue => issue != PrintScheduleIssue.StartOverdue);
        if (blocked && !row.Issues.Contains(PrintScheduleIssue.StartOverdue))
            return null;

        var ready = !blocked && (slot.StartAt <= asOf || canStartEarly) && !occupied.Contains(slot.PrinterId);
        return new(PrintOperatorTaskKind.Start, row.Run.Id, printer, slot.StartAt, ready, canManage)
        {
            IsOutsideWarehouseHours = ready && canStartEarly && outsideWarehouseHours,
        };
    }
}
