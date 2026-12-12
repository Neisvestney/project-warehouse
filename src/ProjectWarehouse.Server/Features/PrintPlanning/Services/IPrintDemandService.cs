using System.Security.Claims;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public interface IPrintDemandService
{
    Task<IReadOnlyList<Guid>> GetEligibleItemsAsync(Guid warehouseId, IReadOnlyCollection<Guid> itemIds, CancellationToken ct);
    Task<(PrintDemandDefaults? Value, AppProblemDetails? Error)> GetDefaultsAsync(
        ClaimsPrincipal user, Guid warehouseId, Guid itemId, CancellationToken ct);
    Task<(PrintDemandDto? Value, AppProblemDetails? Error)> CreateAsync(
        Guid warehouseId, CreatePrintDemandRequest request, CancellationToken ct);
    Task<(PrintDemandDto? Value, AppProblemDetails? Error)> UpdateAsync(
        Guid warehouseId, Guid id, SavePrintDemandRequest? request, CancellationToken ct);
}
