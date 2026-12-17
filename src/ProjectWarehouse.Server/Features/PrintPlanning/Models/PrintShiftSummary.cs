using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PrintShiftSummary(Guid WarehouseId, DateOnly Date, int Revision,
    PrintShiftPlanSummary? Initial, PrintShiftPlanSummary? Current, IReadOnlyList<PrintShiftChange> History,
    int ActualStarts, int StartsAtRevision, IReadOnlyList<PrintShiftQuantity> Accepted,
    IReadOnlyList<PrintShiftQuantity> AssembledAtRevision, IReadOnlyList<PrintShiftQuantity> Forecast,
    PrintSchedulePeriod? DefaultPeriod, PrintShiftProfile DefaultProfile, bool HasOverride);

public sealed record PrintShiftChange(int Revision, PrintShiftProfile Profile, string Reason,
    DateTime CreatedAt, Guid? AuthorId, string? AuthorName, PrintShiftProfile? PreviousProfile);

public sealed record PrintShiftShare(Guid CatalogItemId, string? CatalogItemName, int Percent, decimal? Carry);

public sealed record PrintShiftQuantity(Guid CatalogItemId, string? CatalogItemName, long Quantity);

public sealed record PrintShiftPlanSummary(DateTime SavedAt, PrintShiftProfile Profile, PrintSchedulePeriod Period,
    IReadOnlyList<PrintShiftVisit> Visits, IReadOnlyList<PrintShiftPickup> Pickups,
    IReadOnlyList<PrintShiftQuantity> RemovedKits, IReadOnlyList<PrintShiftQuantity> ProjectedKits,
    decimal? LaborMinutes, IReadOnlyList<PrintSchedulePeriod> Breaks, int NightStarts, long? Shortfall,
    int? ReserveMinutes, IReadOnlyList<PrintShiftShare> Mix);

public sealed record PrintShiftVisit(DateTime NotifyAt, DateTime ArrivalAt, DateTime ServiceEnd,
    IReadOnlyList<Guid> PrinterIds);

public sealed record PrintShiftPickup(DateTime NotifyAt, DateTime ServiceEnd, IReadOnlyList<Guid> PrinterIds);
