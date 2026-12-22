using System.Security.Claims;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public interface IPrintScheduleService
{
    Task<PrintScheduleBoard?> GetAsync(Guid warehouseId, ClaimsPrincipal user, CancellationToken ct);
    Task<AppProblemDetails?> SkipOptionalVisitAsync(Guid warehouseId, string visitId,
        ClaimsPrincipal user, Guid? authorId, CancellationToken ct);
    Task<PrintShiftSummary?> GetShiftAsync(Guid warehouseId, DateOnly date, ClaimsPrincipal user, CancellationToken ct);
    Task<(PrintShiftProfilePreview? Value, AppProblemDetails? Error)> PreviewShiftProfileAsync(
        Guid warehouseId, DateOnly date, PreviewPrintShiftProfileRequest request, CancellationToken ct);
    Task<AppProblemDetails?> ApplyShiftProfileAsync(Guid warehouseId, DateOnly date,
        ApplyPrintShiftProfileRequest request, Guid? authorId, CancellationToken ct);
    Task<AppProblemDetails?> CheckStartDuringReplanAsync(Guid warehouseId, CancellationToken ct);
    Task<bool> IsGroupMemberAsync(PrintRun run, string groupId, bool start, CancellationToken ct);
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
