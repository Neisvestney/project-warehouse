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
using ProjectWarehouse.Server.Models.Catalog;
using ProjectWarehouse.Server.Models.Files;
using ProjectWarehouse.Server.Models.Stocktakes;
using ProjectWarehouse.Server.Models.Tags;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Controllers;

[Route("api/stocktakes")]
public class StocktakesController(
    ApplicationDbContext db,
    IMapper mapper,
    IStocktakeDiffCalculator diffCalculator,
    EntityAccessRegistry access,
    IChangeLogService<StocktakeDto> changeLog,
    IDocumentStageActorService stageActors,
    IDataFileBindingService fileBinding,
    IStocktakeService stocktakes,
    IDocumentBatchService batch,
    IEntityLockService locks) : AppControllerBase
{
    private EntityAccessRule<Stocktake> Rule => access.For<Stocktake>();

    // ── Helpers ───────────────────────────────────────────────────────────────

    private IQueryable<Stocktake> BaseQuery(bool includeItems = false) =>
        stocktakes.WithDetails(db.Stocktakes, includeItems);

    private async Task<(Stocktake? stocktake, IActionResult? error)> LoadStocktakeWithAccessAsync(
        Guid id, AccessLevel level, CancellationToken ct, bool includeItems = false)
    {
        if (AccessError(await Rule.PrecheckAsync(User, level, ct)) is { } prelude)
            return (null, prelude);

        var stocktake = await BaseQuery(includeItems).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stocktake is null)
            return (null, NotFound(ErrorCode.StocktakeNotFound, "Stocktake not found."));

        if (AccessError(await Rule.CheckAsync(User, level, stocktake, ct)) is { } denied)
            return (null, denied);

        return (stocktake, null);
    }

    private Task<(Stocktake? stocktake, IActionResult? error)> LoadStocktakeWithViewAccessAsync(
        Guid id, CancellationToken ct, bool includeItems = false) =>
        LoadStocktakeWithAccessAsync(id, AccessLevel.View, ct, includeItems);

    private Task<(Stocktake? stocktake, IActionResult? error)> LoadStocktakeWithEditAccessAsync(
        Guid id, CancellationToken ct, bool includeItems = false) =>
        LoadStocktakeWithAccessAsync(id, AccessLevel.Edit, ct, includeItems);

    private async Task<Dictionary<Guid, StoragePlaceNode>> LoadWarehouseNodesAsync(
        Guid warehouseId, CancellationToken ct) =>
        await db.StoragePlacesNodes
            .Where(n => n.RootStoragePlace.WarehouseId == warehouseId)
            .Include(n => n.RootStoragePlace)
            .ToDictionaryAsync(n => n.Id, ct);

    private StocktakeDto MapWithNodes(Stocktake stocktake, Dictionary<Guid, StoragePlaceNode> nodeById) =>
        mapper.Map<StocktakeDto>(stocktake, opts => opts.Items["nodeById"] = nodeById);

    private async Task<StocktakeDto> BuildDtoAsync(Stocktake stocktake, CancellationToken ct)
    {
        var nodeById = await LoadWarehouseNodesAsync(stocktake.WarehouseId, ct);
        return MapWithNodes(stocktake, nodeById);
    }

    private async Task<StocktakeDto> ReloadDtoAsync(Guid id, CancellationToken ct)
    {
        var reloaded = await BaseQuery(includeItems: true).FirstAsync(s => s.Id == id, ct);
        return await BuildDtoAsync(reloaded, ct);
    }

    // ── GET/POST tags ─────────────────────────────────────────────────────────

    /// <summary>List all stocktake tags, optionally filtered by name.</summary>
    /// <remarks>
    /// Query params: <c>search</c> (optional, fuzzy). Not paginated — ordered by search relevance, then by name.
    /// Requires <c>stocktakes.view</c> or <c>stocktakes.view_assigned</c>. No error codes beyond 403
    /// <c>permissionDenied</c>.
    /// </remarks>
    [HttpGet("tags")]
    [Authorize]
    [ProducesResponseType<IReadOnlyList<StocktakeTagDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTags([FromQuery] string? search = null, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var tags = await db.StocktakeTags
            .WhereMatchesSearch(t => t.SearchString, search, fuzzy: true)
            .OrderBySearchRelevance(t => t.SearchString, search, t => t.Name)
            .Select(t => new StocktakeTagDto { Id = t.Id, Name = t.Name })
            .ToListAsync(ct);

        return Ok(tags);
    }

    /// <summary>Create a new stocktake tag.</summary>
    /// <remarks>
    /// Requires <c>stocktakes.edit</c> or <c>stocktakes.edit_assigned</c>. Body: <c>CreateStocktakeTagRequest</c> —
    /// name (trimmed before saving). Errors: 422 <c>validationError</c> (field <c>name</c>) when the trimmed
    /// name is empty; 422 <c>tagNameDuplicate</c> (field <c>name</c>) when another stocktake tag already has
    /// this name; 403 <c>permissionDenied</c>.
    /// </remarks>
    [HttpPost("tags")]
    [Authorize]
    [ProducesResponseType<StocktakeTagDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateTag([FromBody] CreateStocktakeTagRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var name = request.Name.Trim();
        if (name.Length == 0)
            return UnprocessableEntity("name", ErrorCode.ValidationError, "Tag name cannot be blank.");

        var duplicate = await db.StocktakeTags.AnyAsync(t => t.Name == name, ct);
        if (duplicate)
            return UnprocessableEntity("name", ErrorCode.TagNameDuplicate, $"A tag named '{name}' already exists.");

        var tag = new StocktakeTag { Id = Guid.NewGuid(), Name = name };
        db.StocktakeTags.Add(tag);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (UniqueViolations.IsTagName(e))
        {
            return UnprocessableEntity("name", ErrorCode.TagNameDuplicate, $"A tag named '{name}' already exists.");
        }

        var dto = new StocktakeTagDto { Id = tag.Id, Name = tag.Name };
        return Created($"/api/stocktakes/tags/{tag.Id}", dto);
    }

    // ── GET list ──────────────────────────────────────────────────────────────

    /// <summary>List stocktakes with pagination, filtering, and search.</summary>
    /// <remarks>
    /// Query params: <c>page</c> (default 1), <c>pageSize</c> (default 20, max 200), <c>searchString</c>,
    /// <c>warehouseId</c>, <c>status</c>, <c>catalogItemIds</c>, <c>tagIds</c>, <c>excludedTagIds</c>,
    /// <c>sortBy</c> (default
    /// <c>Number</c>), <c>sortOrder</c> (default <c>Desc</c>).
    /// In <c>meta</c> the status counts ignore the <c>status</c> filter; every other filter applies.
    /// <c>catalogItemIds</c> keeps stocktakes with a counted line of any of those catalog items — a stocktake with
    /// nothing counted yet never matches; <c>tagIds</c> keeps stocktakes carrying any of the tags,
    /// <c>excludedTagIds</c> drops those carrying any of them.
    /// <c>searchString</c> is the extended search — it also matches the counted lines, see
    /// <see cref="Stocktake.MatchesExtendedSearch"/>.
    /// Requires <c>stocktakes.view</c> or <c>stocktakes.view_assigned</c>; without either, 403
    /// <c>permissionDenied</c>. 401 <c>tokenInvalid</c> when an <c>_assigned</c> permission is used but the
    /// token carries no resolvable user.
    /// </remarks>
    [HttpGet]
    [Authorize]
    [ProducesResponseType<PaginatedWithMeta<StocktakeSummaryDto, StatusListMetaDto<StocktakeStatus>>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        [FromQuery] string? searchString = null,
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] StocktakeStatus? status = null,
        [FromQuery] IReadOnlyList<Guid>? catalogItemIds = null,
        [FromQuery] IReadOnlyList<Guid>? tagIds = null,
        [FromQuery] IReadOnlyList<Guid>? excludedTagIds = null,
        [FromQuery] StocktakeSortBy sortBy = StocktakeSortBy.Number,
        [FromQuery] SortOrder sortOrder = SortOrder.Desc,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var accessible = await Rule.QueryAsync(User, AccessLevel.View, ct);

        var facetQuery = accessible
            .Where(s => warehouseId == null || s.WarehouseId == warehouseId)
            .Where(s => catalogItemIds == null || catalogItemIds.Count == 0 ||
                        s.Nodes.Any(n => n.Items.Any(i => catalogItemIds.Contains(i.CatalogItemId))))
            .Where(s => tagIds == null || tagIds.Count == 0 || s.Tags.Any(t => tagIds.Contains(t.Id)))
            .Where(s => excludedTagIds == null || excludedTagIds.Count == 0 ||
                        !s.Tags.Any(t => excludedTagIds.Contains(t.Id)))
            .WhereMatchesExtendedSearch((s, pattern) => s.MatchesExtendedSearch(pattern), searchString);

        var baseQuery = facetQuery.Where(s => status == null || s.Status == status);

        var query = sortBy switch
        {
            // Planned is numbered last in the enum to keep stored values stable, so order it explicitly
            StocktakeSortBy.Status => baseQuery
                .Sort(s => s.Status == StocktakeStatus.Planned    ? 0
                         : s.Status == StocktakeStatus.Draft      ? 1
                         : s.Status == StocktakeStatus.InProgress ? 2
                         : s.Status == StocktakeStatus.Finished   ? 3
                         : 4, sortOrder)
                .ThenBy(s => s.Id),
            StocktakeSortBy.CreatedAt     => baseQuery.Sort(s => s.CreatedAt, sortOrder).ThenBy(s => s.Id),
            StocktakeSortBy.WarehouseName => baseQuery.Sort(s => s.Warehouse.Name, sortOrder).ThenBy(s => s.Id),
            StocktakeSortBy.Name          => baseQuery.Sort(s => s.Name, sortOrder).ThenBy(s => s.Id),
            _                             => baseQuery.Sort(s => s.Number, sortOrder).ThenBy(s => s.Id),
        };

        var paginated = await query
            .ProjectTo<StocktakeSummaryDto>(mapper.ConfigurationProvider)
            .ToPaginatedAsync(page, pageSize, ct);

        var meta = new StatusListMetaDto<StocktakeStatus>
        {
            StatusCounts = await facetQuery.CountByStatusAsync(s => s.Status, ct),
        };

        return Ok(paginated.WithMeta(meta));
    }

    // ── GET single ────────────────────────────────────────────────────────────

    /// <summary>Get full stocktake details including counted nodes and their items.</summary>
    /// <remarks>
    /// Errors: 404 <c>stocktakeNotFound</c>; 403 <c>permissionDenied</c> without a view permission, or 403
    /// <c>stocktakeNotAssignedToWarehouse</c> when only <c>stocktakes.view_assigned</c> is held and the
    /// document belongs to another warehouse; 401 <c>tokenInvalid</c> for an unresolvable user.
    /// </remarks>
    [HttpGet("{id:guid}")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct = default)
    {
        var (stocktake, error) = await LoadStocktakeWithViewAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var dto = await BuildDtoAsync(stocktake!, ct);
        dto.StageActors = await stageActors.GetAsync(AppEntityType.Stocktake, id,
            [
                new(nameof(dto.CreatedAt), dto.CreatedAt),
                new(nameof(dto.StartedAt), dto.StartedAt, StocktakeActions.Started),
                new(nameof(dto.FinishedAt), dto.FinishedAt, StocktakeActions.Finished),
                new(nameof(dto.CanceledAt), dto.CanceledAt, StocktakeActions.Canceled),
            ], ct);
        return Ok(dto);
    }

    // ── POST create ───────────────────────────────────────────────────────────

    /// <summary>Create a new stocktake. Always starts in Draft status.</summary>
    /// <remarks>
    /// Body: <c>CreateStocktakeRequest</c> — warehouseId (required), name, notes, type, plannedDate.
    /// Errors: 422 <c>warehouseNotFound</c> for an unknown warehouse; 422 <c>validationError</c> on
    /// <c>plannedDate</c> when <c>type</c> is <c>Scheduled</c> and no date is given; 403
    /// <c>permissionDenied</c> without <c>stocktakes.edit</c>/<c>stocktakes.edit_assigned</c>, or 403
    /// <c>stocktakeNotAssignedToWarehouse</c> when only the <c>_assigned</c> permission is held and the target
    /// warehouse is not assigned.
    /// </remarks>
    [HttpPost]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateStocktakeRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var warehouse = await db.Warehouses.FindAsync([request.WarehouseId], ct);
        if (warehouse is null)
            return UnprocessableEntity("warehouseId", ErrorCode.WarehouseNotFound, "Warehouse not found.");

        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, request.WarehouseId, ct)) is { } denied)
            return denied;

        var isScheduled = request.Type == StocktakeType.Scheduled;

        if (isScheduled && request.PlannedDate is null)
            return UnprocessableEntity("plannedDate", ErrorCode.ValidationError,
                "Planned date is required for a scheduled stocktake.");

        var stocktake = new Stocktake
        {
            Id          = Guid.NewGuid(),
            Name        = request.Name,
            Notes       = request.Notes,
            WarehouseId = request.WarehouseId,
            CreatedById = GetCurrentUserId(),
            CreatedAt   = DateTime.UtcNow,
            Status      = StocktakeStatus.Draft,
            Type        = request.Type,
            PlannedDate = isScheduled ? request.PlannedDate : null,
        };

        db.Stocktakes.Add(stocktake);
        await db.SaveChangesAsync(ct);

        await db.Entry(stocktake).Reference(s => s.Warehouse).LoadAsync(ct);

        var dto = mapper.Map<StocktakeDto>(stocktake);
        await changeLog.CompareAndSaveToChangelog(null, dto);

        return CreatedAtAction(nameof(GetById), new { id = stocktake.Id }, dto);
    }

    // ── PATCH update ──────────────────────────────────────────────────────────

    /// <summary>
    /// Update stocktake name, notes, type and planned date. Allowed while the document is still open;
    /// type and planned date freeze once counting has started.
    /// </summary>
    /// <remarks>
    /// Planned, Draft or InProgress only. Errors:
    /// <list type="bullet">
    ///   <item>404 <c>stocktakeNotFound</c></item>
    ///   <item>422 <c>stocktakeInvalidStatusTransition</c> — the document is Finished or Canceled, or
    ///     <c>type</c>/<c>plannedDate</c> is sent while it is InProgress (field <c>type</c>)</item>
    ///   <item>422 <c>validationError</c> — <c>plannedDate</c> sent without <c>type</c>, or <c>type</c> is
    ///     <c>Scheduled</c> with no <c>plannedDate</c></item>
    ///   <item>403 <c>permissionDenied</c> / <c>stocktakeNotAssignedToWarehouse</c> (edit access)</item>
    ///   <item>409 <c>entityLocked</c> — another request is changing the stocktake; nothing was written</item>
    /// </list>
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPatch("{id:guid}")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateStocktakeRequest request,
        CancellationToken ct = default)
    {
        var (stocktake, error) = await LoadStocktakeWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        if (stocktake!.Status is not (StocktakeStatus.Planned or StocktakeStatus.Draft or StocktakeStatus.InProgress))
            return UnprocessableEntity("root", ErrorCode.StocktakeInvalidStatusTransition,
                "Stocktake can only be updated while it is open.");

        var sendsPlanning = request.Type is not null || request.PlannedDate is not null;

        if (sendsPlanning && stocktake.Status is not (StocktakeStatus.Planned or StocktakeStatus.Draft))
            return UnprocessableEntity("type", ErrorCode.StocktakeInvalidStatusTransition,
                "Planning can only be changed while the stocktake is Planned or Draft.");

        // plannedDate belongs to type — patching it alone would leave the pair ambiguous
        if (sendsPlanning && request.Type is null)
            return UnprocessableEntity("type", ErrorCode.ValidationError,
                "Planned date cannot be changed without sending the type.");

        if (sendsPlanning && request.Type == StocktakeType.Scheduled && request.PlannedDate is null)
            return UnprocessableEntity("plannedDate", ErrorCode.ValidationError,
                "Planned date is required for a scheduled stocktake.");

        var before = await BuildDtoAsync(stocktake, ct);

        stocktake.Name  = request.Name;
        stocktake.Notes = request.Notes;

        if (sendsPlanning)
        {
            stocktake.Type        = request.Type!.Value;
            stocktake.PlannedDate = request.Type == StocktakeType.Scheduled ? request.PlannedDate : null;

            // Planned only makes sense for a scheduled document
            if (stocktake.Status == StocktakeStatus.Planned && request.Type != StocktakeType.Scheduled)
                stocktake.Status = StocktakeStatus.Draft;
        }

        await db.SaveChangesAsync(ct);

        var after = await BuildDtoAsync(stocktake, ct);
        await changeLog.CompareAndSaveToChangelog(before, after);

        return Ok(after);
    }

    // ── PATCH attachments ────────────────────────────────────────────────────

    /// <summary>Update the stocktake's attachments. Allowed in any status.</summary>
    /// <remarks>
    /// Errors: 404 <c>stocktakeNotFound</c>; 422 <c>dataFileNotFound</c> (field <c>attachments</c>) for
    /// an unknown attachment id; 403 <c>permissionDenied</c> / <c>stocktakeNotAssignedToWarehouse</c>
    /// (edit access); 409 <c>entityLocked</c> when another request is changing the stocktake — nothing was written.
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPatch("{id:guid}/attachments")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateAttachments(Guid id, [FromBody] UpdateAttachmentsRequest request,
        CancellationToken ct = default)
    {
        var (stocktake, error) = await LoadStocktakeWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var before = await BuildDtoAsync(stocktake!, ct);

        var problem = await fileBinding.BindListAsync(request.Attachments, stocktake!.Images,
            db.StocktakeImages, setOwner: img => img.StocktakeId = stocktake.Id, field: "attachments", ct);
        if (problem is not null) return Problem(problem);

        await db.SaveChangesAsync(ct);

        var after = await BuildDtoAsync(stocktake, ct);
        await changeLog.CompareAndSaveToChangelog(before, after);

        return Ok(after);
    }

    // ── PATCH tags ───────────────────────────────────────────────────────────

    /// <summary>Replace the stocktake's tags. Allowed in any status.</summary>
    /// <remarks>
    /// Body: <c>UpdateTagsRequest</c> — the full tag id set; unknown ids are ignored. Errors: 404
    /// <c>stocktakeNotFound</c>; 403 <c>permissionDenied</c> / <c>stocktakeNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the stocktake — nothing was written.
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPatch("{id:guid}/tags")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateTags(Guid id, [FromBody] UpdateTagsRequest request,
        CancellationToken ct = default)
    {
        var (stocktake, error) = await LoadStocktakeWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var before = await BuildDtoAsync(stocktake!, ct);

        var newTags = await db.StocktakeTags.Where(t => request.Tags.Contains(t.Id)).ToListAsync(ct);
        stocktake!.Tags.Clear();
        foreach (var tag in newTags)
            stocktake.Tags.Add(tag);

        await db.SaveChangesAsync(ct);

        var after = await BuildDtoAsync(stocktake, ct);
        await changeLog.CompareAndSaveToChangelog(before, after);

        return Ok(after);
    }

    // ── DELETE ────────────────────────────────────────────────────────────────

    /// <summary>Delete a stocktake. Only allowed in Planned or Draft status.</summary>
    /// <remarks>
    /// Errors: 404 <c>stocktakeNotFound</c>; 422 <c>stocktakeInvalidStatusTransition</c> outside Planned or
    /// Draft; 403 <c>permissionDenied</c> / <c>stocktakeNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the stocktake — nothing was written.
    /// </remarks>
    [LocksEntity<Stocktake>(ForDelete = true)]
    [HttpDelete("{id:guid}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        var (stocktake, error) = await LoadStocktakeWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        if (stocktake!.Status is not (StocktakeStatus.Planned or StocktakeStatus.Draft))
            return UnprocessableEntity("root", ErrorCode.StocktakeInvalidStatusTransition,
                "Only Planned or Draft stocktakes can be deleted.");

        var dto = await BuildDtoAsync(stocktake, ct);

        db.Stocktakes.Remove(stocktake);
        await db.SaveChangesAsync(ct);

        await changeLog.CompareAndSaveToChangelog(dto, null);

        return NoContent();
    }

    // ── PUT nodes sync ────────────────────────────────────────────────────────

    /// <summary>
    /// Replace the set of counted cells. Cells already in scope keep their counted items; dropping a
    /// cell discards its lines.
    /// </summary>
    /// <remarks>
    /// Planned, Draft or InProgress only. Errors:
    /// <list type="bullet">
    ///   <item>404 <c>stocktakeNotFound</c></item>
    ///   <item>422 <c>stocktakeInvalidStatusTransition</c> — the document is Finished or Canceled</item>
    ///   <item>422 <c>validationError</c> — a node id repeated in <c>nodeIds</c></item>
    ///   <item>422 <c>storagePlaceNodeNotFound</c> — a node does not belong to this warehouse
    ///     (field <c>nodeIds[i]</c>)</item>
    ///   <item>422 <c>stocktakeNodeAlreadyInProgress</c> — only while InProgress, when a newly added cell is
    ///     already being counted in another InProgress stocktake; <c>args: { nodeId }</c>. A cell may sit in
    ///     any number of Draft or Planned scopes</item>
    ///   <item>403 <c>permissionDenied</c> / <c>stocktakeNotAssignedToWarehouse</c> (edit access)</item>
    ///   <item>409 <c>entityLocked</c> — another request is changing the stocktake; nothing was written</item>
    /// </list>
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPut("{id:guid}/nodes")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SyncNodes(Guid id, [FromBody] SyncStocktakeNodesRequest request,
        CancellationToken ct = default)
    {
        var (stocktake, error) = await LoadStocktakeWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        if (stocktake!.Status is not (StocktakeStatus.Planned or StocktakeStatus.Draft or StocktakeStatus.InProgress))
            return UnprocessableEntity("root", ErrorCode.StocktakeInvalidStatusTransition,
                "Scope can only be changed while the stocktake is open.");

        var requestedIds = request.NodeIds.ToList();

        var duplicates = requestedIds.GroupBy(x => x).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Count > 0)
            return UnprocessableEntity("nodeIds", ErrorCode.ValidationError, "Duplicate storage nodes in request.");

        var validIds = await db.StoragePlacesNodes
            .Where(n => requestedIds.Contains(n.Id) && n.RootStoragePlace.WarehouseId == stocktake.WarehouseId)
            .Select(n => n.Id)
            .ToListAsync(ct);

        for (var i = 0; i < requestedIds.Count; i++)
            if (!validIds.Contains(requestedIds[i]))
                return UnprocessableEntity($"nodeIds[{i}]", ErrorCode.StoragePlaceNodeNotFound,
                    $"Storage node '{requestedIds[i]}' not found in this warehouse.");

        // A cell may sit in several drafts at once — only two running counts clash
        var addedIds = requestedIds.Except(stocktake.Nodes.Select(n => n.StoragePlaceNodeId)).ToList();

        if (stocktake.Status == StocktakeStatus.InProgress)
        {
            var conflict = await stocktakes.FindNodeCountedElsewhereAsync(id, addedIds, ct);
            if (conflict is not null) return Problem(conflict);
        }

        var before = await BuildDtoAsync(stocktake, ct);

        var removed = stocktake.Nodes.Where(n => !requestedIds.Contains(n.StoragePlaceNodeId)).ToList();
        db.StocktakeNodes.RemoveRange(removed);
        foreach (var node in removed) stocktake.Nodes.Remove(node);

        foreach (var nodeId in addedIds)
            db.StocktakeNodes.Add(new StocktakeNode
            {
                Id                 = Guid.NewGuid(),
                StocktakeId        = stocktake.Id,
                StoragePlaceNodeId = nodeId,
            });

        await db.SaveChangesAsync(ct);

        var after = await ReloadDtoAsync(id, ct);
        await changeLog.CompareAndSaveToChangelog(before, after, StocktakeActions.NodesSynced);

        return Ok(after);
    }

    // ── GET node stock ────────────────────────────────────────────────────────

    /// <summary>
    /// Live stock of one cell in the scope, used to pre-populate the counting screen. Served here
    /// rather than through the inventory endpoints so counting does not require warehouse permissions.
    /// </summary>
    /// <remarks>
    /// Errors: 404 <c>stocktakeNotFound</c>; 404 <c>stocktakeNodeNotFound</c> when the cell is not in this
    /// document's scope; 403 <c>permissionDenied</c> / <c>stocktakeNotAssignedToWarehouse</c> (view access);
    /// 401 <c>tokenInvalid</c>.
    /// </remarks>
    [HttpGet("{id:guid}/nodes/{nodeId:guid}/stock")]
    [Authorize]
    [ProducesResponseType<StocktakeNodeStockDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetNodeStock(Guid id, Guid nodeId, CancellationToken ct = default)
    {
        var (stocktake, error) = await LoadStocktakeWithViewAccessAsync(id, ct);
        if (error is not null) return error;

        if (stocktake!.Nodes.All(n => n.StoragePlaceNodeId != nodeId))
            return NotFound(ErrorCode.StocktakeNodeNotFound, "Storage node is not part of this stocktake.");

        var groups = await db.StoragePlacesNodesItemsGroups
            .Where(g => g.StoragePlaceNodeId == nodeId && g.Count > 0)
            .Include(g => g.CatalogItem).ThenInclude(c => c.Group)
            .ToListAsync(ct);

        var standard = groups
            .OrderLikeCatalog(g => g.CatalogItem)
            .ThenBy(g => g.CatalogItemId)
            .Select(g => new StocktakeNodeStandardStockDto
            {
                CatalogItemId   = g.CatalogItemId,
                CatalogItem     = mapper.Map<CatalogItemSummaryDto>(g.CatalogItem),
                CatalogItemName = g.CatalogItem.FullName,
                Expected        = g.Count,
            })
            .ToList();

        var unitItems = await db.InventoryItems.OfType<UnitInventoryItem>()
            .Where(u => u.StoragePlaceNodeId == nodeId)
            .Include(u => u.CatalogItem).ThenInclude(c => c.Group)
            .ToListAsync(ct);

        // natural inventory-number order has no SQL equivalent, so both lists sort in memory with one comparer
        var units = unitItems
            .OrderLikeCatalog(u => u.CatalogItem)
            .ThenBy(u => u.CatalogItemId)
            .ThenBy(u => u.InventoryNumber, SortExtensions.InventoryNumberComparer)
            .Select(u => new StocktakeNodeUnitStockDto
            {
                UnitInventoryItemId = u.Id,
                InventoryNumber     = u.InventoryNumber,
                CatalogItemId       = u.CatalogItemId,
                CatalogItem         = mapper.Map<CatalogItemSummaryDto>(u.CatalogItem),
                CatalogItemName     = u.CatalogItem.FullName,
            })
            .ToList();

        var nodeById = await LoadWarehouseNodesAsync(stocktake.WarehouseId, ct);

        return Ok(new StocktakeNodeStockDto
        {
            StoragePlaceNodeId = nodeId,
            NodePath = nodeById.TryGetValue(nodeId, out var node)
                ? StoragePlaceNodeHelper.BuildPath(node, nodeById)
                : [],
            Standard = standard,
            Units    = units,
        });
    }

    // ── PUT items sync ────────────────────────────────────────────────────────

    /// <summary>
    /// Replace the counted lines of one cell. Scoped to a single cell so accordions save independently.
    /// </summary>
    /// <remarks>
    /// InProgress status only. Errors:
    /// <list type="bullet">
    ///   <item>404 <c>stocktakeNotFound</c>; 404 <c>stocktakeNodeNotFound</c> when the cell is not in scope</item>
    ///   <item>422 <c>stocktakeInvalidStatusTransition</c> — the document is not InProgress</item>
    ///   <item>422 <c>catalogItemNotFound</c> — unknown <c>catalogItemId</c> (field <c>items[i].catalogItemId</c>)</item>
    ///   <item>422 <c>validationError</c> — line kind does not match the catalog item type, a standard line
    ///     carries an inventory number, or a standard item / inventory number is repeated in the request</item>
    ///   <item>422 <c>outOfRange</c> — negative standard quantity, or a unit quantity outside 0..1</item>
    ///   <item>422 <c>required</c> — a unit line without an inventory number</item>
    ///   <item>422 <c>stocktakeUnitItemInAnotherWarehouse</c> — a claimed serial is booked in another
    ///     warehouse; <c>args: { inventoryNumber }</c>. Takes precedence over the clash below</item>
    ///   <item>422 <c>stocktakeUnitCountedTwice</c> — the same serial is claimed found in another InProgress
    ///     stocktake (<c>args: { inventoryNumber, stocktakeId, stocktakeNumber }</c>) or in another cell of
    ///     this document (<c>args: { inventoryNumber }</c>). Surpluses count too</item>
    ///   <item>403 <c>permissionDenied</c> / <c>stocktakeNotAssignedToWarehouse</c> (edit access)</item>
    ///   <item>409 <c>entityLocked</c> — another request is changing the stocktake; nothing was written</item>
    /// </list>
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPut("{id:guid}/nodes/{nodeId:guid}/items")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SyncNodeItems(Guid id, Guid nodeId,
        [FromBody] IReadOnlyList<StocktakeItemRequest> items, CancellationToken ct = default)
    {
        var (stocktake, error) = await LoadStocktakeWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        if (stocktake!.Status != StocktakeStatus.InProgress)
            return UnprocessableEntity("root", ErrorCode.StocktakeInvalidStatusTransition,
                "Counted items can only be edited while the stocktake is in progress.");

        var scopeNode = stocktake.Nodes.FirstOrDefault(n => n.StoragePlaceNodeId == nodeId);
        if (scopeNode is null)
            return NotFound(ErrorCode.StocktakeNodeNotFound, "Storage node is not part of this stocktake.");

        // The counted-twice check reads other stocktakes, so two documents claiming one serial wait for each
        // other; keyed by number, since a surplus serial may have no inventory row to lock.
        await locks.LockKeysAsync("stocktake-unit", items
            .Where(i => i.Kind == StocktakeItemKind.Unit)
            .Select(i => i.InventoryNumber?.Trim())
            .OfType<string>()
            .Where(n => n.Length > 0), ct);

        var validation = await ValidateNodeItemsAsync(stocktake, nodeId, items, ct);
        if (validation is not null) return validation;

        var before = await BuildDtoAsync(stocktake, ct);

        db.StocktakeItems.RemoveRange(scopeNode.Items);
        scopeNode.Items.Clear();

        foreach (var req in items)
        {
            var number = req.InventoryNumber?.Trim();
            var unitId = req.Kind == StocktakeItemKind.Unit
                ? await ResolveUnitIdAsync(req.CatalogItemId, number!, ct)
                : null;

            db.StocktakeItems.Add(new StocktakeItem
            {
                Id                  = Guid.NewGuid(),
                StocktakeNodeId     = scopeNode.Id,
                Kind                = req.Kind,
                CatalogItemId       = req.CatalogItemId,
                CountedQuantity     = req.CountedQuantity,
                InventoryNumber     = req.Kind == StocktakeItemKind.Unit ? number : null,
                UnitInventoryItemId = unitId,
                Notes               = req.Notes,
            });
        }

        await db.SaveChangesAsync(ct);

        var after = await ReloadDtoAsync(id, ct);
        await changeLog.CompareAndSaveToChangelog(before, after, StocktakeActions.ItemsSynced);

        return Ok(after);
    }

    private async Task<IActionResult?> ValidateNodeItemsAsync(
        Stocktake stocktake, Guid nodeId, IReadOnlyList<StocktakeItemRequest> items, CancellationToken ct)
    {
        var catalogIds = items.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalogTypes = await db.CatalogItems
            .Where(c => catalogIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Type, ct);

        for (var i = 0; i < items.Count; i++)
        {
            var req = items[i];
            var prefix = $"items[{i}]";

            if (!catalogTypes.TryGetValue(req.CatalogItemId, out var type))
                return UnprocessableEntity($"{prefix}.catalogItemId", ErrorCode.CatalogItemNotFound,
                    $"Catalog item '{req.CatalogItemId}' not found.");

            if (req.Kind == StocktakeItemKind.Standard)
            {
                if (type != CatalogItemType.Standard)
                    return UnprocessableEntity($"{prefix}.catalogItemId", ErrorCode.ValidationError,
                        "Standard lines require a standard catalog item.");

                if (req.CountedQuantity < 0)
                    return UnprocessableEntity($"{prefix}.countedQuantity", ErrorCode.OutOfRange,
                        "Counted quantity cannot be negative.");

                if (!string.IsNullOrWhiteSpace(req.InventoryNumber))
                    return UnprocessableEntity($"{prefix}.inventoryNumber", ErrorCode.ValidationError,
                        "Standard lines must not carry an inventory number.");
            }
            else
            {
                if (type != CatalogItemType.Unit)
                    return UnprocessableEntity($"{prefix}.catalogItemId", ErrorCode.ValidationError,
                        "Unit lines require a unit catalog item.");

                if (string.IsNullOrWhiteSpace(req.InventoryNumber))
                    return UnprocessableEntity($"{prefix}.inventoryNumber", ErrorCode.Required,
                        "Inventory number is required for unit lines.");

                if (req.CountedQuantity is < 0 or > 1)
                    return UnprocessableEntity($"{prefix}.countedQuantity", ErrorCode.OutOfRange,
                        "Unit lines can only be counted as 0 or 1.");
            }
        }

        var standardDuplicates = items
            .Where(x => x.Kind == StocktakeItemKind.Standard)
            .GroupBy(x => x.CatalogItemId)
            .Any(g => g.Count() > 1);
        if (standardDuplicates)
            return UnprocessableEntity("root", ErrorCode.ValidationError,
                "Duplicate standard item in request.");

        var unitDuplicates = items
            .Where(x => x.Kind == StocktakeItemKind.Unit)
            .GroupBy(x => (x.CatalogItemId, x.InventoryNumber?.Trim()))
            .Any(g => g.Count() > 1);
        if (unitDuplicates)
            return UnprocessableEntity("root", ErrorCode.ValidationError,
                "Duplicate inventory number in request.");

        return await ValidateUnitsAgainstDocumentAsync(stocktake, nodeId, items, ct);
    }

    /// <summary>Cross-cell checks: a serial belongs to this warehouse and is claimed found only once.</summary>
    private async Task<IActionResult?> ValidateUnitsAgainstDocumentAsync(
        Stocktake stocktake, Guid nodeId, IReadOnlyList<StocktakeItemRequest> items, CancellationToken ct)
    {
        var claimed = items
            .Where(i => i.Kind == StocktakeItemKind.Unit && i.CountedQuantity > 0)
            .Select(i => (i.CatalogItemId, Number: i.InventoryNumber!.Trim()))
            .ToList();

        if (claimed.Count == 0) return null;

        var numbers = claimed.Select(c => c.Number).ToList();
        var units = await db.InventoryItems.OfType<UnitInventoryItem>()
            .Where(u => numbers.Contains(u.InventoryNumber))
            .Select(u => new
            {
                u.Id,
                u.InventoryNumber,
                u.CatalogItemId,
                u.StoragePlaceNodeId,
                WarehouseId = u.StoragePlaceNodeId == null
                    ? (Guid?)null
                    : u.StoragePlaceNode!.RootStoragePlace.WarehouseId,
            })
            .ToListAsync(ct);

        // Same serial in two running counts: whichever finishes last decides where it lands, and the
        // other document keeps a phantom shortage. Surpluses count too — both would create the unit.
        var claimedInOtherCounts = await db.StocktakeItems
            .Where(i => i.Kind == StocktakeItemKind.Unit
                        && i.CountedQuantity > 0
                        && i.InventoryNumber != null
                        && numbers.Contains(i.InventoryNumber)
                        && i.StocktakeNode.StocktakeId != stocktake.Id
                        && i.StocktakeNode.Stocktake.Status == StocktakeStatus.InProgress)
            .Select(i => new
            {
                i.CatalogItemId,
                i.InventoryNumber,
                StocktakeId = i.StocktakeNode.StocktakeId,
                i.StocktakeNode.Stocktake.Number,
            })
            .ToListAsync(ct);

        foreach (var (catalogItemId, number) in claimed)
        {
            var unit = units.FirstOrDefault(u => u.CatalogItemId == catalogItemId && u.InventoryNumber == number);

            // Checked before the parallel-count clash: a foreign warehouse is the more permanent reason
            if (unit?.WarehouseId is { } warehouseId && warehouseId != stocktake.WarehouseId)
                return UnprocessableEntity("root", ErrorCode.StocktakeUnitItemInAnotherWarehouse,
                    $"Inventory number '{number}' belongs to another warehouse.",
                    new Dictionary<string, object> { ["inventoryNumber"] = number });

            var other = claimedInOtherCounts
                .FirstOrDefault(i => i.CatalogItemId == catalogItemId && i.InventoryNumber == number);

            if (other is not null)
                return UnprocessableEntity("root", ErrorCode.StocktakeUnitCountedTwice,
                    $"Inventory number '{number}' is already counted in stocktake #{other.Number}.",
                    new Dictionary<string, object>
                    {
                        ["inventoryNumber"] = number,
                        ["stocktakeId"]     = other.StocktakeId,
                        ["stocktakeNumber"] = other.Number,
                    });

            if (unit is null) continue;

            // The same serial claimed found in two cells would make the finish order ambiguous
            var claimedElsewhere = stocktake.Nodes
                .Where(n => n.StoragePlaceNodeId != nodeId)
                .SelectMany(n => n.Items)
                .Any(i => i.Kind == StocktakeItemKind.Unit
                          && i.CountedQuantity > 0
                          && i.CatalogItemId == catalogItemId
                          && i.InventoryNumber == number);

            if (claimedElsewhere)
                return UnprocessableEntity("root", ErrorCode.StocktakeUnitCountedTwice,
                    $"Inventory number '{number}' is already counted in another cell of this stocktake.",
                    new Dictionary<string, object> { ["inventoryNumber"] = number });
        }

        return null;
    }

    private async Task<Guid?> ResolveUnitIdAsync(Guid catalogItemId, string inventoryNumber, CancellationToken ct) =>
        await db.InventoryItems.OfType<UnitInventoryItem>()
            .Where(u => u.CatalogItemId == catalogItemId && u.InventoryNumber == inventoryNumber)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(ct);

    // ── Status transitions ────────────────────────────────────────────────────

    /// <summary>Put a scheduled document on the calendar. Draft → Planned.</summary>
    /// <remarks>
    /// Draft status only. Errors: 404 <c>stocktakeNotFound</c>; 422
    /// <c>stocktakeInvalidStatusTransition</c> from any other status; 422 <c>validationError</c> on
    /// <c>plannedDate</c> when the document is not <c>Scheduled</c> or has no planned date; 422
    /// <c>stocktakeHasNoNodes</c> when the scope is empty; 403 <c>permissionDenied</c> /
    /// <c>stocktakeNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the stocktake — nothing was written.
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPost("{id:guid}/schedule")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Schedule(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, StocktakeTransition.Schedule, ct);

    /// <summary>Return a scheduled document to work. Planned → Draft.</summary>
    /// <remarks>
    /// Planned status only. Errors: 404 <c>stocktakeNotFound</c>; 422
    /// <c>stocktakeInvalidStatusTransition</c> from any other status; 403 <c>permissionDenied</c> /
    /// <c>stocktakeNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the stocktake — nothing was written.
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPost("{id:guid}/to-draft")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> ToDraft(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, StocktakeTransition.ToDraft, ct);

    /// <summary>Start counting. Draft or Planned → InProgress.</summary>
    /// <remarks>
    /// Draft or Planned only. Errors: 404 <c>stocktakeNotFound</c>; 422
    /// <c>stocktakeInvalidStatusTransition</c> from any other status; 422 <c>stocktakeHasNoNodes</c> when the
    /// scope is empty; 422 <c>stocktakeNodeAlreadyInProgress</c> when a cell in scope is already being counted
    /// in another InProgress stocktake, <c>args: { nodeId }</c>; 403 <c>permissionDenied</c> /
    /// <c>stocktakeNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the stocktake — nothing was written.
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPost("{id:guid}/start")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Start(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, StocktakeTransition.Start, ct);

    /// <summary>Return to scope editing. InProgress → Draft. Counted lines are kept.</summary>
    /// <remarks>
    /// InProgress status only. Errors: 404 <c>stocktakeNotFound</c>; 422
    /// <c>stocktakeInvalidStatusTransition</c> from any other status; 403 <c>permissionDenied</c> /
    /// <c>stocktakeNotAssignedToWarehouse</c> (edit access);
    /// 409 <c>entityLocked</c> when another request is changing the stocktake — nothing was written.
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPost("{id:guid}/revert")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Revert(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, StocktakeTransition.Revert, ct);

    /// <summary>Cancel the stocktake without touching stock.</summary>
    /// <remarks>
    /// Errors: 404 <c>stocktakeNotFound</c>; 422 <c>stocktakeInvalidStatusTransition</c> from a terminal
    /// status (Finished or Canceled); 403 <c>permissionDenied</c> / <c>stocktakeNotAssignedToWarehouse</c>
    /// (edit access); 409 <c>entityLocked</c> when another request is changing the stocktake — nothing was written.
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPost("{id:guid}/cancel")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Cancel(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, StocktakeTransition.Cancel, ct);

    // ── POST batch-transition ─────────────────────────────────────────────────

    /// <summary>Apply one transition to several stocktakes in one request, with partial-success semantics.</summary>
    /// <remarks>
    /// Body: <c>BatchStocktakeTransitionRequest</c> — <c>ids</c> (duplicates are collapsed) and <c>transition</c>
    /// (<c>schedule</c>, <c>toDraft</c>, <c>start</c>, <c>revert</c>, <c>cancel</c>). <c>finish</c> is rejected
    /// with 422 <c>validationError</c> (field <c>transition</c>), since it applies the count to stock and is run
    /// from the document's own page. Each stocktake goes through the same checks as its single-document
    /// endpoint and is saved on its own, in request order — so of two documents sharing a cell, <c>start</c>
    /// succeeds for the first and fails the second with <c>stocktakeNodeAlreadyInProgress</c>. The answer is
    /// always 200 with <c>DocumentBatchTransitionResponse</c> — successful ids in <c>transitionedIds</c>, the rest
    /// in <c>failedItems</c> as <c>{ id, number, error }</c>. A stocktake that does not exist or lies outside the
    /// caller's edit access fails as <c>stocktakeNotFound</c> with a null <c>number</c>.
    /// 409 <c>entityLocked</c> when another request is changing one of the stocktakes — nothing was written.
    /// Requires <c>stocktakes.edit</c> or <c>stocktakes.edit_assigned</c>.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-transition")]
    [Authorize]
    [ProducesResponseType<DocumentBatchTransitionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BatchTransition(
        [FromBody] BatchStocktakeTransitionRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        if (request.Transition == StocktakeTransition.Finish)
            return UnprocessableEntity("transition", ErrorCode.ValidationError,
                "Stocktakes cannot be finished in a batch.");

        await locks.LockManyAsync<Stocktake>(request.Ids, ct);

        // Each Start locks its own cells; taking every cell of the batch up front in one sorted pass keeps two
        // batches over crossing cells from locking them in opposite orders.
        if (request.Transition == StocktakeTransition.Start)
            await locks.LockManyAsync<StoragePlaceNode>(await db.StocktakeNodes
                .Where(n => request.Ids.Contains(n.StocktakeId))
                .Select(n => n.StoragePlaceNodeId)
                .ToListAsync(ct), ct);

        var editable = stocktakes.WithDetails(await Rule.QueryAsync(User, AccessLevel.Edit, ct), includeItems: true);

        return Ok(await batch.TransitionAsync(
            editable, request.Ids,
            document => stocktakes.TransitionAsync(document, request.Transition, ct),
            new DocumentBatchChangelog<Stocktake, StocktakeDto>(changeLog, MapWithNodes),
            ActionFor(request.Transition),
            AppProblems.NotFound(ErrorCode.StocktakeNotFound, "Stocktake not found."),
            ct));
    }

    // ── POST batch-update-tags ────────────────────────────────────────────────

    /// <summary>Add or remove one tag on several stocktakes in one request, all or nothing. Allowed in any status.</summary>
    /// <remarks>
    /// Body: <c>BatchUpdateTagsRequest</c> — <c>ids</c> (duplicates are collapsed), <c>tagId</c> and
    /// <c>operation</c> (<c>add</c> / <c>remove</c>). Nothing is written unless every stocktake passes: 422
    /// <c>tagNotFound</c> (field <c>tagId</c>) for an unknown tag, 404 <c>stocktakeNotFound</c> when any
    /// stocktake does not exist or lies outside the caller's edit access — args <c>count</c> (every rejected id)
    /// and <c>stocktakeNumbers</c> (only those the caller can view, ascending). Stocktakes that already have (or
    /// already lack) the tag are left untouched and get no changelog entry. Answers 204.
    /// 409 <c>entityLocked</c> when another request is changing one of the stocktakes — nothing was written.
    /// Requires <c>stocktakes.edit</c> or <c>stocktakes.edit_assigned</c>.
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

        await locks.LockManyAsync<Stocktake>(request.Ids, ct);

        var problem = await batch.UpdateTagsAsync(
            stocktakes.WithDetails(await Rule.QueryAsync(User, AccessLevel.Edit, ct), includeItems: true),
            await Rule.QueryAsync(User, AccessLevel.View, ct),
            db.StocktakeTags,
            request,
            new DocumentBatchChangelog<Stocktake, StocktakeDto>(changeLog, MapWithNodes),
            new DocumentBatchNotFound(ErrorCode.StocktakeNotFound, "stocktakeNumbers", "stocktakes"),
            ct);

        return problem is null ? NoContent() : Problem(problem);
    }

    private async Task<IActionResult> TransitionAsync(Guid id, StocktakeTransition transition, CancellationToken ct)
    {
        var (stocktake, error) = await LoadStocktakeWithEditAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var before = await BuildDtoAsync(stocktake!, ct);

        if (await stocktakes.TransitionAsync(stocktake!, transition, ct) is { } problem)
            return Problem(problem);

        var after = transition == StocktakeTransition.Finish
            ? await ReloadDtoAsync(id, ct)
            : await BuildDtoAsync(stocktake!, ct);
        await changeLog.CompareAndSaveToChangelog(before, after, ActionFor(transition));

        return Ok(after);
    }

    private static string ActionFor(StocktakeTransition transition) => transition switch
    {
        StocktakeTransition.Schedule => StocktakeActions.Scheduled,
        StocktakeTransition.ToDraft  => StocktakeActions.MovedToDraft,
        StocktakeTransition.Start    => StocktakeActions.Started,
        StocktakeTransition.Revert   => StocktakeActions.Reverted,
        StocktakeTransition.Finish   => StocktakeActions.Finished,
        StocktakeTransition.Cancel   => StocktakeActions.Canceled,
        _ => throw new ArgumentOutOfRangeException(nameof(transition), transition, null),
    };

    // ── GET differences ───────────────────────────────────────────────────────

    /// <summary>
    /// What finishing would do, computed against live stock without mutating anything. The finish
    /// endpoint applies the very same plan.
    /// </summary>
    /// <remarks>
    /// Read-only, so blocking conditions come back inside the plan rather than as errors. Errors: 404
    /// <c>stocktakeNotFound</c>; 403 <c>permissionDenied</c> / <c>stocktakeNotAssignedToWarehouse</c>
    /// (view access); 401 <c>tokenInvalid</c>.
    /// </remarks>
    [HttpGet("{id:guid}/differences")]
    [Authorize]
    [ProducesResponseType<StocktakeDifferencesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDifferences(Guid id, CancellationToken ct = default)
    {
        var (stocktake, error) = await LoadStocktakeWithViewAccessAsync(id, ct, includeItems: true);
        if (error is not null) return error;

        var plan = await diffCalculator.BuildPlanAsync(stocktake!, ct);
        return Ok(diffCalculator.ToDto(plan));
    }

    // ── POST finish ───────────────────────────────────────────────────────────

    /// <summary>
    /// Apply the count: bring live stock in line with what was counted. InProgress → Finished.
    /// Stock present in a counted cell but absent from the document is treated as counted zero.
    /// </summary>
    /// <remarks>
    /// InProgress status only; the whole plan is applied in one transaction, so any failure leaves stock
    /// untouched. Errors:
    /// <list type="bullet">
    ///   <item>404 <c>stocktakeNotFound</c></item>
    ///   <item>422 <c>stocktakeInvalidStatusTransition</c> — the document is not InProgress</item>
    ///   <item>422 <c>stocktakeHasNoNodes</c> — the scope is empty</item>
    ///   <item>422 <c>stocktakeUnitItemDetached</c> — a found serial is held by an active assembly
    ///     fulfillment; reported by the plan before anything is applied</item>
    ///   <item>422 <c>stocktakeUnitItemInAnotherWarehouse</c> — a counted serial is booked in another
    ///     warehouse; also reported by the plan</item>
    ///   <item>422 <c>insufficientInventory</c> — a shortage line asks for more than the cell holds;
    ///     <c>args: { itemName, requested, available, missing, path }</c></item>
    ///   <item>422 <c>stocktakeConcurrentModification</c> — a serial left its expected node while the finish
    ///     was running; the transaction rolled back</item>
    ///   <item>409 <c>inventoryWriteConflict</c> — concurrent stock writes outlasted the retry budget;
    ///     nothing was written and the request can be repeated</item>
    ///   <item>422 <c>unitInventoryItemNotFound</c> — a unit item disappeared mid-flight</item>
    ///   <item>422 <c>storagePlaceNodeNotFound</c> — a cell in scope no longer exists</item>
    ///   <item>422 <c>unitInventoryItemNumberDuplicate</c> — a surplus serial lost the race against the unique
    ///     index (field <c>inventoryNumber</c>)</item>
    ///   <item>403 <c>permissionDenied</c> / <c>stocktakeNotAssignedToWarehouse</c> (edit access)</item>
    ///   <item>409 <c>entityLocked</c> — another request is changing the stocktake; nothing was written</item>
    /// </list>
    /// </remarks>
    [LocksEntity<Stocktake>]
    [HttpPost("{id:guid}/finish")]
    [Authorize]
    [ProducesResponseType<StocktakeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Finish(Guid id, CancellationToken ct = default) =>
        TransitionAsync(id, StocktakeTransition.Finish, ct);
}
