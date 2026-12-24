using System.ComponentModel.DataAnnotations;
using AutoMapper;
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
using ProjectWarehouse.Server.Models.Tags;
using ProjectWarehouse.Server.Models.Writeoffs;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Controllers;

[Route("api/writeoffs")]
public class WriteoffsController(
    ApplicationDbContext db,
    IMapper mapper,
    EntityAccessRegistry access,
    IChangeLogService<WriteoffDto> changeLog,
    IDocumentStageActorService stageActors,
    IDataFileBindingService fileBinding,
    IWriteoffService writeoffs,
    IDocumentBatchService batch,
    IEntityLockService locks) : AppControllerBase
{
    private EntityAccessRule<Writeoff> Rule => access.For<Writeoff>();

    // ── Helpers ───────────────────────────────────────────────────────────────

    private IQueryable<Writeoff> BaseQuery(bool includeItems = false) =>
        writeoffs.WithDetails(db.Writeoffs, includeItems);

    private async Task<(Writeoff? writeoff, IActionResult? error)> LoadWriteoffWithAccessAsync(
        Guid id, AccessLevel level, CancellationToken ct, bool includeItems = false)
    {
        if (AccessError(await Rule.PrecheckAsync(User, level, ct)) is { } prelude)
            return (null, prelude);

        var writeoff = await BaseQuery(includeItems).FirstOrDefaultAsync(w => w.Id == id, ct);
        if (writeoff is null)
            return (null, NotFound(ErrorCode.WriteoffNotFound, "Write-off not found."));

        if (AccessError(await Rule.CheckAsync(User, level, writeoff, ct)) is { } denied)
            return (null, denied);

        return (writeoff, null);
    }

    private Task<(Writeoff? writeoff, IActionResult? error)> LoadWriteoffWithEditAccessAsync(
        Guid id, CancellationToken ct, bool includeItems = false) =>
        LoadWriteoffWithAccessAsync(id, AccessLevel.Edit, ct, includeItems);

    private async Task<Dictionary<Guid, StoragePlaceNode>> LoadWarehouseNodesAsync(
        Guid warehouseId, CancellationToken ct) =>
        await db.StoragePlacesNodes
            .Where(n => n.RootStoragePlace.WarehouseId == warehouseId)
            .Include(n => n.RootStoragePlace)
            .ToDictionaryAsync(n => n.Id, ct);

    private WriteoffDto MapWithNodes(Writeoff writeoff, Dictionary<Guid, StoragePlaceNode> nodeById) =>
        mapper.Map<WriteoffDto>(writeoff, opts => opts.Items["nodeById"] = nodeById);

    // ── GET/POST tags ─────────────────────────────────────────────────────────

    /// <summary>List all write-off tags, optionally filtered by name.</summary>
    /// <remarks>
    /// Query params: <c>search</c> (optional, fuzzy). Not paginated — ordered by search relevance, then by name.
    /// Requires <c>writeoffs.view</c> or <c>writeoffs.view_assigned</c>. No error codes beyond 403
    /// <c>permissionDenied</c>.
    /// </remarks>
    [HttpGet("tags")]
    [Authorize]
    [ProducesResponseType<IReadOnlyList<WriteoffTagDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTags([FromQuery] string? search = null, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var tags = await db.WriteoffTags
            .WhereMatchesSearch(t => t.SearchString, search, fuzzy: true)
            .OrderBySearchRelevance(t => t.SearchString, search, t => t.Name)
            .Select(t => new WriteoffTagDto { Id = t.Id, Name = t.Name })
            .ToListAsync(ct);

        return Ok(tags);
    }

    /// <summary>Create a new write-off tag.</summary>
    /// <remarks>
    /// Requires <c>writeoffs.edit</c> or <c>writeoffs.edit_assigned</c>. Body: <c>CreateWriteoffTagRequest</c> —
    /// name (trimmed before saving). Errors: 422 <c>validationError</c> (field <c>name</c>) when the trimmed
    /// name is empty; 422 <c>tagNameDuplicate</c> (field <c>name</c>) when another write-off tag already has
    /// this name; 403 <c>permissionDenied</c>.
    /// </remarks>
    [HttpPost("tags")]
    [Authorize]
    [ProducesResponseType<WriteoffTagDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateTag([FromBody] CreateWriteoffTagRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var name = request.Name.Trim();
        if (name.Length == 0)
            return UnprocessableEntity("name", ErrorCode.ValidationError, "Tag name cannot be blank.");

        var duplicate = await db.WriteoffTags.AnyAsync(t => t.Name == name, ct);
        if (duplicate)
            return UnprocessableEntity("name", ErrorCode.TagNameDuplicate, $"A tag named '{name}' already exists.");

        var tag = new WriteoffTag { Id = Guid.NewGuid(), Name = name };
        db.WriteoffTags.Add(tag);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (UniqueViolations.IsTagName(e))
        {
            return UnprocessableEntity("name", ErrorCode.TagNameDuplicate, $"A tag named '{name}' already exists.");
        }

        var dto = new WriteoffTagDto { Id = tag.Id, Name = tag.Name };
        return Created($"/api/writeoffs/tags/{tag.Id}", dto);
    }

    // ── GET list ──────────────────────────────────────────────────────────────

    /// <summary>List write-offs with pagination, filtering, and search.</summary>
    /// <remarks>
    /// Query params: <c>page</c> (default 1), <c>pageSize</c> (default 20, max 200), <c>searchString</c>,
    /// <c>warehouseId</c>, <c>status</c>, <c>reason</c>, <c>catalogItemIds</c>, <c>tagIds</c>, <c>excludedTagIds</c>,
    /// <c>sortBy</c>
    /// (default <c>Number</c>), <c>sortOrder</c> (default <c>Desc</c>).
    /// In <c>meta</c> the status counts ignore the <c>status</c> filter; every other filter applies.
    /// <c>catalogItemIds</c> keeps write-offs with a line of any of those catalog items — a unit line counts by
    /// its unit's catalog item; <c>tagIds</c> keeps write-offs carrying any of the tags,
    /// <c>excludedTagIds</c> drops those carrying any of them. <c>searchString</c> is the extended search — it also matches the lines, see <see cref="Writeoff.MatchesExtendedSearch"/>.
    /// Requires <c>writeoffs.view</c> or <c>writeoffs.view_assigned</c>; without either, 403
    /// <c>permissionDenied</c>. 401 <c>tokenInvalid</c> when an <c>_assigned</c> permission is used but the
    /// token carries no resolvable user.
    /// </remarks>
    [HttpGet]
    [Authorize]
    [ProducesResponseType<PaginatedWithMeta<WriteoffSummaryDto, StatusListMetaDto<WriteoffStatus>>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        [FromQuery] string? searchString = null,
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] WriteoffStatus? status = null,
        [FromQuery] WriteoffReason? reason = null,
        [FromQuery] IReadOnlyList<Guid>? catalogItemIds = null,
        [FromQuery] IReadOnlyList<Guid>? tagIds = null,
        [FromQuery] IReadOnlyList<Guid>? excludedTagIds = null,
        [FromQuery] WriteoffSortBy sortBy = WriteoffSortBy.Number,
        [FromQuery] SortOrder sortOrder = SortOrder.Desc,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var accessible = await Rule.QueryAsync(User, AccessLevel.View, ct);

        var facetQuery = accessible
            .Where(w => warehouseId == null || w.WarehouseId == warehouseId)
            .Where(w => reason == null || w.Reason == reason)
            .Where(w => catalogItemIds == null || catalogItemIds.Count == 0 ||
                        w.Items.Any(i => (i.CatalogItemId != null && catalogItemIds.Contains(i.CatalogItemId.Value)) ||
                                         (i.UnitInventoryItem != null &&
                                          catalogItemIds.Contains(i.UnitInventoryItem.CatalogItemId))))
            .Where(w => tagIds == null || tagIds.Count == 0 || w.Tags.Any(t => tagIds.Contains(t.Id)))
            .Where(w => excludedTagIds == null || excludedTagIds.Count == 0 ||
                        !w.Tags.Any(t => excludedTagIds.Contains(t.Id)))
            .WhereMatchesExtendedSearch((w, pattern) => w.MatchesExtendedSearch(pattern), searchString);

        var baseQuery = facetQuery
            .Include(w => w.Warehouse)
            .Include(w => w.Items)
            .Include(w => w.Tags)
            .Where(w => status == null || w.Status == status);

        var query = sortBy switch
        {
            WriteoffSortBy.Status        => baseQuery.Sort(w => w.Status, sortOrder).ThenBy(w => w.Id),
            WriteoffSortBy.CreatedAt     => baseQuery.Sort(w => w.CreatedAt, sortOrder).ThenBy(w => w.Id),
            WriteoffSortBy.WarehouseName => baseQuery.Sort(w => w.Warehouse.Name, sortOrder).ThenBy(w => w.Id),
            WriteoffSortBy.Name          => baseQuery.Sort(w => w.Name, sortOrder).ThenBy(w => w.Id),
            _                            => baseQuery.Sort(w => w.Number, sortOrder).ThenBy(w => w.Id),
        };

        var paginated = await query
            .ProjectTo<WriteoffSummaryDto>(mapper.ConfigurationProvider)
            .ToPaginatedAsync(page, pageSize, ct);

        var meta = new StatusListMetaDto<WriteoffStatus>
        {
            StatusCounts = await facetQuery.CountByStatusAsync(w => w.Status, ct),
        };

        return Ok(paginated.WithMeta(meta));
    }

    // ── GET single ────────────────────────────────────────────────────────────

    /// <summary>Get full write-off details including items.</summary>
    /// <remarks>
    /// Errors: 404 <c>writeoffNotFound</c>; 403 <c>permissionDenied</c> without a view permission, or
    /// 403 <c>writeoffNotAssignedToWarehouse</c> when only <c>writeoffs.view_assigned</c> is held and the
    /// document belongs to another warehouse; 401 <c>tokenInvalid</c> for an unresolvable user.
    /// </remarks>
    [HttpGet("{id:guid}")]
    [Authorize]
    [ProducesResponseType<WriteoffDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct = default)
    {
        var (writeoff, error) = await LoadWriteoffWithAccessAsync(id, AccessLevel.View, ct, includeItems: true);
        if (error is not null) return error;

        var nodeById = await LoadWarehouseNodesAsync(writeoff!.WarehouseId, ct);
        var dto = MapWithNodes(writeoff, nodeById);
        dto.StageActors = await stageActors.GetAsync(AppEntityType.Writeoff, id,
            [
                new(nameof(dto.CreatedAt), dto.CreatedAt),
                new(nameof(dto.FinishedAt), dto.FinishedAt, WriteoffActions.Finished),
                new(nameof(dto.CanceledAt), dto.CanceledAt, WriteoffActions.Canceled),
            ], ct);
        return Ok(dto);
    }

    // ── POST create ───────────────────────────────────────────────────────────

    /// <summary>Create a new write-off in Draft status.</summary>
    /// <remarks>
    /// Body: <c>CreateWriteoffRequest</c> — warehouseId (required), name, reason, notes.
    /// Errors: 422 <c>warehouseNotFound</c> for an unknown warehouse; 403 <c>permissionDenied</c> without
    /// <c>writeoffs.edit</c>/<c>writeoffs.edit_assigned</c>, or 403 <c>writeoffNotAssignedToWarehouse</c>
    /// when only <c>writeoffs.edit_assigned</c> is held and the target warehouse is not assigned.
    /// </remarks>
    [HttpPost]
    [Authorize]
    [ProducesResponseType<WriteoffDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateWriteoffRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var warehouse = await db.Warehouses.FindAsync([request.WarehouseId], ct);
        if (warehouse is null)
            return UnprocessableEntity("warehouseId", ErrorCode.WarehouseNotFound, "Warehouse not found.");

        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, request.WarehouseId, ct)) is { } denied)
            return denied;

        var writeoff = new Writeoff
        {
            Id          = Guid.NewGuid(),
            Name        = request.Name,
            Reason      = request.Reason,
            Notes       = request.Notes,
            WarehouseId = request.WarehouseId,
            CreatedById = GetCurrentUserId(),
            CreatedAt   = DateTime.UtcNow,
            Status      = WriteoffStatus.Draft,
        };

        db.Writeoffs.Add(writeoff);
        await db.SaveChangesAsync(ct);

        await db.Entry(writeoff).Reference(w => w.Warehouse).LoadAsync(ct);

        var dto = mapper.Map<WriteoffDto>(writeoff);
        await changeLog.CompareAndSaveToChangelog(null, dto);

        return CreatedAtAction(nameof(GetById), new { id = writeoff.Id }, dto);
    }

    // ── PATCH update ──────────────────────────────────────────────────────────

    /// <summary>Update write-off name, reason, notes. Only allowed in Draft status.</summary>
    /// <remarks>
    /// Errors: 404 <c>writeoffNotFound</c>; 422 <c>writeoffNotDraft</c> outside Draft status; 403
    /// <c>permissionDenied</c> or <c>writeoffNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the write-off — nothing was written.
    /// </remarks>
    [LocksEntity<Writeoff>]
    [HttpPatch("{id:guid}")]
    [Authorize]
    [ProducesResponseType<WriteoffDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateWriteoffRequest request,
        CancellationToken ct = default)
    {
        var (writeoff, error) = await LoadWriteoffWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        if (writeoff!.Status != WriteoffStatus.Draft)
            return UnprocessableEntity("root", ErrorCode.WriteoffNotDraft,
                "Write-off can only be updated in Draft status.");

        var before = await BuildDtoAsync(writeoff, ct);

        writeoff.Name   = request.Name;
        writeoff.Reason = request.Reason;
        writeoff.Notes  = request.Notes;

        await db.SaveChangesAsync(ct);

        var after = await BuildDtoAsync(writeoff, ct);
        await changeLog.CompareAndSaveToChangelog(before, after);

        return Ok(after);
    }

    // ── PATCH attachments ────────────────────────────────────────────────────

    /// <summary>Update the write-off's attachments. Allowed in any status.</summary>
    /// <remarks>
    /// Errors: 404 <c>writeoffNotFound</c>; 422 <c>dataFileNotFound</c> (field <c>attachments</c>) for
    /// an unknown attachment id; 403 <c>permissionDenied</c> or <c>writeoffNotAssignedToWarehouse</c>
    /// (edit access); 409 <c>entityLocked</c> when another request is changing the write-off — nothing was written.
    /// </remarks>
    [LocksEntity<Writeoff>]
    [HttpPatch("{id:guid}/attachments")]
    [Authorize]
    [ProducesResponseType<WriteoffDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateAttachments(Guid id, [FromBody] UpdateAttachmentsRequest request,
        CancellationToken ct = default)
    {
        var (writeoff, error) = await LoadWriteoffWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var before = await BuildDtoAsync(writeoff!, ct);

        var problem = await fileBinding.BindListAsync(request.Attachments, writeoff!.Images,
            db.WriteoffImages, setOwner: img => img.WriteoffId = writeoff.Id, field: "attachments", ct);
        if (problem is not null) return Problem(problem);

        await db.SaveChangesAsync(ct);

        var after = await BuildDtoAsync(writeoff, ct);
        await changeLog.CompareAndSaveToChangelog(before, after);

        return Ok(after);
    }

    // ── PATCH tags ───────────────────────────────────────────────────────────

    /// <summary>Replace the write-off's tags. Allowed in any status.</summary>
    /// <remarks>
    /// Body: <c>UpdateTagsRequest</c> — the full tag id set; unknown ids are ignored. Errors: 404
    /// <c>writeoffNotFound</c>; 403 <c>permissionDenied</c> or <c>writeoffNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the write-off — nothing was written.
    /// </remarks>
    [LocksEntity<Writeoff>]
    [HttpPatch("{id:guid}/tags")]
    [Authorize]
    [ProducesResponseType<WriteoffDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateTags(Guid id, [FromBody] UpdateTagsRequest request,
        CancellationToken ct = default)
    {
        var (writeoff, error) = await LoadWriteoffWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var before = await BuildDtoAsync(writeoff!, ct);

        var newTags = await db.WriteoffTags.Where(t => request.Tags.Contains(t.Id)).ToListAsync(ct);
        writeoff!.Tags.Clear();
        foreach (var tag in newTags)
            writeoff.Tags.Add(tag);

        await db.SaveChangesAsync(ct);

        var after = await BuildDtoAsync(writeoff, ct);
        await changeLog.CompareAndSaveToChangelog(before, after);

        return Ok(after);
    }

    // ── DELETE ────────────────────────────────────────────────────────────────

    /// <summary>Delete a write-off. Only allowed in Draft status.</summary>
    /// <remarks>
    /// Errors: 404 <c>writeoffNotFound</c>; 422 <c>writeoffNotDraft</c> outside Draft status; 403
    /// <c>permissionDenied</c> or <c>writeoffNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the write-off — nothing was written.
    /// </remarks>
    [LocksEntity<Writeoff>(ForDelete = true)]
    [HttpDelete("{id:guid}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        var (writeoff, error) = await LoadWriteoffWithEditAccessAsync(id, ct);
        if (error is not null) return error;

        if (writeoff!.Status != WriteoffStatus.Draft)
            return UnprocessableEntity("root", ErrorCode.WriteoffNotDraft,
                "Only Draft write-offs can be deleted.");

        var dto = mapper.Map<WriteoffDto>(writeoff);

        db.Writeoffs.Remove(writeoff);
        await db.SaveChangesAsync(ct);

        await changeLog.CompareAndSaveToChangelog(dto, null);

        return NoContent();
    }

    // ── PUT items sync ────────────────────────────────────────────────────────

    /// <summary>Replace the full list of items to write off. Only allowed in Draft status.</summary>
    /// <remarks>
    /// Each line is either standard (<c>catalogItemId</c> + <c>count</c>) or unit
    /// (<c>unitInventoryItemId</c>), never both, and carries a <c>sourceNodeId</c> in this write-off's warehouse.
    /// Errors:
    /// <list type="bullet">
    ///   <item>404 <c>writeoffNotFound</c></item>
    ///   <item>422 <c>writeoffNotDraft</c> — outside Draft status</item>
    ///   <item>422 <c>validationError</c> — neither or both discriminators set, or two standard lines with the
    ///     same catalog item and source node</item>
    ///   <item>422 <c>outOfRange</c> — <c>count</c> not greater than zero</item>
    ///   <item>422 <c>storagePlaceNodeNotFound</c> — <c>sourceNodeId</c> is not a node of this warehouse</item>
    ///   <item>422 <c>unitInventoryItemNotFound</c> — the unit item does not sit at the given source node</item>
    ///   <item>422 <c>catalogItemNotFound</c> — unknown catalog item</item>
    ///   <item>403 <c>permissionDenied</c> / <c>writeoffNotAssignedToWarehouse</c> (edit access)</item>
    ///   <item>409 <c>entityLocked</c> — another request is changing the write-off; nothing was written</item>
    /// </list>
    /// </remarks>
    [LocksEntity<Writeoff>]
    [HttpPut("{id:guid}/items")]
    [Authorize]
    [ProducesResponseType<WriteoffDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SyncItems(Guid id, [FromBody] IReadOnlyList<WriteoffItemRequest> items,
        CancellationToken ct = default)
    {
        var (writeoff, error) = await LoadWriteoffWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        if (writeoff!.Status != WriteoffStatus.Draft)
            return UnprocessableEntity("root", ErrorCode.WriteoffNotDraft,
                "Items can only be modified in Draft status.");

        // Validate each item's discriminator and source node
        for (var i = 0; i < items.Count; i++)
        {
            var req = items[i];
            var prefix = $"items[{i}]";

            var isStandard = req.CatalogItemId.HasValue && req.Count.HasValue;
            var isUnit     = req.UnitInventoryItemId.HasValue;

            var setCount = (isStandard ? 1 : 0) + (isUnit ? 1 : 0);
            if (setCount != 1)
                return UnprocessableEntity(prefix, ErrorCode.ValidationError,
                    "Exactly one of (catalogItemId+count) or unitInventoryItemId must be provided.");

            if (isStandard && req.Count!.Value <= 0)
                return UnprocessableEntity($"{prefix}.count", ErrorCode.OutOfRange,
                    "Count must be greater than zero.");

            var nodeExists = await db.StoragePlacesNodes.AnyAsync(
                n => n.Id == req.SourceNodeId && n.RootStoragePlace.WarehouseId == writeoff.WarehouseId, ct);
            if (!nodeExists)
                return UnprocessableEntity($"{prefix}.sourceNodeId", ErrorCode.StoragePlaceNodeNotFound,
                    $"Storage node '{req.SourceNodeId}' not found in this warehouse.");
        }

        // Reject duplicate standard items (same catalogItemId + sourceNodeId)
        var standardDuplicates = items
            .Where(x => x.CatalogItemId.HasValue)
            .GroupBy(x => (x.CatalogItemId, x.SourceNodeId))
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (standardDuplicates.Count > 0)
            return UnprocessableEntity("root", ErrorCode.ValidationError,
                $"Duplicate standard item(s) with the same source node in request.");

        // Verify unit/bundle items exist at their source nodes
        foreach (var req in items.Where(r => r.UnitInventoryItemId.HasValue))
        {
            var exists = await db.InventoryItems.OfType<UnitInventoryItem>()
                .AnyAsync(u => u.Id == req.UnitInventoryItemId && u.StoragePlaceNodeId == req.SourceNodeId, ct);
            if (!exists)
                return UnprocessableEntity("root", ErrorCode.UnitInventoryItemNotFound,
                    $"Unit inventory item '{req.UnitInventoryItemId}' not found at node '{req.SourceNodeId}'.");
        }

        var before = await BuildDtoAsync(writeoff, ct);

        // Remove all existing items and replace with the new list (sync pattern)
        db.WriteoffItems.RemoveRange(writeoff.Items);
        writeoff.Items.Clear();

        for (var order = 0; order < items.Count; order++)
        {
            var req = items[order];
            var item = new WriteoffItem
            {
                Id           = Guid.NewGuid(),
                WriteoffId   = writeoff.Id,
                SourceNodeId = req.SourceNodeId,
                Order        = order,
                Notes        = req.Notes,
            };

            if (req.CatalogItemId.HasValue)
            {
                var catalogItem = await db.CatalogItems.FindAsync([req.CatalogItemId.Value], ct);
                if (catalogItem is null)
                    return UnprocessableEntity("root", ErrorCode.CatalogItemNotFound,
                        $"Catalog item '{req.CatalogItemId}' not found.");
                item.CatalogItemId = req.CatalogItemId.Value;
                item.Count         = req.Count!.Value;
            }
            else
            {
                item.UnitInventoryItemId = req.UnitInventoryItemId!.Value;
            }

            db.WriteoffItems.Add(item);
        }

        await db.SaveChangesAsync(ct);

        // Reload from DB so new items have all navigation properties populated
        var reloaded = await BaseQuery(includeItems: true).FirstAsync(w => w.Id == id, ct);
        var after = await BuildDtoAsync(reloaded, ct);
        await changeLog.CompareAndSaveToChangelog(before, after, WriteoffActions.ItemsSynced);

        return Ok(after);
    }

    // ── POST finish ───────────────────────────────────────────────────────────

    /// <summary>Finish the write-off: execute inventory removal for all items. Draft → Finished.</summary>
    /// <remarks>
    /// Draft status only; all removals run in one transaction, so a failure leaves stock untouched. Errors:
    /// <list type="bullet">
    ///   <item>404 <c>writeoffNotFound</c></item>
    ///   <item>422 <c>writeoffNotDraft</c> — not in Draft status</item>
    ///   <item>422 <c>writeoffHasNoItems</c> — nothing to write off</item>
    ///   <item>422 <c>writeoffInsufficientInventory</c> — a standard line asks for more than the source node
    ///     holds; <c>args: { itemName, requested, available, missing, path }</c>, <c>path</c> being the node
    ///     breadcrumb joined with <c>" / "</c></item>
    ///   <item>422 <c>inventoryItemNodeMismatch</c> — a unit item was moved out of its source node after the
    ///     document was built</item>
    ///   <item>422 <c>unitInventoryItemNotFound</c> — a unit item no longer exists</item>
    ///   <item>409 <c>inventoryWriteConflict</c> — concurrent stock writes outlasted the retry budget;
    ///     nothing was written and the request can be repeated</item>
    ///   <item>403 <c>permissionDenied</c> / <c>writeoffNotAssignedToWarehouse</c> (edit access)</item>
    ///   <item>409 <c>entityLocked</c> — another request is changing the write-off; nothing was written</item>
    /// </list>
    /// </remarks>
    [LocksEntity<Writeoff>]
    [HttpPost("{id:guid}/finish")]
    [Authorize]
    [ProducesResponseType<WriteoffDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Finish(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, WriteoffTransition.Finish, ct);

    // ── POST cancel ───────────────────────────────────────────────────────────

    /// <summary>Cancel the write-off. Only allowed in Draft status.</summary>
    /// <remarks>
    /// Errors: 404 <c>writeoffNotFound</c>; 422 <c>writeoffNotDraft</c> — reused for a document already
    /// Finished or Canceled; 403 <c>permissionDenied</c> / <c>writeoffNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the write-off — nothing was written.
    /// </remarks>
    [LocksEntity<Writeoff>]
    [HttpPost("{id:guid}/cancel")]
    [Authorize]
    [ProducesResponseType<WriteoffDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Cancel(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, WriteoffTransition.Cancel, ct);

    // ── POST batch-transition ─────────────────────────────────────────────────

    /// <summary>Apply one transition to several write-offs in one request, with partial-success semantics.</summary>
    /// <remarks>
    /// Body: <c>BatchWriteoffTransitionRequest</c> — <c>ids</c> (duplicates are collapsed) and <c>transition</c>.
    /// Only <c>cancel</c> is accepted; <c>finish</c> is rejected with 422 <c>validationError</c> (field
    /// <c>transition</c>), since it removes stock and is run from the document's own page. Each write-off goes
    /// through the same checks as <c>POST /{id}/cancel</c> and is saved on its own; the answer is always 200
    /// with <c>DocumentBatchTransitionResponse</c> — successful ids in <c>transitionedIds</c>, the rest in
    /// <c>failedItems</c> as <c>{ id, number, error }</c>. A write-off that does not exist or lies outside the
    /// caller's edit access fails as <c>writeoffNotFound</c> with a null <c>number</c>.
    /// 409 <c>entityLocked</c> when another request is changing one of the write-offs — nothing was written.
    /// Requires <c>writeoffs.edit</c> or <c>writeoffs.edit_assigned</c>.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-transition")]
    [Authorize]
    [ProducesResponseType<DocumentBatchTransitionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BatchTransition(
        [FromBody] BatchWriteoffTransitionRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        if (request.Transition == WriteoffTransition.Finish)
            return UnprocessableEntity("transition", ErrorCode.ValidationError,
                "Write-offs cannot be finished in a batch.");

        await locks.LockManyAsync<Writeoff>(request.Ids, ct);

        var editable = writeoffs.WithDetails(await Rule.QueryAsync(User, AccessLevel.Edit, ct), includeItems: true);

        return Ok(await batch.TransitionAsync(
            editable, request.Ids,
            document => writeoffs.TransitionAsync(document, request.Transition, ct),
            new DocumentBatchChangelog<Writeoff, WriteoffDto>(changeLog, MapWithNodes),
            ActionFor(request.Transition),
            AppProblems.NotFound(ErrorCode.WriteoffNotFound, "Write-off not found."),
            ct));
    }

    // ── POST batch-update-tags ────────────────────────────────────────────────

    /// <summary>Add or remove one tag on several write-offs in one request, all or nothing. Allowed in any status.</summary>
    /// <remarks>
    /// Body: <c>BatchUpdateTagsRequest</c> — <c>ids</c> (duplicates are collapsed), <c>tagId</c> and
    /// <c>operation</c> (<c>add</c> / <c>remove</c>). Nothing is written unless every write-off passes: 422
    /// <c>tagNotFound</c> (field <c>tagId</c>) for an unknown tag, 404 <c>writeoffNotFound</c> when any write-off
    /// does not exist or lies outside the caller's edit access — args <c>count</c> (every rejected id) and
    /// <c>writeoffNumbers</c> (only those the caller can view, ascending). Write-offs that already have (or
    /// already lack) the tag are left untouched and get no changelog entry. Answers 204.
    /// 409 <c>entityLocked</c> when another request is changing one of the write-offs — nothing was written.
    /// Requires <c>writeoffs.edit</c> or <c>writeoffs.edit_assigned</c>.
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

        await locks.LockManyAsync<Writeoff>(request.Ids, ct);

        var problem = await batch.UpdateTagsAsync(
            writeoffs.WithDetails(await Rule.QueryAsync(User, AccessLevel.Edit, ct), includeItems: true),
            await Rule.QueryAsync(User, AccessLevel.View, ct),
            db.WriteoffTags,
            request,
            new DocumentBatchChangelog<Writeoff, WriteoffDto>(changeLog, MapWithNodes),
            new DocumentBatchNotFound(ErrorCode.WriteoffNotFound, "writeoffNumbers", "write-offs"),
            ct);

        return problem is null ? NoContent() : Problem(problem);
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    private async Task<IActionResult> TransitionAsync(Guid id, WriteoffTransition transition, CancellationToken ct)
    {
        var (writeoff, error) = await LoadWriteoffWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var nodeById = await LoadWarehouseNodesAsync(writeoff!.WarehouseId, ct);
        var before   = MapWithNodes(writeoff, nodeById);

        if (await writeoffs.TransitionAsync(writeoff, transition, ct) is { } problem)
            return Problem(problem);

        // Reload items after finish (unit FKs may be SetNull after removal)
        var updated = transition == WriteoffTransition.Finish
            ? await BaseQuery(includeItems: true).FirstAsync(w => w.Id == id, ct)
            : writeoff;
        var after = MapWithNodes(updated, nodeById);
        await changeLog.CompareAndSaveToChangelog(before, after, ActionFor(transition));

        return Ok(after);
    }

    private static string ActionFor(WriteoffTransition transition) => transition switch
    {
        WriteoffTransition.Finish => WriteoffActions.Finished,
        WriteoffTransition.Cancel => WriteoffActions.Canceled,
        _ => throw new ArgumentOutOfRangeException(nameof(transition), transition, null),
    };

    private async Task<WriteoffDto> BuildDtoAsync(Writeoff writeoff, CancellationToken ct)
    {
        var nodeById = await LoadWarehouseNodesAsync(writeoff.WarehouseId, ct);
        return MapWithNodes(writeoff, nodeById);
    }
}
