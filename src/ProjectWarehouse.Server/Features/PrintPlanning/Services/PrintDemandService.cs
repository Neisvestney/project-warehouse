using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public sealed class PrintDemandService(
    ApplicationDbContext db,
    IEntityLockService locks,
    IStockForecastService forecast,
    IInventoryService inventory,
    IChangeLogService<PrintDemandDto> demandLog,
    IChangeLogService<PrintRunDto> runLog) : IPrintDemandService
{
    public async Task<IReadOnlyList<Guid>> GetEligibleItemsAsync(
        Guid warehouseId, IReadOnlyCollection<Guid> itemIds, CancellationToken ct) =>
        await db.EligiblePrintRecipes(warehouseId).Where(recipe => itemIds.Contains(recipe.Id))
            .Select(recipe => recipe.Id).ToListAsync(ct);

    public async Task<(PrintDemandDefaults? Value, AppProblemDetails? Error)> GetDefaultsAsync(
        ClaimsPrincipal user, Guid warehouseId, Guid itemId, CancellationToken ct)
    {
        var product = await db.EligiblePrintRecipes(warehouseId).Where(recipe => recipe.Id == itemId)
            .Select(recipe => new { Name = recipe.CatalogItem.FullName }).SingleOrDefaultAsync(ct);
        if (product is null)
            return (null, IneligibleProduct());

        var result = await forecast.GetForItemsAsync(user, warehouseId, [itemId], ct: ct);
        var timeZoneId = await db.Warehouses.Where(warehouse => warehouse.Id == warehouseId)
            .Select(warehouse => warehouse.TimeZoneId).SingleAsync(ct);
        var today = LocalDate(DateTime.UtcNow, WarehouseWorkSchedule.ResolveTimeZone(timeZoneId));
        if (!result.TryGetValue(itemId, out var item) || item.DailyConsumption <= 0 || item.DaysLeft is null)
            return (new PrintDemandDefaults(itemId, product.Name, null, today), null);

        var days = Math.Clamp(item.DaysLeft.Value, 0, DateOnly.MaxValue.DayNumber - today.DayNumber);
        var suggested = decimal.Ceiling(item.DailyConsumption * item.WarningDays -
            (item.Stock - item.DailyConsumption * days));
        var quantity = suggested > 0 ? (int?)Math.Min(suggested, int.MaxValue) : null;
        return (new PrintDemandDefaults(itemId, product.Name, quantity, today.AddDays(days)), null);
    }

    public async Task<(PrintDemandDto? Value, AppProblemDetails? Error)> CreateAsync(
        Guid warehouseId, CreatePrintDemandRequest request, CancellationToken ct)
    {
        if (Validate(request) is { } validationError)
            return (null, validationError);
        await locks.LockAsync<Warehouse>(warehouseId, ct);
        if (!await db.Warehouses.AnyAsync(warehouse => warehouse.Id == warehouseId, ct))
            return (null, WarehouseMissing());

        await locks.LockAsync<CatalogItem>(request.CatalogItemId, ct);
        if (!await db.EligiblePrintRecipes(warehouseId).AnyAsync(recipe => recipe.Id == request.CatalogItemId, ct))
            return (null, IneligibleProduct());

        var stock = await inventory.GetCurrentStockAsync([warehouseId], warehouseId, null, null, [request.CatalogItemId], ct);
        var demand = new PrintDemand
        {
            Id = Guid.NewGuid(), WarehouseId = warehouseId, CatalogItemId = request.CatalogItemId,
            OpeningStock = stock.GetValueOrDefault(request.CatalogItemId), CreatedAt = DateTime.UtcNow,
        };
        Apply(demand, request);
        db.PrintDemands.Add(demand);
        await db.SaveChangesAsync(ct);
        var after = await SnapshotAsync(demand.Id, ct);
        await demandLog.CompareAndSaveToChangelog(null, after);
        return (after, null);
    }

    public async Task<(PrintDemandDto? Value, AppProblemDetails? Error)> UpdateAsync(
        Guid warehouseId, Guid id, SavePrintDemandRequest? request, CancellationToken ct)
    {
        if (request is not null && Validate(request) is { } validationError)
            return (null, validationError);
        await locks.LockAsync<Warehouse>(warehouseId, ct);
        var demand = await db.PrintDemands.SingleOrDefaultAsync(row => row.Id == id && row.WarehouseId == warehouseId, ct);
        if (demand is null)
            return (null, AppProblems.NotFound(ErrorCode.PrintDemandNotFound, "Print demand not found."));
        var before = await SnapshotAsync(demand.Id, ct);
        if (demand.ClosedAt is not null)
            return request is null ? (before, null) : (null,
                AppProblems.Conflict(ErrorCode.PrintDemandClosed, "The print demand is closed."));

        if (request is null)
            demand.ClosedAt = DateTime.UtcNow;
        else
            Apply(demand, request);
        await db.SaveChangesAsync(ct);
        var after = await SnapshotAsync(demand.Id, ct);
        await demandLog.CompareAndSaveToChangelog(before, after);
        return (after, null);
    }

    internal async Task<(PrintDemandPlanAcceptance? Value, AppProblemDetails? Error)> AcceptAsync(
        Guid warehouseId, AcceptPrintDemandPlanRequest request,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<PrintDemandPlan?>> calculate, CancellationToken ct)
    {
        // Printer edits and manual assignments take printer locks before the warehouse lock.
        var printerIds = await db.PrintPrinters.Where(printer => printer.WarehouseId == warehouseId && printer.IsActive)
            .Select(printer => printer.Id).ToListAsync(ct);
        await locks.LockManyAsync<Printer>(printerIds, ct: ct);
        await locks.LockAsync<Warehouse>(warehouseId, ct);
        if (!await db.Warehouses.AnyAsync(warehouse => warehouse.Id == warehouseId, ct))
            return (null, WarehouseMissing());
        var plan = await calculate(printerIds, ct);
        if (plan is null || plan.Batches.Count == 0 ||
            !string.Equals(plan.ProposalToken, request.ProposalToken, StringComparison.Ordinal))
            return (null, AppProblems.Conflict(ErrorCode.PrintDemandPlanChanged, "The print proposal has changed."));

        var versionIds = plan.Batches.Select(batch => batch.PlateVersionId).Distinct().ToList();
        var versions = db.PrintPlateVersions.Where(version => versionIds.Contains(version.Id));
        var plateIds = await versions.Select(version => version.PlateId).Distinct().ToListAsync(ct);
        await locks.LockManyAsync<PrintPlate>(plateIds, ct: ct);
        if (await versions.ActivePrintVersions().CountAsync(ct) != versionIds.Count)
            return (null, AppProblems.Conflict(ErrorCode.PrintDemandPlanChanged, "The print proposal has changed."));

        var now = DateTime.UtcNow;
        var runs = plan.Batches.SelectMany(batch => Enumerable.Repeat(batch, batch.RunCount))
            .Select((batch, index) => new PrintRun
        {
            Id = Guid.NewGuid(), WarehouseId = warehouseId, PrinterId = batch.PrinterId,
            PlateVersionId = batch.PlateVersionId, CreatedAt = now.AddTicks(index * 10),
        }).ToList();
        db.PrintRuns.AddRange(runs);
        await db.SaveChangesAsync(ct);
        var runIds = runs.Select(run => run.Id).ToList();
        var snapshots = await db.PrintRuns.AsSplitQuery().Where(run => runIds.Contains(run.Id))
            .Select(PrintRunDto.Projection).ToListAsync(ct);
        await runLog.CompareAndSaveBatchToChangelog(snapshots.Select(snapshot =>
            new ChangeLogChange<PrintRunDto>(null, snapshot)), ct);
        return (new PrintDemandPlanAcceptance(runIds), null);
    }

    internal async Task<ScheduleSource> LoadScheduleSourceAsync(
        Guid warehouseId, IReadOnlyCollection<Guid>? lockedPrinters, DateTime now, TimeZoneInfo zone,
        WarehousePrintSettings settings, IReadOnlyDictionary<Guid, DateTime> recentReleases, CancellationToken ct,
        IReadOnlyList<WarehousePrintMixItem>? mix = null)
    {
        var demands = await db.PrintDemands.Where(demand => demand.WarehouseId == warehouseId && demand.ClosedAt == null)
            .Select(demand => new
            {
                Row = new PrintDemandDto(demand.Id, demand.WarehouseId, demand.CatalogItemId, demand.CatalogItem.FullName,
                    demand.Quantity, demand.DueDate, demand.Priority, demand.CreatedAt, demand.ClosedAt),
                demand.OpeningStock,
            }).ToListAsync(ct);
        var today = LocalDate(now, zone);
        if (demands.Count == 0 && (mix is null || mix.Count == 0))
        {
            var balances = await db.PrintPartStocks.Where(row => row.WarehouseId == warehouseId && row.Quantity > 0)
                .Select(row => new PrintPartSupply(row.PartId, row.Quantity, today, null)).ToListAsync(ct);
            return new ScheduleSource([], [], new Dictionary<Guid, long>(), balances, [],
                new Dictionary<Guid, long>(), [], [], today, zone,
                new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>());
        }

        var itemIds = demands.Select(demand => demand.Row.CatalogItemId)
            .Concat(mix?.Select(row => row.CatalogItemId) ?? []).Distinct().ToList();
        var recipes = await db.PrintProductRecipes.Where(recipe => itemIds.Contains(recipe.Id) && !recipe.CatalogItem.IsArchived)
            .Select(recipe => new
            {
                recipe.Id,
                Parts = recipe.Components.OrderBy(part => part.Part.Name).ThenBy(part => part.PartId)
                    .Select(part => new PrintPartQuantityDto(part.PartId, part.Part.Name, part.Quantity)).ToList(),
            }).ToDictionaryAsync(recipe => recipe.Id, recipe => recipe.Parts, ct);
        var partIds = recipes.Values.SelectMany(parts => parts).Select(part => part.PartId).Distinct().ToList();
        var supply = await LoadSupplyAsync(warehouseId, itemIds, ct);
        var stock = supply.Where(row => row.Kind == SupplyKind.Stock).GroupBy(row => row.ItemId)
            .ToDictionary(group => group.Key, group => group.Sum(row => row.Quantity));
        var incomingProducts = supply.Where(row => row.Kind is SupplyKind.Transit or SupplyKind.Assembled)
            .Select(row => new PrintProductSupply(row.ItemId, row.Quantity, row.AvailableOn ?? today,
                row.Kind == SupplyKind.Assembled)).ToList();
        var freeParts = supply.Where(row => row.Kind == SupplyKind.Part)
            .Select(row => new PrintPartSupply(row.ItemId, row.Quantity, today, null)).ToList();
        var runRows = supply.Where(row => row.Kind == SupplyKind.Run).ToList();
        var (assignedParts, printerLoad) = EstimateQueue(runRows, now, zone, settings, recentReleases);
        var versions = await LoadCandidatesAsync(warehouseId, partIds, lockedPrinters, settings, now, ct);
        return new ScheduleSource(demands.Select(demand => new PrintDemandInput(demand.Row, demand.OpeningStock,
                recipes.GetValueOrDefault(demand.Row.CatalogItemId) ?? [])).ToList(),
            incomingProducts, stock, freeParts, versions, printerLoad, assignedParts,
            runRows.Select(row => row.RunId!.Value).Distinct().Order().ToList(), today, zone,
            recipes.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<PrintPartQuantityDto>)pair.Value));
    }

    private async Task<IReadOnlyList<PrintVersionCandidate>> LoadCandidatesAsync(
        Guid warehouseId, IReadOnlyCollection<Guid> partIds, IReadOnlyCollection<Guid>? lockedPrinters,
        WarehousePrintSettings settings, DateTime asOf, CancellationToken ct)
    {
        var printers = db.PrintPrinters.Where(printer => printer.WarehouseId == warehouseId && printer.IsActive);
        if (lockedPrinters is not null)
            printers = printers.Where(printer => lockedPrinters.Contains(printer.Id));
        var active = await printers.OrderBy(printer => printer.Id).Select(printer => new
            { printer.Id, printer.Name, printer.PreparationMinutes, printer.Type })
            .ToListAsync(ct);
        if (active.Count == 0 || partIds.Count == 0)
            return [];

        var versions = await db.CompatiblePrintVersions(warehouseId).AsSplitQuery()
            .Where(version => version.Outputs.Any(output => partIds.Contains(output.PartId)))
            .Select(version => new
            {
                version.Id, version.Plate.Name, version.Number, version.DurationMinutes, version.AnyPrinter, version.Sha256,
                Output = version.Outputs.OrderBy(output => output.Part.Name).ThenBy(output => output.PartId)
                    .Select(output => new PrintPartQuantityDto(output.PartId, output.Part.Name, output.Quantity)).ToList(),
                PrinterIds = version.CompatiblePrinters.Select(link => link.PrinterId).ToList(),
            }).ToListAsync(ct);
        var history = await PrintDurationHistory.LoadAsync(db, warehouseId,
            versions.Select(version => version.Sha256).Distinct().ToArray(), asOf, ct);
        return versions.Select(version =>
        {
            var duration = version.DurationMinutes!.Value;
            var available = active.Where(printer => version.AnyPrinter || version.PrinterIds.Contains(printer.Id)).ToList();
            var models = available.Select(printer => printer.Type).Distinct().ToArray();
            if (models.Length == 1 && history.TryGetValue((version.Sha256, models[0]), out var estimate))
                duration = estimate;
            var compatible = available
                .Select(printer => new PrintDemandPrinter(printer.Id, printer.Name,
                    duration + settings.RemovalMinutes + settings.BetweenRunsMinutes +
                    PrintCycleTiming.Preparation(printer.PreparationMinutes, settings)))
                .ToList();
            return new PrintVersionCandidate(version.Id, version.Name, version.Number, duration, version.Output, compatible);
        }).Where(candidate => candidate.Printers.Count > 0).ToList();
    }

    private Task<List<SupplyRow>> LoadSupplyAsync(
        Guid warehouseId, IReadOnlyCollection<Guid> itemIds, CancellationToken ct)
    {
        var stock = inventory.QueryCurrentStock([warehouseId], warehouseId, null, null, itemIds)
            .Select(row => new SupplyRow
            {
                Kind = SupplyKind.Stock, ItemId = row.CatalogItemId, Quantity = row.Quantity,
                AvailableOn = null, RunId = null, PrinterId = null, CreatedAt = null, StartedAt = null,
                EndedAt = null, BedReleasedAt = null, DurationMinutes = 0, ExpectsOutput = false,
                PreparationMinutes = null, TracksTelemetry = false, ObservedPrintingAt = null,
                IsUnconfirmed = false, RequiresReassignment = false,
            });
        var transit = db.ReceiptItems.Where(line => line.Receipt.WarehouseId == warehouseId &&
                itemIds.Contains(line.CatalogItemId) &&
                (line.Receipt.Status == ReceiptStatus.Planned || line.Receipt.Status == ReceiptStatus.Processing))
            .Select(line => new SupplyRow
            {
                Kind = SupplyKind.Transit, ItemId = line.CatalogItemId,
                Quantity = line.Receipt.Status == ReceiptStatus.Planned
                    ? line.PlannedCount
                    : Math.Max((line.ReceivedCount ?? line.PlannedCount) -
                        line.Placements.Sum(placement => placement.Count == 0 ? 1L : placement.Count), 0L),
                AvailableOn = line.Receipt.Status == ReceiptStatus.Planned ? line.Receipt.PlannedDeliveryDate : null,
                RunId = null, PrinterId = null, CreatedAt = null, StartedAt = null, EndedAt = null,
                BedReleasedAt = null, DurationMinutes = 0, ExpectsOutput = false,
                PreparationMinutes = null, TracksTelemetry = false, ObservedPrintingAt = null,
                IsUnconfirmed = false, RequiresReassignment = false,
            });
        var assembled = db.PrintAssemblyReleases.Where(release => release.WarehouseId == warehouseId &&
                itemIds.Contains(release.CatalogItemId) &&
                (release.ReceiptItem == null || release.ReceiptItem.Receipt.Status == ReceiptStatus.Canceled))
            .Select(release => new SupplyRow
            {
                Kind = SupplyKind.Assembled, ItemId = release.CatalogItemId, Quantity = release.Quantity,
                AvailableOn = null, RunId = null, PrinterId = null, CreatedAt = null, StartedAt = null,
                EndedAt = null, BedReleasedAt = null, DurationMinutes = 0, ExpectsOutput = false,
                PreparationMinutes = null, TracksTelemetry = false, ObservedPrintingAt = null,
                IsUnconfirmed = false, RequiresReassignment = false,
            });
        var parts = db.PrintPartStocks.Where(row => row.WarehouseId == warehouseId && row.Quantity > 0)
            .Select(row => new SupplyRow
            {
                Kind = SupplyKind.Part, ItemId = row.PartId, Quantity = row.Quantity,
                AvailableOn = null, RunId = null, PrinterId = null, CreatedAt = null, StartedAt = null,
                EndedAt = null, BedReleasedAt = null, DurationMinutes = 0, ExpectsOutput = false,
                PreparationMinutes = null, TracksTelemetry = false, ObservedPrintingAt = null,
                IsUnconfirmed = false, RequiresReassignment = false,
            });
        var activePrinters = db.PrintPrinters.Where(printer => printer.WarehouseId == warehouseId && printer.IsActive);
        var runs =
            from run in db.PrintRuns
            let assignedPrinterAvailable = run.Printer.WarehouseId == warehouseId && run.Printer.IsActive
            let expectsOutput = run.WarehouseId == warehouseId && run.InspectedAt == null &&
                (run.Outcome == null || run.Outcome == PrintRunOutcome.Completed) &&
                (run.StartedAt != null || assignedPrinterAvailable ||
                    (run.Outcome == null && (run.PlateVersion!.AnyPrinter
                        ? activePrinters.Any()
                        : run.PlateVersion.CompatiblePrinters.Any(link =>
                            link.Printer.WarehouseId == warehouseId && link.Printer.IsActive))))
            where expectsOutput ||
                  (run.Printer.WarehouseId == warehouseId && run.StartedAt != null && run.BedReleasedAt == null)
            from output in run.PlateVersion!.Outputs
            select new SupplyRow
            {
                Kind = SupplyKind.Run, ItemId = output.PartId, Quantity = output.Quantity,
                AvailableOn = null, RunId = run.Id, PrinterId = run.PrinterId, CreatedAt = run.CreatedAt,
                StartedAt = run.StartedAt, EndedAt = run.EndedAt, BedReleasedAt = run.BedReleasedAt,
                DurationMinutes = run.DurationMinutes, ExpectsOutput = expectsOutput,
                PreparationMinutes = run.Printer.PreparationMinutes,
                TracksTelemetry = run.RemoteFileName != null, ObservedPrintingAt = run.ObservedPrintingAt,
                IsUnconfirmed = run.RemoteStartUnconfirmed || run.RemoteNeedsReview,
                RequiresReassignment = run.StartedAt == null && !assignedPrinterAvailable,
            };

        // A release can move between these pools while a reader is running.
        return stock.Concat(transit).Concat(assembled).Concat(parts).Concat(runs).ToListAsync(ct);
    }

    private static (IReadOnlyList<PrintPartSupply> Parts, IReadOnlyDictionary<Guid, long> Load) EstimateQueue(
        IEnumerable<SupplyRow> runRows, DateTime now, TimeZoneInfo zone, WarehousePrintSettings settings,
        IReadOnlyDictionary<Guid, DateTime> recentReleases)
    {
        var lots = new List<PrintPartSupply>();
        var load = recentReleases.ToDictionary(release => release.Key,
            release => MinutesUntilAvailable(release.Value.AddMinutes(settings.BetweenRunsMinutes)));
        foreach (var printer in runRows.GroupBy(row => row.PrinterId!.Value))
        {
            var available = recentReleases.TryGetValue(printer.Key, out var latestRelease)
                ? Later(now, latestRelease.AddMinutes(settings.BetweenRunsMinutes)) : now;
            foreach (var run in printer.GroupBy(row => row.RunId!.Value)
                         .OrderByDescending(group => group.First().StartedAt.HasValue)
                         .ThenBy(group => group.First().CreatedAt).ThenBy(group => group.Key))
            {
                var row = run.First();
                if (row.RequiresReassignment)
                {
                    lots.AddRange(run.Select(part => new PrintPartSupply(part.ItemId, part.Quantity,
                        DateOnly.MaxValue, run.Key)));
                    continue;
                }

                var preparation = PrintCycleTiming.Preparation(row.PreparationMinutes, settings);
                var printStart = PrintCycleTiming.PrintingStartsAt(row.StartedAt ?? available, preparation,
                    row.TracksTelemetry && !row.IsUnconfirmed, row.ObservedPrintingAt, now);
                var end = row.EndedAt ?? printStart.AddMinutes(row.DurationMinutes);
                var released = row.BedReleasedAt ?? Later(end, now).AddMinutes(settings.RemovalMinutes);
                available = Later(available, released.AddMinutes(settings.BetweenRunsMinutes));
                if (!row.ExpectsOutput)
                    continue;
                var ready = Later(released, now).AddMinutes(PrintCycleTiming.HandlingMinutes);
                lots.AddRange(run.Select(part => row.IsUnconfirmed
                    ? new PrintPartSupply(part.ItemId, part.Quantity, DateOnly.MaxValue, run.Key, IsUnconfirmed: true)
                    : new PrintPartSupply(part.ItemId, part.Quantity, LocalDate(ready, zone), run.Key, ready)));
            }
            load[printer.Key] = MinutesUntilAvailable(available);
        }
        return (lots, load);

        long MinutesUntilAvailable(DateTime available) => (long)Math.Ceiling((Later(available, now) - now).TotalMinutes);
        static DateTime Later(DateTime left, DateTime right) => left > right ? left : right;
    }

    internal static PrintDemandPlan ToPlan(PrintDemandCalculation calculation, IReadOnlyList<Guid> activeRunIds)
    {
        var token = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                Demands = calculation.Demands.Select(row => row with { ForecastShortfallByDue = null }),
                calculation.Batches, ActiveRunIds = activeRunIds,
            })));
        return new PrintDemandPlan(calculation.Demands, calculation.Batches, token, calculation.BatchLimitReached);
    }

    private Task<PrintDemandDto> SnapshotAsync(Guid id, CancellationToken ct) =>
        db.PrintDemands.Where(demand => demand.Id == id).Select(PrintDemandDto.Projection).SingleAsync(ct);

    private static void Apply(PrintDemand demand, SavePrintDemandRequest request)
    {
        demand.Quantity = request.Quantity;
        demand.DueDate = request.DueDate;
        demand.Priority = request.Priority;
    }

    private static AppProblemDetails? Validate(SavePrintDemandRequest request) =>
        request.DueDate == DateOnly.MinValue
            ? AppProblems.UnprocessableEntity("dueDate", ErrorCode.InvalidFormat, "Choose a valid demand date.")
            : !Enum.IsDefined(request.Priority)
                ? AppProblems.UnprocessableEntity("priority", ErrorCode.InvalidFormat, "Unknown demand priority.")
                : null;

    private static DateOnly LocalDate(DateTime utc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));

    private static AppProblemDetails IneligibleProduct() => AppProblems.UnprocessableEntity(
        "catalogItemId", ErrorCode.PrintDemandProductUnavailable,
        "Choose an active product with a recipe and compatible published plates for all components.");

    private static AppProblemDetails WarehouseMissing() =>
        AppProblems.UnprocessableEntity("warehouseId", ErrorCode.WarehouseNotFound, "Warehouse not found.");

    internal sealed record ScheduleSource(
        IReadOnlyList<PrintDemandInput> Demands, IReadOnlyList<PrintProductSupply> Incoming,
        IReadOnlyDictionary<Guid, long> Stock, IReadOnlyList<PrintPartSupply> FreeParts,
        IReadOnlyList<PrintVersionCandidate> Versions, IReadOnlyDictionary<Guid, long> PrinterLoad,
        IReadOnlyList<PrintPartSupply> EstimatedParts, IReadOnlyList<Guid> ActiveRunIds, DateOnly Today, TimeZoneInfo Zone,
        IReadOnlyDictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> Recipes)
    {
        internal PrintDemandCalculation Calculate(IReadOnlyDictionary<Guid, DateTime>? availability = null,
            bool includeUnscheduled = false, IReadOnlyList<PrintPartSupply>? projected = null,
            Func<PrintDemandInput, IReadOnlyList<PrintDemandCandidate>, PrintDemandCandidate?>? choose = null,
            int maxProposedRuns = PrintDemandPlanner.MaxProposedRuns, bool preferTimelySupply = false)
        {
            var parts = availability is null ? EstimatedParts : EstimatedParts
                .Where(part => includeUnscheduled || part.IsUnconfirmed ||
                    availability.ContainsKey(part.RunId!.Value))
                .Select(part => !part.IsUnconfirmed &&
                    availability.TryGetValue(part.RunId!.Value, out var ready)
                    ? part with { AvailableAt = ready, AvailableOn = LocalDate(ready, Zone) }
                    : part with { AvailableAt = null, AvailableOn = DateOnly.MaxValue });
            return PrintDemandPlanner.Calculate(Demands, Stock, Incoming, FreeParts.Concat(parts).Concat(projected ?? []),
                Versions, PrinterLoad, Today, choose, maxProposedRuns, preferTimelySupply);
        }
    }

    private enum SupplyKind { Stock = 0, Transit = 1, Assembled = 2, Part = 3, Run = 4 }

    private sealed class SupplyRow
    {
        public SupplyKind Kind { get; init; }
        public Guid ItemId { get; init; }
        public long Quantity { get; init; }
        public DateOnly? AvailableOn { get; init; }
        public Guid? RunId { get; init; }
        public Guid? PrinterId { get; init; }
        public DateTime? CreatedAt { get; init; }
        public DateTime? StartedAt { get; init; }
        public DateTime? EndedAt { get; init; }
        public DateTime? BedReleasedAt { get; init; }
        public int DurationMinutes { get; init; }
        public bool ExpectsOutput { get; init; }
        public int? PreparationMinutes { get; init; }
        public bool TracksTelemetry { get; init; }
        public DateTime? ObservedPrintingAt { get; init; }
        public bool IsUnconfirmed { get; init; }
        public bool RequiresReassignment { get; init; }
    }
}
