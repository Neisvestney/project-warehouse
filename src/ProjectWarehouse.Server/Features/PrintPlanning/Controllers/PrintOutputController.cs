using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Authorize]
[Route(PrintPlanningExtensions.ApiPrefix + "/output/{warehouseId:guid}")]
public sealed class PrintOutputController(
    ApplicationDbContext db,
    EntityAccessRegistry access,
    IPrintOutputService output,
    IReceiptService receipts) : AppControllerBase
{
    private EntityAccessRule<PrintPartStock> StockRule => access.For<PrintPartStock>();
    private EntityAccessRule<PrintAssemblyRelease> ReleaseRule => access.For<PrintAssemblyRelease>();

    /// <summary>List good parts held at the printers of the selected warehouse.</summary>
    [HttpGet("parts")]
    [ProducesResponseType<Paginated<PrintPartBalanceDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetParts(Guid warehouseId,
        [FromQuery][MaxLength(200)] string? search,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (AccessError(await StockRule.CheckWarehouseAsync(User, AccessLevel.View, warehouseId, ct)) is { } denied)
            return denied;
        var parts = db.PrintParts.WhereMatchesSearch(part => part.Name, search);
        var balances = from part in parts
            join stock in db.PrintPartStocks.Where(stock => stock.WarehouseId == warehouseId)
                on part.Id equals stock.PartId into entries
            from stock in entries.DefaultIfEmpty()
            orderby part.Name, part.Id
            select new PrintPartBalanceDto(part.Id, part.Name, stock == null ? 0 : stock.Quantity,
                stock == null ? null : stock.Id);
        return Ok(await balances.ToPaginatedAsync(page, pageSize, ct));
    }

    /// <summary>Record the counted quantity of a good part, including zero.</summary>
    /// <remarks>Returns 409 <c>printPartStockChanged</c> if the counted balance was stale.</remarks>
    [HttpPut("parts/{partId:guid}")]
    [Transactional]
    [ProducesResponseType<PrintPartStockDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetPart(Guid warehouseId, Guid partId, SetPrintPartStockRequest request,
        CancellationToken ct)
    {
        if (AccessError(await StockRule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (stock, error) = await output.SetStockAsync(warehouseId, partId, request, ct);
        return error is null ? Ok(stock) : Problem(error);
    }

    /// <summary>List printed products with their assembly capacity from the current good-part balances.</summary>
    [HttpGet("assembly-options")]
    [ProducesResponseType<Paginated<PrintAssemblyOptionDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAssemblyOptions(Guid warehouseId,
        [FromQuery][MaxLength(200)] string? search,
        [FromQuery] Guid? catalogItemId,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (AccessError(await ReleaseRule.CheckWarehouseAsync(User, AccessLevel.View, warehouseId, ct)) is { } denied)
            return denied;

        return Ok(await output.QueryAssemblyOptions(warehouseId, search, catalogItemId: catalogItemId)
            .ToPaginatedAsync(page, pageSize, ct));
    }

    /// <summary>Confirm assembly, consume good parts and transfer the release to the daily receipt when open.</summary>
    /// <remarks>
    /// A repeated <c>requestId</c> with the same product and quantity returns the original release.
    /// Returns 409 <c>printAssemblyInsufficientParts</c> if the parts have already been used.
    /// </remarks>
    [HttpPost("assemble")]
    [Transactional]
    [ProducesResponseType<PrintAssemblyReleaseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Assemble(Guid warehouseId, ConfirmPrintAssemblyRequest request, CancellationToken ct)
    {
        if (AccessError(await ReleaseRule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var (release, error) = await output.AssembleAsync(warehouseId, request, GetCurrentUserId(), ct);
        return error is null ? Ok(await GetSnapshotAsync(release!.Id, ct)) : Problem(error);
    }

    /// <summary>List confirmed releases with their transferred and placed quantities.</summary>
    [HttpGet("releases")]
    [ProducesResponseType<Paginated<PrintAssemblyReleaseDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetReleases(Guid warehouseId,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (AccessError(await ReleaseRule.CheckWarehouseAsync(User, AccessLevel.View, warehouseId, ct)) is { } denied)
            return denied;
        var releases = db.PrintAssemblyReleases.Where(release => release.WarehouseId == warehouseId)
            .OrderByDescending(release => release.AssembledAt).ThenBy(release => release.Id);
        return Ok(await (await output.QueryReleasesAsync(User, releases, ct)).ToPaginatedAsync(page, pageSize, ct));
    }

    /// <summary>List open unplanned receipts eligible for a manual transfer.</summary>
    /// <remarks>Requires print output confirmation and permission to process receipts in the warehouse.</remarks>
    [HttpGet("receipt-options")]
    [ProducesResponseType<Paginated<PrintReceiptOptionDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetReceiptOptions(Guid warehouseId,
        [FromQuery][MaxLength(200)] string? search,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (await CheckTransferAccessAsync(warehouseId, ct) is { } denied)
            return denied;
        var candidates = receipts.ProductionTargets(warehouseId);
        if (int.TryParse(search?.Trim(), out var number))
            candidates = candidates.Where(receipt => receipt.Number == number);
        else
            candidates = candidates.WhereMatchesSearch(receipt => receipt.Name ?? "", search);
        var options = candidates.OrderByDescending(receipt => receipt.CreatedAt)
            .ThenBy(receipt => receipt.Id)
            .Select(receipt => new PrintReceiptOptionDto(receipt.Id, receipt.Number, receipt.Name, receipt.CreatedAt));
        return Ok(await options.ToPaginatedAsync(page, pageSize, ct));
    }

    /// <summary>Assign a waiting release to an eligible receipt in the same warehouse.</summary>
    /// <remarks>Returns 409 if the receipt is closed or the release has already been sent to another active receipt.</remarks>
    [HttpPost("releases/{id:guid}/transfer")]
    [LocksEntity<PrintAssemblyRelease>]
    [ProducesResponseType<PrintAssemblyReleaseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Transfer(Guid warehouseId, Guid id, TransferPrintReleaseRequest request,
        CancellationToken ct)
    {
        if (await CheckTransferAccessAsync(warehouseId, ct) is { } denied)
            return denied;

        var release = await db.PrintAssemblyReleases.SingleOrDefaultAsync(
            release => release.Id == id && release.WarehouseId == warehouseId, ct);
        if (release is null)
            return NotFound(ErrorCode.PrintAssemblyReleaseNotFound, "Print release not found.");
        var error = await output.TransferAsync(release, request.ReceiptId, ct);
        return error is null ? Ok(await GetSnapshotAsync(id, ct)) : Problem(error);
    }

    private async Task<IActionResult?> CheckTransferAccessAsync(Guid warehouseId, CancellationToken ct) =>
        AccessError(await ReleaseRule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct))
        ?? AccessError(await receipts.CheckProcessAccessAsync(User, warehouseId, ct));

    private async Task<PrintAssemblyReleaseDto> GetSnapshotAsync(Guid id, CancellationToken ct) =>
        await (await output.QueryReleasesAsync(User, db.PrintAssemblyReleases.Where(release => release.Id == id), ct))
            .SingleAsync(ct);
}
