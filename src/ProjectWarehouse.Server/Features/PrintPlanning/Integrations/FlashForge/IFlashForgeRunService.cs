using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

public interface IFlashForgeRunService
{
    Task<(PrintRunDto? Run, AppProblemDetails? Error)> StartAsync(
        Guid id, StartPrintRunRequest request, CancellationToken ct);
    Task PollAsync(Guid id, CancellationToken ct);
}
