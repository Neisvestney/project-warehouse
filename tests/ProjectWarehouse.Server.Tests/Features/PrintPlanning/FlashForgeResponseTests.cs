using System.Text;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Models;
using Xunit;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public sealed class FlashForgeResponseTests
{
    [Theory]
    [InlineData("0", "1", "48")]
    [InlineData("\"0\"", "\"1\"", "\"48\"")]
    public void ReadsStatusAndCounters(string code, string layer, string duration)
    {
        var json = $$"""{"code":{{code}},"detail":{"name":"Office 5M","status":"printing","printFileName":"plate.gcode","printLayer":{{layer}},"printDuration":{{duration}} } }""";

        var response = FlashForgeResponse.Read(Result(200, json));

        Assert.Equal(0, response?.Code);
        Assert.Equal(new FlashForgeDetail("Office 5M", "printing", "plate.gcode", 1, 48), response?.Detail);
    }

    [Theory]
    [InlineData(502, "{\"code\":0}")]
    [InlineData(200, "{\"detail\":{}}")]
    [InlineData(200, "invalid JSON")]
    public void RejectsRepliesThatCannotConfirmACommand(int status, string body) =>
        Assert.Null(FlashForgeResponse.Read(Result(status, body)));

    [Theory]
    [InlineData(200, "{\"code\":3}", true)]
    [InlineData(200, "{\"code\":\"3\"}", true)]
    [InlineData(200, "{\"code\":0}", false)]
    [InlineData(200, "{\"code\":2}", false)]
    [InlineData(404, "{\"code\":3}", false)]
    [InlineData(502, "{\"code\":3}", false)]
    [InlineData(200, "invalid JSON", false)]
    public void OnlyAnExplicitPrinterReplyConfirmsAMissingFile(int status, string body, bool expected) =>
        Assert.Equal(expected, FlashForgeResponse.Read(Result(status, body))?.ConfirmsMissingFile == true);

    [Theory]
    [InlineData("completed", PrintRunOutcome.Completed)]
    [InlineData("cancel", PrintRunOutcome.Canceled)]
    public void TerminalTelemetryCanOnlyResolveAConfirmedStart(string status, PrintRunOutcome outcome)
    {
        Assert.Null(FlashForgeRunService.ReadTerminalOutcome(status, startUnconfirmed: true));
        Assert.Equal(outcome, FlashForgeRunService.ReadTerminalOutcome(status, startUnconfirmed: false));
    }

    [Theory]
    [InlineData(ErrorCode.WarehouseGatewayTransportError, "connection_failed", true)]
    [InlineData(ErrorCode.WarehouseGatewayTransportError, "timeout", true)]
    [InlineData(ErrorCode.WarehouseGatewayTransportError, "invalid_target", false)]
    [InlineData(ErrorCode.WarehouseGatewayTransportError, null, false)]
    [InlineData(ErrorCode.WarehouseGatewayDisconnected, null, true)]
    [InlineData(ErrorCode.DataFileNotFound, null, false)]
    public void RetriesOnlyTransientUploadFailures(ErrorCode code, string? gatewayCode, bool expected)
    {
        var args = gatewayCode is null ? null : new Dictionary<string, object> { ["gatewayCode"] = gatewayCode };
        var error = AppProblems.Root(502, code, "Upload failed.", args);

        Assert.Equal(expected, FlashForgeRunService.CanRetryUpload(error));
    }

    [Theory]
    [InlineData("35")]
    [InlineData("\"35\"")]
    [InlineData("\"0023\"")]
    public void NormalizesAdventurer5MProductId(string pid)
    {
        var json = $$"""{"code":0,"detail":{"pid":{{pid}} } }""";
        Assert.Equal(FlashForgeDiscovery.Adventurer5MProductId, FlashForgeResponse.Read(Result(200, json))?.Detail?.Pid);
    }

    private static GatewayHttpResult Result(int status, string body) => new(status, [], Encoding.UTF8.GetBytes(body));
}
