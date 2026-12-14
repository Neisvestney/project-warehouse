using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

public interface IFlashForgeRunService
{
    Task<(PrintRunDto? Run, AppProblemDetails? Error)> QueueStartAsync(
        PrintRun run, StartPrintRunRequest request, CancellationToken ct);
    Task ProcessStartAsync(Guid id, DateTime queuedAt, bool interrupted, CancellationToken ct);
    Task<AppProblemDetails?> ConfirmNotStartedAsync(PrintRun run, DateTime expectedStartedAt, CancellationToken ct);
    Task PollAsync(Guid id, CancellationToken ct);
}
