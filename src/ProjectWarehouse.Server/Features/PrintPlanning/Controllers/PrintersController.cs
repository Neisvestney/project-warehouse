using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Authorize]
[Route(PrintPlanningExtensions.ApiPrefix + "/printers")]
public sealed class PrintersController(
    ApplicationDbContext db,
    EntityAccessRegistry access,
    IEntityLockService locks,
    IChangeLogService<PrinterDto> changeLog,
    IPrinterConnectionService connections) : AppControllerBase
{
    private PrinterAccessRule Rule => (PrinterAccessRule)access.For<Printer>();

    /// <summary>List printers in warehouses available to the caller.</summary>
    /// <remarks>
    /// Requires <c>print_planning.view</c>, <c>print_planning.manage</c>, <c>print_planning.confirm_output</c>,
    /// or their warehouse-scoped variants. Returns 404 when print planning is disabled.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<Paginated<PrinterDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAll(
        [FromQuery] Guid? warehouseId,
        [FromQuery] bool? isActive,
        [FromQuery][MaxLength(200)] string? search,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var printers = await Rule.QueryAsync(User, AccessLevel.View, ct);
        if (warehouseId is { } id)
            printers = printers.Where(printer => printer.WarehouseId == id);
        if (isActive is { } active)
            printers = printers.Where(printer => printer.IsActive == active);
        printers = printers.WhereMatchesSearch(printer => printer.Name, search);

        return Ok(await printers.OrderBy(printer => printer.Name).ThenBy(printer => printer.Id)
            .Select(PrinterDto.Projection).ToPaginatedAsync(page, pageSize, ct));
    }

    /// <summary>Read device activity and WMS bed occupancy for visible printers.</summary>
    /// <remarks>Uses the list's view permissions. Missing printers and printers outside the caller's scope are omitted.</remarks>
    [HttpGet("statuses")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<IReadOnlyList<PrinterStatusDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetStatuses([FromQuery, MaxLength(200)] Guid[] id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var printers = await Rule.QueryAsync(User, AccessLevel.View, ct);
        var visible = await printers.AsNoTracking().Include(printer => printer.Gateway)
            .Where(printer => id.Contains(printer.Id)).ToListAsync(ct);
        return Ok(await connections.GetStatusesAsync(visible, ct));
    }

    /// <summary>List warehouse choices in the print planning module.</summary>
    /// <remarks>
    /// By default returns warehouses the caller can view in print planning. With <c>forEdit=true</c>, returns
    /// warehouses the caller can manage through <c>print_planning.manage</c> or <c>print_planning.manage_assigned</c>.
    /// </remarks>
    [HttpGet("warehouses")]
    [ProducesResponseType<IReadOnlyList<PrintWarehouseOption>>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetWarehouses([FromQuery] bool forEdit = false, CancellationToken ct = default)
    {
        var level = forEdit ? AccessLevel.Edit : AccessLevel.View;
        if (AccessError(await Rule.PrecheckAsync(User, level, ct)) is { } error)
            return error;

        var warehouses = await Rule.QueryWarehousesAsync(User, level, ct);
        return Ok(await warehouses.OrderBy(warehouse => warehouse.Name).ThenBy(warehouse => warehouse.Id)
            .Select(warehouse => new PrintWarehouseOption(warehouse.Id, warehouse.Name)).ToListAsync(ct));
    }

    /// <summary>Get a printer by ID.</summary>
    /// <remarks>
    /// Requires the same permissions as <see cref="GetAll"/>. Returns 403 <c>printerNotAssignedToWarehouse</c>
    /// when access is scoped to assigned warehouses and the printer belongs to another warehouse.
    /// Returns 404 <c>printerNotFound</c> for an unknown printer.
    /// </remarks>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<PrinterDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var printer = await db.PrintPrinters.AsNoTracking().Include(printer => printer.Warehouse)
            .FirstOrDefaultAsync(printer => printer.Id == id, ct);
        if (printer is null)
            return NotFound(ErrorCode.PrinterNotFound, "Printer not found.");
        if (AccessError(await Rule.CheckAsync(User, AccessLevel.View, printer, ct)) is { } denied)
            return denied;

        return Ok(PrinterDto.From(printer));
    }

    /// <summary>Register a printer at a warehouse.</summary>
    /// <remarks>
    /// Requires <c>print_planning.manage</c> or <c>print_planning.manage_assigned</c> for the target warehouse.
    /// Returns 403 <c>printerNotAssignedToWarehouse</c> outside the caller's scope and 422 <c>warehouseNotFound</c>
    /// for an unknown warehouse.
    /// With <c>reuseByName=true</c>, an active unmanaged registration can reuse a single active printer with
    /// the same name on the warehouse (200). Returns 409 <c>printerNameUnavailable</c> if the name matches
    /// only inactive printers or matches multiple active printers.
    /// </remarks>
    [HttpPost]
    [Transactional]
    [ProducesResponseType<PrinterDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<PrinterDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(
        SavePrinterRequest request, [FromQuery] bool reuseByName = false, CancellationToken ct = default)
    {
        var (warehouse, error) = await GetEditableWarehouseAsync(request.WarehouseId, ct);
        if (error is not null)
            return error;

        if (reuseByName)
        {
            if (!request.IsActive || request.Type is not (null or PrinterType.Unmanaged) ||
                !string.IsNullOrWhiteSpace(request.Model))
                return UnprocessableEntity("reuseByName", ErrorCode.ValidationError,
                    "Name reuse is only available for active unmanaged printers without model details.");

            var name = request.Name.Trim().ToLowerInvariant();
            var matches = await db.PrintPrinters
                .Where(printer => printer.WarehouseId == request.WarehouseId && printer.Type == PrinterType.Unmanaged &&
                    printer.Name.ToLower() == name)
                .OrderByDescending(printer => printer.IsActive)
                .ThenBy(printer => printer.Id)
                .Select(PrinterDto.Projection)
                .Take(2)
                .ToListAsync(ct);
            if (matches.Count > 0)
            {
                if (matches[0].IsActive && (matches.Count == 1 || !matches[1].IsActive))
                    return Ok(matches[0]);

                return Conflict(ErrorCode.PrinterNameUnavailable, "The printer name is inactive or ambiguous.");
            }
        }

        var printer = new Printer { Id = Guid.NewGuid() };
        Apply(printer, request, warehouse!);
        db.PrintPrinters.Add(printer);
        await db.SaveChangesAsync(ct);

        var dto = PrinterDto.From(printer);
        await changeLog.CompareAndSaveToChangelog(null, dto);
        return CreatedAtAction(nameof(GetById), new { id = printer.Id }, dto);
    }

    /// <summary>Update a printer, including its warehouse and availability.</summary>
    /// <remarks>
    /// Requires <c>print_planning.manage</c> or <c>print_planning.manage_assigned</c> for both warehouses.
    /// Returns 403 <c>printerNotAssignedToWarehouse</c> outside the caller's scope, 404 <c>printerNotFound</c>
    /// for an unknown printer and 422 <c>warehouseNotFound</c> for an unknown target warehouse.
    /// An omitted type retains the registered printer type.
    /// </remarks>
    [HttpPut("{id:guid}")]
    [LocksEntity<Printer>]
    [ProducesResponseType<PrinterDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Update(Guid id, SavePrinterRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var printer = await db.PrintPrinters.Include(printer => printer.Warehouse)
            .FirstOrDefaultAsync(printer => printer.Id == id, ct);
        if (printer is null)
            return NotFound(ErrorCode.PrinterNotFound, "Printer not found.");
        if (AccessError(await Rule.CheckAsync(User, AccessLevel.Edit, printer, ct)) is { } denied)
            return denied;

        var before = PrinterDto.From(printer);
        var (warehouse, warehouseError) = await GetEditableWarehouseAsync(request.WarehouseId, ct);
        if (warehouseError is not null)
            return warehouseError;

        if (printer.SerialNumber is not null && (printer.WarehouseId != request.WarehouseId ||
                request.Type is PrinterType.Unmanaged))
        {
            if (await PrinterConnectionService.IsRemoteBedOccupiedAsync(db, id, ct))
                return Problem(PrinterConnectionService.ConnectionInUse());
            PrinterConnectionService.ClearConnection(db, printer);
        }

        Apply(printer, request, warehouse!);
        await db.SaveChangesAsync(ct);

        var dto = PrinterDto.From(printer);
        await changeLog.CompareAndSaveToChangelog(before, dto);
        return Ok(dto);
    }

    /// <summary>Delete a printer without print runs or plate compatibility links.</summary>
    /// <remarks>
    /// Requires management access to the printer's warehouse. Returns 409 <c>printerInUse</c> while a print
    /// run or plate version references the printer.
    /// </remarks>
    [HttpDelete("{id:guid}")]
    [Transactional]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var warehouseId = await db.PrintPrinters.Where(printer => printer.Id == id)
            .Select(printer => (Guid?)printer.WarehouseId).SingleOrDefaultAsync(ct);
        if (warehouseId is null)
            return NotFound(ErrorCode.PrinterNotFound, "Printer not found.");
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId.Value, ct)) is { } denied)
            return denied;

        await locks.LockAsync<Printer>(id, ct, forDelete: true);
        var printer = await db.PrintPrinters.Include(printer => printer.Warehouse)
            .FirstOrDefaultAsync(printer => printer.Id == id, ct);
        if (printer is null)
            return NotFound(ErrorCode.PrinterNotFound, "Printer not found.");
        if (AccessError(await Rule.CheckAsync(User, AccessLevel.Edit, printer, ct)) is { } currentDenied)
            return currentDenied;

        await locks.LockAsync<Warehouse>(printer.WarehouseId, ct);
        if (await db.PrintRuns.AnyAsync(run => run.PrinterId == id, ct) ||
            await db.Set<PrintPlatePrinter>().AnyAsync(compatibility => compatibility.PrinterId == id, ct))
            return Conflict(ErrorCode.PrinterInUse, "The printer is referenced by a print run or plate version.");

        var before = PrinterDto.From(printer);
        db.PrintPrinters.Remove(printer);
        await db.SaveChangesAsync(ct);
        await changeLog.CompareAndSaveToChangelog(before, null);
        return NoContent();
    }

    private async Task<(Warehouse? Warehouse, IActionResult? Error)> GetEditableWarehouseAsync(
        Guid warehouseId, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return (null, denied);

        await locks.LockAsync<Warehouse>(warehouseId, ct: ct);
        var warehouse = await db.Warehouses.FindAsync([warehouseId], ct);
        return warehouse is null
            ? (null, UnprocessableEntity("warehouseId", ErrorCode.WarehouseNotFound, "Warehouse not found."))
            : (warehouse, null);
    }

    private static void Apply(Printer printer, SavePrinterRequest request, Warehouse warehouse)
    {
        if (printer.WarehouseId != warehouse.Id || !request.IsActive)
            printer.ReadyUntil = null;
        printer.WarehouseId = warehouse.Id;
        printer.Warehouse = warehouse;
        if (printer.SerialNumber is null)
            printer.Name = request.Name.Trim();
        printer.Type = request.Type ?? printer.Type;
        printer.Model = printer.Type switch
        {
            PrinterType.FlashForgeAdventurer5M => Printer.Adventurer5MModel,
            _ => string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
        };
        printer.IsActive = request.IsActive;
        printer.PreparationMinutes = request.PreparationMinutes;
    }
}
