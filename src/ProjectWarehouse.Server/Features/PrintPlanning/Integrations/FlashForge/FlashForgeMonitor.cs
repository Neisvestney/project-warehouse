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
    private readonly Dictionary<Guid, int> _cacheBypasses = new();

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
            .Select(run => new { run.Id, run.WarehouseId, run.Printer.GatewayId, run.RemoteStartPending, run.RemoteUploadRetryAt,
                PreparationBlocked = run.RemoteStartError != null,
                Cached = db.PrinterGCodeFiles.Any(file => file.PrinterId == run.PrinterId &&
                    file.PrinterSerialNumber == run.Printer.SerialNumber &&
                    file.Sha256 == (run.PlateVersionId != null ? run.PlateVersion!.Sha256 : run.GCodeSha256)),
                StartedAt = run.StartedAt!.Value })
            .ToListAsync(ct);
        var idle = await db.PrintPrinters.AsNoTracking()
            .Where(printer => printer.Type == PrinterType.FlashForgeAdventurer5M && printer.GatewayId != null &&
                !activeRuns.Any(run => run.PrinterId == printer.Id && !run.RemoteStartPending))
            .OrderBy(printer => printer.StatusObservedAt != null).ThenBy(printer => printer.StatusObservedAt)
            .ThenBy(printer => printer.Id)
            .Select(printer => new { printer.Id, printer.WarehouseId, printer.StatusObservedAt, GatewayId = printer.GatewayId!.Value })
            .ToListAsync(ct);
        var activeByGateway = active.ToLookup(run => run.GatewayId ?? Guid.Empty);
        var now = DateTime.UtcNow;
        var due = active.Where(run => run.RemoteStartPending &&
            IsPreparationDue(run.PreparationBlocked, run.RemoteUploadRetryAt, now) &&
            (run.RemoteUploadRetryAt is null || run.GatewayId is not { } gatewayId ||
                sessions.Find(run.WarehouseId, gatewayId)?.IsOnline == true)).ToLookup(run => run.GatewayId ?? Guid.Empty);
        var preparingGateways = due.Where(group => group.Any(run => !run.Cached)).Select(group => group.Key).ToHashSet();
        var idleDueBefore = now.AddSeconds(-45);
        var idleByGateway = idle.Where(printer => sessions.Find(printer.WarehouseId, printer.GatewayId)?.IsOnline == true)
            .GroupBy(printer => printer.GatewayId).ToDictionary(group => group.Key, group =>
                (preparingGateways.Contains(group.Key) ? group : group.Where(printer =>
                    printer.StatusObservedAt == null || printer.StatusObservedAt < idleDueBefore).Take(1))
                .Select(printer => printer.Id).ToArray());
        foreach (var gatewayId in activeByGateway.Select(group => group.Key).Union(idleByGateway.Keys))
        {
            if (!polling.ContainsKey(gatewayId))
            {
                var candidates = activeByGateway[gatewayId].ToArray();
                var pending = due[gatewayId]
                    .OrderBy(run => run.RemoteUploadRetryAt ?? run.StartedAt).ToArray();
                var selectedIndex = SelectPending(pending.Select(run => run.Cached).ToArray(),
                    _cacheBypasses.GetValueOrDefault(gatewayId));
                var selected = selectedIndex < 0 ? null : pending[selectedIndex];
                if (selected is not null)
                    _cacheBypasses[gatewayId] = selected == pending.First() ? 0 : _cacheBypasses.GetValueOrDefault(gatewayId) + 1;
                var ordered = candidates.Where(run => !run.RemoteStartPending)
                    .Concat(selected is null ? [] : new[] { selected });
                polling.Add(gatewayId, PollGatewayAsync(ordered.Select(run =>
                    (run.Id, run.RemoteStartPending, run.StartedAt)),
                    selected?.Cached == true
                        ? (idleByGateway.GetValueOrDefault(gatewayId) ?? []).Take(1).ToArray()
                        : idleByGateway.GetValueOrDefault(gatewayId) ?? [], gatewayId, ct));
            }
        }
    }

    internal static bool IsPreparationDue(bool blocked, DateTime? retryAt, DateTime now) =>
        !blocked && (retryAt is null || retryAt <= now);

    internal static int SelectPending(IReadOnlyList<bool> cached, int bypasses)
    {
        if (cached.Count == 0)
            return -1;
        if (bypasses < 3)
            for (var index = 0; index < cached.Count; index++)
                if (cached[index])
                    return index;
        return 0;
    }

    private async Task PollGatewayAsync(IEnumerable<(Guid Id, bool Pending, DateTime StartedAt)> runs,
        Guid[] idlePrinterIds, Guid gatewayId, CancellationToken ct)
    {
        foreach (var idlePrinterId in idlePrinterIds)
            await PollIdlePrinterAsync(idlePrinterId, gatewayId, ct);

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
                        await service.ProcessStartAsync(id, startedAt, false, ct);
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
                    run.StartedAt != null && run.Outcome == null && !run.RemoteStartPending), ct);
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
