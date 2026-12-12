using System.Security.Claims;
using AutoMapper;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Receipts;

namespace ProjectWarehouse.Server.Services;

public class ReceiptService(
    ApplicationDbContext db,
    AccessScope scope,
    IMapper mapper,
    IChangeLogService<ReceiptDto> changeLog) : IReceiptService
{
    public IQueryable<Receipt> WithDetails(IQueryable<Receipt> source, bool includeItems = false)
    {
        var q = source
            .Include(r => r.Warehouse)
            .Include(r => r.Tags)
            .Include(r => r.Images).ThenInclude(i => i.DataFile)
            .AsSplitQuery();

        if (includeItems)
            q = q.Include(r => r.Items)
                .ThenInclude(i => i.CatalogItem).ThenInclude(c => c.Group)
                .Include(r => r.Items)
                .ThenInclude(i => i.Placements)
                .ThenInclude(p => p.StoragePlaceNode)
                .ThenInclude(n => n.RootStoragePlace)
                .Include(r => r.Items)
                .ThenInclude(i => i.Placements)
                .ThenInclude(p => p.UnitInventoryItem);

        return q;
    }

    public async Task<AccessVerdict> CheckProcessAccessAsync(
        ClaimsPrincipal user, Guid? warehouseId, CancellationToken ct)
    {
        if (AccessScope.Has(user, Permissions.Receipts.Edit))
            return AccessVerdict.Allow;
        if (!AccessScope.Has(user, Permissions.Receipts.ProcessAssigned))
            return AccessVerdict.NoPermission;

        var assigned = await scope.GetAssignedWarehouseIdsAsync(user, ct);
        if (assigned is null)
            return AccessVerdict.TokenInvalid;
        return warehouseId is null || assigned.Contains(warehouseId.Value)
            ? AccessVerdict.Allow
            : AccessVerdict.NotAssigned(ErrorCode.ReceiptNotAssignedToWarehouse,
                "You are not assigned to the warehouse of this receipt.");
    }

    public IQueryable<Receipt> ProductionTargets(Guid warehouseId) => db.Receipts.Where(receipt =>
        receipt.WarehouseId == warehouseId && receipt.Status == ReceiptStatus.Processing &&
        receipt.IsUnplanned && receipt.Items.All(item => item.PlannedCount == 0));

    public async Task<Receipt> CreateProductionReceiptAsync(
        Guid warehouseId, Guid? userId, DateTime now, string tagName, CancellationToken ct)
    {
        // The upsert also holds the tag in place until the receipt links to it.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Tags" ("Id", "Name", "TagType") VALUES ({Guid.NewGuid()}, {tagName}, 'Receipt')
            ON CONFLICT ("TagType", "Name") DO UPDATE SET "Name" = EXCLUDED."Name"
            """, ct);
        var tag = await db.ReceiptTags.SingleAsync(tag => tag.Name == tagName, ct);
        var receipt = new Receipt
        {
            Id = Guid.NewGuid(),
            WarehouseId = warehouseId,
            Warehouse = await db.Warehouses.SingleAsync(warehouse => warehouse.Id == warehouseId, ct),
            CreatedById = userId,
            CreatedAt = now,
            StartedAt = now,
            Reason = ReceiptReason.NewGoods,
            Status = ReceiptStatus.Processing,
            IsUnplanned = true,
            Tags = [tag],
        };
        db.Receipts.Add(receipt);
        return receipt;
    }

    public async Task<(ReceiptItem? Item, AppProblemDetails? Error)> AddProductionAsync(
        Receipt receipt, Guid catalogItemId, int quantity, CancellationToken ct)
    {
        if (receipt.Status != ReceiptStatus.Processing || !receipt.IsUnplanned ||
            receipt.Items.Any(item => item.PlannedCount != 0))
            return (null, AppProblems.Conflict(ErrorCode.PrintReleaseReceiptUnavailable,
                "Choose a processing receipt without planned quantities."));

        var item = receipt.Items.SingleOrDefault(item =>
            item.CatalogItemId == catalogItemId && item.IsProductionOutput);
        var received = item?.ReceivedCount ?? 0;
        var total = receipt.Items.Sum(line => (long)(line.ReceivedCount ?? 0));
        if (received > int.MaxValue - quantity || total > int.MaxValue - quantity)
            return (null, AppProblems.Conflict(ErrorCode.PrintReleaseReceiptUnavailable,
                "The receipt has reached its quantity limit."));

        var isNew = db.Entry(receipt).State == EntityState.Added;
        var before = isNew ? null : mapper.Map<ReceiptDto>(receipt);
        if (item is null)
        {
            item = new ReceiptItem
            {
                Id = Guid.NewGuid(),
                ReceiptId = receipt.Id,
                CatalogItemId = catalogItemId,
                Order = receipt.Items.Count == 0 ? 0 : receipt.Items.Max(item => item.Order) + 1,
                IsProductionOutput = true,
            };
            receipt.Items.Add(item);
            db.ReceiptItems.Add(item);
        }

        item.ReceivedCount = received + quantity;
        await db.SaveChangesAsync(ct);
        await db.Entry(item).Reference(line => line.CatalogItem).Query().Include(product => product.Group).LoadAsync(ct);
        await changeLog.CompareAndSaveToChangelog(before, mapper.Map<ReceiptDto>(receipt), ReceiptActions.ProductionReceived);
        return (item, null);
    }

    /// <summary>Units one placement stands for: a Unit placement carries no count and always means one.</summary>
    public static int PlacedUnits(ReceiptItemPlacement p) => p.Count == 0 ? 1 : p.Count;

    public static int TotalPlaced(ReceiptItem item) => item.Placements.Sum(PlacedUnits);

    public static bool CanPlaceProduction(ReceiptItem item, int count) =>
        !item.IsProductionOutput || count <= (item.ReceivedCount ?? 0) - TotalPlaced(item);

    public async Task<AppProblemDetails?> TransitionAsync(
        Receipt receipt, ReceiptTransition transition, CancellationToken ct = default)
    {
        var problem = transition switch
        {
            ReceiptTransition.Plan            => Step(receipt, ReceiptStatus.Draft, ReceiptStatus.Planned),
            ReceiptTransition.StartProcessing => Step(receipt, ReceiptStatus.Planned, ReceiptStatus.Processing),
            ReceiptTransition.Finish          => Finish(receipt),
            ReceiptTransition.Revert          => Revert(receipt),
            ReceiptTransition.Cancel          => Cancel(receipt),
            _ => throw new ArgumentOutOfRangeException(nameof(transition), transition, null),
        };
        if (problem is not null) return problem;

        await db.SaveChangesAsync(ct);
        return null;
    }

    private static AppProblemDetails? Step(Receipt receipt, ReceiptStatus from, ReceiptStatus to)
    {
        if (receipt.Status != from)
            return AppProblems.UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                $"Receipt must be in '{from}' status to perform this action (current: '{receipt.Status}').");

        receipt.Status = to;
        if (to == ReceiptStatus.Processing)
            receipt.StartedAt = DateTime.UtcNow;
        return null;
    }

    private static AppProblemDetails? Finish(Receipt receipt)
    {
        if (receipt.Status != ReceiptStatus.Processing)
            return AppProblems.UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                $"Receipt must be in 'Processing' status to finish (current: '{receipt.Status}').");

        var counted = receipt.Items.Where(i => i.ReceivedCount.HasValue).ToList();

        var underplaced = counted.Where(i => TotalPlaced(i) < i.ReceivedCount!.Value).ToList();
        if (underplaced.Count > 0)
            return AppProblems.UnprocessableEntity("root", ErrorCode.ReceiptItemsUnderplaced,
                $"Некоторые позиции размещены не полностью: {string.Join(", ", underplaced.Select(i => i.CatalogItem?.Name ?? i.Id.ToString()))}.");

        var overplaced = counted.Where(i => TotalPlaced(i) > i.ReceivedCount!.Value).ToList();
        if (overplaced.Count > 0)
            return AppProblems.UnprocessableEntity("root", ErrorCode.ReceiptItemsOverplaced,
                $"Некоторые позиции размещены сверх принятого количества: {string.Join(", ", overplaced.Select(i => i.CatalogItem?.Name ?? i.Id.ToString()))}.");

        receipt.Status     = ReceiptStatus.Finished;
        receipt.FinishedAt = DateTime.UtcNow;
        return null;
    }

    private static AppProblemDetails? Revert(Receipt receipt)
    {
        switch (receipt.Status)
        {
            case ReceiptStatus.Planned:
                receipt.Status = ReceiptStatus.Draft;
                return null;

            case ReceiptStatus.Processing:
                if (receipt.Items.Any(item => item.IsProductionOutput))
                    return AppProblems.UnprocessableEntity("root", ErrorCode.ReceiptProductionOutputLocked,
                        "A receipt with production quantities cannot return to planning.");
                if (receipt.Items.Any(i => i.Placements.Count > 0))
                    return AppProblems.UnprocessableEntity("root", ErrorCode.ReceiptHasPlacements,
                        "Cannot revert from Processing: some items already have placements. Remove them first.");
                receipt.Status = ReceiptStatus.Planned;
                receipt.IsUnplanned = false;
                return null;

            case ReceiptStatus.Finished:
                receipt.Status     = ReceiptStatus.Processing;
                receipt.FinishedAt = null;
                return null;

            default:
                return AppProblems.UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                    $"Cannot revert from '{receipt.Status}' status.");
        }
    }

    private static AppProblemDetails? Cancel(Receipt receipt)
    {
        if (receipt.Status is ReceiptStatus.Finished or ReceiptStatus.Canceled)
            return AppProblems.UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                $"Cannot cancel a receipt in '{receipt.Status}' status.");

        if (receipt.Status == ReceiptStatus.Processing && receipt.Items.Any(i => i.Placements.Count > 0))
            return AppProblems.UnprocessableEntity("root", ErrorCode.ReceiptHasPlacements,
                "Cannot cancel: some items already have placements. Remove them first.");

        receipt.Status     = ReceiptStatus.Canceled;
        receipt.CanceledAt = DateTime.UtcNow;
        return null;
    }
}
