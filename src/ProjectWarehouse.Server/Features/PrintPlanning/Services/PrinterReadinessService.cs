using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Services;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed class PrinterReadinessService(ApplicationDbContext db, IEntityLockService locks,
    PrintScheduleService schedule, IPrinterConnectionService connections, IFlashForgeRunService remote,
    IRealtimeNotifier notifier, ILogger<PrinterReadinessService> logger, PrintAutoPlanState autoPlanState) : IPrinterReadinessService
{
    internal static bool IsFree(PrinterStatusDto status, DateTime now) =>
        status is { Connection: PrinterConnectionStatus.Online, Activity: "ready", BedOccupied: false,
            PreviouslyObserved: false, ObservedAt: { } observed } && observed >= now.AddMinutes(-2);

    private async Task<DateTime?> ShiftEndAsync(Guid warehouseId, CancellationToken ct)
    {
        var source = await schedule.LoadAsync(warehouseId, DateTime.UtcNow, ct, loadAssignments: false);
        return source is null ? null : PrintScheduleService.ActiveShift(source, PrintScheduleService.NextShift(source))?.End;
    }

    public async Task<List<PrinterReadinessDto>> GetAsync(Guid warehouseId, bool edit, CancellationToken ct)
    {
        var printers = await db.PrintPrinters.AsNoTracking().Where(p => p.WarehouseId == warehouseId && p.IsActive &&
            p.Type == PrinterType.FlashForgeAdventurer5M).OrderBy(p => p.Name).ToListAsync(ct);
        var statuses = await connections.GetStatusesAsync(printers, ct);
        var end = await ShiftEndAsync(warehouseId, ct);
        var now = DateTime.UtcNow;
        var rows = new List<PrinterReadinessDto>();
        foreach (var (printer, status) in printers.Zip(statuses))
        {
            var armed = printer.ReadyUntil > now && printer.ReadyUntil == end;
            var free = IsFree(status, now);
            if (armed || free)
                rows.Add(new(printer.Id, printer.Name, armed ? end : null, edit && free && !armed && end > now,
                    edit && armed));
        }
        return rows;
    }

    public async Task<AppProblemDetails?> ApproveReleasedAsync(Guid warehouseId, Guid printerId, CancellationToken ct)
    {
        var printer = await db.PrintPrinters.FindAsync([printerId], ct);
        if (printer is not { IsActive: true, Type: PrinterType.FlashForgeAdventurer5M } ||
            await ShiftEndAsync(warehouseId, ct) is not { } end || end <= DateTime.UtcNow)
            return AppProblems.Conflict(ErrorCode.PrinterReadinessUnavailable,
                "Readiness requires an active managed printer and an active warehouse shift.");
        printer.ReadyUntil = end;
        return null;
    }

    public async Task<List<PrinterReadinessResult>> SetAsync(SetPrinterReadinessRequest request, CancellationToken ct)
    {
        var results = new List<PrinterReadinessResult>();
        foreach (var id in request.PrinterIds.Distinct())
        {
            try
            {
                var (error, approvedAt) = await db.Database.ExecuteInTransactionAsync<(string?, DateTime?)>(
                    "print.readiness", async () =>
                {
                    await locks.LockAsync<Printer>(id, ct);
                    await locks.LockAsync<Warehouse>(request.WarehouseId, ct);
                    var printer = await db.PrintPrinters.SingleOrDefaultAsync(p => p.Id == id &&
                        p.WarehouseId == request.WarehouseId, ct);
                    DateTime? confirmedAt = null;
                    if (request.Ready)
                    {
                        if (printer is not { IsActive: true } ||
                            !IsFree((await connections.GetStatusesAsync([printer], ct)).Single(), DateTime.UtcNow) ||
                            await ShiftEndAsync(request.WarehouseId, ct) is not { } end || end <= DateTime.UtcNow)
                            return ("notReady", null);
                        var confirmed = await db.PrintPrinters.Where(p => p.Id == id && p.IsActive &&
                                p.ObservedConnection == PrinterConnectionStatus.Online &&
                                p.ObservedActivity == "ready" && p.StatusObservedAt == printer.StatusObservedAt)
                            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.ReadyUntil, end), ct);
                        if (confirmed == 0)
                            return ("notReady", null);
                        confirmedAt = DateTime.UtcNow;
                    }
                    else
                    {
                        if (printer?.ReadyUntil is not { } until || until <= DateTime.UtcNow)
                            return ("notArmed", null);
                        printer.ReadyUntil = null;
                    }
                    await db.SaveChangesAsync(ct);
                    await notifier.PublishEntityChangedAsync(AppEntityType.Printer, id, httpContext: null, ct: ct);
                    return (null, confirmedAt);
                }, ct);
                if (approvedAt is { } at)
                    autoPlanState.ConfirmReadiness(request.WarehouseId, id, at);
                results.Add(new(id, error is null, error));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Could not update readiness for printer {PrinterId}", id);
                results.Add(new(id, false, "failed"));
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
        return results;
    }

    internal static Dictionary<Guid, Guid> Candidates(PrintScheduleService.ScheduleSource source)
    {
        if (!source.Periods.Any(period => period.Start <= source.AsOf && source.AsOf < period.End))
            return [];
        var plan = source.Build(false);
        if (source.ApprovedPrinters.Count > 0)
            return plan.Placements.Where(p => p.Automatic)
                .OrderBy(p => p.Input.Run.PlannedStartAt).ThenBy(p => p.Input.Run.Id)
                .ToDictionary(p => p.Input.Run.PrinterId, p => p.Input.Run.Id);
        var runs = plan.Runs.Where(row => row.Run.CanStartRemotely && row.Slot?.PrinterId == row.Run.PrinterId)
            .ToDictionary(row => row.Run.Id, row => row.Run.PrinterId);
        return PrintScheduleService.RunTasks(source, plan, true, false)
            .Where(task => task.Kind == PrintOperatorTaskKind.Start && task.IsReady && runs.ContainsKey(task.Id))
            .OrderBy(task => task.ExpectedAt).ThenBy(task => task.Id)
            .DistinctBy(task => runs[task.Id]).ToDictionary(task => runs[task.Id], task => task.Id);
    }

    public async Task DispatchAsync(Guid warehouseId, CancellationToken ct)
    {
        var armed = await db.PrintPrinters.Where(p => p.WarehouseId == warehouseId && p.ReadyUntil > DateTime.UtcNow)
            .Select(p => p.Id).ToHashSetAsync(ct);
        if (armed.Count == 0)
            return;

        await db.Database.ExecuteInTransactionAsync("print.ready_start", async () =>
        {
            var ids = await db.PrintRuns.Where(r => r.WarehouseId == warehouseId && armed.Contains(r.PrinterId) &&
                r.StartedAt == null && r.Outcome == null).Select(r => r.Id).ToHashSetAsync(ct);
            if (ids.Count == 0)
                return;
            await locks.LockManyAsync<PrintRun>(ids, ct);
            await locks.LockManyAsync<Printer>(armed, ct);
            await locks.LockAsync<Warehouse>(warehouseId, ct);
            var now = DateTime.UtcNow;
            if (await schedule.LoadAsync(warehouseId, PrintScheduleService.Minute(now), ct) is not { } source ||
                PrintScheduleService.ActiveShift(source, PrintScheduleService.NextShift(source)) is not { } shift ||
                !source.Periods.Any(p => p.Start <= now && now < p.End))
                return;

            var window = source.Periods.Single(p => p.Start <= now && now < p.End);
            if (source.ApprovedPrinters.Count == 0)
                return;
            var candidates = Candidates(source);
            var printers = await db.PrintPrinters.AsNoTracking().Where(p => armed.Contains(p.Id) && p.IsActive &&
                p.WarehouseId == warehouseId && p.ReadyUntil == shift.End).ToListAsync(ct);
            var statuses = (await connections.GetStatusesAsync(printers, ct)).ToDictionary(s => s.Id);
            foreach (var (printerId, runId) in candidates)
            {
                if (!ids.Contains(runId))
                    continue;
                var printer = printers.FirstOrDefault(p => p.Id == printerId);
                if (printer is null || !statuses.TryGetValue(printer.Id, out var status) ||
                    !IsFree(status, DateTime.UtcNow) || DateTime.UtcNow >= shift.End)
                    continue;
                var run = await db.PrintRuns.FindAsync([runId], ct);
                if (run is not { StartedAt: null, Outcome: null } || run.PrinterId != printer.Id)
                    continue;
                var claimed = await db.PrintPrinters.Where(p => p.Id == printer.Id && p.ReadyUntil == shift.End &&
                        p.StatusObservedAt == printer.StatusObservedAt)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.ReadyUntil, shift.End), ct);
                if (claimed == 0)
                    continue;
                var preparation = PrintCycleTiming.Preparation(printer.PreparationMinutes, source.Settings);
                var deadline = source.Settings.AllowUnattendedPrinting ? window.End :
                    shift.End.AddMinutes(-preparation - source.Inputs.Single(i => i.Run.Id == runId).Run.DurationMinutes -
                        source.Settings.RemovalMinutes);
                if (deadline > window.End)
                    deadline = window.End;
                if (DateTime.UtcNow >= deadline)
                    continue;
                var request = new StartPrintRunRequest(printer.Id, run.PlateVersionId, run.GCodeFileId)
                {
                    AutomaticStartDeadline = deadline
                };
                var (_, error) = await remote.QueueStartAsync(run, request, ct);
                if (error is not null)
                    logger.LogWarning("Approved print run {PrintRunId} was not queued: {Error}", run.Id, error.Title);
            }
        }, ct);
    }
}
