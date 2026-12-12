using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed class PrintRunOutput
{
    public Guid RunId { get; set; }
    public Guid PartId { get; set; }
    public PrintPart Part { get; set; } = null!;
    public int GoodCount { get; set; }
    public int RejectedCount { get; set; }
}

public sealed class PrintPartStock
{
    public Guid Id { get; set; }
    public Guid WarehouseId { get; set; }
    public Guid PartId { get; set; }
    public PrintPart Part { get; set; } = null!;
    public int Quantity { get; set; }
}

public sealed class PrintAssemblyRelease
{
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public Guid WarehouseId { get; set; }
    public Guid CatalogItemId { get; set; }
    public CatalogItem CatalogItem { get; set; } = null!;
    public int Quantity { get; set; }
    public DateTime AssembledAt { get; set; }
    public DateOnly LocalDate { get; set; }
    public Guid? ReceiptItemId { get; set; }
    public ReceiptItem? ReceiptItem { get; set; }
    public int? ReceiptItemOffset { get; set; }
    public DateTime? TransferredAt { get; set; }
    public List<PrintAssemblyComponent> Components { get; set; } = [];
}

public sealed class PrintAssemblyComponent
{
    public Guid ReleaseId { get; set; }
    public Guid PartId { get; set; }
    public PrintPart Part { get; set; } = null!;
    public int Quantity { get; set; }
}

public sealed class PrintDailyReceipt
{
    public Guid WarehouseId { get; set; }
    public DateOnly LocalDate { get; set; }
    public Guid ReceiptId { get; set; }
}
