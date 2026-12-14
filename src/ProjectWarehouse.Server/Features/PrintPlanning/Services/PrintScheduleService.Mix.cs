using AutoMapper.QueryableExtensions;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Warehouses;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    public async Task<PrintMixDto?> GetMixAsync(Guid warehouseId, CancellationToken ct)
    {
        var warehouse = await db.Warehouses.AsNoTracking().SingleOrDefaultAsync(row => row.Id == warehouseId, ct);
        return warehouse is null ? null : await ToMixAsync(warehouse.PrintMix ?? [], ct);
    }

    public async Task<(PrintMixDto? Value, AppProblemDetails? Error)> SaveMixAsync(
        Guid warehouseId, SavePrintMixRequest request, CancellationToken ct)
    {
        if (request.Items.Any(row => row is null) ||
            request.Items.Select(row => row.CatalogItemId).Distinct().Count() != request.Items.Count ||
            request.Items.Any(row => row.Percent is < 0 or > 100) ||
            request.Items.Sum(row => row.Percent) is not (0 or 100))
            return (null, AppProblems.UnprocessableEntity("items", ErrorCode.InvalidFormat,
                "Choose distinct products and set the total proportion to 100%, or set all proportions to zero."));

        var warehouse = await db.Warehouses.FindAsync([warehouseId], ct);
        if (warehouse is null)
            return (null, WarehouseMissing());

        var existing = (warehouse.PrintMix ?? []).Select(row => row.CatalogItemId).ToHashSet();
        var added = request.Items.Select(row => row.CatalogItemId).Where(id => !existing.Contains(id)).ToArray();
        if (added.Length > 0 && (await demandService.GetEligibleItemsAsync(warehouseId, added, ct)).Count != added.Length)
            return (null, IneligibleMixProduct("items"));

        return (await UpdateMixAsync(warehouse,
            request.Items.Select(row => new WarehousePrintMixItem(row.CatalogItemId, row.Percent)).ToArray(), ct), null);
    }

    public async Task<(PrintMixDto? Value, AppProblemDetails? Error)> AddToMixAsync(
        Guid warehouseId, Guid catalogItemId, CancellationToken ct)
    {
        var warehouse = await db.Warehouses.FindAsync([warehouseId], ct);
        if (warehouse is null)
            return (null, WarehouseMissing());
        var mix = warehouse.PrintMix ?? [];
        if (mix.Any(row => row.CatalogItemId == catalogItemId))
            return (await ToMixAsync(mix, ct), null);
        if (mix.Length >= 100)
            return (null, AppProblems.UnprocessableEntity("catalogItemId", ErrorCode.OutOfRange,
                "The production mix can contain at most 100 products."));
        if ((await demandService.GetEligibleItemsAsync(warehouseId, [catalogItemId], ct)).Count == 0)
            return (null, IneligibleMixProduct("catalogItemId"));
        return (await UpdateMixAsync(warehouse, [.. mix, new(catalogItemId, 0)], ct), null);
    }

    private async Task<PrintMixDto> UpdateMixAsync(Warehouse warehouse, WarehousePrintMixItem[] mix, CancellationToken ct)
    {
        var existing = warehouse.PrintMix ?? [];
        if (!existing.SequenceEqual(mix))
        {
            var snapshots = db.Warehouses.Where(row => row.Id == warehouse.Id)
                .ProjectTo<WarehouseDto>(mapper.ConfigurationProvider).AsSplitQuery();
            var before = await snapshots.SingleAsync(ct);
            if (MixProportionsChanged(existing, mix))
                warehouse.PrintMixRevision = Guid.NewGuid();
            warehouse.PrintMix = mix;
            await db.SaveChangesAsync(ct);
            await warehouseLog.CompareAndSaveToChangelog(before, await snapshots.SingleAsync(ct));
        }
        return await ToMixAsync(mix, ct);
    }

    internal static bool MixProportionsChanged(WarehousePrintMixItem[] before, WarehousePrintMixItem[] after) =>
        !before.Where(row => row.Percent > 0).OrderBy(row => row.CatalogItemId)
            .SequenceEqual(after.Where(row => row.Percent > 0).OrderBy(row => row.CatalogItemId));

    private async Task<PrintMixDto> ToMixAsync(WarehousePrintMixItem[] mix, CancellationToken ct)
    {
        if (mix.Length == 0)
            return new([]);
        var ids = mix.Select(row => row.CatalogItemId).ToList();
        var names = await db.CatalogItems.Where(row => ids.Contains(row.Id))
            .ToDictionaryAsync(row => row.Id, row => row.FullName, ct);
        return new(mix.Select(row => new PrintMixItemDto(row.CatalogItemId,
            names.GetValueOrDefault(row.CatalogItemId) ?? "", row.Percent)).ToList());
    }

    private static AppProblemDetails IneligibleMixProduct(string field) => AppProblems.UnprocessableEntity(
        field, ErrorCode.PrintDemandProductUnavailable, "Choose an active product with compatible published plates.");
}
