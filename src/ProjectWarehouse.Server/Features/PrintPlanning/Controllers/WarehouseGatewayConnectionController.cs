using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Route(PrintPlanningExtensions.ApiPrefix + "/warehouse-gateways/connect")]
public sealed class WarehouseGatewayConnectionController(GatewaySessions sessions) : AppControllerBase
{
    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet]
    public async Task<IActionResult> Connect()
    {
        var error = await sessions.ConnectAsync(HttpContext);
        if (error is null)
            return new EmptyResult();

        if (error.Status == StatusCodes.Status401Unauthorized)
            Response.Headers.WWWAuthenticate = "Bearer";
        return Problem(error);
    }
}
