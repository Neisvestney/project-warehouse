using System.Security.Claims;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public interface IPrintOutputService
{
    IQueryable<PrintAssemblyOptionDto> QueryAssemblyOptions(
        Guid warehouseId, string? search = null, bool onlyAvailable = false, Guid? catalogItemId = null);
    Task<AppProblemDetails?> InspectAsync(PrintRun run, InspectPrintRunRequest request, CancellationToken ct);
    Task<(PrintPartStockDto? Stock, AppProblemDetails? Error)> SetStockAsync(
        Guid warehouseId, Guid partId, SetPrintPartStockRequest request, CancellationToken ct);
    Task<(PrintAssemblyRelease? Release, AppProblemDetails? Error)> AssembleAsync(
        Guid warehouseId, ConfirmPrintAssemblyRequest request, Guid? userId, CancellationToken ct);
    Task<AppProblemDetails?> TransferAsync(PrintAssemblyRelease release, Guid receiptId, CancellationToken ct);
    Task<IQueryable<PrintAssemblyReleaseDto>> QueryReleasesAsync(
        ClaimsPrincipal user, IQueryable<PrintAssemblyRelease> releases, CancellationToken ct);
}
