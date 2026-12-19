using EntityFrameworkCore.Projectables;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed class PrintRun
{
    public Guid Id { get; set; }
    public Guid WarehouseId { get; set; }
    public Warehouse Warehouse { get; set; } = null!;
    public Guid PrinterId { get; set; }
    public Printer Printer { get; set; } = null!;
    public Guid? PlateVersionId { get; set; }
    public PrintPlateVersion? PlateVersion { get; set; }
    public Guid? GCodeFileId { get; set; }
    public DataFile? GCodeFile { get; set; }
    public string? GCodeSha256 { get; set; }
    public PrintGCodeMetadata? GCodeMetadata { get; set; }
    public int? CustomDurationMinutes { get; set; }
    public PrintRunManualPriority ManualPriority { get; set; }
    public DateTime? AutoPlanShiftStartAt { get; set; }
    public Guid? AutoPlanMixCatalogItemId { get; set; }
    public Guid? AutoPlanMixRevision { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? PlannedStartAt { get; set; }
    public DateTime? PlannedReleaseAt { get; set; }
    public bool IsSchedulePinned { get; set; }
    public DateTime? ScheduleUpdatedAt { get; set; }
    public DateTime? OperatorStartedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public string? RemoteFileName { get; set; }
    public bool RemoteStartPending { get; set; }
    public bool RemoteUploadPending { get; set; }
    public int RemoteUploadAttempts { get; set; }
    public DateTime? RemoteUploadRetryAt { get; set; }
    public DateTime? AutomaticStartDeadline { get; set; }
    public AppFieldError? RemoteStartError { get; set; }
    public bool RemoteStartUnconfirmed { get; set; }
    public DateTime? RemoteUnavailableSince { get; set; }
    public bool RemoteNeedsReview { get; set; }
    public bool RemotePrinterError { get; set; }
    public DateTime? ObservedPrintingAt { get; set; }
    public int? ObservedCompletedPrintSeconds { get; set; }
    public PrintRunOutcome? Outcome { get; set; }
    public DateTime? EndedAt { get; set; }
    public DateTime? BedReleasedAt { get; set; }
    public string? ReleaseGroupId { get; set; }
    public DateTime? ReleaseGroupNotifyAt { get; set; }
    public DateTime? InspectedAt { get; set; }
    public List<PrintRunOutput> ActualOutputs { get; set; } = [];

    [Projectable]
    public int DurationMinutes => CustomDurationMinutes ?? PlateVersion!.DurationMinutes!.Value;

    [Projectable]
    public string DisplayName => (PlateVersionId != null ? PlateVersion!.Plate.Name : GCodeFile!.OriginalFileName) ?? "";

    [Projectable]
    public PrintRunStatus Status => Outcome == null
        ? StartedAt == null ? PrintRunStatus.Assigned : PrintRunStatus.Printing
        : StartedAt != null && BedReleasedAt == null
            ? Outcome == PrintRunOutcome.Completed ? PrintRunStatus.AwaitingRemoval : PrintRunStatus.AwaitingCleanup
            : Outcome == PrintRunOutcome.Completed ? PrintRunStatus.Completed
            : Outcome == PrintRunOutcome.Canceled ? PrintRunStatus.Canceled
            : PrintRunStatus.Failed;

    [Projectable]
    public bool AwaitsInspection => BedReleasedAt != null && InspectedAt == null;
}

public enum PrintRunManualPriority
{
    AfterDemands = 0,
    BeforeDemands = 1,
}

public enum PrintRunStatus
{
    Assigned = 0,
    Printing = 1,
    AwaitingRemoval = 2,
    AwaitingCleanup = 3,
    Completed = 4,
    Canceled = 5,
    Failed = 6,
}

public enum PrintRunOutcome
{
    Completed = 0,
    Canceled = 1,
    Failed = 2,
}
