using Microsoft.EntityFrameworkCore;
using Npgsql;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Integrations.Sync;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

internal sealed class FlashForgeMonitor(
    IServiceScopeFactory scopes, NpgsqlDataSource dataSource, ILogger<FlashForgeMonitor> logger) : BackgroundService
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
            .OrderBy(run => run.RemoteStartPending).ThenBy(run => run.StartedAt).ThenBy(run => run.Id)
            .Select(run => new { run.Id, run.Printer.GatewayId, run.RemoteStartPending, StartedAt = run.StartedAt!.Value })
            .ToListAsync(ct);

        foreach (var group in active.GroupBy(row => row.GatewayId ?? Guid.Empty))
        {
            if (!polling.ContainsKey(group.Key))
                polling.Add(group.Key, PollGatewayAsync(group.Select(row =>
                    (row.Id, row.RemoteStartPending, row.StartedAt)), ct));
        }
    }

    private async Task PollGatewayAsync(IEnumerable<(Guid Id, bool Pending, DateTime StartedAt)> runs, CancellationToken ct)
    {
        foreach (var (id, pending, startedAt) in runs)
        {
            if (ct.IsCancellationRequested)
                return;

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<IFlashForgeRunService>();
                if (pending)
                {
                    await using var jobLock = await PostgresAdvisoryLock.TryAcquireAsync(dataSource,
                        "flashforge-start:", id.ToString("N"), ct);
                    if (jobLock is not null)
                        await service.ProcessStartAsync(id, startedAt, startedAt < _startedAt, ct);
                    return;
                }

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
}
