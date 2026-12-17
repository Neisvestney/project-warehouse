using Microsoft.EntityFrameworkCore;
using Npgsql;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Integrations.Sync;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

internal sealed class FlashForgeMonitor(
    IServiceScopeFactory scopes, NpgsqlDataSource dataSource, GatewaySessions sessions,
    ILogger<FlashForgeMonitor> logger) : BackgroundService
{
    private readonly DateTime _startedAt = DateTime.UtcNow;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var polling = new Dictionary<Guid, Task>();
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await QueuePollingAsync(polling, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Could not scan FlashForge runs and printers");
                }
            }
        }
        finally
        {
            await Task.WhenAll(polling.Values);
        }
    }

    private async Task QueuePollingAsync(Dictionary<Guid, Task> polling, CancellationToken ct)
    {
        foreach (var id in polling.Where(item => item.Value.IsCompleted).Select(item => item.Key).ToArray())
        {
            var completed = polling[id];
            polling.Remove(id);
            await completed;
        }

        await using var scan = scopes.CreateAsyncScope();
        var db = scan.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var activeRuns = db.PrintRuns.AsNoTracking().Where(run => run.RemoteFileName != null &&
            run.StartedAt != null && run.Outcome == null);
        var active = await activeRuns
            .OrderBy(run => run.RemoteStartPending).ThenBy(run => run.StartedAt).ThenBy(run => run.Id)
            .Select(run => new { run.Id, run.Printer.GatewayId, run.RemoteStartPending, StartedAt = run.StartedAt!.Value })
            .ToListAsync(ct);
        var idleDueBefore = DateTime.UtcNow.AddSeconds(-45);
        var idle = await db.PrintPrinters.AsNoTracking()
            .Where(printer => printer.Type == PrinterType.FlashForgeAdventurer5M && printer.GatewayId != null &&
                (printer.StatusObservedAt == null || printer.StatusObservedAt < idleDueBefore) &&
                !activeRuns.Any(run => run.PrinterId == printer.Id))
            .OrderBy(printer => printer.StatusObservedAt != null).ThenBy(printer => printer.StatusObservedAt)
            .ThenBy(printer => printer.Id)
            .Select(printer => new { printer.Id, printer.WarehouseId, GatewayId = printer.GatewayId!.Value })
            .ToListAsync(ct);
        var activeByGateway = active.ToLookup(run => run.GatewayId ?? Guid.Empty);
        var idleByGateway = idle.Where(printer => sessions.Find(printer.WarehouseId, printer.GatewayId)?.IsOnline == true)
            .GroupBy(printer => printer.GatewayId).ToDictionary(group => group.Key, group => group.First().Id);
        foreach (var gatewayId in activeByGateway.Select(group => group.Key).Union(idleByGateway.Keys))
        {
            if (!polling.ContainsKey(gatewayId))
                polling.Add(gatewayId, PollGatewayAsync(activeByGateway[gatewayId].Select(run =>
                    (run.Id, run.RemoteStartPending, run.StartedAt)),
                    idleByGateway.GetValueOrDefault(gatewayId), gatewayId, ct));
        }
    }

    private async Task PollGatewayAsync(IEnumerable<(Guid Id, bool Pending, DateTime StartedAt)> runs,
        Guid idlePrinterId, Guid gatewayId, CancellationToken ct)
    {
        foreach (var (id, pending, startedAt) in runs)
        {
            if (ct.IsCancellationRequested)
                return;

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<IFlashForgeRunService>();
                await using var jobLock = await PostgresAdvisoryLock.TryAcquireAsync(dataSource,
                    "flashforge-start:", id.ToString("N"), ct);
                if (pending)
                {
                    if (jobLock is not null)
                        await service.ProcessStartAsync(id, startedAt, startedAt < _startedAt, ct);
                    return;
                }

                if (jobLock is not null)
                    await service.PollAsync(id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not poll FlashForge run {PrintRunId}", id);
            }
        }

        if (idlePrinterId != Guid.Empty && !ct.IsCancellationRequested)
            await PollIdlePrinterAsync(idlePrinterId, gatewayId, ct);
    }

    private async Task PollIdlePrinterAsync(Guid id, Guid gatewayId, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var printer = await db.PrintPrinters.AsNoTracking().SingleOrDefaultAsync(printer =>
                printer.Id == id && printer.GatewayId == gatewayId && printer.Type == PrinterType.FlashForgeAdventurer5M &&
                !db.PrintRuns.Any(run => run.PrinterId == id && run.RemoteFileName != null &&
                    run.StartedAt != null && run.Outcome == null), ct);
            if (printer is null)
                return;

            var telemetry = scope.ServiceProvider.GetRequiredService<FlashForgePrinterTelemetry>();
            if (await telemetry.ProbeAsync(printer, ct) is { } observation)
                await telemetry.SaveAsync(observation, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not poll idle FlashForge printer {PrinterId}", id);
        }
    }
}
