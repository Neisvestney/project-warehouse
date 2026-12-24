using System.ComponentModel.DataAnnotations;
using AutoMapper;
using ValidationException = ProjectWarehouse.Server.Infrastructure.ValidationException;
using AutoMapper.QueryableExtensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Files;
using ProjectWarehouse.Server.Models.Receipts;
using ProjectWarehouse.Server.Models.Tags;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Controllers;

[Route("api/receipts")]
public class ReceiptsController(
    ApplicationDbContext db,
    IMapper mapper,
    IInventoryService inventory,
    EntityAccessRegistry access,
    IChangeLogService<ReceiptDto> changeLog,
    IDocumentStageActorService stageActors,
    IDataFileBindingService fileBinding,
    IReceiptService receipts,
    IDocumentBatchService batch,
    IEntityLockService locks) : AppControllerBase
{
    private EntityAccessRule<Receipt> Rule => access.For<Receipt>();

    // ── Helpers ───────────────────────────────────────────────────────────────

    private IQueryable<Receipt> BaseQuery(bool includeItems = false) =>
        receipts.WithDetails(db.Receipts, includeItems);

    // ── GET/POST tags ─────────────────────────────────────────────────────────

    /// <summary>List all receipt tags, optionally filtered by name.</summary>
    /// <remarks>
    /// Query params: <c>search</c> (optional, fuzzy). Not paginated — ordered by search relevance, then by name.
    /// Requires <c>receipts.view</c> or <c>receipts.view_assigned</c>. No error codes beyond 403
    /// <c>permissionDenied</c>.
    /// </remarks>
    [HttpGet("tags")]
    [Authorize]
    [ProducesResponseType<IReadOnlyList<ReceiptTagDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTags([FromQuery] string? search = null, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var tags = await db.ReceiptTags
            .WhereMatchesSearch(t => t.SearchString, search, fuzzy: true)
            .OrderBySearchRelevance(t => t.SearchString, search, t => t.Name)
            .Select(t => new ReceiptTagDto { Id = t.Id, Name = t.Name })
            .ToListAsync(ct);

        return Ok(tags);
    }

    /// <summary>Create a new receipt tag.</summary>
    /// <remarks>
    /// Requires <c>receipts.edit</c> or <c>receipts.edit_assigned</c>. Body: <c>CreateReceiptTagRequest</c> —
    /// name (trimmed before saving). Errors: 422 <c>validationError</c> (field <c>name</c>) when the trimmed
    /// name is empty; 422 <c>tagNameDuplicate</c> (field <c>name</c>) when another receipt tag already has this
    /// name; 403 <c>permissionDenied</c>.
    /// </remarks>
    [HttpPost("tags")]
    [Authorize]
    [ProducesResponseType<ReceiptTagDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateTag([FromBody] CreateReceiptTagRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var name = request.Name.Trim();
        if (name.Length == 0)
            return UnprocessableEntity("name", ErrorCode.ValidationError, "Tag name cannot be blank.");

        var duplicate = await db.ReceiptTags.AnyAsync(t => t.Name == name, ct);
        if (duplicate)
            return UnprocessableEntity("name", ErrorCode.TagNameDuplicate, $"A tag named '{name}' already exists.");

        var tag = new ReceiptTag { Id = Guid.NewGuid(), Name = name };
        db.ReceiptTags.Add(tag);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (UniqueViolations.IsTagName(e))
        {
            return UnprocessableEntity("name", ErrorCode.TagNameDuplicate, $"A tag named '{name}' already exists.");
        }

        var dto = new ReceiptTagDto { Id = tag.Id, Name = tag.Name };
        return Created($"/api/receipts/tags/{tag.Id}", dto);
    }

    // ── GET list ──────────────────────────────────────────────────────────────

    /// <summary>List receipts with pagination, filtering, and search.</summary>
    /// <remarks>
    /// Query params: <c>page</c> (default 1), <c>pageSize</c> (default 20, max 200), <c>searchString</c>,
    /// <c>warehouseId</c>, <c>status</c>, <c>reason</c>, <c>catalogItemIds</c>, <c>tagIds</c>, <c>excludedTagIds</c>,
    /// <c>sortBy</c>
    /// (default <c>Number</c>), <c>sortOrder</c> (default <c>Desc</c>).
    /// In <c>meta</c> the status counts ignore the <c>status</c> filter; every other filter applies.
    /// <c>catalogItemIds</c> keeps receipts with a line of any of those catalog items; <c>tagIds</c> keeps receipts
    /// carrying any of the tags, <c>excludedTagIds</c> drops those carrying any of them. <c>searchString</c> is the extended search — it also matches the catalog items of
    /// the lines, see <see cref="Receipt.MatchesExtendedSearch"/>.
    /// Requires <c>receipts.view</c> or <c>receipts.view_assigned</c>; <c>receipts.process_assigned</c> alone
    /// also opens the list but narrows it to receipts in <c>Processing</c> status. Without any of them, 403
    /// <c>permissionDenied</c>; 401 <c>tokenInvalid</c> when an <c>_assigned</c> permission is used but the
    /// token carries no resolvable user.
    /// </remarks>
    [HttpGet]
    [Authorize]
    [ProducesResponseType<PaginatedWithMeta<ReceiptSummaryDto, StatusListMetaDto<ReceiptStatus>>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        [FromQuery] string? searchString = null,
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] ReceiptStatus? status = null,
        [FromQuery] ReceiptReason? reason = null,
        [FromQuery] IReadOnlyList<Guid>? catalogItemIds = null,
        [FromQuery] IReadOnlyList<Guid>? tagIds = null,
        [FromQuery] IReadOnlyList<Guid>? excludedTagIds = null,
        [FromQuery] ReceiptSortBy sortBy = ReceiptSortBy.Number,
        [FromQuery] SortOrder sortOrder = SortOrder.Desc,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var accessible = await Rule.QueryAsync(User, AccessLevel.View, ct);

        var facetQuery = accessible
            .Where(r => warehouseId == null || r.WarehouseId == warehouseId)
            .Where(r => reason == null || r.Reason == reason)
            .Where(r => catalogItemIds == null || catalogItemIds.Count == 0 ||
                        r.Items.Any(i => catalogItemIds.Contains(i.CatalogItemId)))
            .Where(r => tagIds == null || tagIds.Count == 0 || r.Tags.Any(t => tagIds.Contains(t.Id)))
            .Where(r => excludedTagIds == null || excludedTagIds.Count == 0 ||
                        !r.Tags.Any(t => excludedTagIds.Contains(t.Id)))
            .WhereMatchesExtendedSearch((r, pattern) => r.MatchesExtendedSearch(pattern), searchString);

        var baseQuery = facetQuery
            .Include(r => r.Warehouse)
            .Include(r => r.Items)
            .Include(r => r.Tags)
            .Where(r => status == null || r.Status == status);

        var query = sortBy switch
        {
            ReceiptSortBy.Status              => baseQuery.Sort(r => r.Status, sortOrder).ThenBy(r => r.Id),
            ReceiptSortBy.CreatedAt           => baseQuery.Sort(r => r.CreatedAt, sortOrder).ThenBy(r => r.Id),
            ReceiptSortBy.WarehouseName       => baseQuery.Sort(r => r.Warehouse.Name, sortOrder).ThenBy(r => r.Id),
            ReceiptSortBy.Name                => baseQuery.Sort(r => r.Name, sortOrder).ThenBy(r => r.Id),
            ReceiptSortBy.PlannedDeliveryDate => baseQuery.Sort(r => r.PlannedDeliveryDate, sortOrder).ThenBy(r => r.Id),
            _                                 => baseQuery.Sort(r => r.Number, sortOrder).ThenBy(r => r.Id),
        };

        var paginated = await query
            .ProjectTo<ReceiptSummaryDto>(mapper.ConfigurationProvider)
            .ToPaginatedAsync(page, pageSize, ct);

        var meta = new StatusListMetaDto<ReceiptStatus>
        {
            StatusCounts = await facetQuery.CountByStatusAsync(r => r.Status, ct),
        };

        return Ok(paginated.WithMeta(meta));
    }

    // ── GET single ────────────────────────────────────────────────────────────

    /// <summary>Get full receipt details including items and placements.</summary>
    /// <remarks>
    /// Errors: 404 <c>receiptNotFound</c>; 403 <c>receiptNotAssignedToWarehouse</c> when only an
    /// <c>_assigned</c> permission is held and the receipt belongs to another warehouse; 403
    /// <c>permissionDenied</c> without a view permission, or when <c>receipts.process_assigned</c> is the only
    /// grant and the receipt is not in <c>Processing</c>; 401 <c>tokenInvalid</c> for an unresolvable user.
    /// </remarks>
    [HttpGet("{id:guid}")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } prelude)
            return prelude;

        var receipt = await BaseQuery(includeItems: true)
            .FirstOrDefaultAsync(r => r.Id == id, ct);

        if (receipt is null)
            return NotFound(ErrorCode.ReceiptNotFound, "Receipt not found.");

        if (AccessError(await Rule.CheckAsync(User, AccessLevel.View, receipt, ct)) is { } denied)
            return denied;

        var nodeById = await LoadWarehouseNodesAsync(receipt.WarehouseId, ct);
        var dto = mapper.Map<ReceiptDto>(receipt, opts => opts.Items["nodeById"] = nodeById);
        dto.StageActors = await stageActors.GetAsync(AppEntityType.Receipt, id,
            [
                new(nameof(dto.CreatedAt), dto.CreatedAt),
                new(nameof(dto.StartedAt), dto.StartedAt, ReceiptActions.ProcessingStarted),
                new(nameof(dto.FinishedAt), dto.FinishedAt, ReceiptActions.Finished),
                new(nameof(dto.CanceledAt), dto.CanceledAt, ReceiptActions.Canceled),
            ], ct);
        return Ok(dto);
    }

    // ── POST create ───────────────────────────────────────────────────────────

    /// <summary>Create a new receipt in Draft or start it immediately in Processing.</summary>
    /// <remarks>
    /// Body: <c>CreateReceiptRequest</c> — warehouseId (required), name, reason, notes, plannedDeliveryDate.
    /// Set <c>startProcessing</c> to true to create the receipt in Processing and record its start time.
    /// Errors: 422 <c>warehouseNotFound</c> for an unknown warehouse; 403 <c>permissionDenied</c> without
    /// <c>receipts.edit</c>/<c>receipts.edit_assigned</c>, or 403 <c>receiptNotAssignedToWarehouse</c> when
    /// only <c>receipts.edit_assigned</c> is held and the target warehouse is not assigned.
    /// </remarks>
    [HttpPost]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateReceiptRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var warehouse = await db.Warehouses.FindAsync([request.WarehouseId], ct);
        if (warehouse is null)
            return UnprocessableEntity("warehouseId", ErrorCode.WarehouseNotFound, "Warehouse not found.");

        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, request.WarehouseId, ct)) is { } denied)
            return denied;

        var now = DateTime.UtcNow;
        var startProcessing = request.StartProcessing == true;
        var receipt = new Receipt
        {
            Id                   = Guid.NewGuid(),
            Name                 = request.Name,
            Reason               = request.Reason,
            Notes                = request.Notes,
            PlannedDeliveryDate  = request.PlannedDeliveryDate,
            WarehouseId          = request.WarehouseId,
            CreatedById          = GetCurrentUserId(),
            CreatedAt            = now,
            Status               = startProcessing ? ReceiptStatus.Processing : ReceiptStatus.Draft,
            IsUnplanned          = startProcessing,
            StartedAt            = startProcessing ? now : null,
        };

        db.Receipts.Add(receipt);
        await db.SaveChangesAsync(ct);

        await db.Entry(receipt).Reference(r => r.Warehouse).LoadAsync(ct);

        var dto = mapper.Map<ReceiptDto>(receipt);
        await changeLog.CompareAndSaveToChangelog(null, dto);

        return CreatedAtAction(nameof(GetById), new { id = receipt.Id }, dto);
    }

    // ── PATCH update ──────────────────────────────────────────────────────────

    /// <summary>Update receipt name, reason, notes. Only allowed in Draft status.</summary>
    /// <remarks>
    /// Errors: 404 <c>receiptNotFound</c>; 422 <c>receiptInvalidStatusTransition</c> outside Draft status;
    /// 403 <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPatch("{id:guid}")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateReceiptRequest request,
        CancellationToken ct = default)
    {
        var (receipt, error) = await LoadReceiptWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        if (receipt!.Status != ReceiptStatus.Draft)
            return UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                "Receipt can only be updated in Draft status.");

        var nodeById = await LoadWarehouseNodesAsync(receipt.WarehouseId, ct);
        var before = mapper.Map<ReceiptDto>(receipt, opts => opts.Items["nodeById"] = nodeById);

        receipt.Name                = request.Name;
        receipt.Reason              = request.Reason;
        receipt.Notes               = request.Notes;
        receipt.PlannedDeliveryDate = request.PlannedDeliveryDate;

        await db.SaveChangesAsync(ct);

        var after = mapper.Map<ReceiptDto>(receipt, opts => opts.Items["nodeById"] = nodeById);
        await changeLog.CompareAndSaveToChangelog(before, after);

        return Ok(after);
    }

    // ── PATCH tags ───────────────────────────────────────────────────────────

    /// <summary>Replace the receipt's tags. Allowed in any status.</summary>
    /// <remarks>
    /// Body: <c>UpdateTagsRequest</c> — the full tag id set; unknown ids are ignored. Errors: 404
    /// <c>receiptNotFound</c>; 403 <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPatch("{id:guid}/tags")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateTags(Guid id, [FromBody] UpdateTagsRequest request,
        CancellationToken ct = default)
    {
        var (receipt, error) = await LoadReceiptWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var nodeById = await LoadWarehouseNodesAsync(receipt!.WarehouseId, ct);
        var before = mapper.Map<ReceiptDto>(receipt, opts => opts.Items["nodeById"] = nodeById);

        var newTags = await db.ReceiptTags.Where(t => request.Tags.Contains(t.Id)).ToListAsync(ct);
        receipt.Tags.Clear();
        foreach (var tag in newTags)
            receipt.Tags.Add(tag);

        await db.SaveChangesAsync(ct);

        var after = mapper.Map<ReceiptDto>(receipt, opts => opts.Items["nodeById"] = nodeById);
        await changeLog.CompareAndSaveToChangelog(before, after);

        return Ok(after);
    }

    // ── PATCH attachments ────────────────────────────────────────────────────

    /// <summary>Update the receipt's attachments. Allowed in any status.</summary>
    /// <remarks>
    /// Errors: 404 <c>receiptNotFound</c>; 422 <c>dataFileNotFound</c> (field <c>attachments</c>) for an
    /// unknown attachment id; 403 <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c> (edit
    /// access); 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPatch("{id:guid}/attachments")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateAttachments(Guid id, [FromBody] UpdateAttachmentsRequest request,
        CancellationToken ct = default)
    {
        var (receipt, error) = await LoadReceiptWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var nodeById = await LoadWarehouseNodesAsync(receipt!.WarehouseId, ct);
        var before = mapper.Map<ReceiptDto>(receipt, opts => opts.Items["nodeById"] = nodeById);

        var problem = await fileBinding.BindListAsync(request.Attachments, receipt.Images,
            db.ReceiptImages, setOwner: img => img.ReceiptId = receipt.Id, field: "attachments", ct);
        if (problem is not null) return Problem(problem);

        await db.SaveChangesAsync(ct);

        var after = mapper.Map<ReceiptDto>(receipt, opts => opts.Items["nodeById"] = nodeById);
        await changeLog.CompareAndSaveToChangelog(before, after);

        return Ok(after);
    }

    // ── DELETE ────────────────────────────────────────────────────────────────

    /// <summary>Delete a receipt. Only allowed in Draft status.</summary>
    /// <remarks>
    /// Requires the full <c>receipts.edit</c> permission — <c>receipts.edit_assigned</c> does not delete.
    /// Errors: 404 <c>receiptNotFound</c>; 422 <c>receiptInvalidStatusTransition</c> outside Draft status;
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>(ForDelete = true)]
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = Permissions.Receipts.Edit)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        var receipt = await db.Receipts.FindAsync([id], ct);
        if (receipt is null)
            return NotFound(ErrorCode.ReceiptNotFound, "Receipt not found.");

        if (receipt.Status != ReceiptStatus.Draft)
            return UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                "Only Draft receipts can be deleted.");

        await db.Entry(receipt).Reference(r => r.Warehouse).LoadAsync(ct);
        var dto = mapper.Map<ReceiptDto>(receipt);

        db.Receipts.Remove(receipt);
        await db.SaveChangesAsync(ct);

        await changeLog.CompareAndSaveToChangelog(dto, null);

        return NoContent();
    }

    // ── PUT items sync ────────────────────────────────────────────────────────

    // ── POST items / quick-add ────────────────────────────────────────────────

    /// <summary>
    /// Add a single catalog item to the receipt with plannedCount=0 during Processing.
    /// Used when a new item is discovered while physically receiving goods.
    /// </summary>
    /// <remarks>
    /// Processing status only. Requires <c>receipts.edit</c> (any warehouse) or
    /// <c>receipts.process_assigned</c> (assigned warehouses only). Errors:
    /// <list type="bullet">
    ///   <item>404 <c>receiptNotFound</c></item>
    ///   <item>422 <c>receiptInvalidStatusTransition</c> — receipt is not in Processing</item>
    ///   <item>422 <c>catalogItemNotFound</c> — unknown catalog item</item>
    ///   <item>422 <c>catalogItemIsImmutable</c> — the catalog item is archived</item>
    ///   <item>422 <c>validationError</c> — the item is a ProductGroup, Variation or Bundle, or it is already
    ///     in the receipt</item>
    ///   <item>403 <c>permissionDenied</c> (neither permission), 403 <c>receiptNotAssignedToWarehouse</c>
    ///     (operator, other warehouse), 401 <c>tokenInvalid</c></item>
    ///   <item>409 <c>entityLocked</c> — another request is changing the receipt; nothing was written</item>
    /// </list>
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPost("{id:guid}/items/quick-add")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> QuickAddItem(Guid id,
        [FromBody] QuickAddReceiptItemRequest request, CancellationToken ct = default)
    {
        var (receipt, error) = await LoadReceiptWithProcessAccessAsync(id, ct);
        if (error is not null) return error;

        if (receipt!.Status != ReceiptStatus.Processing)
            return UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                "Items can only be quick-added during Processing status.");

        var catalogItem = await db.CatalogItems.FindAsync([request.CatalogItemId], ct);
        if (catalogItem is null)
            return UnprocessableEntity("catalogItemId", ErrorCode.CatalogItemNotFound,
                "Catalog item not found.");

        if (catalogItem.IsArchived)
            return UnprocessableEntity("catalogItemId", ErrorCode.CatalogItemIsImmutable,
                "Archived catalog items cannot be added to a receipt.");

        if (catalogItem.Type is CatalogItemType.ProductGroup
                             or CatalogItemType.Variation
                             or CatalogItemType.Bundle)
            return UnprocessableEntity("catalogItemId", ErrorCode.ValidationError,
                $"Catalog item type '{catalogItem.Type}' cannot be added to a receipt.");

        if (receipt.Items.Any(i => i.CatalogItemId == request.CatalogItemId && !i.IsProductionOutput))
            return UnprocessableEntity("catalogItemId", ErrorCode.ValidationError,
                "This catalog item is already in the receipt.");

        var before = mapper.Map<ReceiptDto>(receipt);

        db.ReceiptItems.Add(new ReceiptItem
        {
            Id            = Guid.NewGuid(),
            ReceiptId     = receipt.Id,
            CatalogItemId = request.CatalogItemId,
            Order         = receipt.Items.Count == 0 ? 0 : receipt.Items.Max(i => i.Order) + 1,
            PlannedCount  = 0,
        });
        await db.SaveChangesAsync(ct);

        var nodeById = await LoadWarehouseNodesAsync(receipt.WarehouseId, ct);
        var updatedReceipt = await BaseQuery(includeItems: true).FirstAsync(r => r.Id == id, ct);
        var after = mapper.Map<ReceiptDto>(updatedReceipt, opts => opts.Items["nodeById"] = nodeById);
        await changeLog.CompareAndSaveToChangelog(before, after, ReceiptActions.ItemQuickAdded);

        return Ok(after);
    }

    // ── PUT items sync ────────────────────────────────────────────────────────

    /// <summary>Replace the full list of expected items. Allowed in Draft and Planned statuses.</summary>
    /// <remarks>
    /// Errors: 404 <c>receiptNotFound</c>; 422 <c>receiptInvalidStatusTransition</c> outside Draft or Planned;
    /// 422 <c>validationError</c> for a <c>catalogItemId</c> repeated in the request; 422
    /// <c>catalogItemNotFound</c> for an unknown catalog item; 403 <c>permissionDenied</c> /
    /// <c>receiptNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPut("{id:guid}/items")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SyncItems(Guid id, [FromBody] IReadOnlyList<ReceiptItemRequest> items,
        CancellationToken ct = default)
    {
        var (receipt, error) = await LoadReceiptWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        if (receipt!.Status is not (ReceiptStatus.Draft or ReceiptStatus.Planned))
            return UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                "Items can only be modified in Draft or Planned status.");

        // #9: reject duplicate CatalogItemIds in the request
        var duplicates = items
            .GroupBy(x => x.CatalogItemId)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (duplicates.Count > 0)
            return UnprocessableEntity("root", ErrorCode.ValidationError,
                $"Duplicate catalog item(s) in request: {string.Join(", ", duplicates)}.");

        var before = mapper.Map<ReceiptDto>(receipt);

        var incomingIds = items.Select(x => x.CatalogItemId).ToHashSet();

        // Remove items no longer in the list
        var toRemove = receipt.Items.Where(i => !incomingIds.Contains(i.CatalogItemId)).ToList();
        foreach (var item in toRemove)
            db.ReceiptItems.Remove(item);

        // Update existing / add new
        for (var order = 0; order < items.Count; order++)
        {
            var req = items[order];
            var existing = receipt.Items.FirstOrDefault(i => i.CatalogItemId == req.CatalogItemId);
            if (existing is not null)
            {
                existing.Order        = order;
                existing.PlannedCount = req.PlannedCount;
                existing.Notes        = req.Notes;
            }
            else
            {
                var catalogItem = await db.CatalogItems.FindAsync([req.CatalogItemId], ct);
                if (catalogItem is null)
                    return UnprocessableEntity("root", ErrorCode.CatalogItemNotFound,
                        $"Catalog item '{req.CatalogItemId}' not found.");

                db.ReceiptItems.Add(new ReceiptItem
                {
                    Id            = Guid.NewGuid(),
                    ReceiptId     = receipt.Id,
                    CatalogItemId = req.CatalogItemId,
                    CatalogItem   = catalogItem,
                    Order         = order,
                    PlannedCount  = req.PlannedCount,
                    Notes         = req.Notes,
                });
            }
        }

        await db.SaveChangesAsync(ct);

        var after = mapper.Map<ReceiptDto>(receipt);
        await changeLog.CompareAndSaveToChangelog(before, after, ReceiptActions.ItemsSynced); // #10

        return Ok(after);
    }

    // ── PATCH received count ──────────────────────────────────────────────────

    /// <summary>Update the actually received count for a specific item. Only in Processing status.</summary>
    /// <remarks>
    /// Requires <c>receipts.edit</c> or <c>receipts.process_assigned</c>. Errors: 404
    /// <c>receiptNotFound</c>; 404 <c>receiptItemNotFound</c> when the item does not belong to this receipt;
    /// 422 <c>receiptInvalidStatusTransition</c> outside Processing; 403 <c>permissionDenied</c> /
    /// <c>receiptNotAssignedToWarehouse</c>; 401 <c>tokenInvalid</c>;
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPatch("{id:guid}/items/{itemId:guid}/received-count")]
    [Authorize]
    [ProducesResponseType<ReceiptItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateReceivedCount(Guid id, Guid itemId,
        [FromBody] UpdateReceivedCountRequest request, CancellationToken ct = default)
    {
        var (receipt, processError) = await LoadReceiptWithProcessAccessAsync(id, ct);
        if (processError is not null) return processError;

        if (receipt!.Status != ReceiptStatus.Processing)
            return UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                "Received count can only be updated in Processing status.");

        var item = await db.ReceiptItems
            .Include(i => i.CatalogItem).ThenInclude(c => c.Group)
            .Include(i => i.Placements).ThenInclude(p => p.StoragePlaceNode).ThenInclude(n => n.RootStoragePlace)
            .Include(i => i.Placements).ThenInclude(p => p.UnitInventoryItem)
            .FirstOrDefaultAsync(i => i.Id == itemId && i.ReceiptId == id, ct);

        if (item is null)
            return NotFound(ErrorCode.ReceiptItemNotFound, "Receipt item not found.");

        if (item.IsProductionOutput)
            return UnprocessableEntity("receivedCount", ErrorCode.ReceiptProductionOutputLocked,
                "Production quantities are confirmed in the print planning module.");

        var nodeById = await LoadWarehouseNodesAsync(receipt!.WarehouseId, ct);
        var itemBefore = mapper.Map<ReceiptItemDto>(item, opts => opts.Items["nodeById"] = nodeById);

        item.ReceivedCount = request.ReceivedCount;
        await db.SaveChangesAsync(ct);

        var itemAfter = mapper.Map<ReceiptItemDto>(item, opts => opts.Items["nodeById"] = nodeById);
        await changeLog.CompareAndSaveToChangelog(
            BuildItemChangelogSnapshot(receipt!, itemBefore),
            BuildItemChangelogSnapshot(receipt!, itemAfter),
            ReceiptActions.ReceivedCountUpdated);

        return Ok(itemAfter);
    }

    // ── POST placement / standard ─────────────────────────────────────────────

    /// <summary>Place Standard (count-based) items at a storage node. Only in Processing status.</summary>
    /// <remarks>
    /// Requires <c>receipts.edit</c> or <c>receipts.process_assigned</c>. The stock increase and the
    /// placement row are written in one transaction. Errors: 404 <c>receiptNotFound</c>; 404
    /// <c>receiptItemNotFound</c>; 422 <c>receiptInvalidStatusTransition</c> outside Processing; 422
    /// <c>storagePlaceNodeNotFound</c> for an unknown <c>storagePlaceNodeId</c>; 403
    /// <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c>; 401 <c>tokenInvalid</c>;
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPost("{id:guid}/items/{itemId:guid}/placements/standard")]
    [Authorize]
    [ProducesResponseType<ReceiptItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AddStandardPlacement(Guid id, Guid itemId,
        [FromBody] CreateStandardPlacementRequest request, CancellationToken ct = default)
    {
        var (receipt, item, error) = await LoadReceiptItemForPlacementAsync(id, itemId, ct);
        if (error is not null) return error;

        var nodeExists = await db.StoragePlacesNodes.AnyAsync(n => n.Id == request.StoragePlaceNodeId &&
            (!item!.IsProductionOutput || n.RootStoragePlace.WarehouseId == receipt!.WarehouseId), ct);
        if (!nodeExists)
            return UnprocessableEntity("storagePlaceNodeId", ErrorCode.StoragePlaceNodeNotFound,
                "Storage place node not found.");

        if (!ReceiptService.CanPlaceProduction(item!, request.Count))
            return UnprocessableEntity("count", ErrorCode.ReceiptItemsOverplaced,
                "The placement exceeds the remaining production quantity.");

        var catalogItemId = item!.CatalogItemId;
        var warehouseId = receipt!.WarehouseId;

        var action = InventoryActionFor(item.IsProductionOutput ? ReceiptReason.NewGoods : receipt.Reason);

        var nodeById = await LoadWarehouseNodesAsync(warehouseId, ct);
        var itemBefore = mapper.Map<ReceiptItemDto>(item, opts => opts.Items["nodeById"] = nodeById);

        await db.Database.ExecuteInTransactionAsync("receipts.placement.standard", async () =>
        {
            await inventory.AddStandardItemsToNodeAsync(
                request.StoragePlaceNodeId,
                catalogItemId,
                request.Count,
                action: action,
                context: new StockMovementContext(id),
                ct: ct);

            db.ReceiptItemPlacements.Add(new ReceiptItemPlacement
            {
                Id                 = Guid.NewGuid(),
                ReceiptItemId      = itemId,
                StoragePlaceNodeId = request.StoragePlaceNodeId,
                Count              = request.Count,
            });
            await db.SaveChangesAsync(ct);
        }, ct);

        var itemAfter = await LoadItemDtoAsync(itemId, warehouseId, ct, nodeById);
        await changeLog.CompareAndSaveToChangelog(
            BuildItemChangelogSnapshot(receipt!, itemBefore),
            BuildItemChangelogSnapshot(receipt!, itemAfter),
            ReceiptActions.PlacementAdded);

        return Ok(itemAfter);
    }

    // ── POST placement / standard / batch ────────────────────────────────────

    /// <summary>Place multiple Standard items at the same storage node in one transaction. Only in Processing status.</summary>
    /// <remarks>
    /// Requires <c>receipts.edit</c> or <c>receipts.process_assigned</c>. Errors:
    /// <list type="bullet">
    ///   <item>404 <c>receiptNotFound</c>; 404 <c>receiptItemNotFound</c> for an id not in this receipt</item>
    ///   <item>422 <c>receiptInvalidStatusTransition</c> — receipt is not in Processing</item>
    ///   <item>422 <c>storagePlaceNodeNotFound</c> — unknown node, either from the up-front check or from the
    ///     inventory service inside the transaction</item>
    ///   <item>422 <c>validationError</c> — an <c>itemId</c> repeated in the request, or an item whose catalog
    ///     type is not Standard</item>
    ///   <item>403 <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c>; 401 <c>tokenInvalid</c></item>
    ///   <item>409 <c>entityLocked</c> — another request is changing the receipt; nothing was written</item>
    /// </list>
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPost("{id:guid}/placements/standard/batch")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AddStandardPlacementBatch(Guid id,
        [FromBody] BatchStandardPlacementRequest request, CancellationToken ct = default)
    {
        var (receipt, error) = await LoadReceiptWithProcessAccessAsync(id, ct);
        if (error is not null) return error;

        if (receipt!.Status != ReceiptStatus.Processing)
            return UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                "Placements can only be added during Processing status.");

        var hasProductionItems = receipt.Items.Any(item =>
            item.IsProductionOutput && request.Items.Any(requested => requested.ItemId == item.Id));
        var nodeExists = await db.StoragePlacesNodes.AnyAsync(n => n.Id == request.StoragePlaceNodeId &&
            (!hasProductionItems || n.RootStoragePlace.WarehouseId == receipt.WarehouseId), ct);
        if (!nodeExists)
            return UnprocessableEntity("storagePlaceNodeId", ErrorCode.StoragePlaceNodeNotFound,
                "Storage place node not found.");

        var duplicateIds = request.Items
            .GroupBy(x => x.ItemId)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (duplicateIds.Count > 0)
            return UnprocessableEntity("items", ErrorCode.ValidationError,
                $"Duplicate item id(s) in request: {string.Join(", ", duplicateIds)}.");

        var requestItemIds = request.Items.Select(i => i.ItemId).ToHashSet();
        var receiptItemsById = receipt.Items
            .Where(i => requestItemIds.Contains(i.Id))
            .ToDictionary(i => i.Id);
        
        foreach (var req in request.Items)
        {
            if (!receiptItemsById.TryGetValue(req.ItemId, out var item))
                return NotFound(ErrorCode.ReceiptItemNotFound, $"Receipt item '{req.ItemId}' not found.");

            if (item.CatalogItem.Type != CatalogItemType.Standard)
                return UnprocessableEntity("items", ErrorCode.ValidationError,
                    $"Item '{item.CatalogItem.Name}' is not Standard type and cannot be batch-placed.");
            if (!ReceiptService.CanPlaceProduction(item, req.Count))
                return UnprocessableEntity("items", ErrorCode.ReceiptItemsOverplaced,
                    "A placement exceeds the remaining production quantity.");
        }

        var warehouseId = receipt.WarehouseId;
        var nodeById = await LoadWarehouseNodesAsync(warehouseId, ct);

        var before = mapper.Map<ReceiptDto>(receipt, opts => opts.Items["nodeById"] = nodeById);

        try
        {
            await db.Database.ExecuteInTransactionAsync("receipts.placement.standard.batch", async () =>
            {
                foreach (var req in request.Items)
                {
                    var item = receiptItemsById[req.ItemId];

                    await inventory.AddStandardItemsToNodeAsync(
                        request.StoragePlaceNodeId,
                        item.CatalogItemId,
                        req.Count,
                        action: InventoryActionFor(item.IsProductionOutput ? ReceiptReason.NewGoods : receipt.Reason),
                        context: new StockMovementContext(id),
                        ct: ct);

                    db.ReceiptItemPlacements.Add(new ReceiptItemPlacement
                    {
                        Id                 = Guid.NewGuid(),
                        ReceiptItemId      = req.ItemId,
                        StoragePlaceNodeId = request.StoragePlaceNodeId,
                        Count              = req.Count,
                    });
                }

                await db.SaveChangesAsync(ct);
            }, ct);
        }
        catch (StoragePlaceNodeNotFoundException)
        {
            return UnprocessableEntity("storagePlaceNodeId", ErrorCode.StoragePlaceNodeNotFound,
                "Storage place node not found.");
        }

        var updatedReceipt = await BaseQuery(includeItems: true).FirstAsync(r => r.Id == id, ct);
        var after = mapper.Map<ReceiptDto>(updatedReceipt, opts => opts.Items["nodeById"] = nodeById);
        await changeLog.CompareAndSaveToChangelog(before, after, ReceiptActions.BatchPlacementsAdded);

        return Ok(after);
    }

    // ── POST auto-accept ──────────────────────────────────────────────────────

    /// <summary>Accept every unfilled Standard item as planned and place it into the warehouse default node.</summary>
    /// <remarks>
    /// Requires <c>receipts.edit</c> or <c>receipts.process_assigned</c>. For each Standard item an unset
    /// <c>receivedCount</c> becomes <c>plannedCount</c>; the placement tops the item up to its received count,
    /// so already entered counts and existing placements are kept. Skipped: Unit items (they need an inventory
    /// number and are placed by hand), items already placed beyond their target (writing the planned count over
    /// them would only block <c>finish</c>), and quick-added items with nothing planned. Errors:
    /// <list type="bullet">
    ///   <item>404 <c>receiptNotFound</c></item>
    ///   <item>422 <c>receiptInvalidStatusTransition</c> — receipt is not in Processing</item>
    ///   <item>422 <c>warehouseDefaultNodeNotSet</c> — the warehouse has no default node, or it points outside
    ///     the warehouse</item>
    ///   <item>422 <c>receiptNothingToAutoAccept</c> — no Standard item needs a count or a placement</item>
    ///   <item>403 <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c>; 401 <c>tokenInvalid</c></item>
    ///   <item>409 <c>entityLocked</c> — another request is changing the receipt; nothing was written</item>
    /// </list>
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPost("{id:guid}/auto-accept")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AutoAccept(Guid id, CancellationToken ct = default)
    {
        var (receipt, error) = await LoadReceiptWithProcessAccessAsync(id, ct);
        if (error is not null) return error;

        if (receipt!.Status != ReceiptStatus.Processing)
            return UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                "Auto-accept is only available during Processing status.");

        var warehouseId = receipt.WarehouseId;
        var nodeById = await LoadWarehouseNodesAsync(warehouseId, ct);

        var defaultNodeId = receipt.Warehouse.DefaultStoragePlaceNodeId;
        if (defaultNodeId is null || !nodeById.ContainsKey(defaultNodeId.Value))
            return UnprocessableEntity("root", ErrorCode.WarehouseDefaultNodeNotSet,
                "No default storage place node is set for this warehouse.");

        var action = InventoryActionFor(receipt.Reason);
        var before = mapper.Map<ReceiptDto>(receipt, opts => opts.Items["nodeById"] = nodeById);
        var touchedCount = 0;

        try
        {
            await db.Database.ExecuteInTransactionAsync("receipts.auto-accept", async () =>
            {
                foreach (var item in receipt.Items)
                {
                    if (item.CatalogItem.Type != CatalogItemType.Standard) continue;

                    var placed = ReceiptService.TotalPlaced(item);
                    var target = item.ReceivedCount ?? item.PlannedCount;

                    // An over-placed item is left to be sorted out by hand: stamping the planned count over it
                    // would only leave the receipt unable to finish.
                    if (placed > target) continue;

                    var needsCount = item.ReceivedCount is null;
                    var countToPlace = target - placed;

                    // A quick-added item (planned 0) is nobody's expectation — accepting zero for it says nothing.
                    if (countToPlace == 0 && (!needsCount || target == 0)) continue;

                    if (needsCount) item.ReceivedCount = target;
                    touchedCount++;

                    if (countToPlace == 0) continue;

                    await inventory.AddStandardItemsToNodeAsync(
                        defaultNodeId.Value,
                        item.CatalogItemId,
                        countToPlace,
                        action: action,
                        context: new StockMovementContext(id),
                        ct: ct);

                    db.ReceiptItemPlacements.Add(new ReceiptItemPlacement
                    {
                        Id                 = Guid.NewGuid(),
                        ReceiptItemId      = item.Id,
                        StoragePlaceNodeId = defaultNodeId.Value,
                        Count              = countToPlace,
                    });
                }

                await db.SaveChangesAsync(ct);
            }, ct);
        }
        catch (StoragePlaceNodeNotFoundException)
        {
            return UnprocessableEntity("root", ErrorCode.WarehouseDefaultNodeNotSet,
                "Default storage place node not found.");
        }

        if (touchedCount == 0)
            return UnprocessableEntity("root", ErrorCode.ReceiptNothingToAutoAccept,
                "Nothing to auto-accept: every Standard item is already filled in and placed.");

        var updatedReceipt = await BaseQuery(includeItems: true).FirstAsync(r => r.Id == id, ct);
        var after = mapper.Map<ReceiptDto>(updatedReceipt, opts => opts.Items["nodeById"] = nodeById);
        await changeLog.CompareAndSaveToChangelog(before, after, ReceiptActions.AutoAccepted);

        return Ok(after);
    }

    // ── POST placement / unit ─────────────────────────────────────────────────

    /// <summary>Place a Unit (serialised) item at a storage node. Only in Processing status.</summary>
    /// <remarks>
    /// Requires <c>receipts.edit</c> or <c>receipts.process_assigned</c>. Errors: 404
    /// <c>receiptNotFound</c>; 404 <c>receiptItemNotFound</c>; 422
    /// <c>receiptInvalidStatusTransition</c> outside Processing; 422 <c>storagePlaceNodeNotFound</c>; 422
    /// <c>unitInventoryItemNumberDuplicate</c> on field <c>inventoryNumber</c> when the number is already used
    /// for this catalog item — raised by the soft check, and again by the unique index when two requests race;
    /// 403 <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c>; 401 <c>tokenInvalid</c>;
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPost("{id:guid}/items/{itemId:guid}/placements/unit")]
    [Authorize]
    [ProducesResponseType<ReceiptItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AddUnitPlacement(Guid id, Guid itemId,
        [FromBody] CreateUnitPlacementRequest request, CancellationToken ct = default)
    {
        var (receipt, item, error) = await LoadReceiptItemForPlacementAsync(id, itemId, ct);
        if (error is not null) return error;

        var nodeExists = await db.StoragePlacesNodes.AnyAsync(n => n.Id == request.StoragePlaceNodeId &&
            (!item!.IsProductionOutput || n.RootStoragePlace.WarehouseId == receipt!.WarehouseId), ct);
        if (!nodeExists)
            return UnprocessableEntity("storagePlaceNodeId", ErrorCode.StoragePlaceNodeNotFound,
                "Storage place node not found.");

        if (!ReceiptService.CanPlaceProduction(item!, 1))
            return UnprocessableEntity("root", ErrorCode.ReceiptItemsOverplaced,
                "The placement exceeds the remaining production quantity.");

        var catalogItemId = item!.CatalogItemId;
        var warehouseId = receipt!.WarehouseId;

        var action = InventoryActionFor(item.IsProductionOutput ? ReceiptReason.NewGoods : receipt.Reason);
        
        var nodeById = await LoadWarehouseNodesAsync(warehouseId, ct);
        var itemBefore = mapper.Map<ReceiptItemDto>(item, opts => opts.Items["nodeById"] = nodeById);

        try
        {
            await db.Database.ExecuteInTransactionAsync("receipts.placement.unit", async () =>
            {
                UnitInventoryItem unitItem;
                try
                {
                    // Soft uniqueness check is done inside PlaceUnitItemToNodeAsync (via CreateUnitItemAsync).
                    // DB unique constraint is the hard guard against races.
                    unitItem = await inventory.PlaceUnitItemToNodeAsync(
                        request.StoragePlaceNodeId,
                        catalogItemId,
                        request.UnitItem.InventoryNumber,
                        action: action,
                        context: new StockMovementContext(id),
                        ct: ct);
                }
                catch (DbUpdateException e) when (UniqueViolations.IsUnitInventoryNumber(e))
                {
                    // Race: the soft check passed but the unique index on the number fired
                    throw new ValidationException("inventoryNumber", ErrorCode.UnitInventoryItemNumberDuplicate,
                        "An item with this inventory number already exists for this catalog item.");
                }

                db.ReceiptItemPlacements.Add(new ReceiptItemPlacement
                {
                    Id                  = Guid.NewGuid(),
                    ReceiptItemId       = itemId,
                    StoragePlaceNodeId  = request.StoragePlaceNodeId,
                    Count               = 0,
                    UnitInventoryItemId = unitItem.Id,
                });
                await db.SaveChangesAsync(ct);
            }, ct);
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }

        var itemAfter = await LoadItemDtoAsync(itemId, warehouseId, ct, nodeById);
        await changeLog.CompareAndSaveToChangelog(
            BuildItemChangelogSnapshot(receipt!, itemBefore),
            BuildItemChangelogSnapshot(receipt!, itemAfter),
            ReceiptActions.PlacementAdded);

        return Ok(itemAfter);
    }

    // ── DELETE placement ──────────────────────────────────────────────────────

    /// <summary>Remove a placement, reversing the inventory change. Only in Processing status.</summary>
    /// <remarks>
    /// Requires <c>receipts.edit</c> or <c>receipts.process_assigned</c>. Errors:
    /// <list type="bullet">
    ///   <item>404 <c>receiptNotFound</c>; 404 <c>receiptItemPlacementNotFound</c> when the placement does not
    ///     belong to this item</item>
    ///   <item>422 <c>receiptInvalidStatusTransition</c> — receipt is not in Processing</item>
    ///   <item>422 <c>inventoryItemMovedToAnotherNodeAfterPlacementCreated</c> — the unit item was moved out of
    ///     the placement's node since it was created</item>
    ///   <item>422 <c>unitInventoryItemNotFound</c> — the unit item is already gone</item>
    ///   <item>422 <c>insufficientInventory</c> — the standard stock to reverse is no longer in the node;
    ///     <c>args: { itemName, requested, available, missing, path }</c></item>
    ///   <item>409 <c>inventoryWriteConflict</c> — concurrent stock writes outlasted the retry budget;
    ///     nothing was written and the request can be repeated</item>
    ///   <item>403 <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c>; 401 <c>tokenInvalid</c></item>
    ///   <item>409 <c>entityLocked</c> — another request is changing the receipt; nothing was written</item>
    /// </list>
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpDelete("{id:guid}/items/{itemId:guid}/placements/{placementId:guid}")]
    [Authorize]
    [ProducesResponseType<ReceiptItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeletePlacement(Guid id, Guid itemId, Guid placementId,
        CancellationToken ct = default)
    {
        var (receipt, processError) = await LoadReceiptWithProcessAccessAsync(id, ct);
        if (processError is not null) return processError;

        if (receipt!.Status != ReceiptStatus.Processing)
            return UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                "Placements can only be removed during Processing status.");

        var placement = await db.ReceiptItemPlacements
            .FirstOrDefaultAsync(p => p.Id == placementId && p.ReceiptItemId == itemId, ct);

        if (placement is null)
            return NotFound(ErrorCode.ReceiptItemPlacementNotFound, "Placement not found.");

        // The item is already in receipt.Items (loaded by BaseQuery with includeItems: true).
        // Use it to build the before snapshot; for standard placements also grab CatalogItemId.
        var itemEntity = receipt!.Items.First(i => i.Id == itemId);

        var nodeById = await LoadWarehouseNodesAsync(receipt.WarehouseId, ct);
        var itemBefore = mapper.Map<ReceiptItemDto>(itemEntity, opts => opts.Items["nodeById"] = nodeById);

        // Reverse the inventory change and remove the placement record atomically.
        try
        {
            await db.Database.ExecuteInTransactionAsync("receipts.placement.delete", async () =>
            {
                if (placement.UnitInventoryItemId is not null)
                    await inventory.RemoveUnitItemAsync(
                        placement.UnitInventoryItemId.Value,
                        placement.StoragePlaceNodeId,
                        action: InventoryActions.CancelledPlacement,
                        context: new StockMovementContext(id),
                        ct: ct);
                else if (placement.Count > 0)
                    await inventory.RemoveStandardItemsFromNodeAsync(
                        placement.StoragePlaceNodeId,
                        itemEntity.CatalogItemId,
                        placement.Count,
                        action: InventoryActions.CancelledPlacement,
                        context: new StockMovementContext(id),
                        ct: ct);

                db.ReceiptItemPlacements.Remove(placement);
                await db.SaveChangesAsync(ct);
            }, ct);
        }
        catch (InventoryItemNodeMismatchException)
        {
            return UnprocessableEntity("root", ErrorCode.InventoryItemMovedToAnotherNodeAfterPlacementCreated,
                "Товар был перемещён в другую ячейку после создания размещения. Обновите страницу.");
        }
        catch (UnitInventoryItemNotFoundException)
        {
            return UnprocessableEntity("root", ErrorCode.UnitInventoryItemNotFound,
                "Единичный товар не найден — возможно, он уже был удалён.");
        }
        catch (InventoryWriteConflictException)
        {
            return Conflict(ErrorCode.InventoryWriteConflict,
                "Stock for this item was changed concurrently; nothing was written.");
        }
        catch (InsufficientInventoryException ex)
        {
            return UnprocessableEntity("root", ErrorCode.InsufficientInventory,
                $"Недостаточно товара для отмены размещения: доступно {ex.Available}, требуется {ex.Requested}.",
                ex.ToArgs());
        }

        var itemAfter = await LoadItemDtoAsync(itemId, receipt.WarehouseId, ct, nodeById);
        await changeLog.CompareAndSaveToChangelog(
            BuildItemChangelogSnapshot(receipt, itemBefore),
            BuildItemChangelogSnapshot(receipt, itemAfter),
            ReceiptActions.PlacementRemoved);

        return Ok(itemAfter);
    }

    // ── Status transitions ────────────────────────────────────────────────────

    /// <summary>Transition: Draft → Planned.</summary>
    /// <remarks>
    /// Draft status only. Errors: 404 <c>receiptNotFound</c>; 422 <c>receiptInvalidStatusTransition</c> from
    /// any other status; 403 <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPost("{id:guid}/plan")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Plan(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, ReceiptTransition.Plan, ct);

    /// <summary>Transition: Planned → Processing.</summary>
    /// <remarks>
    /// Planned status only. Errors: 404 <c>receiptNotFound</c>; 422 <c>receiptInvalidStatusTransition</c> from
    /// any other status; 403 <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPost("{id:guid}/start-processing")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> StartProcessing(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, ReceiptTransition.StartProcessing, ct);

    /// <summary>Transition: Processing → Finished. Validates that each item with a received count has enough placements.</summary>
    /// <remarks>
    /// Processing status only; items without a <c>receivedCount</c> are not checked. Errors: 404
    /// <c>receiptNotFound</c>; 422 <c>receiptInvalidStatusTransition</c> from any other status; 422
    /// <c>receiptItemsUnderplaced</c> when an item has fewer placed units than received; 422
    /// <c>receiptItemsOverplaced</c> when it has more; 403 <c>permissionDenied</c> /
    /// <c>receiptNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPost("{id:guid}/finish")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Finish(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, ReceiptTransition.Finish, ct);

    /// <summary>Revert one step back (Planned → Draft, Processing → Planned if no placements).</summary>
    /// <remarks>
    /// Finished reverts to Processing. Errors: 404 <c>receiptNotFound</c>; 422 <c>receiptHasPlacements</c>
    /// when reverting from Processing while items still have placements; 422
    /// <c>receiptInvalidStatusTransition</c> from Draft or Canceled; 403 <c>permissionDenied</c> /
    /// <c>receiptNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPost("{id:guid}/revert")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Revert(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, ReceiptTransition.Revert, ct);

    /// <summary>Cancel the receipt. Allowed from Draft, Planned, and Processing (if no placements).</summary>
    /// <remarks>
    /// Errors: 404 <c>receiptNotFound</c>; 422 <c>receiptInvalidStatusTransition</c> from Finished or
    /// Canceled; 422 <c>receiptHasPlacements</c> when cancelling from Processing while items still have
    /// placements; 403 <c>permissionDenied</c> / <c>receiptNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the receipt — nothing was written.
    /// </remarks>
    [LocksEntity<Receipt>]
    [HttpPost("{id:guid}/cancel")]
    [Authorize]
    [ProducesResponseType<ReceiptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Cancel(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, ReceiptTransition.Cancel, ct);

    // ── POST batch-transition ─────────────────────────────────────────────────

    /// <summary>Apply one transition to several receipts in one request, with partial-success semantics.</summary>
    /// <remarks>
    /// Body: <c>BatchReceiptTransitionRequest</c> — <c>ids</c> (duplicates are collapsed) and <c>transition</c>
    /// (<c>plan</c>, <c>startProcessing</c>, <c>revert</c>, <c>cancel</c>). <c>finish</c> is rejected with 422
    /// <c>validationError</c> (field <c>transition</c>): a receipt is finished from its own page only. Each
    /// receipt goes through the same checks as its single-receipt endpoint and is saved on its own; the answer
    /// is always 200 with <c>DocumentBatchTransitionResponse</c> — successful ids in <c>transitionedIds</c>,
    /// the rest in <c>failedItems</c> as <c>{ id, number, error }</c>. A receipt that does not exist or lies
    /// outside the caller's edit access fails as <c>receiptNotFound</c> with a null <c>number</c>.
    /// 409 <c>entityLocked</c> when another request is changing one of the receipts — nothing was written.
    /// Requires <c>receipts.edit</c> or <c>receipts.edit_assigned</c>.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-transition")]
    [Authorize]
    [ProducesResponseType<DocumentBatchTransitionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BatchTransition(
        [FromBody] BatchReceiptTransitionRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        if (request.Transition == ReceiptTransition.Finish)
            return UnprocessableEntity("transition", ErrorCode.ValidationError,
                "Receipts cannot be finished in a batch.");

        await locks.LockManyAsync<Receipt>(request.Ids, ct);

        var editable = receipts.WithDetails(await Rule.QueryAsync(User, AccessLevel.Edit, ct), includeItems: true);

        return Ok(await batch.TransitionAsync(
            editable, request.Ids,
            document => receipts.TransitionAsync(document, request.Transition, ct),
            new DocumentBatchChangelog<Receipt, ReceiptDto>(changeLog, MapWithNodes),
            ActionFor(request.Transition),
            AppProblems.NotFound(ErrorCode.ReceiptNotFound, "Receipt not found."),
            ct));
    }

    // ── POST batch-update-tags ────────────────────────────────────────────────

    /// <summary>Add or remove one tag on several receipts in one request, all or nothing. Allowed in any status.</summary>
    /// <remarks>
    /// Body: <c>BatchUpdateTagsRequest</c> — <c>ids</c> (duplicates are collapsed), <c>tagId</c> and
    /// <c>operation</c> (<c>add</c> / <c>remove</c>). Nothing is written unless every receipt passes: 422
    /// <c>tagNotFound</c> (field <c>tagId</c>) for an unknown tag, 404 <c>receiptNotFound</c> when any receipt
    /// does not exist or lies outside the caller's edit access — args <c>count</c> (every rejected id) and
    /// <c>receiptNumbers</c> (only those the caller can view, ascending). Receipts that already have (or already lack)
    /// the tag are left untouched and get no changelog entry. Answers 204.
    /// 409 <c>entityLocked</c> when another request is changing one of the receipts — nothing was written.
    /// Requires <c>receipts.edit</c> or <c>receipts.edit_assigned</c>.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-update-tags")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BatchUpdateTags(
        [FromBody] BatchUpdateTagsRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        await locks.LockManyAsync<Receipt>(request.Ids, ct);

        var problem = await batch.UpdateTagsAsync(
            receipts.WithDetails(await Rule.QueryAsync(User, AccessLevel.Edit, ct), includeItems: true),
            await Rule.QueryAsync(User, AccessLevel.View, ct),
            db.ReceiptTags,
            request,
            new DocumentBatchChangelog<Receipt, ReceiptDto>(changeLog, MapWithNodes),
            new DocumentBatchNotFound(ErrorCode.ReceiptNotFound, "receiptNumbers", "receipts"),
            ct);

        return problem is null ? NoContent() : Problem(problem);
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    private async Task<IActionResult> TransitionAsync(Guid id, ReceiptTransition transition, CancellationToken ct)
    {
        var (receipt, error) = await LoadReceiptWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var nodeById = await LoadWarehouseNodesAsync(receipt!.WarehouseId, ct);
        var before   = MapWithNodes(receipt, nodeById);

        if (await receipts.TransitionAsync(receipt, transition, ct) is { } problem)
            return Problem(problem);

        var after = MapWithNodes(receipt, nodeById);
        await changeLog.CompareAndSaveToChangelog(before, after, ActionFor(transition));

        return Ok(after);
    }

    private static string ActionFor(ReceiptTransition transition) => transition switch
    {
        ReceiptTransition.Plan            => ReceiptActions.Planned,
        ReceiptTransition.StartProcessing => ReceiptActions.ProcessingStarted,
        ReceiptTransition.Finish          => ReceiptActions.Finished,
        ReceiptTransition.Revert          => ReceiptActions.Reverted,
        ReceiptTransition.Cancel          => ReceiptActions.Canceled,
        _ => throw new ArgumentOutOfRangeException(nameof(transition), transition, null),
    };

    private ReceiptDto MapWithNodes(Receipt receipt, Dictionary<Guid, StoragePlaceNode> nodeById) =>
        mapper.Map<ReceiptDto>(receipt, opts => opts.Items["nodeById"] = nodeById);

    private async Task<(Receipt? receipt, IActionResult? error)> LoadReceiptWithEditAccessAsync(
        Guid id, CancellationToken ct, bool includeItems = false)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } prelude)
            return (null, prelude);

        var receipt = await BaseQuery(includeItems).FirstOrDefaultAsync(r => r.Id == id, ct);
        if (receipt is null)
            return (null, NotFound(ErrorCode.ReceiptNotFound, "Receipt not found."));

        if (AccessError(await Rule.CheckAsync(User, AccessLevel.Edit, receipt, ct)) is { } denied)
            return (null, denied);

        return (receipt, null);
    }

    private async Task<(Receipt? receipt, IActionResult? error)> LoadReceiptWithProcessAccessAsync(
        Guid id, CancellationToken ct)
    {
        if (AccessError(await receipts.CheckProcessAccessAsync(User, null, ct)) is { } prelude)
            return (null, prelude);

        var receipt = await BaseQuery(includeItems: true).FirstOrDefaultAsync(r => r.Id == id, ct);
        if (receipt is null)
            return (null, NotFound(ErrorCode.ReceiptNotFound, "Receipt not found."));

        if (AccessError(await receipts.CheckProcessAccessAsync(User, receipt.WarehouseId, ct)) is { } denied)
            return (null, denied);

        return (receipt, null);
    }

    private async Task<(Receipt? receipt, ReceiptItem? item, IActionResult? error)>
        LoadReceiptItemForPlacementAsync(Guid receiptId, Guid itemId, CancellationToken ct)
    {
        var (receipt, error) = await LoadReceiptWithProcessAccessAsync(receiptId, ct);
        if (error is not null)
            return (null, null, error);

        if (receipt!.Status != ReceiptStatus.Processing)
            return (null, null, UnprocessableEntity("root", ErrorCode.ReceiptInvalidStatusTransition,
                "Placements can only be added during Processing status."));

        var item = receipt.Items.FirstOrDefault(i => i.Id == itemId);
        if (item is null)
            return (null, null, NotFound(ErrorCode.ReceiptItemNotFound, "Receipt item not found."));

        return (receipt, item, null);
    }

    private static string InventoryActionFor(ReceiptReason reason) => reason switch
    {
        ReceiptReason.NewGoods => InventoryActions.NewGoods,
        ReceiptReason.Return   => InventoryActions.ReturnStock,
        _                      => InventoryActions.UnknownAction
    };

    private async Task<Dictionary<Guid, StoragePlaceNode>> LoadWarehouseNodesAsync(
        Guid warehouseId, CancellationToken ct) =>
        await db.StoragePlacesNodes
            .Where(n => n.RootStoragePlace.WarehouseId == warehouseId)
            .Include(n => n.RootStoragePlace)
            .ToDictionaryAsync(n => n.Id, ct);

    private async Task<ReceiptItemDto> LoadItemDtoAsync(
        Guid itemId, Guid warehouseId, CancellationToken ct,
        Dictionary<Guid, StoragePlaceNode>? nodeById = null)
    {
        nodeById ??= await LoadWarehouseNodesAsync(warehouseId, ct);
        var item = await db.ReceiptItems
            .Include(i => i.CatalogItem).ThenInclude(c => c.Group)
            .Include(i => i.Placements).ThenInclude(p => p.StoragePlaceNode).ThenInclude(n => n.RootStoragePlace)
            .Include(i => i.Placements).ThenInclude(p => p.UnitInventoryItem)
            .FirstAsync(i => i.Id == itemId, ct);
        return mapper.Map<ReceiptItemDto>(item, opts => opts.Items["nodeById"] = nodeById);
    }

    /// <summary>
    /// Builds a lightweight <see cref="ReceiptDto"/> snapshot containing only the given item.
    /// Used for changelog diffs on item-level operations (received count, placements).
    /// </summary>
    private ReceiptDto BuildItemChangelogSnapshot(Receipt receipt, ReceiptItemDto itemDto) =>
        new()
        {
            Id                  = receipt.Id,
            Number              = receipt.Number,
            Name                = receipt.Name,
            Reason              = receipt.Reason,
            Status              = receipt.Status,
            Notes               = receipt.Notes,
            PlannedDeliveryDate = receipt.PlannedDeliveryDate,
            CreatedAt           = receipt.CreatedAt,
            WarehouseId         = receipt.WarehouseId,
            WarehouseName       = receipt.Warehouse.Name,
            TotalPlannedCount   = itemDto.PlannedCount,
            TotalReceivedCount  = itemDto.ReceivedCount ?? 0,
            Items               = [itemDto],
        };
}
