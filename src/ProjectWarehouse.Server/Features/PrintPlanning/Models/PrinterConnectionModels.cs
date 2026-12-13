using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Infrastructure;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record DiscoverPrintersRequest([property: JsonRequired] Guid GatewayId);

public sealed class ConnectPrinterRequest
{
    [JsonRequired]
    public Guid GatewayId { get; init; }

    public Guid? PrinterId { get; init; }

    [JsonRequired, Required, MaxLength(15)]
    public string Ip { get; init; } = null!;

    [JsonRequired, Required, RegularExpression(GatewayPrinterRequest.CredentialPattern)]
    public string SerialNumber { get; init; } = null!;

    [JsonRequired, Required, RegularExpression(GatewayPrinterRequest.CredentialPattern)]
    public string CheckCode { get; init; } = null!;
}

public sealed record DiscoveredPrinter(string Ip, string SerialNumber, Guid? PrinterId, string? RegisteredName);

public sealed record PrinterRefreshResult(Guid Id, string Name, ErrorCode? Error);
