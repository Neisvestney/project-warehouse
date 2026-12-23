using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Models.Orders;

public class OrderSummaryDto
{
    public Guid Id { get; init; }
    public int Number { get; init; }
    public OrderType Type { get; init; }
    public OrderStatus Status { get; init; }

    /// <summary>Exists on the marketplace but never passed through WMS — not assembled, deducts no stock.</summary>
    public bool IsExternal { get; init; }
    public bool ExcludedFromAnalytics { get; init; }
    public string? Notes { get; init; }
    public DateTime? PlannedShipmentAt { get; init; }
    public DateTime EffectiveDate { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? AssemblyStartedAt { get; init; }
    public DateTime? AssembledAt { get; init; }
    public DateTime? ShippedAt { get; init; }
    /// <summary>Null for an external order: it never entered a WMS warehouse.</summary>
    public Guid? WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public string? CreatedByName { get; init; }
    public int BoxCount { get; init; }
    public int ComponentCount { get; init; }
    public int PositionCount { get; init; }
    public string? SinglePositionName { get; init; }
    public IReadOnlyList<OrderTagDto> Tags { get; init; } = [];

    /// <summary>Null for Direct orders. The FBS table shows the marketplace status from here.</summary>
    public MarketplaceOrderDto? MarketplaceOrder { get; init; }
}
