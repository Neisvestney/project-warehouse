using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure.Access;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    private async Task<IReadOnlyList<PrintOperatorTask>> TasksAsync(
        ScheduleSource source, SchedulePlan plan, ClaimsPrincipal user, CancellationToken ct)
    {
        var warehouseId = source.WarehouseId;
        var canManage = (await access.For<PrintRun>().CheckWarehouseAsync(user, AccessLevel.Edit, warehouseId, ct))
            .Allowed;
        var canConfirm = (await access.For<PrintPartStock>()
            .CheckWarehouseAsync(user, AccessLevel.Edit, warehouseId, ct)).Allowed;
        var occupied = source.External.Select(row => row.PrinterId).Concat(plan.Runs
                .Where(row => row.Run.StartedAt is not null && row.Run.BedReleasedAt is null)
                .Select(row => row.Run.PrinterId))
            .ToHashSet();
        var earlyStarts = source.Planner().FindEarlyStarts(plan.Placements, source.External, source.LatestReleases,
            occupied, source.WarehousePeriods);
        var outsideWarehouseHours = !source.WarehousePeriods.Any(period =>
            period.Start <= source.AsOf && source.AsOf < period.End);
        var tasks = new List<PrintOperatorTask>();
        foreach (var row in plan.Runs)
        {
            var (run, slot) = (row.Run, row.Slot);
            var removalStartsAt = slot?.ReleaseAt?.AddMinutes(-source.Settings.RemovalMinutes);
            var printer = slot is null ? run.PrinterName : source.LocalPrinters
                .FirstOrDefault(printer => printer.Id == slot.PrinterId)?.Name ?? run.PrinterName;
            if (run.StartedAt is null)
            {
                if (BuildStartTask(row, printer, source.AsOf, occupied, canManage,
                        earlyStarts.Contains(run.Id), outsideWarehouseHours) is { } startTask)
                    tasks.Add(startTask);
                if (slot is null || row.Issues.Count != 0)
                    continue;
                tasks.Add(new(PrintOperatorTaskKind.ReleaseBed, run.Id, printer, removalStartsAt, false, canManage));
                tasks.Add(new(PrintOperatorTaskKind.Inspect, run.Id, run.PlateName, slot.ReleaseAt, false, canConfirm));
                continue;
            }
            if (run.RemoteNeedsReview)
                tasks.Add(new(PrintOperatorTaskKind.ReconcileRun, run.Id, printer, null, true, canManage));
            else if (run.Outcome is null && !run.RemoteStartPending)
                tasks.Add(new(PrintOperatorTaskKind.RecordOutcome, run.Id, printer, removalStartsAt ?? slot?.PrintEndAt,
                    !run.TracksPrinterTelemetry || slot?.PrintEndAt <= source.AsOf, canManage));
            if (run.BedReleasedAt is null)
                tasks.Add(new(PrintOperatorTaskKind.ReleaseBed, run.Id, printer, removalStartsAt,
                    run.Outcome is not null, canManage));
            if (run.InspectedAt is null)
                tasks.Add(new(PrintOperatorTaskKind.Inspect, run.Id, run.PlateName, slot?.ReleaseAt,
                    run.BedReleasedAt is not null, canConfirm));
        }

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
