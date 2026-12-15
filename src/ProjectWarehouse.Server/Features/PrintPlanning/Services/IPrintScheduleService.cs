using System.Security.Claims;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public interface IPrintScheduleService
{
    Task<PrintScheduleBoard?> GetAsync(Guid warehouseId, ClaimsPrincipal user, CancellationToken ct);
    Task<AppProblemDetails?> CheckStartDuringReplanAsync(Guid warehouseId, CancellationToken ct);
    Task<(WarehousePrintSettings? Value, AppProblemDetails? Error)> UpdateSettingsAsync(
        Guid warehouseId, WarehousePrintSettings request, CancellationToken ct);
    Task<(PrintSchedulePreview? Value, AppProblemDetails? Error)> PreviewAsync(Guid warehouseId,
        PreviewPrintScheduleRequest request, ClaimsPrincipal user, CancellationToken ct);
    Task<AppProblemDetails?> AcceptAsync(Guid warehouseId, AcceptPrintScheduleRequest request, CancellationToken ct);
    Task<PrintDemandPlan?> GetDemandPlanAsync(Guid warehouseId, CancellationToken ct);
    Task<PrintMixDto?> GetMixAsync(Guid warehouseId, CancellationToken ct);
    Task<(PrintMixDto? Value, AppProblemDetails? Error)> SaveMixAsync(
        Guid warehouseId, SavePrintMixRequest request, CancellationToken ct);
    Task<(PrintMixDto? Value, AppProblemDetails? Error)> AddToMixAsync(
        Guid warehouseId, Guid catalogItemId, CancellationToken ct);
    Task<(PrintDemandPlanAcceptance? Value, AppProblemDetails? Error)> AcceptDemandPlanAsync(
        Guid warehouseId, AcceptPrintDemandPlanRequest request, CancellationToken ct);
}
