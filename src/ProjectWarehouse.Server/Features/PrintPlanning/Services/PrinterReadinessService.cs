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
    IRealtimeNotifier notifier, ILogger<PrinterReadinessService> logger) : IPrinterReadinessService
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
                var error = await db.Database.ExecuteInTransactionAsync<string?>("print.readiness", async () =>
                {
                    await locks.LockAsync<Printer>(id, ct);
                    await locks.LockAsync<Warehouse>(request.WarehouseId, ct);
                    var printer = await db.PrintPrinters.SingleOrDefaultAsync(p => p.Id == id &&
                        p.WarehouseId == request.WarehouseId, ct);
                    if (request.Ready)
                    {
                        if (printer is not { IsActive: true } ||
                            !IsFree((await connections.GetStatusesAsync([printer], ct)).Single(), DateTime.UtcNow) ||
                            await ShiftEndAsync(request.WarehouseId, ct) is not { } end || end <= DateTime.UtcNow)
                            return "notReady";
                        var confirmed = await db.PrintPrinters.Where(p => p.Id == id && p.IsActive &&
                                p.ObservedConnection == PrinterConnectionStatus.Online &&
                                p.ObservedActivity == "ready" && p.StatusObservedAt == printer.StatusObservedAt)
                            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.ReadyUntil, end), ct);
                        if (confirmed == 0)
                            return "notReady";
                    }
                    else
                    {
                        if (printer?.ReadyUntil is not { } until || until <= DateTime.UtcNow)
                            return "notArmed";
                        printer.ReadyUntil = null;
                    }
                    await db.SaveChangesAsync(ct);
                    await notifier.PublishEntityChangedAsync(AppEntityType.Printer, id, httpContext: null, ct: ct);
                    return null;
                }, ct);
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
            .Select(p => p.Id).ToListAsync(ct);
        if (armed.Count == 0 ||
            await schedule.LoadAsync(warehouseId, PrintScheduleService.Minute(DateTime.UtcNow), ct) is not { } source)
            return;

        foreach (var (id, runId) in Candidates(source).Where(pair => armed.Contains(pair.Key)))
        {
            try
            {
                await db.Database.ExecuteInTransactionAsync("print.ready_start", async () =>
                {
                    await locks.LockAsync<PrintRun>(runId, ct);
                    await locks.LockAsync<Printer>(id, ct);
                    await locks.LockAsync<Warehouse>(warehouseId, ct);
                    var printer = await db.PrintPrinters.AsNoTracking().SingleOrDefaultAsync(p =>
                        p.Id == id && p.WarehouseId == warehouseId && p.IsActive, ct);
                    if (printer?.ReadyUntil is not { } end || end <= DateTime.UtcNow ||
                        await schedule.CheckStartDuringReplanAsync(warehouseId, ct) is not null ||
                        await schedule.LoadAsync(warehouseId, PrintScheduleService.Minute(DateTime.UtcNow), ct)
                            is not { } current ||
                        PrintScheduleService.ActiveShift(current, PrintScheduleService.NextShift(current))?.End != end ||
                        Candidates(current).GetValueOrDefault(id) != runId)
                        return;
                    var run = await db.PrintRuns.FindAsync([runId], ct);
                    if (run is not { StartedAt: null, Outcome: null } || run.PrinterId != id ||
                        run.WarehouseId != warehouseId || end <= DateTime.UtcNow ||
                        !IsFree((await connections.GetStatusesAsync([printer], ct)).Single(), DateTime.UtcNow))
                        return;
                    // Telemetry can revoke approval without taking the entity lock.
                    var claimed = await db.PrintPrinters.Where(p => p.Id == id && p.ReadyUntil == end &&
                            p.StatusObservedAt == printer.StatusObservedAt)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.ReadyUntil, end), ct);
                    if (claimed == 0)
                        return;
                    await remote.QueueStartAsync(run, new(id, run.PlateVersionId, run.GCodeFileId), ct);
                }, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Could not queue approved print run {PrintRunId}", runId);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
    }
}
