using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Realtime;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed class PrintAutoPlanState
{
    private readonly ConcurrentDictionary<Guid, Entry> entries = new();

    internal sealed record Entry(string? Fingerprint, PrintAutoPlanStatus Status,
        Guid? MixRevision = null, string? InputsFingerprint = null);

    internal Entry Read(Guid id) => entries.GetValueOrDefault(id) ??
        new(null, new(null, null, null, false, false, []));

    internal void Update(Guid id, Entry state) => entries[id] = state;
}

internal sealed class PrintAutoPlanWorker(IServiceScopeFactory scopes, PrintAutoPlanState state,
    IRealtimeNotifier notifier, ILogger<PrintAutoPlanWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try
            {
                await ScanAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(error, "Could not scan warehouses for print shift planning");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        await using var scan = scopes.CreateAsyncScope();
        var db = scan.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var warehouses = await db.Warehouses.Where(warehouse =>
                warehouse.PrintMix != null ||
                db.PrintPrinters.Any(printer => printer.WarehouseId == warehouse.Id) ||
                db.PrintDemands.Any(demand => demand.WarehouseId == warehouse.Id && demand.ClosedAt == null) ||
                db.PrintRuns.Any(run => run.WarehouseId == warehouse.Id && run.AutoPlanShiftStartAt != null &&
                    run.StartedAt == null && run.Outcome == null))
            .Select(warehouse => warehouse.Id).ToListAsync(ct);
        foreach (var warehouseId in warehouses)
        {
            try
            {
                await using var dispatch = scopes.CreateAsyncScope();
                await dispatch.ServiceProvider.GetRequiredService<IPrinterReadinessService>()
                    .DispatchAsync(warehouseId, ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogError(error, "Could not dispatch ready printers for warehouse {WarehouseId}", warehouseId);
            }
            var before = state.Read(warehouseId);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<PrintScheduleService>();
                var updated = await service.UpdateAutoPlanAsync(warehouseId, before, ct);
                if (updated is null)
                    continue;
                state.Update(warehouseId, updated);
                await NotifyAsync(warehouseId, ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogError(error, "Could not update the print shift plan for warehouse {WarehouseId}", warehouseId);
                state.Update(warehouseId, before with { Status = before.Status with { IsRunning = false, HasError = true } });
                if (!before.Status.HasError)
                    await NotifyAsync(warehouseId, ct);
            }
        }
    }

    private ValueTask NotifyAsync(Guid warehouseId, CancellationToken ct) =>
        notifier.PublishEntityChangedAsync(AppEntityType.Warehouse, warehouseId, httpContext: null, ct: ct);
}
