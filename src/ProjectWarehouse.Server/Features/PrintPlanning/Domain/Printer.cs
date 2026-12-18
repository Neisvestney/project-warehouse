using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed class Printer : IHasIdentity
{
    public const int NameMaxLength = 100;
    public const int ModelMaxLength = 100;
    public const string Adventurer5MModel = "FlashForge Adventurer 5M";

    public Guid Id { get; init; }
    public Guid WarehouseId { get; set; }
    public Warehouse Warehouse { get; set; } = null!;
    public string Name { get; set; } = null!;
    public PrinterType Type { get; set; } = PrinterType.Unmanaged;
    public string? Model { get; set; }
    public bool IsActive { get; set; } = true;
    public int? PreparationMinutes { get; set; }
    public Guid? GatewayId { get; set; }
    public WarehouseGateway? Gateway { get; set; }
    public string? Ip { get; set; }
    public string? SerialNumber { get; set; }
    public string? ProtectedCheckCode { get; set; }
    public DateTime? StatusObservedAt { get; set; }
    public DateTime? ReadyUntil { get; set; }
    public PrinterConnectionStatus? ObservedConnection { get; set; }
    public string? ObservedActivity { get; set; }
    public string? ObservedFileName { get; set; }
    public byte[]? ObservedFileHash { get; set; }
}
