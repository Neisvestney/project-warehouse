using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Authorize]
[Route(PrintPlanningExtensions.ApiPrefix + "/warehouses/{warehouseId:guid}/printers")]
[ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
[ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
public sealed class PrinterConnectionsController(EntityAccessRegistry access, IPrinterConnectionService connections)
    : AppControllerBase
{
    private EntityAccessRule<Printer> Rule => access.For<Printer>();

    /// <summary>Find Adventurer 5M printers and match serial numbers to the selected warehouse.</summary>
    /// <remarks>Returns 404 <c>warehouseGatewayNotFound</c> if the gateway is not registered in this warehouse.</remarks>
    [HttpPost("discover")]
    [ProducesResponseType<IReadOnlyList<DiscoveredPrinter>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Discover(Guid warehouseId, DiscoverPrintersRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (result, problem) = await connections.DiscoverAsync(warehouseId, request.GatewayId, ct);
        return problem is null ? Ok(result) : Problem(problem);
    }

    /// <summary>Authenticate to a printer and register or replace its warehouse connection.</summary>
    /// <remarks>
    /// With an occupied bed, changing the IP through the current gateway requires discovery of the registered serial
    /// at the requested address. Returns 422 <c>printerConnectionRejected</c> if discovery does not confirm the address,
    /// credentials are rejected, or the hardware is incompatible, and <c>printerDeviceNameUnavailable</c> when the
    /// device name is unavailable. Returns 409 <c>printerSerialAlreadyRegistered</c> for a conflicting serial and
    /// <c>printerConnectionInUse</c> when an occupied bed prevents a connection change.
    /// </remarks>
    [HttpPost("connect")]
    [ProducesResponseType<PrinterDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Connect(Guid warehouseId, ConnectPrinterRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (result, problem) = await connections.ConnectAsync(warehouseId, request, ct);
        return problem is null ? Ok(result) : Problem(problem);
    }

    /// <summary>Remove a printer's network connection and stored check code.</summary>
    /// <remarks>Returns 409 <c>printerConnectionInUse</c> while a remotely tracked print occupies the bed.</remarks>
    [HttpDelete("{printerId:guid}/connection")]
    [LocksEntity<Printer>("printerId")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Disconnect(Guid warehouseId, Guid printerId, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var problem = await connections.DisconnectAsync(warehouseId, printerId, ct);
        return problem is null ? NoContent() : Problem(problem);
    }

    /// <summary>Refresh registered printer names from the devices and return each printer's result.</summary>
    [HttpPost("refresh")]
    [ProducesResponseType<IReadOnlyList<PrinterRefreshResult>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Refresh(Guid warehouseId, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (result, problem) = await connections.RefreshAsync(warehouseId, ct);
        return problem is null ? Ok(result) : Problem(problem);
    }
}
