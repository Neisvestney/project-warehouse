using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Infrastructure;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PrintDemandDto(
    Guid Id, Guid WarehouseId, Guid CatalogItemId, string CatalogItemName,
    int Quantity, DateOnly DueDate, PrintDemandPriority Priority, DateTime CreatedAt, DateTime? ClosedAt)
    : IHasIdentity
{
    public static Expression<Func<PrintDemand, PrintDemandDto>> Projection => demand => new(
        demand.Id, demand.WarehouseId, demand.CatalogItemId, demand.CatalogItem.FullName, demand.Quantity,
        demand.DueDate, demand.Priority, demand.CreatedAt, demand.ClosedAt);
}

public sealed record PrintDemandDefaults(Guid CatalogItemId, string CatalogItemName, int? Quantity, DateOnly DueDate);

public sealed record PrintDemandCoverage(
    PrintDemandDto Demand, int StockQuantity, int InboundQuantity, int AssembledQuantity, int GoodPartsQuantity,
    int AssignedQuantity, int LateAssignedQuantity, int UnscheduledAssignedQuantity, int ShortfallByDue,
    int RemainingQuantity, int ProposedQuantity,
    IReadOnlyList<PrintDemandMissingPart> MissingParts)
{
    public int? ForecastShortfallByDue { get; init; }
}

public sealed record PrintDemandMissingPart(Guid PartId, string PartName, long Quantity);

public sealed record PrintProposedBatch(
    Guid DemandId, Guid PlateVersionId, string PlateName, int VersionNumber, Guid PrinterId, string PrinterName,
    int RunCount, int DurationMinutes, IReadOnlyList<PrintPartQuantityDto> Output);

public sealed record PrintDemandPlan(
    IReadOnlyList<PrintDemandCoverage> Demands, IReadOnlyList<PrintProposedBatch> Batches,
    string ProposalToken, bool BatchLimitReached);

public sealed class CreatePrintDemandRequest : SavePrintDemandRequest
{
    [JsonRequired]
    public Guid CatalogItemId { get; init; }
}

public class SavePrintDemandRequest
{
    [JsonRequired, Range(1, int.MaxValue)]
    public int Quantity { get; init; }
    [JsonRequired]
    public DateOnly DueDate { get; init; }
    public PrintDemandPriority Priority { get; init; }
}

public sealed class AcceptPrintDemandPlanRequest
{
    [Required, JsonRequired, StringLength(64, MinimumLength = 64)]
    public string ProposalToken { get; init; } = null!;
}

public sealed record PrintDemandPlanAcceptance(IReadOnlyList<Guid> RunIds);

public sealed record PrintMixItemDto(Guid CatalogItemId, string CatalogItemName, int Percent);

public sealed record PrintMixDto(IReadOnlyList<PrintMixItemDto> Items);

public sealed record SavePrintMixItem(
    [property: JsonRequired] Guid CatalogItemId,
    [property: JsonRequired] [param: Range(0, 100)] int Percent);

public sealed class SavePrintMixRequest
{
    [Required, JsonRequired, MaxLength(100)]
    public List<SavePrintMixItem> Items { get; init; } = null!;
}
