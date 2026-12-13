using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

internal sealed class FlashForgeMonitor(IServiceScopeFactory scopes, ILogger<FlashForgeMonitor> logger) : BackgroundService
{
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
                    await QueueActiveAsync(polling, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Could not scan active FlashForge runs");
                }
            }
        }
        finally
        {
            await Task.WhenAll(polling.Values);
        }
    }

    private async Task QueueActiveAsync(Dictionary<Guid, Task> polling, CancellationToken ct)
    {
        foreach (var id in polling.Where(item => item.Value.IsCompleted).Select(item => item.Key).ToArray())
        {
            var completed = polling[id];
            polling.Remove(id);
            await completed;
        }

        await using var scan = scopes.CreateAsyncScope();
        var db = scan.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var active = await db.PrintRuns.AsNoTracking().Where(run => run.RemoteFileName != null &&
                run.StartedAt != null && run.Outcome == null)
            .OrderBy(run => run.StartedAt).Select(run => new { run.Id, run.Printer.GatewayId }).ToListAsync(ct);

        foreach (var group in active.GroupBy(row => row.GatewayId ?? Guid.Empty))
        {
            if (!polling.ContainsKey(group.Key))
                polling.Add(group.Key, PollGatewayAsync(group.Select(row => row.Id), ct));
        }
    }

    private async Task PollGatewayAsync(IEnumerable<Guid> runIds, CancellationToken ct)
    {
        foreach (var id in runIds)
        {
            if (ct.IsCancellationRequested)
                return;

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IFlashForgeRunService>().PollAsync(id, ct);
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
}
