namespace ProjectWarehouse.Server.Domain;

public enum AppEntityType
{
    Unknown = 0,
    User = 1,
    Roles = 2,
    Warehouse = 3,
    CatalogItem = 4,
    StoragePlaceNode = 5,
    Receipt = 6,
    Writeoff = 7,
    Order = 8,
    Stocktake = 14,
    MarketplaceAccount = 9,
    MarketplaceCard = 10,
    MarketplaceAutoMapRule = 15,

    /// <summary>
    /// The auto-mapping rule set as one object. Individual rules are journalled under
    /// <see cref="MarketplaceAutoMapRule"/>; this value addresses the whole set — the page lock and the
    /// change event are keyed by it.
    /// </summary>
    MarketplaceAutoMapRules = 16,

    /// <summary>
    /// The changelog itself. Not something a user opens a page for — it exists so the storage
    /// statistics can name the table instead of lumping it into Unknown.
    /// </summary>
    ChangeLog = 11,

    /// <summary>Stock rows. Like <see cref="ChangeLog"/>, present for statistics rather than for a page.</summary>
    InventoryItem = 12,

    /// <summary>The stock movement journal. Present for storage statistics, nothing writes a changelog entry with it.</summary>
    StockMovement = 13,
    
    FbsOrdersGrouped = 17,

    /// <summary>A saved column layout of the stock movement report. Shared, so every edit is journalled.</summary>
    StockMovementReportPreset = 18,

    /// <summary>A single tag of any kind — what a changelog entry about a rename or a deletion is keyed by.</summary>
    Tag = 19,

    /// <summary>
    /// The tag list as one object. Individual tags are journalled under <see cref="Tag"/>; this value
    /// addresses the whole list, which is what the settings page watches.
    /// </summary>
    Tags = 20,

    /// <summary>
    /// The assembly worklist as one object — what the assembly screen watches. Nothing is journalled under it;
    /// it only keys the subscription that <c>assemblyChanged</c> is addressed through.
    /// </summary>
    OrderAssembly = 21,

    /// <summary>The single row of analytics calculation parameters.</summary>
    AnalyticsSettings = 22,

    Organization = 23,
    Printer = 24,
    PrintPart = 25,
    PrintProductRecipe = 26,
    PrintPlate = 27,
    PrintPlateVersion = 28,
    PrintRun = 29,
    PrintPartStock = 30,
    PrintAssemblyRelease = 31,
    PrintDemand = 32,
    WarehouseGateway = 33,
}
