using System.Linq.Expressions;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Infrastructure;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed class PrinterDto : IHasIdentity
{
    public Guid Id { get; init; }
    public Guid WarehouseId { get; init; }
    public string WarehouseName { get; init; } = null!;
    public string Name { get; init; } = null!;
    public PrinterType Type { get; init; }
    public string? Model { get; init; }
    public bool IsActive { get; init; }
    public int? PreparationMinutes { get; init; }
    public Guid? GatewayId { get; init; }
    public string? Ip { get; init; }
    public string? SerialNumber { get; init; }

    public static Expression<Func<Printer, PrinterDto>> Projection { get; } = printer => new PrinterDto
    {
        Id = printer.Id,
        WarehouseId = printer.WarehouseId,
        WarehouseName = printer.Warehouse.Name,
        Name = printer.Name,
        Type = printer.Type,
        Model = printer.Model,
        IsActive = printer.IsActive,
        PreparationMinutes = printer.PreparationMinutes,
        GatewayId = printer.GatewayId,
        Ip = printer.Ip,
        SerialNumber = printer.SerialNumber,
    };

    private static readonly Func<Printer, PrinterDto> Map = Projection.Compile();

    public static PrinterDto From(Printer printer) => Map(printer);
}
