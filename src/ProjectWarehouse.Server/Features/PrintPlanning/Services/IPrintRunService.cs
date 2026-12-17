using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public interface IPrintRunService
{
    Task<AppProblemDetails?> AssignAsync(PrintRun run, UpdatePrintRunAssignmentRequest request, CancellationToken ct,
        string? uploadedGCodeSha256 = null, PrintGCodeMetadata? metadata = null);
    Task<AppProblemDetails?> StartAsync(PrintRun run, StartPrintRunRequest request, CancellationToken ct);
    Task<AppProblemDetails?> SetOutcomeAsync(PrintRun run, PrintRunOutcome outcome, CancellationToken ct);
    Task<AppProblemDetails?> ReleaseBedAsync(PrintRun run, CancellationToken ct);
}
