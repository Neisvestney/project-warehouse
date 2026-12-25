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
    Guid? PlateId,
    Guid? PlateVersionId,
    string PlateName,
    int? PlateVersionNumber,
    int DurationMinutes,
    string? FileName,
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
    internal string? ReleaseGroupId { get; init; }
    internal DateTime? ReleaseGroupNotifyAt { get; init; }
    public bool TracksPrinterTelemetry { get; init; }
    internal string? RemoteFileName { get; init; }
    internal bool AutomaticallyQueued { get; init; }
    internal bool IsPrinterActive { get; init; }
    internal bool IsPrinterPaused { get; init; }
    internal DateTime? EstimatedPrintEndAt { get; init; }
    public bool RemoteStartPending { get; init; }
    public bool RemoteStartDeferred { get; init; }
    public bool RemoteUploadPending { get; init; }
    public AppFieldError? RemoteStartError { get; init; }
    public bool RemoteStartUnconfirmed { get; init; }
    public bool RemoteNeedsReview { get; init; }
    public bool RemotePrinterError { get; init; }
    public DateTime? OperatorStartedAt { get; init; }
    public DateTime? ObservedPrintingAt { get; init; }
    public PrintGCodeMetadata? GCodeMetadata { get; init; }
    public Guid? GCodeFileId { get; init; }
    public PrintRunManualPriority ManualPriority { get; init; }
    public DateTime? AutoPlanShiftStartAt { get; init; }
    public Guid? AutoPlanMixCatalogItemId { get; init; }

    public static Expression<Func<PrintRun, PrintRunDto>> Projection { get; } = run =>
        new PrintRunDto(run.Id, run.WarehouseId, run.Warehouse.Name, run.PrinterId, run.Printer.Name,
            run.Printer.Type,
            (Guid?)run.PlateVersion!.PlateId, run.PlateVersionId, run.DisplayName, (int?)run.PlateVersion.Number,
            run.DurationMinutes, run.PlateVersionId != null ? run.PlateVersion.File.OriginalFileName : run.GCodeFile!.OriginalFileName,
            run.PlateVersion.Outputs.OrderBy(output => output.Part.Name).ThenBy(output => output.PartId)
                .Select(output => new PrintPartQuantityDto(output.PartId, output.Part.Name, output.Quantity)).ToList(),
            run.CreatedAt, run.PlannedStartAt, run.IsSchedulePinned, run.StartedAt, run.Outcome, run.EndedAt,
            run.BedReleasedAt, run.InspectedAt, run.Status,
            run.ActualOutputs.OrderBy(output => output.Part.Name).ThenBy(output => output.PartId)
                .Select(output => new PrintRunOutputDto(output.PartId, output.Part.Name, output.GoodCount,
                    output.RejectedCount)).ToList())
        {
            CanStartRemotely = run.Printer.Type == PrinterType.FlashForgeAdventurer5M && run.Printer.GatewayId != null &&
                run.Printer.WarehouseId == run.WarehouseId && (run.PlateVersionId != null || run.GCodeFileId != null),
            TracksPrinterTelemetry = run.RemoteFileName != null,
            RemoteFileName = run.RemoteFileName,
            AutomaticallyQueued = run.AutomaticStartDeadline != null && run.StartedAt != null,
            ReleaseGroupId = run.ReleaseGroupId,
            ReleaseGroupNotifyAt = run.ReleaseGroupNotifyAt,
            RemoteStartPending = run.RemoteStartPending,
            RemoteStartDeferred = run.RemoteStartPending && run.RemoteUploadRetryAt != null,
            RemoteUploadPending = run.RemoteUploadPending,
            RemoteStartError = run.RemoteStartError,
            RemoteStartUnconfirmed = run.RemoteStartUnconfirmed,
            RemoteNeedsReview = run.RemoteNeedsReview,
            RemotePrinterError = run.RemotePrinterError,
            OperatorStartedAt = run.OperatorStartedAt,
            ObservedPrintingAt = run.ObservedPrintingAt,
            GCodeMetadata = run.PlateVersionId != null ? run.PlateVersion.GCodeMetadata : run.GCodeMetadata,
            GCodeFileId = run.GCodeFileId,
            ManualPriority = run.ManualPriority,
            AutoPlanShiftStartAt = run.AutoPlanShiftStartAt,
            AutoPlanMixCatalogItemId = run.AutoPlanMixCatalogItemId,
        };
}

public sealed record PrintRunListMeta(
    IReadOnlyList<PrintRunPrinterOption> Printers,
    int AssignedCount,
    int PrintingCount,
    int AwaitingBedCount,
    int AwaitingInspectionCount);

public sealed record PrintRunPrinterOption(Guid Id, string Name, IReadOnlyList<string> WarehouseNames);

public sealed class CreatePrintRunRequest : UpdatePrintRunAssignmentRequest
{
    [JsonRequired]
    public Guid WarehouseId { get; init; }
}

public class UpdatePrintRunAssignmentRequest
{
    [JsonRequired]
    public Guid PrinterId { get; init; }

    public Guid? PlateVersionId { get; init; }
    public Guid? GCodeFileId { get; init; }
    [Range(1, 525_600)]
    public int? DurationMinutes { get; init; }
    public PrintRunManualPriority? ManualPriority { get; init; }
}

public sealed class UploadPrintRunGCodeRequest
{
    public Guid PrinterId { get; init; }
    [Range(1, 525_600)]
    public int? DurationMinutes { get; init; }
    public PrintRunManualPriority? ManualPriority { get; init; }
    public IFormFile? File { get; init; }
}

public sealed class ConfirmPrintRunNotStartedRequest
{
    [JsonRequired]
    public DateTimeOffset ExpectedStartedAt { get; init; }
}

public sealed record StartPrintRunRequest(
    [property: JsonRequired] Guid ExpectedPrinterId,
    [property: JsonRequired] Guid? ExpectedPlateVersionId,
    Guid? ExpectedGCodeFileId = null)
{
    public DateTimeOffset? ExpectedStartedAt { get; init; }
    internal DateTime? AutomaticStartDeadline { get; init; }
}

public sealed class SetPrintRunOutcomeRequest
{
    public DateTimeOffset? ExpectedStartedAt { get; init; }
    public bool RequireReview { get; init; }
    public bool RequirePending { get; init; }

    [JsonRequired]
    public PrintRunOutcome Outcome { get; init; }
}

public sealed class CancelPrintRunsRequest
{
    [JsonRequired, MinLength(1)]
    public Guid[] Ids { get; init; } = [];
}

public sealed record ConfirmPrintRunGroupRequest(
    [property: JsonRequired] Guid WarehouseId,
    [property: JsonRequired] [param: Required] string GroupId,
    [property: JsonRequired] [param: Required, MinLength(1)] Guid[] RunIds,
    Guid[]? ReadyRunIds = null);

public sealed record StartPrintRunGroupItem(
    [property: JsonRequired] Guid RunId,
    [property: JsonRequired] [param: Required] StartPrintRunRequest Request);

public sealed record StartPrintRunGroupRequest(
    [property: JsonRequired] Guid WarehouseId,
    [property: JsonRequired] [param: Required] string GroupId,
    [property: JsonRequired] [param: Required, MinLength(1)] StartPrintRunGroupItem[] Items);

public sealed record PrintRunGroupItemResult(Guid RunId, AppProblemDetails? Problem);
public sealed record PrintRunGroupResult(IReadOnlyList<PrintRunGroupItemResult> Items);
