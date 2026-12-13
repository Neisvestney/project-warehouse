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
        var tasks = new List<PrintOperatorTask>();
        foreach (var row in plan.Runs)
        {
            var (run, slot) = (row.Run, row.Slot);
            var removalStartsAt = slot?.ReleaseAt?.AddMinutes(-source.Settings.RemovalMinutes);
            var printer = slot is null ? run.PrinterName : source.LocalPrinters
                .FirstOrDefault(printer => printer.Id == slot.PrinterId)?.Name ?? run.PrinterName;
            if (run.StartedAt is null)
            {
                if (BuildStartTask(row, printer, source.AsOf, occupied, canManage) is { } startTask)
                    tasks.Add(startTask);
                if (slot is null || row.Issues.Count != 0)
                    continue;
                tasks.Add(new(PrintOperatorTaskKind.ReleaseBed, run.Id, printer, removalStartsAt, false, canManage));
                tasks.Add(new(PrintOperatorTaskKind.Inspect, run.Id, run.PlateName, slot.ReleaseAt, false, canConfirm));
                continue;
            }
            if (run.RemoteNeedsReview)
                tasks.Add(new(PrintOperatorTaskKind.ReconcileRun, run.Id, printer, null, true, canManage));
            else if (run.Outcome is null)
                tasks.Add(new(PrintOperatorTaskKind.RecordOutcome, run.Id, printer, slot?.PrintEndAt,
                    slot?.PrintEndAt <= source.AsOf, canManage));
            if (run.BedReleasedAt is null)
                tasks.Add(new(PrintOperatorTaskKind.ReleaseBed, run.Id, printer, removalStartsAt,
                    run.Outcome is not null, canManage));
            if (run.InspectedAt is null)
                tasks.Add(new(PrintOperatorTaskKind.Inspect, run.Id, run.PlateName, slot?.ReleaseAt,
                    run.BedReleasedAt is not null, canConfirm));
        }

        var assembly = await output.QueryAssemblyOptions(warehouseId, onlyAvailable: true).ToListAsync(ct);
        tasks.AddRange(assembly.Select(row => new PrintOperatorTask(PrintOperatorTaskKind.Assemble, row.Id,
            row.CatalogItemName, null, true, canConfirm, row.AvailableCount)));
        var readyToAssemble = assembly.Select(row => row.Id).ToHashSet();
        tasks.AddRange(plan.Demands.Where(row =>
                row.AvailableAt.HasValue && !readyToAssemble.Contains(row.Demand.CatalogItemId))
            .OrderBy(row => row.AvailableAt).DistinctBy(row => row.Demand.CatalogItemId)
            .Select(row => new PrintOperatorTask(PrintOperatorTaskKind.Assemble, row.Demand.CatalogItemId,
                row.Demand.CatalogItemName, row.AvailableAt, false, canConfirm)));

        var visibleReceipts = await access.For<Receipt>().QueryAsync(user, AccessLevel.View, ct);
        var canProcess = (await receipts.CheckProcessAccessAsync(user, warehouseId, ct)).Allowed;
        var openReceipts = await visibleReceipts.Where(receipt => receipt.WarehouseId == warehouseId &&
                receipt.Status == ReceiptStatus.Processing && receipt.Items.Any(line => line.IsProductionOutput))
            .OrderBy(receipt => receipt.Number)
            .Select(receipt => new { receipt.Id, receipt.Number, receipt.Name }).ToListAsync(ct);
        tasks.AddRange(openReceipts.Select(row => new PrintOperatorTask(PrintOperatorTaskKind.FinishReceipt, row.Id,
            row.Name ?? $"ПРХ-{row.Number:D5}", null, true, canProcess)));
        return tasks.OrderByDescending(task => task.IsReady).ThenBy(task => task.ExpectedAt is null)
            .ThenBy(task => task.ExpectedAt).ThenBy(task => task.Kind).ThenBy(task => task.Id).ToList();
    }

    internal static PrintOperatorTask? BuildStartTask(PrintScheduleRun row, string printer, DateTime asOf,
        IReadOnlySet<Guid> occupied, bool canManage)
    {
        if (row.Slot is not { } slot)
            return null;

        var blocked = row.Issues.Any(issue => issue != PrintScheduleIssue.StartOverdue);
        if (blocked && !row.Issues.Contains(PrintScheduleIssue.StartOverdue))
            return null;

        var ready = !blocked && slot.StartAt <= asOf && !occupied.Contains(slot.PrinterId);
        return new(PrintOperatorTaskKind.Start, row.Run.Id, printer, slot.StartAt, ready, canManage);
    }
}
