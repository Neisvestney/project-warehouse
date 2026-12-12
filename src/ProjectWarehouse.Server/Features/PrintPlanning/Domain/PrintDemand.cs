using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed class PrintDemand
{
    public Guid Id { get; set; }
    public Guid WarehouseId { get; set; }
    public Warehouse Warehouse { get; set; } = null!;
    public Guid CatalogItemId { get; set; }
    public CatalogItem CatalogItem { get; set; } = null!;
    public int Quantity { get; set; }
    public int OpeningStock { get; set; }
    public DateOnly DueDate { get; set; }
    public PrintDemandPriority Priority { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
}

public enum PrintDemandPriority
{
    Normal = 0,
    Urgent = 1,
}
