using System.ComponentModel.DataAnnotations;
using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Models.Forecast;

/// <summary>
/// Filters of the forecast page. Window, averaging mode and time zone are absent on purpose: they are
/// warehouse settings, not page filters, so the number reads the same for everyone looking at it.
/// </summary>
public class StockForecastListRequest
{
    /// <summary>
    /// Required: consumption differs per warehouse, and an average across all of them means nothing.
    /// </summary>
    [Required]
    public Guid? WarehouseId { get; init; }

    public string? SearchString { get; init; }

    /// <summary>Physical types to keep. Empty means both <c>Standard</c> and <c>Unit</c>.</summary>
    public CatalogItemType[]? CatalogItemTypes { get; init; }

    /// <summary>Keeps items carrying any of these tags.</summary>
    public Guid[]? TagIds { get; init; }

    /// <summary>Drops items carrying any of these tags.</summary>
    public Guid[]? ExcludedTagIds { get; init; }

    public bool? IsArchived { get; init; }

    /// <summary>
    /// <c>true</c> keeps only variation rows, <c>false</c> only physical items, <c>null</c> both — minus the
    /// items already nested as members of a variation row in the same result.
    /// <c>CatalogItemTypes</c> narrows the physical rows only.
    /// </summary>
    public bool? IsVariation { get; init; }

    /// <summary>Leaves only <c>OutOfStock</c> and <c>Warning</c>.</summary>
    public bool OnlyWarnings { get; init; }

    /// <summary>Keeps active products whose recipe can be printed on the selected warehouse's printers.</summary>
    public bool OnlyPrintable { get; init; }

    /// <summary>
    /// Reserves the not-yet-fulfilled quantity of items on orders currently in <c>Assembly</c> against
    /// stock, as if it were already spoken for. A Bundle component is exploded into its own components
    /// recursively; a Variation slot follows the latest assembly of the same item on this warehouse, and
    /// without one reserves against that variation's own row only.
    /// </summary>
    public bool AccountForAssembly { get; init; }

    /// <summary>
    /// <see cref="AccountForAssembly"/> extended to <c>Draft</c> and <c>Confirmed</c> orders, whose boxes are
    /// reserved in full. Implies <see cref="AccountForAssembly"/>.
    /// </summary>
    public bool AccountForAllOrders { get; init; }

    /// <summary>
    /// Adds <see cref="StockForecastDto.InTransit"/> to stock for days left and status. The row's
    /// <c>Stock</c> stays what is on the shelf.
    /// </summary>
    public bool AccountForInTransit { get; init; }

    /// <summary>Uses consumption of distinct members of the item's variations; applies only when IsVariation is false.</summary>
    public bool ConsumptionFromVariations { get; init; }

    public StockForecastSortBy SortBy { get; init; } = StockForecastSortBy.Default;

    public SortOrder SortOrder { get; init; } = SortOrder.Asc;
}
