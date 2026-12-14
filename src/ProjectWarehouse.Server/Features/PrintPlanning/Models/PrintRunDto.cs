using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PrintRunDto(
    Guid Id,
    Guid WarehouseId,
    string WarehouseName,
    Guid PrinterId,
    string PrinterName,
    PrinterType PrinterType,
    Guid PlateId,
    Guid PlateVersionId,
    string PlateName,
    int PlateVersionNumber,
    int DurationMinutes,
    string FileName,
    IReadOnlyList<PrintPartQuantityDto> ExpectedOutputs,
    DateTime CreatedAt,
    DateTime? PlannedStartAt,
    bool IsSchedulePinned,
    DateTime? StartedAt,
    PrintRunOutcome? Outcome,
    DateTime? EndedAt,
    DateTime? BedReleasedAt,
    DateTime? InspectedAt,
    PrintRunStatus Status,
    IReadOnlyList<PrintRunOutputDto> ActualOutputs) : IHasIdentity
{
    public bool CanStartRemotely { get; init; }
    public bool TracksPrinterTelemetry { get; init; }
    public bool RemoteStartPending { get; init; }
    public AppFieldError? RemoteStartError { get; init; }
    public bool RemoteStartUnconfirmed { get; init; }
    public bool RemoteNeedsReview { get; init; }
    public bool RemotePrinterError { get; init; }
    public DateTime? OperatorStartedAt { get; init; }
    public DateTime? ObservedPrintingAt { get; init; }

    public static Expression<Func<PrintRun, PrintRunDto>> Projection { get; } = run =>
        new PrintRunDto(run.Id, run.WarehouseId, run.Warehouse.Name, run.PrinterId, run.Printer.Name,
            run.Printer.Type,
            run.PlateVersion.PlateId, run.PlateVersionId, run.PlateVersion.Plate.Name, run.PlateVersion.Number,
            run.PlateVersion.DurationMinutes!.Value, run.PlateVersion.File.OriginalFileName,
            run.PlateVersion.Outputs.OrderBy(output => output.Part.Name).ThenBy(output => output.PartId)
                .Select(output => new PrintPartQuantityDto(output.PartId, output.Part.Name, output.Quantity)).ToList(),
            run.CreatedAt, run.PlannedStartAt, run.IsSchedulePinned, run.StartedAt, run.Outcome, run.EndedAt,
            run.BedReleasedAt, run.InspectedAt, run.Status,
            run.ActualOutputs.OrderBy(output => output.Part.Name).ThenBy(output => output.PartId)
                .Select(output => new PrintRunOutputDto(output.PartId, output.Part.Name, output.GoodCount,
                    output.RejectedCount)).ToList())
        {
            CanStartRemotely = run.Printer.Type == PrinterType.FlashForgeAdventurer5M && run.Printer.GatewayId != null &&
                run.Printer.WarehouseId == run.WarehouseId,
            TracksPrinterTelemetry = run.RemoteFileName != null,
            RemoteStartPending = run.RemoteStartPending,
            RemoteStartError = run.RemoteStartError,
            RemoteStartUnconfirmed = run.RemoteStartUnconfirmed,
            RemoteNeedsReview = run.RemoteNeedsReview,
            RemotePrinterError = run.RemotePrinterError,
            OperatorStartedAt = run.OperatorStartedAt,
            ObservedPrintingAt = run.ObservedPrintingAt,
        };
}

public sealed record PrintRunListMeta(
    IReadOnlyList<PrintRunPrinterOption> Printers,
    int AssignedCount,
    int PrintingCount,
    int AwaitingBedCount,
    int AwaitingInspectionCount);

public sealed record PrintRunPrinterOption(Guid Id, string Name, IReadOnlyList<string> WarehouseNames);

public sealed class CreatePrintRunRequest
{
    [JsonRequired]
    public Guid WarehouseId { get; init; }

    [JsonRequired]
    public Guid PrinterId { get; init; }

    [JsonRequired]
    public Guid PlateVersionId { get; init; }
}

public sealed class UpdatePrintRunAssignmentRequest
{
    [JsonRequired]
    public Guid PrinterId { get; init; }

    [JsonRequired]
    public Guid PlateVersionId { get; init; }
}

public sealed class ConfirmPrintRunNotStartedRequest
{
    [JsonRequired]
    public DateTimeOffset ExpectedStartedAt { get; init; }
}

public sealed record StartPrintRunRequest(
    [property: JsonRequired] Guid ExpectedPrinterId,
    [property: JsonRequired] Guid ExpectedPlateVersionId);

public sealed class SetPrintRunOutcomeRequest
{
    public DateTimeOffset? ExpectedStartedAt { get; init; }
    public bool RequireReview { get; init; }

    [JsonRequired]
    public PrintRunOutcome Outcome { get; init; }
}

public sealed class CancelPrintRunsRequest
{
    [JsonRequired, MinLength(1)]
    public Guid[] Ids { get; init; } = [];
}
