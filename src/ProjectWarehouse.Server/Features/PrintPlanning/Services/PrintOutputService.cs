using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public sealed class PrintOutputService(
    ApplicationDbContext db,
    IEntityLockService locks,
    EntityAccessRegistry access,
    IReceiptService receipts,
    IOptions<PrintPlanningOptions> options,
    IChangeLogService<PrintPartStockDto> stockLog,
    IChangeLogService<PrintAssemblyReleaseDto> releaseLog) : IPrintOutputService
{
    public IQueryable<PrintAssemblyOptionDto> QueryAssemblyOptions(
        Guid warehouseId, string? search = null, bool onlyAvailable = false, Guid? catalogItemId = null)
    {
        var recipes = db.PrintProductRecipes.Where(recipe => !recipe.CatalogItem.IsArchived)
            .WhereMatchesSearch(recipe => recipe.CatalogItem.FullName, search);
        if (catalogItemId is { } itemId)
            recipes = recipes.Where(recipe => recipe.Id == itemId);
        var balances = db.PrintPartStocks.Where(stock => stock.WarehouseId == warehouseId);
        var candidates = from recipe in recipes
            let capacity = recipe.Components.Min(part => (int?)((balances.Where(stock => stock.PartId == part.PartId)
                .Select(stock => (int?)stock.Quantity).FirstOrDefault() ?? 0) / part.Quantity)) ?? 0
            where !onlyAvailable || capacity > 0
            orderby recipe.CatalogItem.FullName, recipe.Id
            select new PrintAssemblyOptionDto(recipe.Id, recipe.CatalogItem.FullName, capacity,
                recipe.Components.OrderBy(part => part.Part.Name).ThenBy(part => part.PartId)
                    .Select(part => new PrintPartQuantityDto(part.PartId, part.Part.Name, part.Quantity)).ToList());
        return candidates;
    }

    public async Task<AppProblemDetails?> InspectAsync(
        PrintRun run, InspectPrintRunRequest request, CancellationToken ct)
    {
        if (run.BedReleasedAt is null || run.Outcome is null)
            return AppProblems.Conflict(ErrorCode.PrintRunInvalidState,
                "Release the printer bed before inspecting the parts.");

        var expected = await db.PrintPlateVersions.Where(version => version.Id == run.PlateVersionId)
            .SelectMany(version => version.Outputs)
            .ToDictionaryAsync(output => output.PartId, output => output.Quantity, ct);
        IReadOnlyList<InspectPrintPartRequest> actual;
        if (request.AllGood)
        {
            if (run.Outcome != PrintRunOutcome.Completed || request.Parts.Count != 0)
                return AppProblems.UnprocessableEntity("allGood", ErrorCode.ValidationError,
                    "Only successful runs can confirm the entire planned output.");
            actual = expected.Select(part => new InspectPrintPartRequest
            {
                PartId = part.Key,
                GoodCount = part.Value,
            }).ToList();
        }
        else
        {
            if (request.Parts.Count != expected.Count || request.Parts.Any(part => part is null) ||
                request.Parts.Select(part => part.PartId).Distinct().Count() != expected.Count ||
                request.Parts.Any(part => !expected.ContainsKey(part.PartId)))
                return AppProblems.UnprocessableEntity("parts", ErrorCode.ValidationError,
                    "Provide the actual quantities for each part from the printed version.");
            actual = request.Parts;
        }

        if (run.InspectedAt is not null)
        {
            await db.Entry(run).Collection(item => item.ActualOutputs).LoadAsync(ct);
            return actual.All(part => run.ActualOutputs.Any(output =>
                output.PartId == part.PartId && output.GoodCount == part.GoodCount &&
                output.RejectedCount == part.RejectedCount))
                ? null
                : AppProblems.Conflict(ErrorCode.PrintOutputAlreadyInspected, "This output was already inspected.");
        }

        await locks.LockAsync<Warehouse>(run.WarehouseId, ct);
        var balances = await LoadBalancesAsync(run.WarehouseId, actual.Select(part => part.PartId).ToArray(), ct);
        if (actual.Any(part => balances.GetValueOrDefault(part.PartId)?.Quantity > int.MaxValue - part.GoodCount))
            return AppProblems.Conflict(ErrorCode.PrintPartStockLimit, "The part balance has reached its limit.");

        foreach (var part in actual)
        {
            if (part.GoodCount > 0)
                GetOrAddBalance(balances, run.WarehouseId, part.PartId).Quantity += part.GoodCount;
            run.ActualOutputs.Add(new PrintRunOutput
            {
                PartId = part.PartId,
                GoodCount = part.GoodCount,
                RejectedCount = part.RejectedCount,
            });
        }

        run.InspectedAt = DateTime.UtcNow;
        return null;
    }

    public async Task<(PrintPartStockDto? Stock, AppProblemDetails? Error)> SetStockAsync(
        Guid warehouseId, Guid partId, SetPrintPartStockRequest request, CancellationToken ct)
    {
        await locks.LockAsync<Warehouse>(warehouseId, ct);
        if (!await db.Warehouses.AnyAsync(warehouse => warehouse.Id == warehouseId, ct))
            return (null, AppProblems.NotFound(ErrorCode.WarehouseNotFound, "Warehouse not found."));
        await locks.LockAsync<PrintPart>(partId, ct);
        var part = await db.PrintParts.FindAsync([partId], ct);
        if (part is null)
            return (null, AppProblems.NotFound(ErrorCode.PrintPartNotFound, "Part not found."));
        var balances = await LoadBalancesAsync(warehouseId, [partId], ct);
        var balance = balances.GetValueOrDefault(partId);
        var previous = balance?.Quantity ?? 0;
        if (previous != request.PreviousQuantity && previous != request.Quantity)
            return (null, AppProblems.Conflict(ErrorCode.PrintPartStockChanged, "The part balance has changed."));

        if (balance is not null && previous == request.Quantity)
            return (new PrintPartStockDto(balance.Id, warehouseId, partId, part.Name, previous), null);

        balance ??= GetOrAddBalance(balances, warehouseId, partId);
        var before = new PrintPartStockDto(balance.Id, warehouseId, partId, part.Name, previous);
        balance.Quantity = request.Quantity;
        var after = before with { Quantity = balance.Quantity };
        await db.SaveChangesAsync(ct);
        await stockLog.CompareAndSaveToChangelog(before, after);
        return (after, null);
    }

    public async Task<(PrintAssemblyRelease? Release, AppProblemDetails? Error)> AssembleAsync(
        Guid warehouseId, ConfirmPrintAssemblyRequest request, Guid? userId, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty)
            return (null, AppProblems.UnprocessableEntity("requestId", ErrorCode.ValidationError,
                "Use a nonempty confirmation identifier."));

        await locks.LockAsync<Warehouse>(warehouseId, ct);
        var warehouse = await db.Warehouses.FindAsync([warehouseId], ct);
        if (warehouse is null)
            return (null, AppProblems.NotFound(ErrorCode.WarehouseNotFound, "Warehouse not found."));

        var existing = await db.PrintAssemblyReleases.SingleOrDefaultAsync(
            release => release.WarehouseId == warehouseId && release.RequestId == request.RequestId, ct);
        if (existing is not null)
            return existing.CatalogItemId == request.CatalogItemId && existing.Quantity == request.Quantity
                ? (existing, null)
                : (null, AppProblems.Conflict(ErrorCode.PrintAssemblyRequestConflict,
                    "This confirmation identifier was already used with different quantities or a different product."));

        await locks.LockAsync<CatalogItem>(request.CatalogItemId, ct);
        var recipe = await db.PrintProductRecipes.Include(value => value.Components)
            .Include(value => value.CatalogItem)
            .SingleOrDefaultAsync(value => value.Id == request.CatalogItemId && !value.CatalogItem.IsArchived, ct);
        if (recipe is null)
            return (null, AppProblems.NotFound(ErrorCode.PrintProductRecipeNotFound, "Active print composition not found."));

        var balances = await LoadBalancesAsync(warehouseId, recipe.Components.Select(part => part.PartId).ToArray(), ct);
        if (recipe.Components.Count == 0 || recipe.Components.Any(part =>
                request.Quantity > (balances.GetValueOrDefault(part.PartId)?.Quantity ?? 0) / part.Quantity))
            return (null, AppProblems.Conflict(ErrorCode.PrintAssemblyInsufficientParts, "There are not enough good parts."));

        var now = DateTime.UtcNow;
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now,
            WarehouseWorkSchedule.ResolveTimeZone(warehouse.TimeZoneId)));
        var release = new PrintAssemblyRelease
        {
            Id = Guid.NewGuid(),
            RequestId = request.RequestId,
            WarehouseId = warehouseId,
            CatalogItemId = recipe.Id,
            Quantity = request.Quantity,
            AssembledAt = now,
            LocalDate = date,
        };
        foreach (var part in recipe.Components)
        {
            var consumed = request.Quantity * part.Quantity;
            balances[part.PartId].Quantity -= consumed;
            release.Components.Add(new PrintAssemblyComponent { PartId = part.PartId, Quantity = consumed });
        }

        var daily = await db.PrintDailyReceipts.FindAsync([warehouseId, date], ct);
        var createsDailyReceipt = daily is null;
        Receipt? receipt;
        if (daily is null)
        {
            receipt = await receipts.CreateProductionReceiptAsync(
                warehouseId, userId, now, options.Value.ReceiptTag.Trim(), ct);
            daily = new PrintDailyReceipt { WarehouseId = warehouseId, LocalDate = date, ReceiptId = receipt.Id };
        }
        else
        {
            await locks.LockAsync<Receipt>(daily.ReceiptId, ct);
            receipt = await LoadTargetAsync(warehouseId, daily.ReceiptId, ct);
        }

        if (receipt is not null && await AttachAsync(release, receipt, ct) is { } error && createsDailyReceipt)
            return (null, error);

        if (createsDailyReceipt)
            db.PrintDailyReceipts.Add(daily);
        db.PrintAssemblyReleases.Add(release);
        await db.SaveChangesAsync(ct);
        await releaseLog.CompareAndSaveToChangelog(null, await FindAuditSnapshotAsync(release.Id, ct));
        return (release, null);
    }

    public async Task<AppProblemDetails?> TransferAsync(
        PrintAssemblyRelease release, Guid receiptId, CancellationToken ct)
    {
        var current = await db.ReceiptItems.Where(item => item.Id == release.ReceiptItemId)
            .Select(item => new { item.ReceiptId, item.Receipt.Status }).SingleOrDefaultAsync(ct);
        if (current is not null && current.Status != ReceiptStatus.Canceled)
            return current.ReceiptId == receiptId
                ? null
                : AppProblems.Conflict(ErrorCode.PrintReleaseAlreadyTransferred, "This release is already in a receipt.");

        await locks.LockAsync<Receipt>(receiptId, ct);
        var target = await LoadTargetAsync(release.WarehouseId, receiptId, ct);
        if (target is null)
            return AppProblems.Conflict(ErrorCode.PrintReleaseReceiptUnavailable,
                "Choose a processing receipt without planned quantities from the same warehouse.");

        var before = await FindAuditSnapshotAsync(release.Id, ct);
        if (await AttachAsync(release, target, ct) is { } error)
            return error;
        await db.SaveChangesAsync(ct);
        await releaseLog.CompareAndSaveToChangelog(before, await FindAuditSnapshotAsync(release.Id, ct));
        return null;
    }

    public async Task<IQueryable<PrintAssemblyReleaseDto>> QueryReleasesAsync(
        ClaimsPrincipal user, IQueryable<PrintAssemblyRelease> releases, CancellationToken ct) =>
        ProjectReleases(releases, await access.For<Receipt>().QueryAsync(user, AccessLevel.View, ct));

    private IQueryable<Receipt> NoVisibleReceipts => db.Receipts.Where(_ => false);

    private Task<PrintAssemblyReleaseDto?> FindAuditSnapshotAsync(Guid id, CancellationToken ct) =>
        ProjectReleases(db.PrintAssemblyReleases.Where(release => release.Id == id), NoVisibleReceipts)
            .SingleOrDefaultAsync(ct);

    private static IQueryable<PrintAssemblyReleaseDto> ProjectReleases(
        IQueryable<PrintAssemblyRelease> releases, IQueryable<Receipt> visibleReceipts) =>
        from release in releases
        let line = release.ReceiptItem
        let transferred = line != null && line.Receipt.Status != ReceiptStatus.Canceled
        let visible = transferred && visibleReceipts.Any(receipt => receipt.Id == line!.ReceiptId)
        let placed = transferred ? line!.Placements.Sum(placement => placement.Count == 0 ? 1 : placement.Count) : 0
        select new PrintAssemblyReleaseDto(release.Id, release.WarehouseId, release.CatalogItemId,
            release.CatalogItem.FullName, release.Quantity, release.AssembledAt, release.LocalDate,
            transferred ? release.Quantity : 0,
            Math.Min(release.Quantity, Math.Max(0, placed - (release.ReceiptItemOffset ?? 0))),
            visible ? line!.ReceiptId : null, visible ? line!.Receipt.Number : null,
            transferred ? release.TransferredAt : null,
            release.Components.OrderBy(part => part.Part.Name).ThenBy(part => part.PartId)
                .Select(part => new PrintPartQuantityDto(part.PartId, part.Part.Name, part.Quantity)).ToList());

    private Task<Receipt?> LoadTargetAsync(Guid warehouseId, Guid receiptId, CancellationToken ct) =>
        receipts.WithDetails(receipts.ProductionTargets(warehouseId), includeItems: true)
            .SingleOrDefaultAsync(receipt => receipt.Id == receiptId, ct);

    private async Task<AppProblemDetails?> AttachAsync(
        PrintAssemblyRelease release, Receipt receipt, CancellationToken ct)
    {
        var (item, error) = await receipts.AddProductionAsync(receipt, release.CatalogItemId, release.Quantity, ct);
        if (error is not null)
            return error;
        release.ReceiptItemId = item!.Id;
        release.ReceiptItemOffset = item.ReceivedCount!.Value - release.Quantity;
        release.TransferredAt = DateTime.UtcNow;
        return null;
    }

    private Task<Dictionary<Guid, PrintPartStock>> LoadBalancesAsync(
        Guid warehouseId, IReadOnlyCollection<Guid> partIds, CancellationToken ct) =>
        db.PrintPartStocks.Where(stock => stock.WarehouseId == warehouseId && partIds.Contains(stock.PartId))
            .ToDictionaryAsync(stock => stock.PartId, ct);

    private PrintPartStock GetOrAddBalance(Dictionary<Guid, PrintPartStock> balances, Guid warehouseId, Guid partId)
    {
        if (balances.TryGetValue(partId, out var stock))
            return stock;

        stock = new PrintPartStock { Id = Guid.NewGuid(), WarehouseId = warehouseId, PartId = partId };
        balances.Add(partId, stock);
        db.PrintPartStocks.Add(stock);
        return stock;
    }
}
