using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Route(PrintPlanningExtensions.ApiPrefix + "/warehouse-gateways")]
public sealed class WarehouseGatewayConnectionController(GatewaySessions sessions) : AppControllerBase
{
    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("connect")]
    public async Task<IActionResult> Connect() => ToResult(await sessions.ConnectAsync(HttpContext));

    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("transfers/{requestId:guid}")]
    public async Task<IActionResult> Transfer(Guid requestId) => ToResult(await sessions.TransferAsync(HttpContext, requestId));

    private IActionResult ToResult(AppProblemDetails? error)
    {
        if (error is null)
            return new EmptyResult();
        if (error.Status == StatusCodes.Status401Unauthorized)
            Response.Headers.WWWAuthenticate = "Bearer";
        return Problem(error);
    }
}
