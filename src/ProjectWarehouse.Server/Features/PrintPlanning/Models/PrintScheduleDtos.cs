using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PrintSchedulePeriod(DateTime Start, DateTime End);

public sealed record PrintSchedulePrinter(Guid Id, string Name, PrinterType Type, bool IsActive, int? PreparationMinutes = null)
{
    public bool IsAvailable { get; init; } = IsActive;
}

public sealed record PrintScheduleDemand(
    PrintDemandDto Demand, int UncoveredQuantity, int LateQuantity, DateTime? AvailableAt,
    int UnconfirmedQuantity = 0);

public sealed record PrintScheduleAllocation(
    Guid DemandId, string ProductName, PrintDemandPriority Priority, DateOnly DueDate,
    Guid PartId, string PartName, long Quantity, bool IsLate);

public enum PrintSlotReason
{
    DuringShift = 0,
    NextShiftRemoval = 1,
    CombinedRemoval = 2,
    Pinned = 3,
    Manual = 4,
    InProgress = 5,
    AwaitingRemoval = 6,
}

public enum PrintScheduleIssue
{
    NoSlot = 0,
    PrinterUnavailable = 1,
    OutsideWorkHours = 2,
    OverlappingBedUse = 3,
    StartOverdue = 4,
    OperatorUnavailable = 5,
}

public sealed record PrintScheduleSlot(
    Guid PrinterId, DateTime StartAt, DateTime PrintEndAt, DateTime? ReleaseAt, DateTime? AvailableAt,
    PrintSlotReason Reason, DateTime? PrintStartAt = null)
{
    public DateTime? OperatorStartEndsAt { get; init; }
}

public sealed record PrintScheduleRun(
    PrintRunDto Run, PrintScheduleSlot? Slot, bool IsPinned, IReadOnlyList<Guid> CompatiblePrinterIds,
    IReadOnlyList<PrintScheduleIssue> Issues, IReadOnlyList<PrintScheduleAllocation> Allocations);

public enum PrintOperatorTaskKind
{
    Start = 0,
    RecordOutcome = 1,
    ReleaseBed = 2,
    Inspect = 3,
    Assemble = 4,
    FinishReceipt = 5,
    ReconcileRun = 6,
}

public sealed record PrintOperatorTask(
    PrintOperatorTaskKind Kind, Guid Id, string Subject, DateTime? ExpectedAt,
    bool IsReady, bool CanAct, int? Quantity = null, Guid? DemandId = null)
{
    public bool IsOutsideWarehouseHours { get; init; }
    public string? GroupId { get; init; }
    public DateTime? GroupNotifyAt { get; init; }
    public bool IsGroupReady { get; init; }
    public bool CanGroupConfirm { get; init; }
    public bool CanGroupStart { get; init; }
}

public sealed record PrintMainVisit(string Id, DateTime PlannedAt, DateTime? ForecastAt,
    IReadOnlyList<Guid> PrinterIds, IReadOnlyList<Guid> ReadyPrinterIds, IReadOnlyList<Guid> DelayedPrinterIds,
    IReadOnlyList<Guid> RunIds, string? ChangeReason, bool Completed);

public sealed record PrintOptionalVisit(string Id, DateTime EarliestAt, DateTime LatestAt,
    IReadOnlyList<Guid> PrinterIds, IReadOnlyList<Guid> RunIds, string Reason, string Benefit);

public sealed record PrintScheduleBoard(
    string TimeZoneId, DateTime StartsAt, DateTime EndsAt, DateTime AsOf,
    bool IsWorkScheduleConfigured, bool AllowsUnattendedPrinting,
    IReadOnlyList<DateTime> DayBoundaries,
    IReadOnlyList<PrintSchedulePeriod> WorkPeriods, IReadOnlyList<PrintSchedulePrinter> Printers,
    IReadOnlyList<PrintScheduleRun> Runs, IReadOnlyList<PrintScheduleDemand> Demands,
    IReadOnlyList<PrintOperatorTask> Tasks, WarehousePrintSettings Settings)
{
    internal IReadOnlySet<Guid> RemotePrinters { get; init; } = new HashSet<Guid>();
    public PrintAutoPlanStatus? AutoPlan { get; init; }
    public IReadOnlyList<PrintMainVisit> MainVisits { get; init; } = [];
    public IReadOnlyList<PrintOptionalVisit> OptionalVisits { get; init; } = [];
}

public enum PrintMixLimit
{
    MissingRecipe = 0,
    NoCompatiblePlate = 1,
    NoSlot = 2,
}

public sealed record PrintAutoPlanMixOutput(
    Guid CatalogItemId, string CatalogItemName, int Percent, int Quantity, int? ActualQuantity,
    decimal CarryQuantity, PrintMixLimit? Limit);

public sealed record PrintAutoPlanStatus(DateTime? ShiftStartsAt, DateTime? ShiftEndsAt,
    DateTime? UpdatedAt, bool IsRunning, bool HasError, IReadOnlyList<PrintAutoPlanMixOutput> Mix)
{
    public bool IsPending { get; init; }
}

public sealed class MovePrintScheduleRunRequest
{
    [JsonRequired]
    public Guid RunId { get; init; }

    [JsonRequired]
    public Guid PrinterId { get; init; }

    [JsonRequired]
    public DateTimeOffset? StartAt { get; init; }

    [JsonRequired]
    public bool IsPinned { get; init; }
}

public sealed class PreviewPrintScheduleRequest
{
    public MovePrintScheduleRunRequest? Move { get; init; }
}

public sealed class AcceptPrintScheduleRequest
{
    public MovePrintScheduleRunRequest? Move { get; init; }

    [JsonRequired]
    public DateTimeOffset AsOf { get; init; }

    [Required, JsonRequired, StringLength(64, MinimumLength = 64)]
    public string Token { get; init; } = null!;
}

public sealed record PrintScheduleImpact(
    PrintDemandDto Demand, DateTime? BeforeAvailableAt, DateTime? AfterAvailableAt,
    int BeforeUncoveredQuantity, int AfterUncoveredQuantity, int BeforeLateQuantity, int AfterLateQuantity,
    bool IsNewOrIncreasedDelay, int BeforeUnconfirmedQuantity, int AfterUnconfirmedQuantity);

public sealed record PrintSchedulePreview(
    PrintScheduleBoard Schedule, IReadOnlyList<PrintScheduleImpact> Impacts, string Token);
