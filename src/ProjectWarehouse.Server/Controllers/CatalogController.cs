using System.ComponentModel.DataAnnotations;
using AutoMapper;
using AutoMapper.QueryableExtensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Catalog;
using ProjectWarehouse.Server.Models.Tags;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Controllers;

[Route("api/catalog")]
public class CatalogController(
    ApplicationDbContext db,
    IMapper mapper,
    IChangeLogService<CatalogItemDto> changeLog,
    ICatalogService catalogService,
    IDataFileBindingService fileBinding) : AppControllerBase
{
    private const int MaxSelectIds = 500;

    /// <summary>List all catalog item tags, optionally filtered by name.</summary>
    /// <remarks>
    /// Query params: <c>search</c> (optional, fuzzy). Not paginated — ordered by search relevance, then by name.
    /// Requires <c>catalog.view</c>. No error codes beyond 403 <c>permissionDenied</c>.
    /// </remarks>
    [HttpGet("tags")]
    [Authorize(Policy = Permissions.Catalog.View)]
    [ProducesResponseType<IReadOnlyList<CatalogItemTagDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTags([FromQuery] string? search = null, CancellationToken ct = default)
    {
        var tags = await db.CatalogItemTags
            .WhereMatchesSearch(t => t.SearchString, search, fuzzy: true)
            .OrderBySearchRelevance(t => t.SearchString, search, t => t.Name)
            .Select(t => new CatalogItemTagDto { Id = t.Id, Name = t.Name })
            .ToListAsync(ct);

        return Ok(tags);
    }

    /// <summary>Create a new catalog item tag.</summary>
    /// <remarks>
    /// Requires <c>catalog.edit</c>. Body: <c>CreateCatalogItemTagRequest</c> — name (trimmed before saving).
    /// Errors: 422 <c>validationError</c> (field <c>name</c>) when the trimmed name is empty; 422
    /// <c>tagNameDuplicate</c> (field <c>name</c>) when another catalog item tag already has this name; 403
    /// <c>permissionDenied</c>.
    /// </remarks>
    [HttpPost("tags")]
    [Authorize(Policy = Permissions.Catalog.Edit)]
    [ProducesResponseType<CatalogItemTagDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateTag([FromBody] CreateCatalogItemTagRequest request, CancellationToken ct = default)
    {
        var name = request.Name.Trim();
        if (name.Length == 0)
            return UnprocessableEntity("name", ErrorCode.ValidationError, "Tag name cannot be blank.");

        var duplicate = await db.CatalogItemTags.AnyAsync(t => t.Name == name, ct);
        if (duplicate)
            return UnprocessableEntity("name", ErrorCode.TagNameDuplicate, $"A tag named '{name}' already exists.");

        var tag = new CatalogItemTag { Id = Guid.NewGuid(), Name = name };
        db.CatalogItemTags.Add(tag);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (UniqueViolations.IsTagName(e))
        {
            return UnprocessableEntity("name", ErrorCode.TagNameDuplicate, $"A tag named '{name}' already exists.");
        }

        var dto = new CatalogItemTagDto { Id = tag.Id, Name = tag.Name };
        return Created($"/api/catalog/tags/{tag.Id}", dto);
    }

    /// <summary>List all catalog items (paginated, optionally filtered by name).</summary>
    /// <remarks>
    /// Query params: <c>page</c> (default 1), <c>pageSize</c> (default 20, max 200), <c>searchString</c>,
    /// <c>sortBy</c> (default <c>Name</c>), <c>sortOrder</c> (default <c>Asc</c>), <c>itemTypes</c>,
    /// <c>tagIds</c> (any of them), <c>excludedTagIds</c> (none of them), <c>isArchived</c>, <c>whitespaceIssues</c>
    /// (only items counted by <see cref="CatalogListMetaDto.WhitespaceIssueCount"/>). Archived items always sort
    /// last, whatever <c>sortBy</c> says.
    /// Product-group children (<c>groupId != null</c>) are excluded — this is the catalog tree, and a child is
    /// reached through its group. Use <see cref="GetForSelect"/> when children must be pickable.
    /// Requires <c>catalog.view</c>. No error codes beyond 403 <c>permissionDenied</c>.
    /// </remarks>
    [HttpGet]
    [Authorize(Policy = Permissions.Catalog.View)]
    [ProducesResponseType<PaginatedWithMeta<CatalogItemSummaryDto, CatalogListMetaDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        [FromQuery] string? searchString = null,
        [FromQuery] CatalogSortBy sortBy = CatalogSortBy.Name,
        [FromQuery] SortOrder sortOrder = SortOrder.Asc,
        [FromQuery] IReadOnlyList<CatalogItemType>? itemTypes = null,
        [FromQuery] IReadOnlyList<Guid>? tagIds = null,
        [FromQuery] IReadOnlyList<Guid>? excludedTagIds = null,
        [FromQuery] bool? isArchived = null,
        [FromQuery] bool whitespaceIssues = false,
        CancellationToken ct = default)
    {
        var facetQuery = db.CatalogItems
            .Where(c => c.GroupId == null)
            .WhereMatchesSearch(c => c.SearchString, searchString, fuzzy: true);

        if (itemTypes != null && itemTypes.Count > 0)
        {
            facetQuery = facetQuery.Where(c => itemTypes.Contains(c.Type));
        }

        if (tagIds != null && tagIds.Count > 0)
        {
            facetQuery = facetQuery.Where(c => c.Tags.Any(t => tagIds.Contains(t.Id)));
        }

        if (excludedTagIds != null && excludedTagIds.Count > 0)
        {
            facetQuery = facetQuery.Where(c => !c.Tags.Any(t => excludedTagIds.Contains(t.Id)));
        }

        if (isArchived != null)
        {
            facetQuery = facetQuery.Where(c => c.IsArchived == isArchived.Value);
        }

        var baseQuery = whitespaceIssues ? facetQuery.Where(c => c.HasWhitespaceIssues) : facetQuery;

        var orderedQuery = baseQuery
            .OrderBy(c => c.IsArchived);

        var query = sortBy switch
        {
            CatalogSortBy.Article => orderedQuery.ThenSort(c => c.Article, sortOrder).ThenBy(c => c.Id),
            CatalogSortBy.Barcode => orderedQuery.ThenSort(c => c.Barcode, sortOrder).ThenBy(c => c.Id),
            CatalogSortBy.Type    => orderedQuery.ThenSort(c => c.Type, sortOrder).ThenBy(c => c.Id),
            _                     => orderedQuery.ThenSort(c => c.FullName, sortOrder).ThenBy(c => c.Id),
        };

        // one grouping gives both the total and the counter, sparing a COUNT that re-runs the search
        var facets = await facetQuery
            .GroupBy(c => c.HasWhitespaceIssues)
            .Select(g => new { HasIssues = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var issueCount = facets.Where(f => f.HasIssues).Sum(f => f.Count);
        var total = whitespaceIssues ? issueCount : facets.Sum(f => f.Count);

        var paginated = await query
            .ProjectTo<CatalogItemSummaryDto>(mapper.ConfigurationProvider)
            .ToPaginatedAsync(page, pageSize, total, ct);

        return Ok(paginated.WithMeta(new CatalogListMetaDto { WhitespaceIssueCount = issueCount }));
    }

    /// <summary>Get a flat list of catalog items for use in select/autocomplete controls.</summary>
    /// <remarks>
    /// Query params: <c>searchString</c>, <c>types</c>, <c>tagIds</c>, <c>excludedTagIds</c>, <c>take</c> (default 10, max 200).
    /// Unlike <see cref="GetAll"/>, product-group children are included — a picker must be able to reach them.
    /// <c>searchString</c> is fuzzy. Archived items are returned too, always after active ones; within each group
    /// results are ordered by search relevance, then by name.
    /// Requires <c>catalog.view</c>. No error codes beyond 403 <c>permissionDenied</c>.
    /// </remarks>
    [HttpGet("for-select")]
    [Authorize(Policy = Permissions.Catalog.View)]
    [ProducesResponseType<IReadOnlyList<CatalogItemSelectDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetForSelect(
        [FromQuery] string? searchString = null,
        [FromQuery] IReadOnlyList<CatalogItemType>? types = null,
        [FromQuery] IReadOnlyList<Guid>? tagIds = null,
        [FromQuery] IReadOnlyList<Guid>? excludedTagIds = null,
        [FromQuery][Range(1, 200)] int take = 10,
        CancellationToken ct = default)
    {
        var query = db.CatalogItems
            .WhereMatchesSearch(c => c.SearchString, searchString, fuzzy: true);

        if (types != null && types.Count > 0)
            query = query.Where(c => types.Contains(c.Type));

        if (tagIds != null && tagIds.Count > 0)
            query = query.Where(c => c.Tags.Any(t => tagIds.Contains(t.Id)));

        if (excludedTagIds != null && excludedTagIds.Count > 0)
            query = query.Where(c => !c.Tags.Any(t => excludedTagIds.Contains(t.Id)));

        var items = await query
            .OrderBy(c => c.IsArchived)
            .ThenBySearchRelevance(c => c.SearchString, searchString)
            .ThenBy(c => c.FullName)
            .ThenBy(c => c.Id)
            .Take(take)
            .ProjectTo<CatalogItemSelectDto>(mapper.ConfigurationProvider)
            .ToListAsync(ct);

        return Ok(items);
    }

    /// <summary>Resolve a set of ids into the same flat rows <see cref="GetForSelect"/> returns.</summary>
    /// <remarks>
    /// A POST because the id list is unbounded in practice — a selection restored from a URL can hold
    /// hundreds of items, which no query string survives. Body: <c>CatalogItemsByIdsRequest</c> —
    /// <c>ids</c> (at most 500; an empty list answers 200 with an empty array).
    /// Unknown ids are simply absent from the response, and the order is not the order asked for —
    /// the caller knows what it requested and indexes the result by id.
    /// Archived items and product-group children are returned, same as <see cref="GetForSelect"/>.
    /// Requires <c>catalog.view</c>. Returns 422 <c>outOfRange</c> on <c>ids</c> above the limit,
    /// <c>args</c>: <c>max</c>.
    /// </remarks>
    [HttpPost("for-select/by-ids")]
    [Authorize(Policy = Permissions.Catalog.View)]
    [ProducesResponseType<IReadOnlyList<CatalogItemSelectDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetForSelectByIds(
        [FromBody] CatalogItemsByIdsRequest request,
        CancellationToken ct = default)
    {
        if (request.Ids.Count > MaxSelectIds)
            return UnprocessableEntity(nameof(request.Ids), ErrorCode.OutOfRange,
                $"At most {MaxSelectIds} catalog items can be requested at once.",
                new Dictionary<string, object> { ["max"] = MaxSelectIds });

        if (request.Ids.Count == 0)
            return Ok(Array.Empty<CatalogItemSelectDto>());

        var ids = request.Ids.Distinct().ToList();

        var items = await db.CatalogItems
            .Where(c => ids.Contains(c.Id))
            .ProjectTo<CatalogItemSelectDto>(mapper.ConfigurationProvider)
            .ToListAsync(ct);

        return Ok(items);
    }

    /// <summary>Get a catalog item by ID.</summary>
    /// <remarks>
    /// Requires <c>catalog.view</c>. Works for product-group children as well as top-level items.
    /// Returns 404 <c>catalogItemNotFound</c> if the item does not exist.
    /// </remarks>
    [HttpGet("{id:guid}")]
    [Authorize(Policy = Permissions.Catalog.View)]
    [ProducesResponseType<CatalogItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct = default)
    {
        var item = await LoadItemWithDetailsAsync(id, ct);

        if (item is null)
            return NotFound(ErrorCode.CatalogItemNotFound, "Catalog item not found.");

        return Ok(mapper.Map<CatalogItemDto>(item));
    }

    /// <summary>Create a new catalog item.</summary>
    /// <remarks>
    /// Requires <c>catalog.edit</c>. Body: <c>CreateCatalogItemRequest</c> — type, name, article, barcode, gtin and
    /// an optional <c>mainImageFileId</c>. <c>gtin</c> accepts GTIN-8/12/13/14 and is stored padded to 14 digits. <c>type</c> is fixed at creation: it can never be changed later
    /// (<c>catalogItemIsImmutable</c>). Type-specific structure — group, variations, components, children —
    /// is set through <c>PUT /api/catalog/{id}</c>.
    /// Error codes:
    /// <list type="bullet">
    ///   <item>422 <c>catalogItemArticleDuplicate</c> (field <c>article</c>) — another item already has this article</item>
    ///   <item>422 <c>catalogItemBarcodeDuplicate</c> (field <c>barcode</c>) — another item already has this barcode</item>
    ///   <item>422 <c>catalogItemGtinInvalid</c> (field <c>gtin</c>) — wrong length, non-digits or a bad check digit</item>
    ///   <item>422 <c>catalogItemGtinDuplicate</c> (field <c>gtin</c>) — another item already has this GTIN</item>
    ///   <item>422 <c>dataFileNotFound</c> (field <c>mainImageFileId</c>) — the uploaded file was collected before the form was saved</item>
    /// </list>
    /// </remarks>
    [HttpPost]
    [Authorize(Policy = Permissions.Catalog.Edit)]
    [ProducesResponseType<CatalogItemDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateCatalogItemRequest request, CancellationToken ct = default)
    {
        var gtin = NormalizeGtin(request.Gtin);
        var duplicateErrors = await ValidateDuplicates(request.Article, request.Barcode, request.Gtin, gtin,
            excludeItemId: null, ct);
        if (duplicateErrors.Count > 0)
            return Problem(AppProblems.UnprocessableEntities(duplicateErrors));

        var item = new CatalogItem
        {
            Id = Guid.NewGuid(),
            Type = request.Type,
            Name = request.Name,
            Article = request.Article,
            Barcode = request.Barcode,
            Gtin = gtin,
        };

        var imageProblem = await fileBinding.BindSingleAsync(
            request.MainImageFileId, v => item.MainImageFileId = v, "mainImageFileId", ct);
        if (imageProblem is not null) return Problem(imageProblem);

        db.CatalogItems.Add(item);
        await db.SaveChangesAsync(ct);

        var created = await LoadItemWithDetailsAsync(item.Id, ct);
        var dto = mapper.Map<CatalogItemDto>(created!);
        await changeLog.CompareAndSaveToChangelog(null, dto);

        return CreatedAtAction(nameof(GetById), new { id = item.Id }, dto);
    }

    /// <summary>Update a catalog item.</summary>
    /// <remarks>
    /// Requires <c>catalog.edit</c>. Type-specific fields:
    /// <list type="bullet">
    ///   <item><b>Standard / Unit</b>: <c>groupId</c>, <c>variationIds</c> (full replace)</item>
    ///   <item><b>Variation</b>: <c>memberIds</c> (full replace)</item>
    ///   <item><b>Bundle</b>: <c>components</c> — <c>id: null</c> creates, <c>id</c> present updates, missing existing entries are deleted</item>
    ///   <item><b>ProductGroup</b>: <c>children</c> — full-replace sync: <c>id: null</c> creates a child,
    ///         <c>id</c> present updates it, and a child omitted from the list is <b>deleted</b>. Children
    ///         inherit the group's tags and <c>isArchived</c>, and may only be Standard or Unit</item>
    /// </list>
    /// Images: <c>mainImageFileId</c> plus <c>images[{ id, fileId, order }]</c> — the list is a full replace
    /// (<c>id: null</c> adds a link, an omitted link is removed); the same pair applies per product-group child.
    /// Error codes:
    /// <list type="bullet">
    ///   <item>404 <c>catalogItemNotFound</c> — no such item</item>
    ///   <item>422 <c>catalogItemManagedByGroup</c> (field <c>root</c>) — the item is a product-group child; edit it through its group</item>
    ///   <item>422 <c>catalogItemArticleDuplicate</c> / <c>catalogItemBarcodeDuplicate</c> (fields <c>article</c>, <c>barcode</c>,
    ///         or <c>children[i].article</c> / <c>children[i].barcode</c>) — collides with another item, or with another entry of the same request</item>
    ///   <item>422 <c>catalogItemGtinInvalid</c> / <c>catalogItemGtinDuplicate</c> (fields <c>gtin</c>, <c>children[i].gtin</c>) —
    ///         not a valid GTIN-8/12/13/14, or the normalized GTIN collides like a barcode does</item>
    ///   <item>422 <c>catalogItemGroupInvalid</c> — <c>groupId</c> is not an existing ProductGroup, or a
    ///         <c>children[i].type</c> is neither Standard nor Unit</item>
    ///   <item>422 <c>catalogItemVariationInvalid</c> (field <c>memberIds[i]</c>) — the member does not exist or is not Standard/Unit/Bundle</item>
    ///   <item>422 <c>catalogItemComponentInvalid</c> (field <c>components[i].componentId</c>) — the component does not exist
    ///         or its type may not be used as a bundle component</item>
    ///   <item>422 <c>catalogItemComponentNotFound</c> (field <c>components[i].id</c>) — the component row does not belong to this bundle</item>
    ///   <item>422 <c>catalogItemNotFound</c> (field <c>children[i].id</c>) — the child does not belong to this product group</item>
    ///   <item>422 <c>catalogItemIsImmutable</c> (field <c>children[i].type</c>) — a child's type cannot be changed</item>
    ///   <item>422 <c>catalogItemCircularDependency</c> (field <c>root</c>) — the submitted components/members would
    ///         close a cycle in the Bundle↔Variation nesting graph</item>
    ///   <item>422 <c>dataFileNotFound</c> (fields <c>mainImageFileId</c>, <c>images</c>,
    ///         <c>children.mainImageFileId</c>, <c>children.images</c>) — a referenced upload no longer exists</item>
    ///   <item>409 <c>catalogItemIsInUse</c> — a child removed from <c>children</c> is still stored in a warehouse</item>
    ///   <item>409 <c>catalogItemHasHistory</c> — a removed child has print demand history</item>
    /// </list>
    /// </remarks>
    [HttpPut("{id:guid}")]
    [Authorize(Policy = Permissions.Catalog.Edit)]
    [ProducesResponseType<CatalogItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateCatalogItemRequest request, CancellationToken ct = default)
    {
        var item = await db.CatalogItems
            .AsSplitQuery()
            .Include(c => c.Group)
            .Include(c => c.Tags)
            .Include(c => c.BundleComponents).ThenInclude(bc => bc.Component)
            .Include(c => c.VariationMemberships)
            .Include(c => c.VariationMembers.InCatalogOrder())
            .Include(c => c.Images)
            .FirstOrDefaultAsync(c => c.Id == id, ct);

        if (item is null)
            return NotFound(ErrorCode.CatalogItemNotFound, "Catalog item not found.");

        if (item.GroupId is not null)
            return UnprocessableEntity("root", ErrorCode.CatalogItemManagedByGroup,
                "Items belonging to a product group must be edited via the product group page.");

        var gtin = NormalizeGtin(request.Gtin);
        var duplicateErrors = await ValidateDuplicates(request.Article, request.Barcode, request.Gtin, gtin,
            excludeItemId: id, ct);
        if (duplicateErrors.Count > 0)
            return Problem(AppProblems.UnprocessableEntities(duplicateErrors));

        var beforeDto = mapper.Map<CatalogItemDto>(item);

        item.Name = request.Name;
        item.Article = request.Article;
        item.Barcode = request.Barcode;
        item.Gtin = gtin;
        item.Description = request.Description;
        item.Notes = request.Notes;
        item.LabelText = request.LabelText;
        item.IsArchived = request.IsArchived;

        var newTags = await db.CatalogItemTags.Where(t => request.Tags.Contains(t.Id)).ToListAsync(ct);
        item.Tags.Clear();
        foreach (var tag in newTags)
            item.Tags.Add(tag);

        var imageProblem =
            await fileBinding.BindSingleAsync(request.MainImageFileId,
                v => item.MainImageFileId = v, "mainImageFileId", ct)
            ?? await fileBinding.BindListAsync(request.Images, item.Images, db.CatalogItemImages,
                setOwner: img => img.CatalogItemId = item.Id, field: "images", ct);
        if (imageProblem is not null) return Problem(imageProblem);

        switch (item.Type)
        {
            case CatalogItemType.Standard:
            case CatalogItemType.Unit:
            {
                var err = await ValidateGroupId(request.GroupId, ct);
                if (err is not null) return err;
                item.GroupId = request.GroupId;

                break;
            }
            case CatalogItemType.Variation:
            {
                var err = await ValidateMemberIds(request.MemberIds, "memberIds", ct);
                if (err is not null) return err;
                SyncVariationMembers(item, request.MemberIds, id);
                break;
            }
            case CatalogItemType.Bundle:
            {
                var err = await ValidateBundleComponentIds(request.Components, ct);
                if (err is not null) return err;
                err = await ValidateExistingBundleComponentIds(request.Components, id, ct);
                if (err is not null) return err;
                SyncBundleComponents(item, request.Components, id);
                break;
            }
            case CatalogItemType.ProductGroup:
            {
                var err = await SyncGroupChildren(request.Children, id, request.Tags, request.IsArchived, ct);
                if (err is not null) return err;
                break;
            }
        }

        var cycleErr = await EnsureNoBundleOrVariationCycle(item, request, ct);
        if (cycleErr is not null) return cycleErr;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException error) when (IsPrintDemandReference(error))
        {
            return Conflict(ErrorCode.CatalogItemHasHistory, "A removed item has print demand history.");
        }

        // tracked collections keep their in-memory order; a fresh load applies the include ordering
        db.ChangeTracker.Clear();
        var afterItem = await LoadItemWithDetailsAsync(id, ct);
        var afterDto = mapper.Map<CatalogItemDto>(afterItem!);
        await changeLog.CompareAndSaveToChangelog(beforeDto, afterDto);

        return Ok(afterDto);
    }

    /// <summary>
    /// For Bundle/Variation saves, checks the submitted components/members for a circular
    /// dependency in the Bundle↔Variation nesting graph. Returns a 422 result on a cycle,
    /// otherwise null.
    /// </summary>
    private async Task<IActionResult?> EnsureNoBundleOrVariationCycle(
        CatalogItem item, UpdateCatalogItemRequest request, CancellationToken ct)
    {
        if (item.Type != CatalogItemType.Bundle && item.Type != CatalogItemType.Variation)
            return null;

        var edgeIds = item.Type == CatalogItemType.Bundle
            ? request.Components.Select(c => c.ComponentId).ToList()
            : request.MemberIds.ToList();

        try
        {
            await catalogService.EnsureNoCycleAsync(item.Id, item.Type, edgeIds, ct);
            return null;
        }
        catch (BundleCircularDependencyException)
        {
            return UnprocessableEntity("root", ErrorCode.CatalogItemCircularDependency,
                "Circular dependency detected in bundle components.");
        }
    }

    /// <summary>Delete a catalog item.</summary>
    /// <remarks>
    /// Requires <c>catalog.edit</c>. Deleting a ProductGroup deletes its children with it, and every check
    /// below covers them too. Deleting a Variation drops its member links; the member items stay.
    /// Returns 404 <c>catalogItemNotFound</c> if no such item, and 409 when the item is still referenced:
    /// * <c>catalogItemIsInUse</c> — stored in any warehouse, as a node item group or as a unit inventory item
    /// * <c>catalogItemIsBundleComponent</c> — a component of a bundle that is not being deleted with it
    /// * <c>catalogItemHasHistory</c> — appears in a stock movement, a receipt, write-off or stocktake line,
    ///   an order box or an assembly task; such an item can only be archived
    /// * <c>catalogItemHasMarketplaceLinks</c> — a marketplace card is mapped to it or an auto-map rule
    ///   points at it
    /// </remarks>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = Permissions.Catalog.Edit)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        var item = await db.CatalogItems
            .Include(c => c.Group)
            .Include(c => c.GroupChildren)
            .FirstOrDefaultAsync(c => c.Id == id, ct);

        if (item is null)
            return NotFound(ErrorCode.CatalogItemNotFound, "Catalog item not found.");

        var allIds = item.GroupChildren.Select(c => c.Id).Append(id).ToList();

        var isInItemsGroup = await db.StoragePlacesNodesItemsGroups
            .AnyAsync(g => allIds.Contains(g.CatalogItemId) && g.Count > 0, ct);
        var isInInventory = await db.InventoryItems
            .AnyAsync(i => allIds.Contains(i.CatalogItemId), ct);

        if (isInItemsGroup || isInInventory)
            return Conflict(ErrorCode.CatalogItemIsInUse, "Cannot delete a catalog item that is stored in a warehouse.");

        if (await db.BundleComponents.AnyAsync(bc => allIds.Contains(bc.ComponentId) && !allIds.Contains(bc.BundleId), ct))
            return Conflict(ErrorCode.CatalogItemIsBundleComponent, "Cannot delete a catalog item that is a bundle component.");

        if (await HasHistoryAsync(allIds, ct))
            return Conflict(ErrorCode.CatalogItemHasHistory, "Cannot delete a catalog item that has warehouse or order history.");

        var hasMarketplaceLinks =
            await db.MarketplaceCards.AnyAsync(c => c.CatalogItemId != null && allIds.Contains(c.CatalogItemId.Value), ct)
            || await db.MarketplaceAutoMapRules.AnyAsync(r => allIds.Contains(r.CatalogItemId), ct);
        if (hasMarketplaceLinks)
            return Conflict(ErrorCode.CatalogItemHasMarketplaceLinks, "Cannot delete a catalog item mapped to marketplace cards.");

        var itemForLog = await LoadItemWithDetailsAsync(id, ct);
        var dto = mapper.Map<CatalogItemDto>(itemForLog!);

        // Variation side of the link is Restrict, so the rows must go before the item does
        var memberLinks = await db.CatalogItemVariationMembers
            .Where(m => allIds.Contains(m.VariationId))
            .ToListAsync(ct);
        db.CatalogItemVariationMembers.RemoveRange(memberLinks);

        foreach (var child in item.GroupChildren)
            db.CatalogItems.Remove(child);

        db.CatalogItems.Remove(item);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException error) when (IsPrintDemandReference(error))
        {
            return Conflict(ErrorCode.CatalogItemHasHistory, "A removed item has print demand history.");
        }

        await changeLog.CompareAndSaveToChangelog(dto, null);

        return NoContent();
    }

    /// <summary>Add or remove one catalog tag on several items in one request, all or nothing.</summary>
    /// <remarks>
    /// Body: <c>BatchUpdateTagsRequest</c> — <c>ids</c> (duplicates are collapsed), <c>tagId</c> and
    /// <c>operation</c> (<c>add</c> / <c>remove</c>). Touches only the listed items: a ProductGroup's children are
    /// not changed with it, and a child of a group may be listed directly. The next save of the group form still
    /// merges the group's tags into every child, so a tag added to a group reaches the children then, and a tag
    /// removed from a child comes back if the group carries it. Nothing is written unless every item passes: 422
    /// <c>tagNotFound</c> (field <c>tagId</c>) for an unknown catalog tag, 404 <c>catalogItemNotFound</c> when any
    /// item does not exist — arg <c>count</c> (the number of missing ids). Items that already have (or already lack)
    /// the tag are left untouched and get no changelog entry. Answers 204. Requires <c>catalog.edit</c>.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-update-tags")]
    [Authorize(Policy = Permissions.Catalog.Edit)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> BatchUpdateTags([FromBody] BatchUpdateTagsRequest request, CancellationToken ct = default)
    {
        var tag = await db.CatalogItemTags.FirstOrDefaultAsync(t => t.Id == request.TagId, ct);
        if (tag is null)
            return UnprocessableEntity("tagId", ErrorCode.TagNotFound, "Tag not found.");

        var ids   = request.Ids.Distinct().ToList();
        var items = await ItemsWithDetails().Where(c => ids.Contains(c.Id)).ToListAsync(ct);

        if (items.Count != ids.Count)
        {
            var missing = ids.Count - items.Count;
            return Problem(AppProblems.Root(StatusCodes.Status404NotFound, ErrorCode.CatalogItemNotFound,
                $"{missing} of {ids.Count} catalog items were not found.",
                new Dictionary<string, object> { ["count"] = missing }));
        }

        var add     = request.Operation == TagBatchOperation.Add;
        var changed = items.Where(i => i.Tags.Any(t => t.Id == tag.Id) != add).ToList();

        // A group and its child can share one batch; snapshot every item before touching any, so the group's
        // diff includes its child's tag change in `Children` regardless of iteration order.
        var changes = changed.Select(item => (item, before: mapper.Map<CatalogItemDto>(item))).ToList();

        foreach (var item in changed)
        {
            if (add)
                item.Tags.Add(tag);
            else
                item.Tags.Remove(item.Tags.First(t => t.Id == tag.Id));
        }

        await db.SaveChangesAsync(ct);

        await changeLog.CompareAndSaveBatchToChangelog(changes.Select(change =>
            new ChangeLogChange<CatalogItemDto>(change.before, mapper.Map<CatalogItemDto>(change.item))), ct);

        return NoContent();
    }

    private async Task<AppProblemDetails?> BindChildImagesAsync(
        ProductGroupChildRequest request, CatalogItem child, CancellationToken ct) =>
        await fileBinding.BindSingleAsync(request.MainImageFileId,
            v => child.MainImageFileId = v, "children.mainImageFileId", ct)
        ?? await fileBinding.BindListAsync(request.Images, child.Images, db.CatalogItemImages,
            setOwner: img => img.CatalogItemId = child.Id, field: "children.images", ct);

    private static bool IsPrintDemandReference(DbUpdateException error) => error.InnerException is PostgresException
    {
        SqlState: PostgresErrorCodes.ForeignKeyViolation,
        ConstraintName: "FK_PrintDemands_CatalogItems_CatalogItemId",
    };

    // An emptied node group is history too: its row stays at Count 0 and still holds the Restrict FK
    private async Task<bool> HasHistoryAsync(List<Guid> ids, CancellationToken ct) =>
        await db.StockMovements.AnyAsync(m => ids.Contains(m.CatalogItemId), ct)
        || await db.StoragePlacesNodesItemsGroups.AnyAsync(g => ids.Contains(g.CatalogItemId), ct)
        || await db.ReceiptItems.AnyAsync(i => ids.Contains(i.CatalogItemId), ct)
        || await db.PrintAssemblyReleases.AnyAsync(release => ids.Contains(release.CatalogItemId), ct)
        || await db.PrintDemands.AnyAsync(demand => ids.Contains(demand.CatalogItemId), ct)
        || await db.WriteoffItems.AnyAsync(i => i.CatalogItemId != null && ids.Contains(i.CatalogItemId.Value), ct)
        || await db.StocktakeItems.AnyAsync(i => ids.Contains(i.CatalogItemId), ct)
        || await db.OrderBoxComponents.AnyAsync(c => ids.Contains(c.CatalogItemId), ct)
        || await db.AssemblyTaskBoxComponents.AnyAsync(c => ids.Contains(c.CatalogItemId), ct)
        || await db.AssemblyFulfillments.AnyAsync(
            f => f.ResolvedCatalogItemId != null && ids.Contains(f.ResolvedCatalogItemId.Value), ct)
        || await db.AssemblyFulfillmentBundleComponents.AnyAsync(c => ids.Contains(c.CatalogItemId), ct);

    // nine collection includes in one query multiply into each other; images pushed it over the edge
    private Task<CatalogItem?> LoadItemWithDetailsAsync(Guid id, CancellationToken ct) =>
        ItemsWithDetails().FirstOrDefaultAsync(c => c.Id == id, ct);

    private IQueryable<CatalogItem> ItemsWithDetails() =>
        db.CatalogItems
            .AsSplitQuery()
            .Include(c => c.Group).ThenInclude(g => g!.MainImageFile).ThenInclude(f => f!.CreatedBy)
            .Include(c => c.Tags)
            .Include(c => c.BundleComponents).ThenInclude(bc => bc.Component).ThenInclude(comp => comp.Group)
            .Include(c => c.VariationMemberships)
            .Include(c => c.VariationMembers.InCatalogOrder())
            .Include(c => c.MainImageFile).ThenInclude(f => f!.CreatedBy)
            .Include(c => c.Images).ThenInclude(i => i.DataFile).ThenInclude(f => f.CreatedBy)
            .Include(c => c.GroupChildren).ThenInclude(child => child.Tags)
            .Include(c => c.GroupChildren).ThenInclude(child => child.VariationMemberships)
            .Include(c => c.GroupChildren).ThenInclude(child => child.MainImageFile).ThenInclude(f => f!.CreatedBy)
            .Include(c => c.GroupChildren).ThenInclude(child => child.Images).ThenInclude(i => i.DataFile)
            .Include(c => c.MarketplaceCards).ThenInclude(child => child.MarketplaceAccount);

    private async Task<IActionResult?> ValidateGroupId(Guid? groupId, CancellationToken ct)
    {
        if (groupId is null) return null;
        var valid = await db.CatalogItems
            .AnyAsync(c => c.Id == groupId && c.Type == CatalogItemType.ProductGroup, ct);
        return valid
            ? null
            : UnprocessableEntity("groupId", ErrorCode.CatalogItemGroupInvalid,
                "The specified group does not exist or is not a product group.");
    }

    private async Task<IActionResult?> ValidateVariationIds(IReadOnlyList<Guid> variationIds, string field, CancellationToken ct)
    {
        if (variationIds.Count == 0) return null;
        var validIdSet = (await db.CatalogItems
            .Where(c => variationIds.Contains(c.Id) && c.Type == CatalogItemType.Variation)
            .Select(c => c.Id)
            .ToListAsync(ct)).ToHashSet();
        var errors = variationIds
            .Select((id, i) => (id, i))
            .Where(x => !validIdSet.Contains(x.id))
            .Select(x => (Field: $"{field}[{x.i}]", Code: ErrorCode.CatalogItemVariationInvalid,
                Message: $"Item '{x.id}' does not exist or is not a variation.",
                Args: (IReadOnlyDictionary<string, object>?)null))
            .ToList();
        return errors.Count > 0 ? Problem(AppProblems.UnprocessableEntities(errors)) : null;
    }

    private async Task<IActionResult?> ValidateMemberIds(IReadOnlyList<Guid> memberIds, string field, CancellationToken ct)
    {
        if (memberIds.Count == 0) return null;
        var validIdSet = (await db.CatalogItems
            .Where(c => memberIds.Contains(c.Id) &&
                        (c.Type == CatalogItemType.Standard || c.Type == CatalogItemType.Unit ||
                         c.Type == CatalogItemType.Bundle))
            .Select(c => c.Id)
            .ToListAsync(ct)).ToHashSet();
        var errors = memberIds
            .Select((id, i) => (id, i))
            .Where(x => !validIdSet.Contains(x.id))
            .Select(x => (Field: $"{field}[{x.i}]", Code: ErrorCode.CatalogItemVariationInvalid,
                Message: $"Item '{x.id}' does not exist or is not a standard/unit/bundle item.",
                Args: (IReadOnlyDictionary<string, object>?)null))
            .ToList();
        return errors.Count > 0 ? Problem(AppProblems.UnprocessableEntities(errors)) : null;
    }

    private async Task<IActionResult?> ValidateBundleComponentIds(IReadOnlyList<BundleComponentRequest> components, CancellationToken ct)
    {
        if (components.Count == 0) return null;
        var reqComponentIds = components.Select(c => c.ComponentId).Distinct().ToList();
        var validIds = await db.CatalogItems
            .Where(c => reqComponentIds.Contains(c.Id) &&
                        (c.Type == CatalogItemType.Standard || c.Type == CatalogItemType.Unit ||
                         c.Type == CatalogItemType.ProductGroup || c.Type == CatalogItemType.Variation))
            .Select(c => c.Id)
            .ToListAsync(ct);
        var errors = components
            .Select((c, i) => (c, i))
            .Where(x => !validIds.Contains(x.c.ComponentId))
            .Select(x => (Field: $"components[{x.i}].componentId", Code: ErrorCode.CatalogItemComponentInvalid,
                Message: $"Component '{x.c.ComponentId}' does not exist or cannot be used as a bundle component.",
                Args: (IReadOnlyDictionary<string, object>?)null))
            .ToList();
        return errors.Count > 0 ? Problem(AppProblems.UnprocessableEntities(errors)) : null;
    }

    private async Task<IActionResult?> ValidateExistingBundleComponentIds(IReadOnlyList<BundleComponentRequest> components, Guid bundleId, CancellationToken ct)
    {
        var existingIds = components.Where(c => c.Id.HasValue).Select(c => c.Id!.Value).ToList();
        if (existingIds.Count == 0) return null;
        var validIds = await db.BundleComponents
            .Where(bc => bc.BundleId == bundleId && existingIds.Contains(bc.Id))
            .Select(bc => bc.Id)
            .ToListAsync(ct);
        var errors = components
            .Select((c, i) => (c, i))
            .Where(x => x.c.Id.HasValue && !validIds.Contains(x.c.Id.Value))
            .Select(x => (Field: $"components[{x.i}].id", Code: ErrorCode.CatalogItemComponentNotFound,
                Message: $"Bundle component '{x.c.Id}' not found in this bundle.",
                Args: (IReadOnlyDictionary<string, object>?)null))
            .ToList();
        return errors.Count > 0 ? Problem(AppProblems.UnprocessableEntities(errors)) : null;
    }

    private async Task<IActionResult?> SyncGroupChildren(
        IReadOnlyList<ProductGroupChildRequest> children,
        Guid groupId,
        IReadOnlyList<Guid> groupTagIds,
        bool groupIsArchived,
        CancellationToken ct)
    {
        // Validate types — only Standard/Unit allowed as group children
        var typeErrors = children
            .Select((c, i) => (c, i))
            .Where(x => x.c.Type != CatalogItemType.Standard && x.c.Type != CatalogItemType.Unit)
            .Select(x => (
                Field: $"children[{x.i}].type",
                Code: ErrorCode.CatalogItemGroupInvalid,
                Message: "Only Standard and Unit items can be children of a product group.",
                Args: (IReadOnlyDictionary<string, object>?)null))
            .ToList();
        if (typeErrors.Count > 0) return Problem(AppProblems.UnprocessableEntities(typeErrors));

        var existingChildren = await db.CatalogItems
            .Where(c => c.GroupId == groupId)
            .Include(c => c.Tags)
            .Include(c => c.VariationMemberships)
            .Include(c => c.Images)
            .ToListAsync(ct);
        var existingById = existingChildren.ToDictionary(c => c.Id);

        // Validate IDs in request — must belong to this group
        var idErrors = children
            .Select((c, i) => (c, i))
            .Where(x => x.c.Id.HasValue && !existingById.ContainsKey(x.c.Id.Value))
            .Select(x => (
                Field: $"children[{x.i}].id",
                Code: ErrorCode.CatalogItemNotFound,
                Message: $"Child item '{x.c.Id}' not found in this product group.",
                Args: (IReadOnlyDictionary<string, object>?)null))
            .ToList();
        if (idErrors.Count > 0) return Problem(AppProblems.UnprocessableEntities(idErrors));

        // Validate type immutability for existing children
        var typeChangeErrors = children
            .Select((c, i) => (c, i))
            .Where(x => x.c.Id.HasValue && existingById[x.c.Id.Value].Type != x.c.Type)
            .Select(x => (
                Field: $"children[{x.i}].type",
                Code: ErrorCode.CatalogItemIsImmutable,
                Message: "The type of a catalog item cannot be changed.",
                Args: (IReadOnlyDictionary<string, object>?)null))
            .ToList();
        if (typeChangeErrors.Count > 0) return Problem(AppProblems.UnprocessableEntities(typeChangeErrors));

        // Validate deletions (children in DB not present in request)
        var requestIdSet = children.Where(c => c.Id.HasValue).Select(c => c.Id!.Value).ToHashSet();
        var toDelete = existingChildren.Where(c => !requestIdSet.Contains(c.Id)).ToList();
        if (toDelete.Count > 0)
        {
            var deleteIds = toDelete.Select(c => c.Id).ToList();
            var inUseInGroup = await db.StoragePlacesNodesItemsGroups
                .AnyAsync(g => deleteIds.Contains(g.CatalogItemId) && g.Count > 0, ct);
            var inUseInInventory = await db.InventoryItems
                .AnyAsync(i => deleteIds.Contains(i.CatalogItemId), ct);
            if (inUseInGroup || inUseInInventory)
                return Conflict(ErrorCode.CatalogItemIsInUse,
                    "One or more children cannot be removed because they are stored in a warehouse.");
            if (await db.PrintDemands.AnyAsync(demand => deleteIds.Contains(demand.CatalogItemId), ct))
                return Conflict(ErrorCode.CatalogItemHasHistory, "A removed child has print demand history.");
        }

        // Validate article/barcode/GTIN uniqueness
        var duplicateErrors = new List<(string, ErrorCode, string, IReadOnlyDictionary<string, object>?)>();

        var gtins = children.Select(c => NormalizeGtin(c.Gtin)).ToList();
        foreach (var (c, i) in children.Select((c, i) => (c, i)))
            if (c.Gtin is not null && gtins[i] is null)
                duplicateErrors.Add(($"children[{i}].gtin", ErrorCode.CatalogItemGtinInvalid,
                    $"'{c.Gtin}' is not a valid GTIN.", null));

        var articleGroups = children.Select((c, i) => (c.Article, i)).GroupBy(x => x.Article);
        foreach (var g in articleGroups.Where(x => x.Count() > 1))
            foreach (var (_, idx) in g)
                duplicateErrors.Add(($"children[{idx}].article", ErrorCode.CatalogItemArticleDuplicate,
                    $"Duplicate article '{g.Key}' within children list.", null));

        var barcodeGroups = children
            .Select((c, i) => (c.Barcode, i))
            .Where(x => x.Barcode != null)
            .GroupBy(x => x.Barcode!);
        foreach (var g in barcodeGroups.Where(x => x.Count() > 1))
            foreach (var (_, idx) in g)
                duplicateErrors.Add(($"children[{idx}].barcode", ErrorCode.CatalogItemBarcodeDuplicate,
                    $"Duplicate barcode '{g.Key}' within children list.", null));

        var gtinGroups = gtins
            .Select((g, i) => (Gtin: g, i))
            .Where(x => x.Gtin != null)
            .GroupBy(x => x.Gtin!);
        foreach (var g in gtinGroups.Where(x => x.Count() > 1))
            foreach (var (_, idx) in g)
                duplicateErrors.Add(($"children[{idx}].gtin", ErrorCode.CatalogItemGtinDuplicate,
                    $"Duplicate GTIN '{g.Key}' within children list.", null));

        // Batch DB check — exclude updated children (old values) and deleted children (being removed in same request)
        var excludeFromDuplicateCheck = requestIdSet.Concat(toDelete.Select(c => c.Id)).ToHashSet();

        var requestArticles = children.Select(c => c.Article).Distinct().ToList();
        var conflictingArticles = (await db.CatalogItems
            .Where(c => requestArticles.Contains(c.Article) && !excludeFromDuplicateCheck.Contains(c.Id))
            .Select(c => c.Article)
            .ToListAsync(ct)).ToHashSet();
        foreach (var (c, i) in children.Select((c, i) => (c, i)))
            if (conflictingArticles.Contains(c.Article))
                duplicateErrors.Add(($"children[{i}].article", ErrorCode.CatalogItemArticleDuplicate,
                    $"A catalog item with article '{c.Article}' already exists.", null));

        var requestBarcodes = children.Select(c => c.Barcode).Where(b => b != null).Select(b => b!).Distinct().ToList();
        if (requestBarcodes.Count > 0)
        {
            var conflictingBarcodes = (await db.CatalogItems
                .Where(c => c.Barcode != null && requestBarcodes.Contains(c.Barcode) && !excludeFromDuplicateCheck.Contains(c.Id))
                .Select(c => c.Barcode!)
                .ToListAsync(ct)).ToHashSet();
            foreach (var (c, i) in children.Select((c, i) => (c, i)))
                if (c.Barcode != null && conflictingBarcodes.Contains(c.Barcode))
                    duplicateErrors.Add(($"children[{i}].barcode", ErrorCode.CatalogItemBarcodeDuplicate,
                        $"A catalog item with barcode '{c.Barcode}' already exists.", null));
        }

        var requestGtins = gtins.OfType<string>().Distinct().ToList();
        if (requestGtins.Count > 0)
        {
            var conflictingGtins = (await db.CatalogItems
                .Where(c => c.Gtin != null && requestGtins.Contains(c.Gtin) && !excludeFromDuplicateCheck.Contains(c.Id))
                .Select(c => c.Gtin!)
                .ToListAsync(ct)).ToHashSet();
            foreach (var (g, i) in gtins.Select((g, i) => (g, i)))
                if (g != null && conflictingGtins.Contains(g))
                    duplicateErrors.Add(($"children[{i}].gtin", ErrorCode.CatalogItemGtinDuplicate,
                        $"A catalog item with GTIN '{g}' already exists.", null));
        }

        if (duplicateErrors.Count > 0) return Problem(AppProblems.UnprocessableEntities(duplicateErrors));

        // Apply: delete removed children
        foreach (var child in toDelete)
            db.CatalogItems.Remove(child);

        // Apply: update or create children
        foreach (var (req, i) in children.Select((c, i) => (c, i)))
        {
            if (req.Id.HasValue)
            {
                var existing = existingById[req.Id.Value];
                existing.Name = req.Name;
                existing.Article = req.Article;
                existing.Barcode = req.Barcode;
                existing.Gtin = gtins[i];
                existing.Description = req.Description;
                existing.Notes = req.Notes;
                existing.LabelText = req.LabelText;
                existing.IsArchived = groupIsArchived;

                var combinedTagIds = req.Tags.Concat(groupTagIds).Distinct().ToList();
                var childTags = await db.CatalogItemTags.Where(t => combinedTagIds.Contains(t.Id)).ToListAsync(ct);
                existing.Tags.Clear();
                foreach (var tag in childTags)
                    existing.Tags.Add(tag);

                var childImageProblem = await BindChildImagesAsync(req, existing, ct);
                if (childImageProblem is not null) return Problem(childImageProblem);
            }
            else
            {
                var combinedTagIds = req.Tags.Concat(groupTagIds).Distinct().ToList();
                var childTags = await db.CatalogItemTags.Where(t => combinedTagIds.Contains(t.Id)).ToListAsync(ct);
                var newChild = new CatalogItem
                {
                    Id = Guid.NewGuid(),
                    Type = req.Type,
                    Name = req.Name,
                    Article = req.Article,
                    Barcode = req.Barcode,
                    Gtin = gtins[i],
                    Description = req.Description,
                    Notes = req.Notes,
                    LabelText = req.LabelText,
                    IsArchived = groupIsArchived,
                    GroupId = groupId,
                    Tags = childTags
                };

                var childImageProblem = await BindChildImagesAsync(req, newChild, ct);
                if (childImageProblem is not null) return Problem(childImageProblem);

                db.CatalogItems.Add(newChild);
            }
        }

        return null;
    }

    private static string? NormalizeGtin(string? raw) => raw is null ? null : Gtin.Normalize(raw);

    private void SyncVariationMembers(CatalogItem item, IReadOnlyList<Guid> memberIds, Guid variationId)
    {
        var requestIds = memberIds.ToHashSet();
        var toRemove = item.VariationMembers.Where(m => !requestIds.Contains(m.ItemId)).ToList();
        foreach (var m in toRemove)
            db.CatalogItemVariationMembers.Remove(m);
        var existingIds = item.VariationMembers.Select(m => m.ItemId).ToHashSet();
        foreach (var mid in requestIds.Where(m => !existingIds.Contains(m)))
            item.VariationMembers.Add(new CatalogItemVariationMember { ItemId = mid, VariationId = variationId });
    }

    private void SyncBundleComponents(CatalogItem item, IReadOnlyList<BundleComponentRequest> components, Guid bundleId)
    {
        var requestIds = components.Where(c => c.Id.HasValue).Select(c => c.Id!.Value).ToHashSet();
        var toRemove = item.BundleComponents.Where(bc => !requestIds.Contains(bc.Id)).ToList();
        foreach (var bc in toRemove)
            item.BundleComponents.Remove(bc);

        for (var order = 0; order < components.Count; order++)
        {
            var req = components[order];
            if (req.Id.HasValue)
            {
                var existing = item.BundleComponents.First(bc => bc.Id == req.Id.Value);
                existing.ComponentId = req.ComponentId;
                existing.Quantity = req.Quantity;
                existing.Order = order;
            }
            else
            {
                db.BundleComponents.Add(new BundleComponent
                {
                    Id = Guid.NewGuid(),
                    BundleId = bundleId,
                    ComponentId = req.ComponentId,
                    Quantity = req.Quantity,
                    Order = order
                });
            }
        }
    }

    private async Task<List<(string Field, ErrorCode Code, string Message, IReadOnlyDictionary<string, object>? Args)>>
        ValidateDuplicates(string article, string? barcode, string? rawGtin, string? gtin, Guid? excludeItemId,
            CancellationToken ct)
    {
        var errors = new List<(string, ErrorCode, string, IReadOnlyDictionary<string, object>?)>();

        var articleExists = await db.CatalogItems
            .AnyAsync(c => c.Article == article && (excludeItemId == null || c.Id != excludeItemId), ct);
        if (articleExists)
            errors.Add(("article", ErrorCode.CatalogItemArticleDuplicate,
                $"A catalog item with article '{article}' already exists.", null));

        if (barcode is not null)
        {
            var barcodeExists = await db.CatalogItems
                .AnyAsync(c => c.Barcode == barcode && (excludeItemId == null || c.Id != excludeItemId), ct);
            if (barcodeExists)
                errors.Add(("barcode", ErrorCode.CatalogItemBarcodeDuplicate,
                    $"A catalog item with barcode '{barcode}' already exists.", null));
        }

        if (rawGtin is not null && gtin is null)
            errors.Add(("gtin", ErrorCode.CatalogItemGtinInvalid, $"'{rawGtin}' is not a valid GTIN.", null));

        if (gtin is not null)
        {
            var gtinExists = await db.CatalogItems
                .AnyAsync(c => c.Gtin == gtin && (excludeItemId == null || c.Id != excludeItemId), ct);
            if (gtinExists)
                errors.Add(("gtin", ErrorCode.CatalogItemGtinDuplicate,
                    $"A catalog item with GTIN '{gtin}' already exists.", null));
        }

        return errors;
    }
}
