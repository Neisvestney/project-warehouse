using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed class Printer : IHasIdentity
{
    public const int NameMaxLength = 100;
    public const int ModelMaxLength = 100;

    public Guid Id { get; init; }
    public Guid WarehouseId { get; set; }
    public Warehouse Warehouse { get; set; } = null!;
    public string Name { get; set; } = null!;
    public PrinterType Type { get; set; } = PrinterType.Unmanaged;
    public string? Model { get; set; }
    public bool IsActive { get; set; } = true;
}
