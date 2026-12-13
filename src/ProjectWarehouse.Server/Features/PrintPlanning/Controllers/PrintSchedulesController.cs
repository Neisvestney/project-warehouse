using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Authorize]
[Route(PrintPlanningExtensions.ApiPrefix + "/schedule/{warehouseId:guid}")]
public sealed class PrintSchedulesController(
    EntityAccessRegistry access, IPrintScheduleService schedule) : AppControllerBase
{
    private EntityAccessRule<PrintRun> Rule => access.For<PrintRun>();

    /// <summary>Show the warehouse's accepted schedule, current bed occupancy and operator tasks.</summary>
    [HttpGet]
    [ProducesResponseType<PrintScheduleBoard>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid warehouseId, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.View, warehouseId, ct)) is { } denied)
            return denied;
        var result = await schedule.GetAsync(warehouseId, User, ct);
        return result is null ? NotFound(ErrorCode.WarehouseNotFound, "Warehouse not found.") : Ok(result);
    }

    /// <summary>Set preparation, operator hours, turnaround and unattended printing for the warehouse.</summary>
    [HttpPut("settings")]
    [PublishesEntityChanged(AppEntityType.Warehouse, routeKey: "warehouseId")]
    [LocksEntity<Warehouse>("warehouseId")]
    [ProducesResponseType<WarehousePrintSettings>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateSettings(Guid warehouseId, WarehousePrintSettings request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (result, problem) = await schedule.UpdateSettingsAsync(warehouseId, request, ct);
        return problem is null ? Ok(result) : Problem(problem);
    }

    /// <summary>Preview a recalculation or a manual move, including changed demand availability.</summary>
    /// <remarks>Returns 422 <c>printScheduleSlotUnavailable</c> for an invalid explicit move.</remarks>
    [HttpPost("preview")]
    [ProducesResponseType<PrintSchedulePreview>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Preview(Guid warehouseId, PreviewPrintScheduleRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (result, problem) = await schedule.PreviewAsync(warehouseId, request, User, ct);
        return problem is null ? Ok(result) : Problem(problem);
    }

    /// <summary>Apply a complete preview without modifying started or implicitly moving pinned runs.</summary>
    /// <remarks>Returns 409 <c>printScheduleChanged</c> when the snapshot has changed or expired.</remarks>
    [HttpPost("accept")]
    [Transactional]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Accept(Guid warehouseId, AcceptPrintScheduleRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var problem = await schedule.AcceptAsync(warehouseId, request, ct);
        return problem is null ? NoContent() : Problem(problem);
    }
}
