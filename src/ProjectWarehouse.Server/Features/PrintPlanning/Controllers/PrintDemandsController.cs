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
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Authorize]
[Route(PrintPlanningExtensions.ApiPrefix + "/demands/{warehouseId:guid}")]
public sealed class PrintDemandsController(EntityAccessRegistry access, IPrintDemandService demands,
    IPrintScheduleService schedule) : AppControllerBase
{
    private EntityAccessRule<PrintDemand> Rule => access.For<PrintDemand>();

    /// <summary>Show open warehouse demands, their coverage and the additional runs proposed.</summary>
    [HttpGet("plan")]
    [ProducesResponseType<PrintDemandPlan>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPlan(Guid warehouseId, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.View, warehouseId, ct)) is { } denied)
            return denied;
        var result = await schedule.GetDemandPlanAsync(warehouseId, ct);
        return result is null ? NotFound(ErrorCode.WarehouseNotFound, "Warehouse not found.") : Ok(result);
    }

    /// <summary>Show the warehouse's recurring production proportions.</summary>
    [HttpGet("mix")]
    [ProducesResponseType<PrintMixDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMix(Guid warehouseId, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.View, warehouseId, ct)) is { } denied)
            return denied;
        var result = await schedule.GetMixAsync(warehouseId, ct);
        return result is null ? NotFound(ErrorCode.WarehouseNotFound, "Warehouse not found.") : Ok(result);
    }

    /// <summary>Save the recurring product proportions as whole percentages.</summary>
    [HttpPut("mix")]
    [LocksEntity<Warehouse>("warehouseId")]
    [ProducesResponseType<PrintMixDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SaveMix(Guid warehouseId, SavePrintMixRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (value, error) = await schedule.SaveMixAsync(warehouseId, request, ct);
        return error is null ? Ok(value) : Problem(error);
    }

    /// <summary>Add a product to the recurring mix without changing its existing percentages.</summary>
    [HttpPost("mix/{catalogItemId:guid}")]
    [LocksEntity<Warehouse>("warehouseId")]
    [ProducesResponseType<PrintMixDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> AddToMix(Guid warehouseId, Guid catalogItemId, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (value, error) = await schedule.AddToMixAsync(warehouseId, catalogItemId, ct);
        return error is null ? Ok(value) : Problem(error);
    }

    /// <summary>Filter forecast rows to products with a recipe and compatible published plate coverage.</summary>
    /// <remarks>Accepts up to 100 catalog item IDs. Requires print planning management rights in the warehouse.</remarks>
    [HttpGet("eligible")]
    [ProducesResponseType<IReadOnlyList<Guid>>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetEligible(Guid warehouseId, [FromQuery] Guid[]? catalogItemIds, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var ids = catalogItemIds ?? [];
        if (ids.Length > 100)
            return UnprocessableEntity("catalogItemIds", ErrorCode.OutOfRange, "Request at most 100 catalog items.");
        return Ok(ids.Length == 0 ? [] : await demands.GetEligibleItemsAsync(warehouseId, ids, ct));
    }

    /// <summary>Suggest the initial deadline and quantity from the warehouse stock forecast.</summary>
    /// <remarks>Requires permission to manage print demands and view the stock forecast of the warehouse.</remarks>
    [HttpGet("defaults/{catalogItemId:guid}")]
    [ProducesResponseType<PrintDemandDefaults>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetDefaults(Guid warehouseId, Guid catalogItemId, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        if (AccessError(await access.For<StockMovement>().CheckWarehouseAsync(User, AccessLevel.View, warehouseId, ct)) is { } statsDenied)
            return statsDenied;
        if (AccessError(await access.For<Warehouse>().CheckWarehouseAsync(User, AccessLevel.View, warehouseId, ct)) is { } warehouseDenied)
            return warehouseDenied;
        try
        {
            var (value, error) = await demands.GetDefaultsAsync(User, warehouseId, catalogItemId, ct);
            return error is null ? Ok(value) : Problem(error);
        }
        catch (Infrastructure.ValidationException error)
        {
            return UnprocessableEntity(error);
        }
    }

    /// <summary>Create a warehouse demand for an active product with compatible plate coverage.</summary>
    [HttpPost]
    [Transactional]
    [ProducesResponseType<PrintDemandDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(Guid warehouseId, CreatePrintDemandRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (value, error) = await demands.CreateAsync(warehouseId, request, ct);
        return error is null ? StatusCode(StatusCodes.Status201Created, value) : Problem(error);
    }

    /// <summary>Change an open demand's quantity, deadline or priority.</summary>
    [HttpPut("{id:guid}")]
    [Transactional]
    [ProducesResponseType<PrintDemandDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public Task<IActionResult> Update(Guid warehouseId, Guid id, SavePrintDemandRequest request, CancellationToken ct) =>
        MutateAsync(warehouseId, id, request, ct);

    /// <summary>Close a demand and release its projected supplies for the remaining open demands.</summary>
    [HttpPost("{id:guid}/close")]
    [Transactional]
    [ProducesResponseType<PrintDemandDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Close(Guid warehouseId, Guid id, CancellationToken ct) =>
        MutateAsync(warehouseId, id, null, ct);

    /// <summary>Accept the current proposed additional runs into the manual print queue.</summary>
    /// <remarks>A stale or already accepted proposal returns 409 <c>printDemandPlanChanged</c>.</remarks>
    [HttpPost("plan/accept")]
    [Transactional]
    [ProducesResponseType<PrintDemandPlanAcceptance>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Accept(Guid warehouseId, AcceptPrintDemandPlanRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (value, error) = await schedule.AcceptDemandPlanAsync(warehouseId, request, ct);
        return error is null ? Ok(value) : Problem(error);
    }

    private async Task<IActionResult> MutateAsync(Guid warehouseId, Guid id, SavePrintDemandRequest? request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (value, error) = await demands.UpdateAsync(warehouseId, id, request, ct);
        return error is null ? Ok(value) : Problem(error);
    }
}
