using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using AutoMapper;
using AutoMapper.QueryableExtensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Warehouses;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService(
    ApplicationDbContext db,
    IWarehouseWorkScheduleService warehouseSchedule,
    PrintDemandService demandService,
    IPrintOutputService output,
    IReceiptService receipts,
    EntityAccessRegistry access,
    IEntityLockService locks,
    IChangeLogService<PrintRunDto> runLog,
    IChangeLogService<WarehouseDto> warehouseLog,
    IMapper mapper,
    PrintAutoPlanState autoPlanState,
    IOptions<PrintPlanningOptions> options,
    GatewaySessions? sessions = null,
    TimeProvider? autoPlanTime = null,
    ILogger<PrintScheduleService>? logger = null,
    IMemoryCache? cache = null) : IPrintScheduleService
{
    internal const int HorizonDays = 14;
    private const int ForecastHorizonDays = 366;
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(3);

    public async Task<PrintScheduleBoard?> GetAsync(Guid warehouseId, ClaimsPrincipal user, CancellationToken ct)
    {
        var source = await LoadAsync(warehouseId, Minute(DateTime.UtcNow), ct);
        if (source is null)
            return null;
        var plan = source.Build(false);
        var board = await BoardAsync(source, plan, user, ct);
        LogUnscheduled(source, plan);
        return board;
    }

    private void LogUnscheduled(ScheduleSource source, SchedulePlan plan)
    {
        if (logger?.IsEnabled(LogLevel.Information) != true)
            return;

        var rows = plan.Placements.Where(row => row.Slot is null).OrderBy(row => row.Input.Run.Id).ToArray();
        var key = (nameof(PrintScheduleService), source.WarehouseId);
        var previous = cache?.Get<string>(key);
        if (rows.Length == 0)
        {
            if (previous is not null)
            {
                cache!.Remove(key);
                logger.LogInformation("Print schedule at warehouse {WarehouseId} has no unscheduled runs", source.WarehouseId);
            }
            return;
        }

        var signature = string.Join(';', rows.Select(row =>
            $"{row.Input.Run.Id}:{row.Input.Run.PrinterId}:{row.NoSlotReason}:{row.BlockingRunId}"));
        if (previous == signature)
            return;
        cache?.Set(key, signature, TimeSpan.FromMinutes(5));
        logger.LogInformation("Print schedule at warehouse {WarehouseId} has {UnscheduledCount} unscheduled runs at {AsOf}, horizon {Horizon}",
            source.WarehouseId, rows.Length, source.AsOf, source.EndsAt);
        foreach (var row in rows)
        {
            var run = row.Input.Run;
            logger.LogInformation(
                "Unscheduled print run {PrintRunId} at warehouse {WarehouseId} on printer {PrinterId}: {NoSlotReason}, blocking run {BlockingRunId}, version {PlateVersionId}, shift {ShiftStartAt}, planned start {PlannedStartAt}, release {PlannedReleaseAt}, updated {ScheduleUpdatedAt}, duration {DurationMinutes} min, compatible printers {CompatibleCount}",
                run.Id, source.WarehouseId, run.PrinterId, row.NoSlotReason, row.BlockingRunId, run.PlateVersionId,
                run.AutoPlanShiftStartAt, run.PlannedStartAt, row.Input.PlannedReleaseAt, row.Input.ScheduleUpdatedAt, run.DurationMinutes,
                row.Input.CompatiblePrinterIds.Count);
        }
    }

    public async Task<(WarehousePrintSettings? Value, AppProblemDetails? Error)> UpdateSettingsAsync(
        Guid warehouseId, WarehousePrintSettings request, CancellationToken ct)
    {
        var warehouse = await db.Warehouses.FindAsync([warehouseId], ct);
        if (warehouse is null)
            return (null, WarehouseMissing());

        var snapshots = db.Warehouses.Where(row => row.Id == warehouseId)
            .ProjectTo<WarehouseDto>(mapper.ConfigurationProvider).AsSplitQuery();
        var before = await snapshots.SingleAsync(ct);
        warehouse.PrintSettings = request;
        await db.SaveChangesAsync(ct);
        await warehouseLog.CompareAndSaveToChangelog(before, await snapshots.SingleAsync(ct));
        return (request, null);
    }

    public Task<PrintDemandPlan?> GetDemandPlanAsync(Guid warehouseId, CancellationToken ct) =>
        LoadDemandPlanAsync(warehouseId, null, ct);

    public Task<(PrintDemandPlanAcceptance? Value, AppProblemDetails? Error)> AcceptDemandPlanAsync(
        Guid warehouseId, AcceptPrintDemandPlanRequest request, CancellationToken ct) =>
        demandService.AcceptAsync(warehouseId, request,
            (printerIds, token) => LoadDemandPlanAsync(warehouseId, printerIds, token), ct);

    private async Task<PrintDemandPlan?> LoadDemandPlanAsync(
        Guid warehouseId, IReadOnlyCollection<Guid>? lockedPrinters, CancellationToken ct)
    {
        var source = await LoadAsync(warehouseId, Minute(DateTime.UtcNow), ct, lockedPrinters, forForecast: true);
        if (source is null)
            return null;
        var current = source.Build(false);
        var calculation = source.Demand.Calculate(current.Availability, includeUnscheduled: true);
        if (lockedPrinters is null)
            calculation = await AddDemandForecastAsync(source, current, calculation, ct);
        return PrintDemandService.ToPlan(calculation, source.Demand.ActiveRunIds);
    }

    public async Task<(PrintSchedulePreview? Value, AppProblemDetails? Error)> PreviewAsync(
        Guid warehouseId, PreviewPrintScheduleRequest request, ClaimsPrincipal user, CancellationToken ct)
    {
        var source = await LoadAsync(warehouseId, Minute(DateTime.UtcNow), ct);
        if (source is null)
            return (null, WarehouseMissing());
        var (plan, problem) = Proposed(source, request.Move);
        if (problem is not null)
            return (null, problem);
        var current = source.Build(false);
        return (new PrintSchedulePreview(await BoardAsync(source, plan!, user, ct),
            BuildImpacts(current.Demands, plan!.Demands), Token(source, current, plan)), null);
    }

    public async Task<AppProblemDetails?> AcceptAsync(
        Guid warehouseId, AcceptPrintScheduleRequest request, CancellationToken ct)
    {
        var at = request.AsOf.UtcDateTime;
        var now = DateTime.UtcNow;
        if (at != Minute(at) || at > now || now - at > PreviewLifetime)
            return Changed();

        var pendingQuery = db.PrintRuns.Where(run => run.WarehouseId == warehouseId &&
            run.StartedAt == null && run.Outcome == null);
        var pendingIds = await pendingQuery.Select(run => run.Id).Order().ToListAsync(ct);
        var printerIds = await db.PrintPrinters.Where(printer => printer.WarehouseId == warehouseId)
            .Select(printer => printer.Id).Order().ToListAsync(ct);
        var occupiedPrinterIds = await db.PrintRuns.Where(run => run.WarehouseId == warehouseId &&
                run.StartedAt != null && run.BedReleasedAt == null)
            .Select(run => run.PrinterId).ToListAsync(ct);
        await locks.LockManyAsync<PrintRun>(pendingIds, ct: ct);
        await locks.LockManyAsync<Printer>(printerIds.Concat(occupiedPrinterIds).Distinct().ToList(), ct: ct);
        await locks.LockAsync<Warehouse>(warehouseId, ct);

        var source = await LoadAsync(warehouseId, at, ct);
        if (source is null)
            return WarehouseMissing();
        if (!pendingIds.ToHashSet().SetEquals(source.Inputs.Where(input =>
                input.Run is { StartedAt: null, Outcome: null }).Select(input => input.Run.Id)) ||
            !printerIds.ToHashSet().SetEquals(source.LocalPrinters.Select(printer => printer.Id)))
            return Changed();

        var (plan, problem) = Proposed(source, request.Move);
        if (problem is not null || !string.Equals(Token(source, source.Build(false), plan!), request.Token,
                StringComparison.Ordinal))
            return Changed();

        var originals = source.Inputs.ToDictionary(input => input.Run.Id, input => input.Run);
        var updates = plan!.Placements.Where(placement => placement.Input.Run is { StartedAt: null, Outcome: null })
            .Where(placement => request.Move is null || placement.Input.Run.Id == request.Move.RunId)
            .Select(placement => (Placement: placement, Original: originals[placement.Input.Run.Id]))
            .Where(row => row.Original.Id == request.Move?.RunId || !row.Original.IsSchedulePinned)
            .Where(row => row.Placement.Slot?.StartAt != row.Original.PlannedStartAt ||
                (!row.Placement.IsPinned && row.Placement.Slot?.ReleaseAt != row.Placement.Input.PlannedReleaseAt) ||
                (row.Placement.Slot?.PrinterId ?? row.Original.PrinterId) != row.Original.PrinterId ||
                row.Placement.IsPinned != row.Original.IsSchedulePinned)
            .ToDictionary(row => row.Original.Id, row => row.Placement);
        if (updates.Count == 0)
            return null;

        var updateIds = updates.Keys.ToList();
        var runs = await pendingQuery.Where(run => updateIds.Contains(run.Id)).ToListAsync(ct);
        foreach (var run in runs)
        {
            var placement = updates[run.Id];
            run.PrinterId = placement.Slot?.PrinterId ?? run.PrinterId;
            run.PlannedStartAt = placement.Slot?.StartAt ??
                (request.Move is { StartAt: null, IsPinned: false } && run.IsSchedulePinned ? run.PlannedStartAt : null);
            run.IsSchedulePinned = placement.IsPinned;
            run.PlannedReleaseAt = placement.IsPinned ? null : placement.Slot?.ReleaseAt;
            run.ScheduleUpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        var updated = await db.PrintRuns.Where(run => updateIds.Contains(run.Id)).AsSplitQuery()
            .Select(PrintRunDto.Projection).ToListAsync(ct);
        await runLog.CompareAndSaveBatchToChangelog(updated.Select(snapshot =>
            new ChangeLogChange<PrintRunDto>(originals[snapshot.Id], snapshot)), ct);
        return null;
    }

    private static (SchedulePlan? Plan, AppProblemDetails? Error) Proposed(
        ScheduleSource source, MovePrintScheduleRunRequest? move)
    {
        if (move is not null && (!source.Inputs.Any(input => input.Run.Id == move.RunId &&
                input.Run is { StartedAt: null, Outcome: null } &&
                (move.StartAt.HasValue || input.Run.PrinterId == move.PrinterId)) ||
                (move.StartAt is { } start && (start.UtcDateTime < source.AsOf || start.UtcDateTime >= source.EndsAt))))
            return (null, InvalidSlot());
        var target = source.Inputs.FirstOrDefault(input => input.Run.Id == move?.RunId);
        var plan = move is { StartAt: null, IsPinned: false } && target?.Run.IsSchedulePinned == true
            ? (source with
            {
                Inputs = source.Inputs.Select(row => row.Run.Id == move.RunId
                    ? row with { Run = row.Run with { IsSchedulePinned = false } } : row).ToList(),
            }).Build(false)
            : source.Build(move is null, move);
        if (move?.StartAt is not null && plan.Placements.Any(placement =>
                placement.Input.Run.Id == move.RunId && placement.Issues.Count > 0))
            return (null, InvalidSlot());
        return (plan, null);
    }

    internal static IReadOnlyList<PrintScheduleImpact> BuildImpacts(
        IReadOnlyList<PrintScheduleDemand> before, IReadOnlyList<PrintScheduleDemand> after)
    {
        var byId = before.ToDictionary(row => row.Demand.Id);
        return after.Select(row => (Row: row, Previous: byId[row.Demand.Id]))
            .Where(pair => pair.Row.UncoveredQuantity != pair.Previous.UncoveredQuantity ||
                pair.Row.UnconfirmedQuantity != pair.Previous.UnconfirmedQuantity ||
                pair.Row.LateQuantity != pair.Previous.LateQuantity || pair.Row.AvailableAt != pair.Previous.AvailableAt)
            .Select(pair => new PrintScheduleImpact(pair.Row.Demand, pair.Previous.AvailableAt, pair.Row.AvailableAt,
                pair.Previous.UncoveredQuantity, pair.Row.UncoveredQuantity, pair.Previous.LateQuantity,
                pair.Row.LateQuantity, pair.Row.UncoveredQuantity > pair.Previous.UncoveredQuantity ||
                    pair.Row.UnconfirmedQuantity > pair.Previous.UnconfirmedQuantity ||
                    pair.Row.LateQuantity > pair.Previous.LateQuantity ||
                    (pair.Row.LateQuantity > 0 && pair.Row.AvailableAt > pair.Previous.AvailableAt),
                pair.Previous.UnconfirmedQuantity, pair.Row.UnconfirmedQuantity))
            .ToList();
    }

    private static string Token(ScheduleSource source, SchedulePlan before, SchedulePlan after) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            source.AsOf, source.Settings, source.Periods, source.External, source.Inputs, source.LocalPrinters,
            source.LatestReleases, source.Assignments,
            Before = before.Demands, After = after.Demands, after.Runs,
        })));

    internal static DateTime Minute(DateTime value) =>
        value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMinute));

    private static AppProblemDetails Changed() =>
        AppProblems.Conflict(ErrorCode.PrintScheduleChanged, "The schedule preview has changed or expired.");

    private static AppProblemDetails InvalidSlot() => AppProblems.UnprocessableEntity("startAt",
        ErrorCode.PrintScheduleSlotUnavailable, "Choose an available work interval and a compatible printer.");

    private static AppProblemDetails WarehouseMissing() =>
        AppProblems.NotFound(ErrorCode.WarehouseNotFound, "Warehouse not found.");
}
