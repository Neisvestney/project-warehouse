using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
internal sealed record FlashForgeDetail(string? Name, string? Status, string? PrintFileName,
    int PrintLayer, int PrintDuration, [property: JsonPropertyName("pid")] JsonElement? ProductId = null)
{
    public JsonElement? PrintProgress { get; init; }

    internal double? ProgressRatio
    {
        get
        {
            double ratio = 0;
            var parsed = PrintProgress switch
            {
                { ValueKind: JsonValueKind.Number } number => number.TryGetDouble(out ratio),
                { ValueKind: JsonValueKind.String } text => double.TryParse(text.GetString(),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out ratio),
                _ => false,
            };
            return parsed && ratio is >= 0 and <= 1 ? ratio : null;
        }
    }

    internal int? Pid => ProductId switch
    {
        null => null,
        { ValueKind: JsonValueKind.Number } number when number.TryGetInt32(out var value) => value,
        { ValueKind: JsonValueKind.String } text when text.GetString() is "35" or "23" or "0023" or "0x0023" or "0x23"
            => FlashForgeDiscovery.Adventurer5MProductId,
        _ => -1,
    };
}

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
internal sealed record FlashForgeResponse(int? Code, FlashForgeDetail? Detail)
{
    public bool ConfirmsMissingFile => Code == 3;

    public static FlashForgeResponse? Read(GatewayHttpResult? result)
    {
        if (result?.StatusCode is not (>= 200 and < 300))
            return null;

        try
        {
            var response = JsonSerializer.Deserialize<FlashForgeResponse>(result.Body, GatewayProtocol.Json);
            return response?.Code is null ? null : response;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
