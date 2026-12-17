using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PrintShiftSummary(Guid WarehouseId, DateOnly Date, int Revision,
    PrintShiftPlanSummary? Initial, PrintShiftPlanSummary? Current, IReadOnlyList<PrintShiftChange> History,
    int ActualStarts, IReadOnlyList<PrintShiftQuantity> Accepted);

public sealed record PrintShiftChange(int Revision, PrintShiftProfile Profile, string Reason,
    DateTime CreatedAt, Guid? AuthorId);

public sealed record PrintShiftQuantity(Guid CatalogItemId, string? CatalogItemName, long Quantity);

public sealed record PrintShiftPlanSummary(DateTime SavedAt, PrintShiftProfile Profile, PrintSchedulePeriod Period,
    IReadOnlyList<PrintShiftVisit> Visits, IReadOnlyList<PrintShiftPickup> Pickups,
    IReadOnlyList<PrintShiftQuantity> RemovedKits, IReadOnlyList<PrintShiftQuantity> ProjectedKits,
    decimal? LaborMinutes);

public sealed record PrintShiftVisit(DateTime NotifyAt, DateTime ArrivalAt, DateTime ServiceEnd,
    IReadOnlyList<Guid> PrinterIds);

public sealed record PrintShiftPickup(DateTime NotifyAt, DateTime ServiceEnd, IReadOnlyList<Guid> PrinterIds);
