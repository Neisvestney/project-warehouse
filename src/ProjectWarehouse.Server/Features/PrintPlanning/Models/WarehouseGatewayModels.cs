using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Infrastructure;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record RegisterWarehouseGatewayRequest
{
    [JsonRequired, Required, MaxLength(WarehouseGateway.NameMaxLength)]
    public string Name { get; init; } = null!;
}

public sealed record WarehouseGatewayDto(Guid Id, Guid WarehouseId, string Name) : IHasIdentity;

public sealed record RegisteredWarehouseGateway(WarehouseGatewayDto Gateway, string Token);

public sealed record WarehouseGatewayStatus(WarehouseGatewayDto Gateway, bool IsOnline,
    DateTime? ConnectedAt, DateTime? DisconnectedAt, WarehouseGatewayOperation? Operation);

public enum WarehouseGatewayOperation
{
    DiscoverPrinters = 0,
    ReadPrinterStatus = 1,
    UploadFile = 2,
    StartPrint = 3,
    ExecuteCommand = 4,
}

public sealed record GatewayPrinterRequest
{
    public const string CredentialPattern = "^[!-~]{1,128}$";

    [JsonRequired, Required, MaxLength(15)]
    public string Ip { get; init; } = null!;

    [JsonRequired, Required, RegularExpression(CredentialPattern)]
    public string SerialNumber { get; init; } = null!;

    [JsonRequired, Required, RegularExpression(CredentialPattern)]
    public string CheckCode { get; init; } = null!;
}

public sealed record GatewayHttpResult(
    int StatusCode, Dictionary<string, string> Headers, byte[] Body);

public sealed record GatewayDatagram(string Ip, int Port, byte[] Payload);
