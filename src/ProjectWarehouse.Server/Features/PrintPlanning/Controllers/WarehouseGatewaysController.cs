using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Authorize]
[Route(PrintPlanningExtensions.ApiPrefix + "/warehouses/{warehouseId:guid}/gateways")]
[ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
[ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
public sealed class WarehouseGatewaysController(
    ApplicationDbContext db,
    EntityAccessRegistry access,
    GatewaySessions sessions,
    WarehouseGatewayCommands commands,
    IEntityLockService locks,
    IChangeLogService<WarehouseGatewayDto> changeLog,
    IRealtimeNotifier notifier) : AppControllerBase
{
    private EntityAccessRule<WarehouseGateway> Rule => access.For<WarehouseGateway>();

    /// <summary>List registered devices and their connection status.</summary>
    /// <remarks>All gateway management operations require <c>print_planning.manage</c> or
    /// <c>print_planning.manage_assigned</c> for the target warehouse.</remarks>
    [HttpGet]
    [ProducesResponseType<WarehouseGatewayStatus[]>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(Guid warehouseId, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        if (!await db.Warehouses.AnyAsync(warehouse => warehouse.Id == warehouseId, ct))
            return NotFound(ErrorCode.WarehouseNotFound, "Warehouse not found.");

        var gateways = await db.WarehouseGateways.Where(gateway => gateway.WarehouseId == warehouseId)
            .OrderBy(gateway => gateway.Name).ThenBy(gateway => gateway.Id)
            .Select(gateway => new
            {
                Gateway = new WarehouseGatewayDto(gateway.Id, gateway.WarehouseId, gateway.Name),
                gateway.DisconnectedAt,
            })
            .ToListAsync(ct);
        return Ok(gateways.Select(row =>
        {
            var (connectedAt, operation) = sessions.Find(warehouseId, row.Gateway.Id)?.ReadStatus() ?? default;
            return new WarehouseGatewayStatus(row.Gateway, connectedAt != null, connectedAt, row.DisconnectedAt, operation);
        }).ToArray());
    }

    /// <summary>Register a device and issue a token displayed only in this response.</summary>
    /// <remarks>Returns 404 <c>warehouseNotFound</c> for an unknown warehouse.</remarks>
    [HttpPost]
    [LocksEntity<Warehouse>(routeKey: "warehouseId")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<RegisteredWarehouseGateway>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Register(Guid warehouseId, RegisterWarehouseGatewayRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        if (!await db.Warehouses.AnyAsync(warehouse => warehouse.Id == warehouseId, ct))
            return NotFound(ErrorCode.WarehouseNotFound, "Warehouse not found.");

        var token = GatewaySessions.GenerateToken();
        var gateway = new WarehouseGateway
        {
            Id = Guid.NewGuid(),
            WarehouseId = warehouseId,
            Name = request.Name.Trim(),
            TokenHash = GatewaySessions.HashToken(token),
        };
        db.WarehouseGateways.Add(gateway);
        await db.SaveChangesAsync(ct);
        var dto = new WarehouseGatewayDto(gateway.Id, warehouseId, gateway.Name);
        await changeLog.CompareAndSaveToChangelog(null, dto);
        return StatusCode(StatusCodes.Status201Created, new RegisteredWarehouseGateway(dto, token));
    }

    /// <summary>Revoke the device token and disconnect the gateway.</summary>
    /// <remarks>Returns 404 <c>warehouseGatewayNotFound</c> for an unknown device in this warehouse.</remarks>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Revoke(Guid warehouseId, Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;

        var query = db.WarehouseGateways.Where(gateway => gateway.WarehouseId == warehouseId && gateway.Id == id);
        var before = await query.Select(gateway => new WarehouseGatewayDto(gateway.Id, gateway.WarehouseId, gateway.Name))
            .SingleOrDefaultAsync(ct);
        if (before is null)
        {
            sessions.Disconnect(warehouseId, id);
            return GatewayNotFound();
        }

        ct.ThrowIfCancellationRequested();
        var outbox = RealtimeOutbox.Open(HttpContext);
        bool deleted;
        try
        {
            deleted = await db.Database.ExecuteInTransactionAsync("warehouse_gateway.revoke", async () =>
            {
                await locks.LockAsync<WarehouseGateway>(id, CancellationToken.None);
                var printerIds = await db.PrintPrinters.Where(printer => printer.GatewayId == id)
                    .Select(printer => printer.Id).ToListAsync();
                if (await query.ExecuteDeleteAsync() == 0)
                    return false;
                await changeLog.CompareAndSaveToChangelog(before, null);
                foreach (var printerId in printerIds)
                    await notifier.PublishEntityChangedAsync(AppEntityType.Printer, printerId, httpContext: null);
                return true;
            }, CancellationToken.None);
        }
        catch
        {
            outbox.Discard(HttpContext);
            throw;
        }
        finally
        {
            sessions.Disconnect(warehouseId, id);
        }

        await outbox.FlushAsync(HttpContext, notifier, ct);
        return deleted ? NoContent() : GatewayNotFound();
    }

    /// <summary>Read the Adventurer 5M status via a registered gateway.</summary>
    /// <remarks>
    /// Returns the printer's HTTP response with base64 body. Returns 409 <c>warehouseGatewayBusy</c> while busy,
    /// 503 <c>warehouseGatewayOffline</c> before dispatch, 504 <c>warehouseGatewayTimeout</c> on a timeout or
    /// 502 <c>warehouseGatewayDisconnected</c> or <c>warehouseGatewayTransportError</c> during exchange.
    /// </remarks>
    [HttpPost("{id:guid}/detail")]
    [ProducesResponseType<GatewayHttpResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public Task<IActionResult> Detail(Guid warehouseId, Guid id, GatewayPrinterRequest request, CancellationToken ct) =>
        ExecuteAsync(warehouseId, id, () => commands.GetPrinterDetailsAsync(warehouseId, id, request, ct), ct);

    /// <summary>Upload a G-code file to the Adventurer 5M with auto-start disabled.</summary>
    /// <remarks>Returns the printer's HTTP response with base64 body. Gateway errors match the detail endpoint.</remarks>
    [HttpPost("{id:guid}/upload")]
    [RequestSizeLimit(WarehouseGatewayCommands.MaxFileSize + 64 * 1024)]
    [Consumes("multipart/form-data")]
    [ProducesResponseType<GatewayHttpResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public Task<IActionResult> Upload(
        Guid warehouseId,
        Guid id,
        [FromForm, Required, MaxLength(15)] string ip,
        [FromForm, Required, RegularExpression(GatewayPrinterRequest.CredentialPattern)] string serialNumber,
        [FromForm, Required, RegularExpression(GatewayPrinterRequest.CredentialPattern)] string checkCode,
        [Required] IFormFile file,
        CancellationToken ct)
    {
        var request = new GatewayPrinterRequest { Ip = ip, SerialNumber = serialNumber, CheckCode = checkCode };
        return ExecuteAsync(warehouseId, id, () => commands.UploadAsync(warehouseId, id, request, file, ct), ct);
    }

    /// <summary>Collect FlashForge discovery replies on the local network of a gateway.</summary>
    /// <remarks>Each datagram includes its sender address, port and base64 payload. Gateway errors match the detail endpoint.</remarks>
    [HttpPost("{id:guid}/discover")]
    [ProducesResponseType<GatewayDatagram[]>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public Task<IActionResult> Discover(Guid warehouseId, Guid id, CancellationToken ct) =>
        ExecuteAsync(warehouseId, id, () => commands.DiscoverAsync(warehouseId, id, ct), ct);

    private async Task<IActionResult> ExecuteAsync<T>(
        Guid warehouseId, Guid id, Func<Task<(T? Result, AppProblemDetails? Error)>> run, CancellationToken ct)
        where T : class
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        if (!await db.WarehouseGateways.AnyAsync(gateway => gateway.WarehouseId == warehouseId && gateway.Id == id, ct))
            return GatewayNotFound();

        var (result, error) = await run();
        return error is null ? Ok(result) : Problem(error);
    }

    private IActionResult GatewayNotFound() =>
        NotFound(ErrorCode.WarehouseGatewayNotFound, "Gateway not found in this warehouse.");
}
