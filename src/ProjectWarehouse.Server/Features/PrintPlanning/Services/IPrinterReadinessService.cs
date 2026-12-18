using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public interface IPrinterReadinessService
{
    Task<List<PrinterReadinessDto>> GetAsync(Guid warehouseId, bool edit, CancellationToken ct);
    Task<List<PrinterReadinessResult>> SetAsync(SetPrinterReadinessRequest request, CancellationToken ct);
    Task DispatchAsync(Guid warehouseId, CancellationToken ct);
    Task<AppProblemDetails?> ApproveReleasedAsync(Guid warehouseId, Guid printerId, CancellationToken ct);
}
