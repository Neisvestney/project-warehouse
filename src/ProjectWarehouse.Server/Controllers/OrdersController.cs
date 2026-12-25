using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using AutoMapper;
using ValidationException = ProjectWarehouse.Server.Infrastructure.ValidationException;
using AutoMapper.QueryableExtensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Infrastructure.Marketplaces;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Integrations.Abstractions;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Files;
using ProjectWarehouse.Server.Models.Orders;
using ProjectWarehouse.Server.Models.Tags;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Controllers;

[Route("api/orders")]
// Order-level mutations (create/update/delete/status/self-assign) get their realtime event from the
// changelog write below; endpoints that only touch boxes/components/assembly tasks/fulfillments carry
// their own [PublishesEntityChanged] since those are not (yet) tracked in the changelog.
public class OrdersController(
    ApplicationDbContext db,
    IMapper mapper,
    IOrderService orders,
    IMarketplaceLabelService labels,
    EntityAccessRegistry access,
    AccessScope scope,
    IRealtimeNotifier realtime,
    ICatalogService catalog,
    IChangeLogService<OrderDetailsDto> changeLog,
    IDocumentStageActorService stageActors,
    IDataFileBindingService fileBinding,
    IAssemblyChangeNotifier assemblyChanges,
    IEntityLockService locks,
    IOrderRebindService rebind,
    IAssemblyCheckService assemblyCheck,
    IAssemblyPickHintService pickHints,
    IRequestTimeZoneAccessor requestTimeZone,
    IOptions<MarketplacesOptions> marketplacesOptions) : AppControllerBase
{
    private EntityAccessRule<Order> Rule => access.For<Order>();

    /// <summary>
    /// Browsing the order list needs a view permission of its own. The access rule also admits
    /// <c>assemble_assigned</c> — an assembler must be able to read the orders they work on — but that
    /// permission alone has never opened the order list, and widening it here is not part of this change.
    /// </summary>
    private bool CanBrowseOrders =>
        AccessScope.Has(User, Permissions.Orders.View) || AccessScope.Has(User, Permissions.Orders.ViewAssigned);

    /// <summary>Positions the composition preview returns before it starts reporting the rest as a count.</summary>
    private const int CompositionPreviewPositionLimit = 10;

    // ── Base query helpers ────────────────────────────────────────────────────

    private IQueryable<Order> BaseQuery() =>
        db.Orders
            .Include(o => o.Warehouse)
            .Include(o => o.CreatedBy)
            // details are mapped in memory, so the marketplace block silently vanishes without this
            .Include(o => o.MarketplaceOrder).ThenInclude(m => m!.MarketplaceAccount)
            .Include(o => o.Tags)
            .Include(o => o.Images).ThenInclude(i => i.DataFile);

    private IQueryable<Order> DetailsQuery() => WithDetailsIncludes(BaseQuery());

    /// <summary>Adds the full detail Include chain to an already-filtered order query — shared by
    /// <see cref="DetailsQuery"/> and <see cref="LoadBatchDetailsAsync"/>, whose callers need the same shape from a
    /// source other than <see cref="BaseQuery"/>: <see cref="BatchTransitionStatus"/> from an access-rule-filtered
    /// <c>Rule.QueryAsync</c>, <see cref="BatchSelfAssign"/> from plain <c>db.Orders</c>.</summary>
    private IQueryable<Order> WithDetailsIncludes(IQueryable<Order> query) =>
        query
            // duplicated Include calls on an already-BaseQuery-shaped query are harmless no-ops
            .Include(o => o.Warehouse)
            .Include(o => o.CreatedBy)
            .Include(o => o.MarketplaceOrder).ThenInclude(m => m!.MarketplaceAccount)
            .Include(o => o.MarketplaceOrder).ThenInclude(m => m!.Parcels)
            .Include(o => o.Tags)
            .Include(o => o.Images).ThenInclude(i => i.DataFile)
            // unlabeled boxes are named by their position in this list, so the order is pinned rather than
            // left to EF — GetCompositionPreview sorts the same way to keep those names in agreement
            .Include(o => o.Boxes.OrderBy(b => b.Id)).ThenInclude(b => b.Components).ThenInclude(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(o => o.AssemblyTasks).ThenInclude(t => t.AssignedTo)
            .Include(o => o.AssemblyTasks).ThenInclude(t => t.Boxes).ThenInclude(tb => tb.OrderBox)
            .Include(o => o.AssemblyTasks).ThenInclude(t => t.Boxes)
                .ThenInclude(tb => tb.Components).ThenInclude(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(o => o.AssemblyTasks).ThenInclude(t => t.Boxes)
                .ThenInclude(tb => tb.Components).ThenInclude(c => c.Fulfillments)
                .ThenInclude(f => f.BundleComponents).ThenInclude(bc => bc.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(o => o.AssemblyTasks).ThenInclude(t => t.Boxes)
                .ThenInclude(tb => tb.Components).ThenInclude(c => c.Fulfillments)
                .ThenInclude(f => f.BundleComponents).ThenInclude(bc => bc.SourceNode).ThenInclude(n => n.RootStoragePlace)
            .Include(o => o.AssemblyTasks).ThenInclude(t => t.Boxes)
                .ThenInclude(tb => tb.Components).ThenInclude(c => c.Fulfillments)
                .ThenInclude(f => f.SourceNode).ThenInclude(n => n!.RootStoragePlace)
            .Include(o => o.AssemblyTasks).ThenInclude(t => t.Boxes)
                .ThenInclude(tb => tb.Components).ThenInclude(c => c.Fulfillments)
                .ThenInclude(f => f.ResolvedCatalogItem).ThenInclude(ci => ci!.Group)
            .Include(o => o.AssemblyTasks).ThenInclude(t => t.Boxes)
                .ThenInclude(tb => tb.Components).ThenInclude(c => c.Fulfillments)
                .ThenInclude(f => f.CreatedBy)
            .Include(o => o.MarketplaceItems)
                .ThenInclude(i => i.MarketplaceCard).ThenInclude(c => c!.CatalogItem)
            // details map in memory, so ReturnState and ReturnedQuantity read nothing without this; tracking
            // fix-up spreads the rows over the lines as well
            .Include(o => o.MarketplaceReturns)
            .AsSplitQuery();

    /// <summary>
    /// An external order is bound to no warehouse, so it lies outside every assignment — only the
    /// unscoped permissions reach it.
    /// </summary>
    /// <summary>
    /// Refuses a claim of work on an order WMS never handled. Mostly belt-and-braces — an external order is
    /// already Shipped, which the status checks refuse on their own — but the code says why.
    /// </summary>
    private IActionResult? ExternalOrderError(Order order) =>
        order.IsExternal
            ? UnprocessableEntity("root", ErrorCode.OrderIsExternal,
                "This order was imported from the marketplace and is not handled by WMS.")
            : null;

    /// <summary>
    /// An FBS draft's box is rebuilt from the posting on every sync, so a hand edit would not survive it.
    /// </summary>
    private IActionResult? MarketplaceDraftError(Order order) =>
        order is { Type: OrderType.FBS, IsExternal: false, Status: OrderStatus.Draft }
            ? UnprocessableEntity("root", ErrorCode.OrderIsMarketplaceDraft,
                "This FBS order is a draft driven by the marketplace sync.")
            : null;

    /// <summary>
    /// A working FBS order ships exactly what its posting holds: boxes may be rearranged, the items may not.
    /// A wrong item is fixed by remapping the card and rebinding the order.
    /// </summary>
    private IActionResult? CompositionLockedError(Order order) =>
        order is { Type: OrderType.FBS, IsExternal: false }
            ? UnprocessableEntity("root", ErrorCode.OrderCompositionLocked,
                "The items of an FBS order follow its posting and cannot be edited.")
            : null;

    private static bool IsAssignedTo(IReadOnlySet<Guid> assignedIds, Order order) =>
        order.WarehouseId is { } warehouseId && assignedIds.Contains(warehouseId);

    /// <summary>Takes nullable ids and drops the nulls: an external order is bound to no warehouse.</summary>
    private async Task<Dictionary<Guid, StoragePlaceNode>> LoadWarehouseNodesAsync(
        IEnumerable<Guid?> warehouseIds, CancellationToken ct)
    {
        var ids = warehouseIds.OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
            return [];

        return await db.StoragePlacesNodes
            .Where(n => ids.Contains(n.RootStoragePlace.WarehouseId))
            .Include(n => n.RootStoragePlace)
            .ToDictionaryAsync(n => n.Id, ct);
    }

    // ── Access helpers ────────────────────────────────────────────────────────

    private async Task<(Order? order, IActionResult? error)> LoadOrderWithEditAccessAsync(
        Guid id, CancellationToken ct, bool fullDetails = false)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } prelude)
            return (null, prelude);

        var query  = fullDetails ? DetailsQuery() : BaseQuery();
        var order  = await query.FirstOrDefaultAsync(o => o.Id == id, ct);
        if (order is null)
            return (null, NotFound(ErrorCode.OrderNotFound, "Order not found."));

        if (AccessError(await Rule.CheckAsync(User, AccessLevel.Edit, order, ct)) is { } denied)
            return (null, denied);

        return (order, null);
    }

    /// <summary>
    /// Assembly is warehouse-bound for everyone, including holders of the unscoped <c>orders.edit</c> —
    /// physically picking stock requires being assigned to the warehouse it sits in.
    /// </summary>
    private async Task<(Order? order, IActionResult? error)> LoadOrderWithAssembleAccessAsync(
        Guid id, CancellationToken ct, bool fullDetails = false)
    {
        var canAssemble = AccessScope.Has(User, Permissions.Orders.AssembleAssigned);
        var canEdit     = AccessScope.Has(User, Permissions.Orders.Edit)
                       || AccessScope.Has(User, Permissions.Orders.EditAssigned);

        if (!canAssemble && !canEdit)
            return (null, Forbidden());

        var query = fullDetails ? DetailsQuery() : BaseQuery();
        var order = await query.FirstOrDefaultAsync(o => o.Id == id, ct);
        if (order is null)
            return (null, NotFound(ErrorCode.OrderNotFound, "Order not found."));

        var assignedIds = await scope.GetAssignedWarehouseIdsAsync(User, ct);
        if (assignedIds is null)
            return (null, Unauthorized(ErrorCode.TokenInvalid, "Invalid token."));
        if (!IsAssignedTo(assignedIds, order))
            return (null, Forbidden(ErrorCode.OrderNotAssignedToWarehouse,
                "You are not assigned to the warehouse of this order."));

        if (ExternalOrderError(order) is { } external)
            return (null, external);

        return (order, null);
    }

    private async Task<Order?> LoadOrderDetailsAsync(Guid id, CancellationToken ct) =>
        await DetailsQuery().FirstOrDefaultAsync(o => o.Id == id, ct);

    private async Task<OrderDetailsDto> MapDetailsAsync(Order order, CancellationToken ct) =>
        MapDetails(order, await LoadWarehouseNodesAsync([order.WarehouseId], ct));

    private OrderDetailsDto MapDetails(Order order, Dictionary<Guid, StoragePlaceNode> nodeById) =>
        mapper.Map<OrderDetailsDto>(order, opts => opts.Items["nodeById"] = nodeById);

    /// <summary>Loads the whole batch with the detail Include chain in one split query and the storage nodes
    /// of every warehouse it touches in one more, instead of a round of each per order.</summary>
    private async Task<(Dictionary<Guid, Order> orders, Dictionary<Guid, StoragePlaceNode> nodeById)>
        LoadBatchDetailsAsync(IQueryable<Order> source, IReadOnlyCollection<Guid> orderIds, CancellationToken ct)
    {
        var loaded   = await LoadBatchOrdersAsync(source, orderIds, ct);
        var nodeById = await LoadWarehouseNodesAsync(loaded.Values.Select(o => o.WarehouseId).Distinct().ToList(), ct);
        return (loaded, nodeById);
    }

    private async Task<Dictionary<Guid, Order>> LoadBatchOrdersAsync(
        IQueryable<Order> source, IReadOnlyCollection<Guid> orderIds, CancellationToken ct) =>
        await WithDetailsIncludes(source)
            .Where(o => orderIds.Contains(o.Id))
            .ToDictionaryAsync(o => o.Id, ct);

    /// <summary>404 <c>orderNotFound</c> for an all-or-nothing batch that did not load every id; null when it did.</summary>
    private async Task<IActionResult?> BatchNotFoundAsync(
        IReadOnlyList<Guid> orderIds, IReadOnlyDictionary<Guid, Order> loaded, CancellationToken ct)
    {
        if (loaded.Count == orderIds.Count)
            return null;

        var missingIds = orderIds.Where(id => !loaded.ContainsKey(id)).ToList();
        // only the numbers the caller may see: an id outside view access must not reveal its order
        var viewable = await Rule.QueryAsync(User, AccessLevel.View, ct);
        var missingNumbers = await viewable
            .Where(o => missingIds.Contains(o.Id))
            .OrderBy(o => o.Number)
            .Select(o => o.Number)
            .ToListAsync(ct);

        return Problem(AppProblems.Root(StatusCodes.Status404NotFound, ErrorCode.OrderNotFound,
            $"{missingIds.Count} of {orderIds.Count} orders were not found or cannot be edited.",
            new Dictionary<string, object>
            {
                ["orderNumbers"] = missingNumbers,
                ["count"]        = missingIds.Count,
            }));
    }

    /// <summary>Reloads every changed order of a batch in one query and writes their changelog entries, which
    /// also publishes realtime for each.</summary>
    private async Task SaveBatchChangelogsAsync(
        IReadOnlyList<(OrderDetailsDto before, string action)> changes,
        Dictionary<Guid, StoragePlaceNode> nodeById, CancellationToken ct)
    {
        if (changes.Count == 0)
            return;

        var ids  = changes.Select(c => c.before.Id).ToList();
        var full = await DetailsQuery().Where(o => ids.Contains(o.Id)).ToDictionaryAsync(o => o.Id, ct);

        foreach (var (before, action) in changes)
            await changeLog.CompareAndSaveToChangelog(before, MapDetails(full[before.Id], nodeById), action);
    }

    /// <summary>The batch counterpart of <see cref="PublishesAssemblyChangedAttribute"/>: the route carries no id,
    /// so the state is captured by the action and only the orders that actually changed are announced.</summary>
    private Task PublishBatchAssemblyChangedAsync(IReadOnlyDictionary<Guid, AssemblyOrderState> before,
        IReadOnlyCollection<Guid> changedOrderIds, CancellationToken ct) =>
        assemblyChanges.PublishAsync(
            before.Where(kv => changedOrderIds.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value),
            AssemblyChangeScope.Order, null, HttpContext, ct);

    /// <summary>Picks the <see cref="OrderActions"/> constant that best describes a status transition, for the
    /// changelog entry <see cref="TransitionStatus"/> and <see cref="BatchTransitionStatus"/> write.</summary>
    private static string ActionForTransition(OrderStatus from, OrderStatus to) => to switch
    {
        OrderStatus.Confirmed when from == OrderStatus.Draft => OrderActions.Confirmed,
        OrderStatus.Confirmed => OrderActions.RolledBack,
        OrderStatus.Assembly => OrderActions.SentToAssembly,
        OrderStatus.Assembled when from == OrderStatus.Shipped => OrderActions.RolledBack,
        OrderStatus.Assembled => OrderActions.Assembled,
        OrderStatus.Shipped => OrderActions.Shipped,
        OrderStatus.Canceled => OrderActions.Canceled,
        OrderStatus.Draft => OrderActions.RolledBack,
        _ => OrderActions.Updated,
    };

    // ── GET/POST /api/orders/tags ─────────────────────────────────────────────

    /// <summary>List all order tags, optionally filtered by name.</summary>
    /// <remarks>
    /// Query params: <c>search</c> (optional, fuzzy). Not paginated — ordered by search relevance, then by name.
    /// Requires view access to orders (<c>orders.view</c>, <c>orders.view_assigned</c> or
    /// <c>orders.assemble_assigned</c> — the assembly worklist filters by tag too). No error codes beyond 403
    /// <c>permissionDenied</c>.
    /// </remarks>
    [HttpGet("tags")]
    [Authorize]
    [ProducesResponseType<IReadOnlyList<OrderTagDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTags([FromQuery] string? search = null, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var tags = await db.OrderTags
            .WhereMatchesSearch(t => t.SearchString, search, fuzzy: true)
            .OrderBySearchRelevance(t => t.SearchString, search, t => t.Name)
            .Select(t => new OrderTagDto { Id = t.Id, Name = t.Name })
            .ToListAsync(ct);

        return Ok(tags);
    }

    /// <summary>Create a new order tag.</summary>
    /// <remarks>
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>. Body: <c>CreateOrderTagRequest</c> — name
    /// (trimmed before saving). Errors: 422 <c>validationError</c> (field <c>name</c>) when the trimmed name is
    /// empty; 422 <c>tagNameDuplicate</c> (field <c>name</c>) when another order tag already has this name; 403
    /// <c>permissionDenied</c>.
    /// </remarks>
    [HttpPost("tags")]
    [Authorize]
    [ProducesResponseType<OrderTagDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateTag([FromBody] CreateOrderTagRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var name = request.Name.Trim();
        if (name.Length == 0)
            return UnprocessableEntity("name", ErrorCode.ValidationError, "Tag name cannot be blank.");

        var duplicate = await db.OrderTags.AnyAsync(t => t.Name == name, ct);
        if (duplicate)
            return UnprocessableEntity("name", ErrorCode.TagNameDuplicate, $"A tag named '{name}' already exists.");

        var tag = new OrderTag { Id = Guid.NewGuid(), Name = name };
        db.OrderTags.Add(tag);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (UniqueViolations.IsTagName(e))
        {
            return UnprocessableEntity("name", ErrorCode.TagNameDuplicate, $"A tag named '{name}' already exists.");
        }

        var dto = new OrderTagDto { Id = tag.Id, Name = tag.Name };
        return Created($"/api/orders/tags/{tag.Id}", dto);
    }

    // ── GET /api/orders/supplies ──────────────────────────────────────────────

    /// <summary>Marketplace supplies for the supply picker of the orders list.</summary>
    /// <remarks>
    /// Query params: <c>search</c> (optional, exact, over the supply id and name), <c>marketplaceAccountId</c>
    /// (optional), <c>take</c> (default 50, max 200). Not paginated — newest first by creation date, whatever the
    /// search relevance. Requires view access to orders (<c>orders.view</c>, <c>orders.view_assigned</c> or
    /// <c>orders.assemble_assigned</c>). No error codes beyond 403 <c>permissionDenied</c>.
    /// </remarks>
    [HttpGet("supplies")]
    [Authorize]
    [ProducesResponseType<IReadOnlyList<MarketplaceSupplyDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSupplies(
        [FromQuery] string? search = null,
        [FromQuery] Guid? marketplaceAccountId = null,
        [FromQuery][Range(1, 200)] int take = 50,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var supplies = await db.MarketplaceSupplies
            .Where(s => marketplaceAccountId == null || s.MarketplaceAccountId == marketplaceAccountId)
            .WhereMatchesSearch(s => s.SearchString, search)
            .OrderByDescending(s => s.CreatedAt)
            .ThenBy(s => s.Id)
            .Take(take)
            .ProjectTo<MarketplaceSupplyDto>(mapper.ConfigurationProvider)
            .ToListAsync(ct);

        return Ok(supplies);
    }

    /// <summary>One marketplace supply, for a supply filter opened from a link.</summary>
    /// <remarks>
    /// Requires view access to orders (<c>orders.view</c>, <c>orders.view_assigned</c> or
    /// <c>orders.assemble_assigned</c>). Errors: 404 <c>marketplaceSupplyNotFound</c>; 403 <c>permissionDenied</c>.
    /// </remarks>
    [HttpGet("supplies/{supplyId:guid}")]
    [Authorize]
    [ProducesResponseType<MarketplaceSupplyDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSupply(Guid supplyId, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var supply = await db.MarketplaceSupplies
            .Where(s => s.Id == supplyId)
            .ProjectTo<MarketplaceSupplyDto>(mapper.ConfigurationProvider)
            .FirstOrDefaultAsync(ct);

        return supply is null
            ? NotFound(ErrorCode.MarketplaceSupplyNotFound, "Marketplace supply not found.")
            : Ok(supply);
    }

    // ── GET /api/orders ───────────────────────────────────────────────────────

    private static readonly Expression<Func<Order, DateTime?>> LabelFetchedAtSelector = o => o.MarketplaceOrder != null
        ? o.MarketplaceOrder.Parcels.Max(p => p.LabelFetchedAt)
        : null;

    internal static IQueryable<Order> WhereDateRange(IQueryable<Order> query,
        Expression<Func<Order, DateTime?>> timestamp, DateOnly? from, DateOnly? to, TimeZoneInfo zone)
    {
        if (from is null && to is null)
            return query;

        var start = from is { } first ? zone.StartOfDayUtc(first) : (DateTime?)null;
        var end = to is { } last && last < DateOnly.MaxValue ? zone.StartOfDayUtc(last.AddDays(1)) : (DateTime?)null;
        Expression<Func<DateTime?, bool>> inRange = start is null && end is null
            ? value => value != null
            : value => (start == null || value >= start) && (end == null || value < end);
        var predicate = ReplacingExpressionVisitor.Replace(inRange.Parameters[0], timestamp.Body, inRange.Body);
        return query.Where(Expression.Lambda<Func<Order, bool>>(predicate, timestamp.Parameters));
    }

    /// <summary>List orders (paginated, filtered, sorted).</summary>
    /// <remarks>
    /// Query params: <c>page</c> (default 1), <c>pageSize</c> (default 20, max 500), <c>searchString</c>,
    /// <c>warehouseId</c>, <c>type</c>, <c>status</c>, <c>statuses</c>, <c>marketplaceType</c>, <c>marketplaceAccountId</c>,
    /// <c>marketplaceStatus</c>, <c>supplyId</c>, <c>includeExternal</c> (default false), <c>catalogItemIds</c>, <c>tagIds</c>,
    /// <c>excludedTagIds</c>, <c>overdue</c>, <c>unmapped</c> (default false), <c>createdFrom</c>, <c>createdTo</c>,
    /// <c>confirmedFrom</c>, <c>confirmedTo</c>, <c>plannedShipmentFrom</c>, <c>plannedShipmentTo</c>,
    /// <c>effectiveFrom</c>, <c>effectiveTo</c>,
    /// <c>assemblyStartedFrom</c>, <c>assemblyStartedTo</c>, <c>assembledFrom</c>, <c>assembledTo</c>,
    /// <c>shippedFrom</c>, <c>shippedTo</c>, <c>inProcessFrom</c>, <c>inProcessTo</c>, <c>labelFetchedFrom</c>,
    /// <c>labelFetchedTo</c>, <c>shipmentDateFrom</c>, <c>shipmentDateTo</c>, <c>shipmentDateWithoutDelayFrom</c>,
    /// <c>shipmentDateWithoutDelayTo</c>, <c>deliveringFrom</c>, <c>deliveringTo</c>, <c>statusSyncedFrom</c>,
    /// <c>statusSyncedTo</c>, <c>sortBy</c> (default <c>Number</c>), <c>sortOrder</c> (default <c>Desc</c>).
    /// <c>statuses</c> keeps any of the supplied statuses; an empty list is unrestricted. If <c>status</c> is also
    /// supplied, both constraints apply. Status facets ignore both constraints.
    /// <c>unmapped</c> keeps orders with a marketplace line not bound to a catalog item; it applies to every count in
    /// <c>meta</c>, so <c>unmappedOrderCount</c> then equals the total.
    /// <c>overdue</c> keeps orders past their planned shipment date: <c>Assembly</c> — not assembled yet (draft,
    /// confirmed, assembly), <c>Shipment</c> — assembled but not shipped. Every facet count in <c>meta</c> —
    /// status, overdue, warehouse, marketplace/account, marketplace status — ignores its own filter and applies
    /// every other one.
    /// External orders — imported from the marketplace, never assembled here — are left out unless
    /// <c>includeExternal</c> asks for them.
    /// <c>catalogItemIds</c> keeps orders that have a box component with any of those catalog items; <c>tagIds</c> keeps
    /// orders carrying any of the tags, <c>excludedTagIds</c> drops those carrying any of them. <c>supplyId</c> keeps
    /// the postings of one marketplace supply and narrows every count in <c>meta</c>, like <c>tagIds</c>.
    /// Date filters combine with AND and apply to every count in <c>meta</c>. Each bound is an inclusive
    /// calendar day in <c>X-Time-Zone</c> or the server zone, including when a warehouse is selected.
    /// An order with no timestamp for a filtered date is excluded.
    /// The effective date filter uses the same order date as the calendar.
    /// The in-process, label fetch, marketplace shipment, shipment without delay, delivery handoff and status sync
    /// date filters apply only to FBS. They narrow results to FBS when <c>type</c> is omitted and are ignored when
    /// another type is requested. The label fetch filter uses the latest fetch across the posting's parcels.
    /// Any of the three marketplace filters also excludes orders without a <c>MarketplaceOrder</c>, so they
    /// never match Direct orders. <c>searchString</c> is the extended search — it also matches box labels and
    /// the catalog items and marketplace cards of the order contents, see <see cref="Order.MatchesExtendedSearch"/>.
    /// Requires <c>orders.view</c> or <c>orders.view_assigned</c>; <c>orders.assemble_assigned</c> alone does
    /// not open the list (403).
    /// </remarks>
    [HttpGet]
    [Authorize]
    [TimeZoneAware(UseCallerZoneOnly = true)]
    [ProducesResponseType<PaginatedWithMeta<OrderSummaryDto, OrderListMetaDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 500)] int pageSize = 20,
        [FromQuery] string? searchString = null,
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] OrderType? type = null,
        [FromQuery] OrderStatus? status = null,
        [FromQuery] IReadOnlyList<OrderStatus>? statuses = null,
        [FromQuery] MarketplaceType? marketplaceType = null,
        [FromQuery] Guid? marketplaceAccountId = null,
        [FromQuery] MarketplaceOrderStatus? marketplaceStatus = null,
        [FromQuery] Guid? supplyId = null,
        [FromQuery] bool includeExternal = false,
        [FromQuery] IReadOnlyList<Guid>? catalogItemIds = null,
        [FromQuery] IReadOnlyList<Guid>? tagIds = null,
        [FromQuery] IReadOnlyList<Guid>? excludedTagIds = null,
        [FromQuery] OrderOverdueKind? overdue = null,
        [FromQuery] bool unmapped = false,
        [FromQuery] DateOnly? createdFrom = null,
        [FromQuery] DateOnly? createdTo = null,
        [FromQuery] DateOnly? confirmedFrom = null,
        [FromQuery] DateOnly? confirmedTo = null,
        [FromQuery] DateOnly? plannedShipmentFrom = null,
        [FromQuery] DateOnly? plannedShipmentTo = null,
        [FromQuery] DateOnly? assemblyStartedFrom = null,
        [FromQuery] DateOnly? assemblyStartedTo = null,
        [FromQuery] DateOnly? assembledFrom = null,
        [FromQuery] DateOnly? assembledTo = null,
        [FromQuery] DateOnly? shippedFrom = null,
        [FromQuery] DateOnly? shippedTo = null,
        [FromQuery] DateOnly? inProcessFrom = null,
        [FromQuery] DateOnly? inProcessTo = null,
        [FromQuery] DateOnly? labelFetchedFrom = null,
        [FromQuery] DateOnly? labelFetchedTo = null,
        [FromQuery] DateOnly? shipmentDateFrom = null,
        [FromQuery] DateOnly? shipmentDateTo = null,
        [FromQuery] DateOnly? shipmentDateWithoutDelayFrom = null,
        [FromQuery] DateOnly? shipmentDateWithoutDelayTo = null,
        [FromQuery] DateOnly? deliveringFrom = null,
        [FromQuery] DateOnly? deliveringTo = null,
        [FromQuery] DateOnly? statusSyncedFrom = null,
        [FromQuery] DateOnly? statusSyncedTo = null,
        [FromQuery] DateOnly? effectiveFrom = null,
        [FromQuery] DateOnly? effectiveTo = null,
        [FromQuery] OrderSortBy sortBy = OrderSortBy.Number,
        [FromQuery] SortOrder sortOrder = SortOrder.Desc,
        CancellationToken ct = default)
    {
        if (!CanBrowseOrders)
            return Forbidden();

        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var accessible = await Rule.QueryAsync(User, AccessLevel.View, ct);

        var now = DateTime.UtcNow;

        var facetQuery = accessible
            .Where(o => includeExternal || !o.IsExternal)
            .Where(o => type == null || o.Type == type)
            .Where(o => catalogItemIds == null || catalogItemIds.Count == 0 ||
                        o.Boxes.Any(b => b.Components.Any(c => catalogItemIds.Contains(c.CatalogItemId))))
            .Where(o => tagIds == null || tagIds.Count == 0 || o.Tags.Any(t => tagIds.Contains(t.Id)))
            .Where(o => excludedTagIds == null || excludedTagIds.Count == 0 ||
                        !o.Tags.Any(t => excludedTagIds.Contains(t.Id)))
            .Where(o => !unmapped || o.MarketplaceItems.Any(i => i.CatalogItemId == null))
            .Where(o => supplyId == null || (o.MarketplaceOrder != null && o.MarketplaceOrder.SupplyId == supplyId))
            .WhereMatchesExtendedSearch((o, pattern) => o.MatchesExtendedSearch(pattern), searchString);

        // Warehouse facets must keep the same day boundaries when the selection changes.
        var zone = requestTimeZone.TimeZone ?? TimeZoneInfo.Local;
        facetQuery = WhereDateRange(facetQuery, o => o.EffectiveDate, effectiveFrom, effectiveTo, zone);
        facetQuery = WhereDateRange(facetQuery, o => o.CreatedAt, createdFrom, createdTo, zone);
        facetQuery = WhereDateRange(facetQuery, o => o.ConfirmedAt, confirmedFrom, confirmedTo, zone);
        facetQuery = WhereDateRange(facetQuery, o => o.PlannedShipmentAt, plannedShipmentFrom, plannedShipmentTo, zone);
        facetQuery = WhereDateRange(facetQuery, o => o.AssemblyStartedAt, assemblyStartedFrom, assemblyStartedTo, zone);
        facetQuery = WhereDateRange(facetQuery, o => o.AssembledAt, assembledFrom, assembledTo, zone);
        facetQuery = WhereDateRange(facetQuery, o => o.ShippedAt, shippedFrom, shippedTo, zone);

        if ((type is null or OrderType.FBS) && (inProcessFrom.HasValue || inProcessTo.HasValue || labelFetchedFrom.HasValue ||
            labelFetchedTo.HasValue || shipmentDateFrom.HasValue || shipmentDateTo.HasValue ||
            shipmentDateWithoutDelayFrom.HasValue || shipmentDateWithoutDelayTo.HasValue || deliveringFrom.HasValue ||
            deliveringTo.HasValue || statusSyncedFrom.HasValue || statusSyncedTo.HasValue))
        {
            facetQuery = facetQuery.Where(o => o.Type == OrderType.FBS && o.MarketplaceOrder != null);
            facetQuery = WhereDateRange(facetQuery, o => o.MarketplaceOrder!.InProcessAt, inProcessFrom, inProcessTo, zone);
            facetQuery = WhereDateRange(facetQuery, LabelFetchedAtSelector, labelFetchedFrom, labelFetchedTo, zone);
            facetQuery = WhereDateRange(facetQuery, o => o.MarketplaceOrder!.ShipmentDate,
                shipmentDateFrom, shipmentDateTo, zone);
            facetQuery = WhereDateRange(facetQuery, o => o.MarketplaceOrder!.ShipmentDateWithoutDelay,
                shipmentDateWithoutDelayFrom, shipmentDateWithoutDelayTo, zone);
            facetQuery = WhereDateRange(facetQuery, o => o.MarketplaceOrder!.DeliveringAt, deliveringFrom, deliveringTo, zone);
            facetQuery = WhereDateRange(facetQuery, o => o.MarketplaceOrder!.StatusSyncedAt, statusSyncedFrom, statusSyncedTo, zone);
        }

        var baseQuery = facetQuery
            .Where(o => warehouseId == null || o.WarehouseId == warehouseId)
            .Where(o => marketplaceType == null ||
                        (o.MarketplaceOrder != null && o.MarketplaceOrder.MarketplaceAccount.Type == marketplaceType))
            .Where(o => marketplaceAccountId == null ||
                        (o.MarketplaceOrder != null && o.MarketplaceOrder.MarketplaceAccountId == marketplaceAccountId))
            .Where(o => marketplaceStatus == null ||
                        (o.MarketplaceOrder != null && o.MarketplaceOrder.Status == marketplaceStatus))
            .Where(o => status == null || o.Status == status)
            .Where(o => statuses == null || statuses.Count == 0 || statuses.Contains(o.Status))
            .Where(o => overdue == null || o.OverdueKindAt(now) == overdue);

        var query = sortBy switch
        {
            OrderSortBy.Status           => baseQuery.Sort(o => o.Status, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.CreatedAt        => baseQuery.Sort(o => o.CreatedAt, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.PlannedShipmentAt => baseQuery.Sort(o => o.PlannedShipmentAt, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.EffectiveDate    => baseQuery.Sort(o => o.EffectiveDate, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.WarehouseName    => baseQuery.Sort(o => o.Warehouse != null ? o.Warehouse.Name : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.AssembledAt      => baseQuery.Sort(o => o.AssembledAt, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.ShippedAt        => baseQuery.Sort(o => o.ShippedAt, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.PositionCount    => baseQuery.Sort(o => o.Boxes.SelectMany(b => b.Components)
                .Select(c => c.CatalogItemId).Distinct().Count(), sortOrder).ThenBy(o => o.Id),
            OrderSortBy.Composition => baseQuery.Sort(o => o.Boxes.SelectMany(b => b.Components)
                .Select(c => c.CatalogItemId).Distinct().Count() == 1
                    ? o.Boxes.SelectMany(b => b.Components).Select(c => c.CatalogItem.FullName).FirstOrDefault()
                    : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.ComponentCount   => baseQuery.Sort(o => o.Boxes.SelectMany(b => b.Components)
                .Sum(c => c.Quantity), sortOrder).ThenBy(o => o.Id),
            OrderSortBy.MarketplaceType  => baseQuery.Sort(o => o.MarketplaceOrder != null
                ? (MarketplaceType?)o.MarketplaceOrder.MarketplaceAccount.Type : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.MarketplaceAccountName => baseQuery.Sort(o => o.MarketplaceOrder != null
                ? o.MarketplaceOrder.MarketplaceAccount.Name : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.ShipmentDate     => baseQuery.Sort(o => o.MarketplaceOrder != null
                ? o.MarketplaceOrder.ShipmentDate : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.ShipmentDateWithoutDelay => baseQuery
                .OrderBy(o => o.MarketplaceOrder == null || o.MarketplaceOrder.ShipmentDateWithoutDelay == null)
                .ThenSort(o => o.MarketplaceOrder != null
                    ? o.MarketplaceOrder.ShipmentDateWithoutDelay : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.AssemblyStartedAt => baseQuery
                .OrderBy(o => o.AssemblyStartedAt == null)
                .ThenSort(o => o.AssemblyStartedAt, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.StatusSyncedAt   => baseQuery.Sort(o => o.MarketplaceOrder != null
                ? (DateTime?)o.MarketplaceOrder.StatusSyncedAt : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.ReturnState      => baseQuery.Sort(o => o.MarketplaceOrder != null
                ? (MarketplaceOrderReturnState?)o.MarketplaceOrder.ReturnState : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.CancelReason     => baseQuery.Sort(o => o.MarketplaceOrder != null
                ? o.MarketplaceOrder.CancelReason : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.Notes            => baseQuery.Sort(o => o.Notes, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.MarketplaceStatus => baseQuery.Sort(o => o.MarketplaceOrder != null
                ? (MarketplaceOrderStatus?)o.MarketplaceOrder.Status : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.PostingNumber    => baseQuery.Sort(o => o.MarketplaceOrder != null
                ? o.MarketplaceOrder.PostingNumber : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.Supply           => baseQuery.Sort(o => o.MarketplaceOrder != null && o.MarketplaceOrder.Supply != null
                ? o.MarketplaceOrder.Supply.ExternalId : null, sortOrder).ThenBy(o => o.Id),
            OrderSortBy.LabelFetchedAt   => baseQuery
                .OrderBy(o => o.MarketplaceOrder == null ||
                    !o.MarketplaceOrder.Parcels.Any(p => p.LabelFetchedAt != null))
                .ThenSort(LabelFetchedAtSelector, sortOrder).ThenBy(o => o.Id),
            _                            => baseQuery.Sort(o => o.Number, sortOrder).ThenBy(o => o.Id),
        };

        // one grouping feeds every facet: each drops its own filter and keeps the others
        var cells = await facetQuery
            .GroupBy(o => new
            {
                o.Status,
                Overdue = o.OverdueKindAt(now),
                o.WarehouseId,
                AccountId = o.MarketplaceOrder != null ? (Guid?)o.MarketplaceOrder.MarketplaceAccountId : null,
                MarketplaceType = o.MarketplaceOrder != null
                    ? (MarketplaceType?)o.MarketplaceOrder.MarketplaceAccount.Type
                    : null,
                MarketplaceStatus = o.MarketplaceOrder != null ? (MarketplaceOrderStatus?)o.MarketplaceOrder.Status : null,
            })
            .Select(g => new OrderFacetCell(g.Key.Status, g.Key.Overdue, g.Key.WarehouseId, g.Key.AccountId,
                g.Key.MarketplaceType, g.Key.MarketplaceStatus, g.Count()))
            .ToListAsync(ct);

        List<OrderFacetCell> CellsExcept(OrderFacet? skip) => cells
            .Where(c => skip == OrderFacet.Status || status == null || c.Status == status)
            .Where(c => skip == OrderFacet.Status || statuses == null || statuses.Count == 0 || statuses.Contains(c.Status))
            .Where(c => skip == OrderFacet.Overdue || overdue == null || c.Overdue == overdue)
            .Where(c => skip == OrderFacet.Warehouse || warehouseId == null || c.WarehouseId == warehouseId)
            .Where(c => skip == OrderFacet.Source ||
                        ((marketplaceType == null || c.MarketplaceType == marketplaceType) &&
                         (marketplaceAccountId == null || c.AccountId == marketplaceAccountId)))
            .Where(c => skip == OrderFacet.MarketplaceStatus || marketplaceStatus == null ||
                        c.MarketplaceStatus == marketplaceStatus)
            .ToList();

        // the total is the facet cell under every filter, which spares a COUNT that re-runs the search
        var total = CellsExcept(null).Sum(c => c.Count);

        var paginated = await query
            .ProjectTo<OrderSummaryDto>(mapper.ConfigurationProvider)
            .ToPaginatedAsync(page, pageSize, total, ct);

        var overdueCells = CellsExcept(OrderFacet.Overdue);
        var statusCells = CellsExcept(OrderFacet.Status);
        var sourceCells = CellsExcept(OrderFacet.Source);
        var marketplaceStatusCells = CellsExcept(OrderFacet.MarketplaceStatus);

        var meta = new OrderListMetaDto
        {
            ComponentCount = await baseQuery
                .SelectMany(o => o.Boxes)
                .SelectMany(b => b.Components)
                .SumAsync(c => (int?)c.Quantity, ct) ?? 0,
            // only an FBS draft is held back by an unmapped line, so nothing else pays for the query
            UnmappedOrderCount = type == OrderType.FBS && status == OrderStatus.Draft
                ? await baseQuery.CountAsync(o => o.MarketplaceItems.Any(i => i.CatalogItemId == null), ct)
                : 0,
            OverdueAssemblyCount = overdueCells.Where(c => c.Overdue == OrderOverdueKind.Assembly).Sum(c => c.Count),
            OverdueShipmentCount = overdueCells.Where(c => c.Overdue == OrderOverdueKind.Shipment).Sum(c => c.Count),
            StatusCounts = Enum.GetValues<OrderStatus>()
                .Select(s => new StatusCountDto<OrderStatus>
                {
                    Status = s,
                    Count = statusCells.Where(c => c.Status == s).Sum(c => c.Count),
                })
                .ToList(),
            WarehouseCounts = CellsExcept(OrderFacet.Warehouse)
                .Where(c => c.WarehouseId != null)
                .GroupBy(c => c.WarehouseId!.Value)
                .Select(g => new WarehouseCountDto { WarehouseId = g.Key, Count = g.Sum(c => c.Count) })
                .ToList(),
            MarketplaceTypeCounts = Enum.GetValues<MarketplaceType>()
                .Select(t => new MarketplaceTypeCountDto
                {
                    Type = t,
                    Count = sourceCells.Where(c => c.MarketplaceType == t).Sum(c => c.Count),
                })
                .ToList(),
            MarketplaceAccountCounts = sourceCells
                .Where(c => c.AccountId != null)
                .GroupBy(c => c.AccountId!.Value)
                .Select(g => new MarketplaceAccountCountDto { MarketplaceAccountId = g.Key, Count = g.Sum(c => c.Count) })
                .ToList(),
            MarketplaceStatusCounts = Enum.GetValues<MarketplaceOrderStatus>()
                .Select(s => new StatusCountDto<MarketplaceOrderStatus>
                {
                    Status = s,
                    Count = marketplaceStatusCells.Where(c => c.MarketplaceStatus == s).Sum(c => c.Count),
                })
                .ToList(),
        };

        return Ok(paginated.WithMeta(meta));
    }

    // ── GET /api/orders/assembly ──────────────────────────────────────────────

    /// <summary>The current user's personal assembly worklist: full details of Assembly-status orders that have a task assigned to them.</summary>
    /// <remarks>
    /// Not paginated and not filtered — the client filters the whole list itself; every order carries
    /// <c>extendedSearchString</c> for that (see <see cref="Order.BuildExtendedSearchString"/>).
    /// Only orders in <c>Assembly</c> status with at least one <c>AssemblyTask</c> assigned to the caller are
    /// returned, and each order carries only that caller's own tasks; other assemblers' tasks are filtered out.
    /// Every task box component is annotated with <c>containsUnit</c>, computed by walking the Bundle/Variation
    /// tree — the client uses it to exclude such tasks from batch assembly.
    /// Requires view access to orders (<c>orders.view</c>, <c>orders.view_assigned</c> or
    /// <c>orders.assemble_assigned</c>).
    /// </remarks>
    [HttpGet("assembly")]
    [Authorize]
    [ProducesResponseType<List<OrderDetailsDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllAssembly(CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var userId = GetCurrentUserId();
        if (userId is null)
            return Unauthorized(ErrorCode.TokenInvalid, "Invalid token.");

        var orders = await AssemblyQuery(await Rule.QueryAsync(User, AccessLevel.View, ct), userId.Value)
            .ToListAsync(ct);

        return Ok(await MapAssemblyAsync(orders, ct));
    }

    // ── GET /api/orders/{id}/assembly ─────────────────────────────────────────

    /// <summary>One order of the caller's assembly worklist, in exactly the shape <c>GET /assembly</c> returns it.</summary>
    /// <remarks>
    /// Lets the assembly screen reread a single order after an <c>assemblyChanged</c> event or its own mutation
    /// instead of the whole list.
    /// Returns 404 <c>orderNotFound</c> when the order does not exist, is not in <c>Assembly</c>, carries no task
    /// assigned to the caller or lies outside the caller's warehouses — every case in which it is not on the list.
    /// Requires the same view access as <c>GET /assembly</c>.
    /// </remarks>
    [HttpGet("{id:guid}/assembly")]
    [Authorize]
    [ProducesResponseType<OrderDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAssemblyById(Guid id, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var userId = GetCurrentUserId();
        if (userId is null)
            return Unauthorized(ErrorCode.TokenInvalid, "Invalid token.");

        var order = await AssemblyQuery(await Rule.QueryAsync(User, AccessLevel.View, ct), userId.Value)
            .FirstOrDefaultAsync(o => o.Id == id, ct);
        if (order is null)
            return NotFound(ErrorCode.OrderNotFound, "Order not found.");

        return Ok((await MapAssemblyAsync([order], ct))[0]);
    }

    /// <summary>Assembly-status orders carrying a task of <paramref name="userId"/>, with only that user's tasks loaded.</summary>
    private static IQueryable<Order> AssemblyQuery(IQueryable<Order> accessible, Guid userId) =>
        accessible
            .Include(o => o.Warehouse)
            .Include(o => o.MarketplaceOrder!.MarketplaceAccount)
            .Include(o => o.MarketplaceOrder!.Parcels)
            .Include(o => o.CreatedBy)
            .Include(o => o.Tags)
            .Include(o => o.Boxes.OrderBy(b => b.Id)).ThenInclude(b => b.Components).ThenInclude(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(o => o.AssemblyTasks.Where(t => t.AssignedToId == userId))
                .ThenInclude(t => t.AssignedTo)
            .Include(o => o.AssemblyTasks.Where(t => t.AssignedToId == userId))
                .ThenInclude(t => t.Boxes).ThenInclude(tb => tb.OrderBox)
            .Include(o => o.AssemblyTasks.Where(t => t.AssignedToId == userId))
                .ThenInclude(t => t.Boxes).ThenInclude(tb => tb.Components).ThenInclude(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(o => o.AssemblyTasks.Where(t => t.AssignedToId == userId))
                .ThenInclude(t => t.Boxes).ThenInclude(tb => tb.Components)
                .ThenInclude(c => c.Fulfillments).ThenInclude(f => f.BundleComponents).ThenInclude(bc => bc.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(o => o.AssemblyTasks.Where(t => t.AssignedToId == userId))
                .ThenInclude(t => t.Boxes).ThenInclude(tb => tb.Components)
                .ThenInclude(c => c.Fulfillments).ThenInclude(f => f.BundleComponents).ThenInclude(bc => bc.SourceNode).ThenInclude(n => n.RootStoragePlace)
            .Include(o => o.AssemblyTasks.Where(t => t.AssignedToId == userId))
                .ThenInclude(t => t.Boxes).ThenInclude(tb => tb.Components)
                .ThenInclude(c => c.Fulfillments).ThenInclude(f => f.SourceNode).ThenInclude(n => n!.RootStoragePlace)
            .Include(o => o.AssemblyTasks.Where(t => t.AssignedToId == userId))
                .ThenInclude(t => t.Boxes).ThenInclude(tb => tb.Components)
                .ThenInclude(c => c.Fulfillments).ThenInclude(f => f.ResolvedCatalogItem).ThenInclude(ci => ci!.Group)
            .Include(o => o.AssemblyTasks.Where(t => t.AssignedToId == userId))
                .ThenInclude(t => t.Boxes).ThenInclude(tb => tb.Components)
                .ThenInclude(c => c.Fulfillments).ThenInclude(f => f.CreatedBy)
            // ReturnState compares the returned units with the lines, so both are needed
            .Include(o => o.MarketplaceItems)
                .ThenInclude(i => i.MarketplaceCard).ThenInclude(c => c!.CatalogItem)
            .Include(o => o.MarketplaceReturns)
            .Where(o => o.Status == OrderStatus.Assembly)
            .Where(o => o.AssemblyTasks.Any(t => t.AssignedToId == userId))
            .AsSplitQuery()
            .AsNoTracking();

    /// <summary>Maps worklist orders, fills <c>extendedSearchString</c> and annotates every task box component with <c>containsUnit</c>.</summary>
    private async Task<List<OrderDetailsDto>> MapAssemblyAsync(List<Order> result, CancellationToken ct)
    {
        await labels.FillMissingBarcodesAsync(result.Select(o => o.MarketplaceOrder).OfType<MarketplaceOrder>(), ct);

        var nodeById = await LoadWarehouseNodesAsync(
            result.Select(o => o.WarehouseId).Distinct().ToList(), ct);
        var dtos = mapper.Map<List<OrderDetailsDto>>(result, opts => opts.Items["nodeById"] = nodeById);
        for (var i = 0; i < dtos.Count; i++)
            dtos[i].ExtendedSearchString = result[i].BuildExtendedSearchString();

        var componentDtos = dtos
            .SelectMany(o => o.AssemblyTasks)
            .SelectMany(t => t.Boxes)
            .SelectMany(b => b.Components)
            .ToList();
        var containsUnitByCatalogItemId = await catalog.ComputeContainsUnitAsync(
            componentDtos.Select(c => c.CatalogItemId).Distinct().ToList(), ct);
        foreach (var componentDto in componentDtos)
            componentDto.ContainsUnit = containsUnitByCatalogItemId.GetValueOrDefault(componentDto.CatalogItemId);

        return dtos;
    }

    // ── GET /api/orders/{id} ──────────────────────────────────────────────────

    /// <summary>Get full order details — boxes, components, assembly tasks with their fulfillments, and marketplace data.</summary>
    /// <remarks>
    /// Returns 404 <c>orderNotFound</c> if the order does not exist.
    /// Requires <c>orders.view</c> or <c>orders.view_assigned</c>; <c>orders.assemble_assigned</c> alone does
    /// not open the order page (403).
    /// </remarks>
    [HttpGet("{id:guid}")]
    [Authorize]
    [ProducesResponseType<OrderDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct = default)
    {
        if (!CanBrowseOrders)
            return Forbidden();

        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } prelude)
            return prelude;

        var order = await DetailsQuery().FirstOrDefaultAsync(o => o.Id == id, ct);
        if (order is null)
            return NotFound(ErrorCode.OrderNotFound, "Order not found.");

        if (AccessError(await Rule.CheckAsync(User, AccessLevel.View, order, ct)) is { } denied)
            return denied;

        var details = await MapDetailsAsync(order, ct);
        if (!order.IsExternal)
            details.StageActors = await stageActors.GetAsync(AppEntityType.Order, id,
                [
                    new(nameof(details.ConfirmedAt), details.ConfirmedAt, OrderActions.Confirmed, OrderActions.RolledBack),
                    new(nameof(details.AssemblyStartedAt), details.AssemblyStartedAt,
                        OrderActions.SentToAssembly, OrderActions.Assigned, OrderActions.SelfAssigned),
                    new(nameof(details.AssembledAt), details.AssembledAt, OrderActions.Assembled),
                    new(nameof(details.ShippedAt), details.ShippedAt, OrderActions.Shipped),
                    new(nameof(details.CanceledAt), details.CanceledAt, OrderActions.Canceled),
                ], ct);
        return Ok(details);
    }

    // ── GET /api/orders/{id}/composition-preview ──────────────────────────────

    /// <summary>Boxes and components of one order, trimmed to the first few positions.</summary>
    /// <remarks>
    /// Feeds the hover preview in the order list, so it carries neither assembly tasks nor marketplace data.
    /// Returns 404 <c>orderNotFound</c> if the order does not exist. Requires the same view access as
    /// <see cref="GetById"/>.
    /// </remarks>
    [HttpGet("{id:guid}/composition-preview")]
    [Authorize]
    [ProducesResponseType<OrderCompositionPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCompositionPreview(Guid id, CancellationToken ct = default)
    {
        if (!CanBrowseOrders)
            return Forbidden();

        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } prelude)
            return prelude;

        var order = await db.Orders
            .AsNoTracking()
            .Where(o => o.Id == id)
            .Select(o => new
            {
                o.WarehouseId,
                // same order as WithDetailsIncludes pins, so position-based box names agree with the order page
                Boxes = o.Boxes
                    .OrderBy(b => b.Id)
                    .Select(b => new
                    {
                        b.Id,
                        b.Label,
                        Components = b.Components
                            .OrderByDescending(c => c.Quantity)
                            .ThenBy(c => c.CatalogItem.Name)
                            .Select(c => new OrderCompositionPreviewComponentDto
                            {
                                CatalogItemId = c.CatalogItemId,
                                CatalogItemName = c.CatalogItem.Name,
                                Quantity = c.Quantity,
                            })
                            .ToList(),
                    })
                    .ToList(),
            })
            .FirstOrDefaultAsync(ct);

        if (order is null)
            return NotFound(ErrorCode.OrderNotFound, "Order not found.");

        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.View, order.WarehouseId ?? Guid.Empty, ct)) is { } denied)
            return denied;

        var positionCount = order.Boxes.Sum(b => b.Components.Count);
        var budget = CompositionPreviewPositionLimit;
        var boxes = new List<OrderCompositionPreviewBoxDto>(order.Boxes.Count);

        foreach (var box in order.Boxes)
        {
            var take = Math.Min(budget, box.Components.Count);
            budget -= take;
            boxes.Add(new OrderCompositionPreviewBoxDto
            {
                Id = box.Id,
                Label = box.Label,
                Components = box.Components.Take(take).ToList(),
            });
        }

        return Ok(new OrderCompositionPreviewDto
        {
            BoxCount = order.Boxes.Count,
            PositionCount = positionCount,
            TotalQuantity = order.Boxes.Sum(b => b.Components.Sum(c => c.Quantity)),
            Boxes = boxes,
            HiddenPositionCount = Math.Max(0, positionCount - CompositionPreviewPositionLimit),
        });
    }

    // ── POST /api/orders/composition-summary ──────────────────────────────────

    /// <summary>Box components of several orders summed per catalog item.</summary>
    /// <remarks>
    /// Body: <c>OrderCompositionSummaryRequest</c> — <c>orderIds</c> (duplicates are collapsed, unknown ids are
    /// skipped). Returns 422 <c>required</c> for an empty list. Items come in no particular order.
    /// Requires <c>orders.view</c>, or <c>orders.view_assigned</c> limited to the caller's warehouses —
    /// 403 <c>orderNotAssignedToWarehouse</c> when any of the orders lies outside them.
    /// </remarks>
    [HttpPost("composition-summary")]
    [Authorize]
    [ProducesResponseType<OrderCompositionSummaryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetCompositionSummary(
        [FromBody] OrderCompositionSummaryRequest request, CancellationToken ct = default)
    {
        var orderIds = request.OrderIds.Distinct().ToList();
        if (orderIds.Count == 0)
            return UnprocessableEntity(nameof(request.OrderIds), ErrorCode.Required, "No orders were requested.");

        if (!CanBrowseOrders)
            return Forbidden();

        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var narrowing = await scope.GetWarehouseNarrowingAsync(User, Permissions.Orders.View, ct);
        if (AccessError(narrowing.Verdict) is { } tokenError)
            return tokenError;

        if (narrowing.Ids is { } assignedIds)
        {
            var outside = await db.Orders
                .AnyAsync(o => orderIds.Contains(o.Id)
                               && (o.WarehouseId == null || !assignedIds.Contains(o.WarehouseId.Value)), ct);

            if (outside)
                return Forbidden(ErrorCode.OrderNotAssignedToWarehouse,
                    "Some of the orders belong to a warehouse you are not assigned to.");
        }

        var totals = await db.OrderBoxComponents
            .AsNoTracking()
            .Where(c => orderIds.Contains(c.OrderBox.OrderId))
            .GroupBy(c => c.CatalogItemId)
            .Select(g => new
            {
                CatalogItemId = g.Key,
                Quantity = g.Sum(c => c.Quantity),
                OrderCount = g.Select(c => c.OrderBox.OrderId).Distinct().Count(),
            })
            .ToListAsync(ct);

        var itemIds = totals.Select(t => t.CatalogItemId).ToList();
        var names = await db.CatalogItems
            .AsNoTracking()
            .Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.FullName, i.Article })
            .ToDictionaryAsync(i => i.Id, ct);

        return Ok(new OrderCompositionSummaryDto
        {
            Items = totals
                .Select(t => new OrderCompositionSummaryItemDto
                {
                    CatalogItemId = t.CatalogItemId,
                    CatalogItemName = names[t.CatalogItemId].FullName,
                    Article = names[t.CatalogItemId].Article,
                    Quantity = t.Quantity,
                    OrderCount = t.OrderCount,
                })
                .ToList(),
        });
    }

    // ── POST /api/orders/assembly-check/preview ───────────────────────────────

    /// <summary>What is left to assemble in several orders, shaped as assembly tasks for the stock check dialog.</summary>
    /// <remarks>
    /// Body: <c>AssemblyCheckPreviewRequest</c> — <c>orderIds</c> (duplicates are collapsed, unknown ids are
    /// skipped). Returns 422 <c>required</c> for an empty list.
    /// An <c>Assembly</c> order contributes every task it has, whoever it is assigned to; a <c>Draft</c> or
    /// <c>Confirmed</c> order contributes the one task assignment would create from its boxes — its id is the
    /// order's, box and component ids are the order's own. Component <c>quantity</c> is what is still left to
    /// assemble, <c>fulfillments</c> is empty and <c>containsUnit</c> is filled as in <c>GET /assembly</c>.
    /// Orders in any other status, external ones and ones outside the caller's warehouses are left out.
    /// Requires <c>orders.view</c> or <c>orders.view_assigned</c>.
    /// </remarks>
    [HttpPost("assembly-check/preview")]
    [Authorize]
    [ProducesResponseType<AssemblyCheckPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetAssemblyCheckPreview(
        [FromBody] AssemblyCheckPreviewRequest request, CancellationToken ct = default)
    {
        var orderIds = request.OrderIds.Distinct().ToList();
        if (orderIds.Count == 0)
            return UnprocessableEntity(nameof(request.OrderIds), ErrorCode.Required, "No orders were requested.");

        if (!CanBrowseOrders)
            return Forbidden();

        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var accessible = await Rule.QueryAsync(User, AccessLevel.View, ct);
        return Ok(await assemblyCheck.PreviewAsync(accessible, orderIds, ct));
    }

    // ── POST /api/orders/assembly-check ───────────────────────────────────────

    /// <summary>Checks whether the shelves hold what a set of fulfillments would take, without recording any.</summary>
    /// <remarks>
    /// Body: <c>AssemblyCheckRequest</c> — <c>items[]</c> of <c>{ catalogItemId, fulfillment }</c>, the fulfillment
    /// in the same shape <c>batch-fulfill</c> takes. Demand is summed per catalog item and storage node over the
    /// whole request and compared with the current stock; <c>insufficientInventoryErrors</c> carries one error
    /// per pair that falls short, in the same shape as <c>batch-fulfill</c>'s. Unit picks and items of unknown
    /// catalog ids ask nothing of stock. Nothing is written and nothing is locked.
    /// Requires <c>orders.view</c> or <c>orders.view_assigned</c>; with the latter every storage node of the request
    /// must belong to one of the caller's warehouses, otherwise 403 <c>warehouseNotAssigned</c>.
    /// </remarks>
    [HttpPost("assembly-check")]
    [Authorize]
    [ProducesResponseType<AssemblyCheckResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CheckAssembly(
        [FromBody] AssemblyCheckRequest request, CancellationToken ct = default)
    {
        if (!CanBrowseOrders)
            return Forbidden();

        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var narrowing = await scope.GetWarehouseNarrowingAsync(User, Permissions.Orders.View, ct);
        if (AccessError(narrowing.Verdict) is { } tokenError)
            return tokenError;

        if (narrowing.Ids is { } assignedIds)
        {
            var nodeIds = request.Items
                .SelectMany(i => (i.Fulfillment.BundleComponents ?? []).Select(b => (Guid?)b.SourceNodeId)
                    .Append(i.Fulfillment.SourceNodeId))
                .OfType<Guid>()
                .Distinct()
                .ToList();

            var outside = await db.StoragePlacesNodes
                .AnyAsync(n => nodeIds.Contains(n.Id) && !assignedIds.Contains(n.RootStoragePlace.WarehouseId), ct);

            if (outside)
                return Forbidden(ErrorCode.WarehouseNotAssigned,
                    "Some of the storage nodes belong to a warehouse you are not assigned to.");
        }

        return Ok(await assemblyCheck.CheckAsync(request.Items, ct));
    }

    // ── POST /api/orders/assembly-tasks/last-picks ────────────────────────────

    /// <summary>The caller's variant choices from their latest assembly of each item at each warehouse.</summary>
    /// <remarks>
    /// Body: <c>AssemblyLastPicksRequest</c> — <c>items[]</c> of <c>{ catalogItemId, warehouseId }</c>. For each pair
    /// the latest non-unit fulfillment the caller created for a component of that item, in an order of that
    /// warehouse, is turned into a hint: <c>chain</c> — the variant picked at every level of a Variation;
    /// <c>bundlePicks</c> — the variant picked at every variation slot of a Bundle (or of the Bundle a Variation
    /// resolved to), found by matching the recorded leaves against the current composition. Standard items get no
    /// hint, and neither does a pair with no such fulfillment, a variant that is no longer a member, or a Bundle
    /// some current leaf of which was not picked last time; in the last case a Variation keeps its <c>chain</c>.
    /// Cells are never part of a hint. Requires view access to orders (<c>orders.view</c>,
    /// <c>orders.view_assigned</c> or <c>orders.assemble_assigned</c>).
    /// </remarks>
    [HttpPost("assembly-tasks/last-picks")]
    [Authorize]
    [ProducesResponseType<List<AssemblyLastPickDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLastPicks(
        [FromBody] AssemblyLastPicksRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var userId = GetCurrentUserId();
        if (userId is null)
            return Unauthorized(ErrorCode.TokenInvalid, "Invalid token.");

        return Ok(await pickHints.GetLastPicksAsync(userId.Value, request.Items, ct));
    }

    // ── POST /api/orders/direct ───────────────────────────────────────────────

    /// <summary>Create a Direct (non-marketplace) order in Draft status.</summary>
    /// <remarks>
    /// Body: <c>CreateDirectOrderRequest</c> — warehouseId (required), notes, plannedShipmentAt.
    /// The order is created empty; boxes and components are added afterwards.
    /// Returns 422 <c>warehouseNotFound</c> for an unknown warehouse.
    /// Requires <c>orders.edit</c>, or <c>orders.edit_assigned</c> for the target warehouse.
    /// </remarks>
    [Transactional]
    [HttpPost("direct")]
    [Authorize]
    [ProducesResponseType<OrderDetailsDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateDirect([FromBody] CreateDirectOrderRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var warehouse = await db.Warehouses.FindAsync([request.WarehouseId], ct);
        if (warehouse is null)
            return UnprocessableEntity("warehouseId", ErrorCode.WarehouseNotFound, "Warehouse not found.");

        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, request.WarehouseId, ct)) is { } denied)
            return denied;

        var order = await orders.CreateDirectOrderAsync(request, GetCurrentUserId(), ct);

        var full = await LoadOrderDetailsAsync(order.Id, ct);
        var dto  = await MapDetailsAsync(full!, ct);
        await changeLog.CompareAndSaveToChangelog(null, dto, OrderActions.Created);

        return CreatedAtAction(nameof(GetById), new { id = order.Id }, dto);
    }

    // ── PUT /api/orders/{id} ──────────────────────────────────────────────────

    /// <summary>Update an order's notes and planned shipment date.</summary>
    /// <remarks>
    /// Body: <c>UpdateOrderRequest</c> — only <c>notes</c> and <c>plannedShipmentAt</c> are writable here;
    /// composition and status are changed through their own endpoints. Allowed in any status.
    /// Returns 404 <c>orderNotFound</c>, 409 <c>entityLocked</c> when another request is changing the order —
    /// nothing was written. Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPut("{id:guid}")]
    [Authorize]
    [ProducesResponseType<OrderDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateOrderRequest request, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct, fullDetails: true);
        if (error is not null) return error;

        var beforeDto = await MapDetailsAsync(order!, ct);

        await orders.UpdateOrderAsync(order!, request, ct);

        var full = await LoadOrderDetailsAsync(id, ct);
        var afterDto = await MapDetailsAsync(full!, ct);
        await changeLog.CompareAndSaveToChangelog(beforeDto, afterDto, OrderActions.Updated);

        return Ok(afterDto);
    }

    // ── PATCH /api/orders/{id}/attachments ────────────────────────────────────

    /// <summary>Update the order's attachments. Allowed in any status.</summary>
    /// <remarks>
    /// Returns 404 <c>orderNotFound</c>; 422 <c>dataFileNotFound</c> (field <c>attachments</c>) for an
    /// unknown attachment id; 409 <c>entityLocked</c> when another request is changing the order — nothing
    /// was written. Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPatch("{id:guid}/attachments")]
    [Authorize]
    [ProducesResponseType<OrderDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateAttachments(Guid id, [FromBody] UpdateAttachmentsRequest request,
        CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct, fullDetails: true);
        if (error is not null) return error;

        var beforeDto = await MapDetailsAsync(order!, ct);

        var problem = await fileBinding.BindListAsync(request.Attachments, order!.Images,
            db.OrderImages, setOwner: img => img.OrderId = order.Id, field: "attachments", ct);
        if (problem is not null) return Problem(problem);

        await db.SaveChangesAsync(ct);

        var full = await LoadOrderDetailsAsync(id, ct);
        var afterDto = await MapDetailsAsync(full!, ct);
        await changeLog.CompareAndSaveToChangelog(beforeDto, afterDto, OrderActions.Updated);

        return Ok(afterDto);
    }

    // ── PATCH /api/orders/{id}/tags ───────────────────────────────────────────

    /// <summary>Replace the order's tags. Allowed in any status.</summary>
    /// <remarks>
    /// Body: <c>UpdateTagsRequest</c> — the full tag id set; unknown ids are ignored. Returns 404
    /// <c>orderNotFound</c>, 409 <c>entityLocked</c> when another request is changing the order — nothing
    /// was written. Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPatch("{id:guid}/tags")]
    [Authorize]
    [ProducesResponseType<OrderDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateTags(Guid id, [FromBody] UpdateTagsRequest request,
        CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct, fullDetails: true);
        if (error is not null) return error;

        var beforeDto = await MapDetailsAsync(order!, ct);

        var newTags = await db.OrderTags.Where(t => request.Tags.Contains(t.Id)).ToListAsync(ct);
        order!.Tags.Clear();
        foreach (var tag in newTags)
            order.Tags.Add(tag);

        await db.SaveChangesAsync(ct);

        var full = await LoadOrderDetailsAsync(id, ct);
        var afterDto = await MapDetailsAsync(full!, ct);
        await changeLog.CompareAndSaveToChangelog(beforeDto, afterDto, OrderActions.Updated);

        return Ok(afterDto);
    }

    // ── DELETE /api/orders/{id} ───────────────────────────────────────────────

    /// <summary>Delete an order. Only allowed in Draft status.</summary>
    /// <remarks>
    /// Returns 422 <c>orderNotDraft</c> for any other status, 422 <c>orderIsMarketplaceDraft</c> for an FBS draft —
    /// the sync deletes it once its posting is split — 404 <c>orderNotFound</c> if it does not exist,
    /// 409 <c>entityLocked</c> when another request is changing the order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>(ForDelete = true)]
    [HttpDelete("{id:guid}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct, fullDetails: true);
        if (error is not null) return error;

        var beforeDto = await MapDetailsAsync(order!, ct);

        try
        {
            await orders.DeleteOrderAsync(order!, ct);
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }

        await changeLog.CompareAndSaveToChangelog(beforeDto, null, OrderActions.Deleted);

        return NoContent();
    }

    // ── PUT /api/orders/{id}/status ───────────────────────────────────────────

    /// <summary>Move the order to another status.</summary>
    /// <remarks>
    /// Body: <c>TransitionOrderStatusRequest</c> — <c>targetStatus</c>. Allowed transitions:
    /// <list type="bullet">
    ///   <item>Draft → Confirmed | Canceled</item>
    ///   <item>Confirmed → Draft (not FBS) | Assembly | Canceled</item>
    ///   <item>Assembly → Confirmed | Assembled | Canceled</item>
    ///   <item>Assembled → Shipped</item>
    ///   <item>Shipped → Assembled</item>
    ///   <item>Canceled → Draft (Direct orders) | Confirmed (FBO, FBS orders)</item>
    /// </list>
    /// Anything else is 422 <c>orderInvalidStatusTransition</c>. An FBS draft moves only with the marketplace sync,
    /// so any transition of one is 422 <c>orderIsMarketplaceDraft</c>. Assembly → Confirmed is additionally refused
    /// when any assembly task is already <c>Done</c>; otherwise it deletes every assembly task of the order and
    /// restores the inventory of their fulfillments. Assembled is normally reached automatically when the last
    /// task turns Done with every component fully fulfilled (see the assembly-task status endpoint); Assembly →
    /// Assembled through this endpoint is the manual recovery path for when that condition became true only
    /// after the last task was already Done (e.g. a missing fulfillment was added afterwards) — it re-checks the
    /// same condition (every task Done and fully fulfilled) and is refused with 422
    /// <c>orderInvalidStatusTransition</c> otherwise. Shipped → Assembled is a pure status change — inventory was
    /// already deducted when fulfillments were added during assembly and is not touched by shipment or its
    /// rollback. Cancelling is refused with 422 <c>orderHasFulfillments</c>
    /// while any fulfillment still exists. Leaving Canceled deletes the assembly tasks the order kept from
    /// before it was canceled. Returns 404 <c>orderNotFound</c>, 409 <c>inventoryWriteConflict</c>
    /// when the inventory restored by Assembly → Confirmed loses to concurrent stock writes — nothing was
    /// written and the request can be repeated; 409 <c>entityLocked</c> when another request is changing the
    /// order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPut("{id:guid}/status")]
    [Authorize]
    [ProducesResponseType<OrderDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> TransitionStatus(
        Guid id, [FromBody] TransitionOrderStatusRequest request, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct, fullDetails: true);
        if (error is not null) return error;

        var fromStatus = order!.Status;
        var beforeDto  = await MapDetailsAsync(order, ct);

        try
        {
            await orders.TransitionOrderStatusAsync(order, request.TargetStatus, ct);
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }
        catch (InventoryWriteConflictException)
        {
            return Conflict(ErrorCode.InventoryWriteConflict,
                "Stock for this item was changed concurrently; nothing was written.");
        }

        var full = await LoadOrderDetailsAsync(id, ct);
        var afterDto = await MapDetailsAsync(full!, ct);
        await changeLog.CompareAndSaveToChangelog(beforeDto, afterDto, ActionForTransition(fromStatus, request.TargetStatus));

        return Ok(afterDto);
    }

    // ── POST /api/orders/{id}/self-assign ─────────────────────────────────────

    /// <summary>Take a Confirmed order for yourself: moves it to Assembly and creates one task with all of its boxes, assigned to the caller.</summary>
    /// <remarks>
    /// Requires <c>orders.self_assign</c> and an assignment to the order's warehouse — otherwise 403, with
    /// <c>orderNotAssignedToWarehouse</c> in the latter case. The warehouse check is skipped for holders of the
    /// unscoped <c>orders.view</c>, who see every order anyway. Returns 422 <c>orderNotConfirmed</c> if the order
    /// is in any other status, 422 <c>orderHasAssemblyTasks</c> if it already has assembly tasks,
    /// 404 <c>orderNotFound</c> if it does not exist, 409 <c>entityLocked</c> when another request is changing
    /// the order — nothing was written.
    /// </remarks>
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPost("{id:guid}/self-assign")]
    [Authorize]
    [ProducesResponseType<OrderDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SelfAssign(Guid id, CancellationToken ct = default)
    {
        if (!User.HasClaim("permission", Permissions.Orders.SelfAssign))
            return Forbidden();

        var narrowing = await scope.GetWarehouseNarrowingAsync(User, Permissions.Orders.View, ct);
        if (AccessError(narrowing.Verdict) is { } tokenError)
            return tokenError;

        var order = await DetailsQuery().FirstOrDefaultAsync(o => o.Id == id, ct);
        if (order is null)
            return NotFound(ErrorCode.OrderNotFound, "Order not found.");

        if (narrowing.Ids is { } assignedIds && !IsAssignedTo(assignedIds, order))
            return Forbidden(ErrorCode.OrderNotAssignedToWarehouse,
                "You are not assigned to the warehouse of this order.");

        var userId = GetCurrentUserId();
        if (userId is null)
            return Unauthorized(ErrorCode.TokenInvalid, "Invalid token.");

        var beforeDto = await MapDetailsAsync(order, ct);

        try
        {
            await orders.AssignOrderAsync(order, userId.Value, ct);
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }

        var full = await LoadOrderDetailsAsync(id, ct);
        var afterDto = await MapDetailsAsync(full!, ct);
        await changeLog.CompareAndSaveToChangelog(beforeDto, afterDto, OrderActions.SelfAssigned);

        return Ok(afterDto);
    }

    // ── POST /api/orders/labels ───────────────────────────────────────────────

    /// <summary>Marketplace labels for the given orders, merged into one printable PDF.</summary>
    /// <remarks>
    /// Lives here rather than under integrations because it is invoked from the order list and is
    /// scoped by warehouse like every other order operation.
    /// Body: <c>orderIds</c> (deduplicated, at most <c>Marketplaces:Labels:MaxOrdersPerJob</c>), an optional
    /// <c>grouping</c> and an optional <c>forceRegenerate</c>. Answers <c>application/pdf</c> — one merged
    /// document in the order the ids were sent.
    /// <para>All or nothing: if any requested label is missing the file is withheld entirely. A batch of 30
    /// quietly arriving with 28 labels means two unshipped boxes.</para>
    /// <list type="bullet">
    ///   <item>422 <c>required</c> — empty <c>orderIds</c></item>
    ///   <item>422 <c>outOfRange</c> (<c>args.max</c>) — more than <c>MaxOrdersPerJob</c> requested</item>
    ///   <item>403 <c>orderNotAssignedToWarehouse</c> — an order lies outside the caller's warehouses</item>
    ///   <item>422 <c>marketplaceOrderNotFromMarketplace</c> (<c>args.orderIds</c>) — an order has no posting</item>
    ///   <item>422 <c>marketplaceOrderNotAwaitingDeliver</c> (<c>args.postingNumbers</c>, <c>args.count</c>) —
    ///     a label is not stored yet and its posting is not awaiting shipment</item>
    ///   <item>409 <c>marketplaceLabelNotReady</c> (<c>args.postingNumbers</c>, <c>args.count</c>) — the
    ///     marketplace has not produced every label yet</item>
    ///   <item>502 <c>marketplaceApiError</c> (<c>args.marketplaceStatus</c>, <c>args.marketplaceResponse</c>)</item>
    /// </list>
    /// <c>count</c> travels beside <c>postingNumbers</c> because the client interpolates a scalar to pluralize;
    /// an array cannot. Per-posting labels are cached in <c>DataFile</c>, so a repeat call does not hit the
    /// marketplace; the merged document itself is not stored.
    /// <para><c>forceRegenerate</c> ignores that cache: every label is refetched from the marketplace and the
    /// stored file replaced. Since only a posting awaiting shipment can be reprinted, a forced job answers
    /// 422 <c>marketplaceOrderNotAwaitingDeliver</c> for any posting that has moved on — including ones that
    /// would have reprinted from the cache.</para>
    /// Requires <c>orders.view</c>, or <c>orders.view_assigned</c> limited to the caller's warehouses.
    /// </remarks>
    [HttpPost("labels")]
    [Authorize]
    [Produces("application/pdf", "application/problem+json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetLabels([FromBody] OrderLabelsRequest request, CancellationToken ct = default)
    {
        var orderIds = request.OrderIds.Distinct().ToList();
        if (orderIds.Count == 0)
            return UnprocessableEntity(nameof(request.OrderIds), ErrorCode.Required, "No orders were requested.");

        var maxLabelOrders = marketplacesOptions.Value.Labels.MaxOrdersPerJob;
        if (orderIds.Count > maxLabelOrders)
            return UnprocessableEntity(nameof(request.OrderIds), ErrorCode.OutOfRange,
                $"At most {maxLabelOrders} labels can be printed at once.",
                new Dictionary<string, object> { ["max"] = maxLabelOrders });

        if (!CanBrowseOrders)
            return Forbidden();

        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } error)
            return error;

        var narrowing = await scope.GetWarehouseNarrowingAsync(User, Permissions.Orders.View, ct);
        if (AccessError(narrowing.Verdict) is { } tokenError)
            return tokenError;

        if (narrowing.Ids is { } assignedIds)
        {
            var outside = await db.Orders
                .AnyAsync(o => orderIds.Contains(o.Id)
                               && (o.WarehouseId == null || !assignedIds.Contains(o.WarehouseId.Value)), ct);

            if (outside)
                return Forbidden(ErrorCode.OrderNotAssignedToWarehouse,
                    "Some of the orders belong to a warehouse you are not assigned to.");
        }

        LabelBundle bundle;
        try
        {
            bundle = await labels.BuildAsync(orderIds, request.Grouping, GetCurrentUserId(),
                request.ForceRegenerate, request.PrintAccountName, request.PrintArticle, request.SmallArticle,
                request.Copies, ct);
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }
        catch (MarketplaceApiException ex)
        {
            return Problem(AppProblems.Root(StatusCodes.Status502BadGateway,
                ErrorCode.MarketplaceApiError, ex.Message, ex.Args));
        }

        if (bundle.NonMarketplaceOrderIds.Count > 0)
            return UnprocessableEntity(nameof(request.OrderIds), ErrorCode.MarketplaceOrderNotFromMarketplace,
                "Some of the orders did not come from a marketplace.",
                new Dictionary<string, object> { ["orderIds"] = bundle.NonMarketplaceOrderIds });

        if (bundle.NotAwaitingDeliverPostingNumbers.Count > 0)
            return UnprocessableEntity(nameof(request.OrderIds), ErrorCode.MarketplaceOrderNotAwaitingDeliver,
                "A label that is not stored yet can only be printed for a posting awaiting shipment.",
                new Dictionary<string, object>
                {
                    ["postingNumbers"] = bundle.NotAwaitingDeliverPostingNumbers,
                    ["count"] = bundle.NotAwaitingDeliverPostingNumbers.Count,
                });

        if (bundle.UnreadablePostingNumbers.Count > 0)
            return Problem(AppProblems.Root(StatusCodes.Status409Conflict,
                ErrorCode.MarketplaceLabelFormatChanged,
                "The marketplace label format has changed and a label can no longer be matched to its posting.",
                new Dictionary<string, object>
                {
                    ["postingNumbers"] = bundle.UnreadablePostingNumbers,
                    ["count"] = bundle.UnreadablePostingNumbers.Count,
                }));

        if (bundle.NotReadyPostingNumbers.Count > 0)
            // count travels separately: the client interpolates a scalar, an array does not pluralize
            return Problem(AppProblems.Root(StatusCodes.Status409Conflict, ErrorCode.MarketplaceLabelNotReady,
                "The marketplace has not produced all of the labels yet.",
                new Dictionary<string, object>
                {
                    ["postingNumbers"] = bundle.NotReadyPostingNumbers,
                    ["count"] = bundle.NotReadyPostingNumbers.Count,
                }));

        // a MemoryStream, because PdfDocument.Save needs a seekable target and Response.Body is not one
        return File(new MemoryStream(bundle.Pdf!), "application/pdf", "labels.pdf");
    }

    // ── POST /api/orders/batch-self-assign ────────────────────────────────────

    /// <summary>Self-assign several orders in one request, with partial-success semantics.</summary>
    /// <remarks>
    /// Body: <c>BatchSelfAssignRequest</c> — <c>orderIds</c> (duplicates are collapsed). Each order is checked
    /// independently and always answers 200 with <c>BatchSelfAssignResponse</c>: successful ids in
    /// <c>assignedOrderIds</c>, the rest in <c>failedItems</c> as <c>{ orderId, orderNumber, error }</c> with the
    /// real error code (<c>orderNotFound</c>, <c>orderNotAssignedToWarehouse</c>, <c>orderNotConfirmed</c>, <c>orderHasAssemblyTasks</c>, …).
    /// A business failure of one order does not undo the others: already-assigned orders stay assigned when
    /// later ones fail. 409 <c>entityLocked</c> when another request is changing one of the orders — nothing
    /// was written.
    /// 403 is returned only for the request as a whole, when <c>orders.self_assign</c> is missing.
    /// Holders of the unscoped <c>orders.view</c> are not narrowed to their assigned warehouses.
    /// The route carries no id, so realtime change events are published explicitly for each assigned order.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-self-assign")]
    [Authorize]
    [ProducesResponseType<BatchSelfAssignResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BatchSelfAssign(
        [FromBody] BatchSelfAssignRequest request, CancellationToken ct = default)
    {
        if (!User.HasClaim("permission", Permissions.Orders.SelfAssign))
            return Forbidden();

        var narrowing = await scope.GetWarehouseNarrowingAsync(User, Permissions.Orders.View, ct);
        if (AccessError(narrowing.Verdict) is { } tokenError)
            return tokenError;

        var userId = GetCurrentUserId();
        if (userId is null)
            return Unauthorized(ErrorCode.TokenInvalid, "Invalid token.");

        var orderIds = request.OrderIds.Distinct().ToList();
        await locks.LockManyAsync<Order>(orderIds, ct);

        var (loaded, nodeById) = await LoadBatchDetailsAsync(db.Orders, orderIds, ct);
        var assemblyBefore     = await assemblyChanges.CaptureAsync(loaded.Keys, ct);

        var assignedOrderIds = new List<Guid>();
        var failedItems      = new List<BatchSelfAssignFailedItem>();
        var changes          = new List<(OrderDetailsDto before, string action)>();

        void Fail(Guid orderId, ErrorCode code, string message, int? number = null) =>
            failedItems.Add(new BatchSelfAssignFailedItem
            {
                OrderId     = orderId,
                OrderNumber = number,
                Error       = AppProblems.MakeError(code, message),
            });

        foreach (var orderId in orderIds)
        {
            if (!loaded.TryGetValue(orderId, out var order))
            {
                Fail(orderId, ErrorCode.OrderNotFound, "Order not found.");
                continue;
            }

            if (narrowing.Ids is { } assignedIds && !IsAssignedTo(assignedIds, order))
            {
                Fail(orderId, ErrorCode.OrderNotAssignedToWarehouse,
                    "You are not assigned to the warehouse of this order.", order.Number);
                continue;
            }

            var beforeDto = MapDetails(order, nodeById);

            try
            {
                await orders.AssignOrderAsync(order, userId.Value, ct);
                assignedOrderIds.Add(orderId);
                changes.Add((beforeDto, OrderActions.SelfAssigned));
            }
            catch (ValidationException ex)
            {
                Fail(orderId, ex.ErrorCode, ex.Message, order.Number);
            }
        }

        await SaveBatchChangelogsAsync(changes, nodeById, ct);
        await PublishBatchAssemblyChangedAsync(assemblyBefore, assignedOrderIds, ct);

        return Ok(new BatchSelfAssignResponse
        {
            AssignedOrderIds = assignedOrderIds,
            FailedItems      = failedItems,
        });
    }

    // ── POST /api/orders/batch-assign ─────────────────────────────────────────

    /// <summary>Assign several Confirmed orders to one employee in one request, with partial-success semantics.</summary>
    /// <remarks>
    /// The admin counterpart of <c>batch-self-assign</c>: each order moves to Assembly and gets one task with all
    /// of its boxes, assigned to <c>assigneeId</c>. The assignee must hold <c>orders.assemble_assigned</c> and be
    /// assigned to the warehouse of each order.
    /// Body: <c>BatchAssignRequest</c> — <c>orderIds</c> (duplicates are collapsed) and <c>assigneeId</c>.
    /// Always answers 200 with <c>BatchAssignResponse</c>: successful ids in <c>assignedOrderIds</c>, the rest in
    /// <c>failedItems</c> as <c>{ orderId, orderNumber, error }</c> with the real error code (<c>orderNotFound</c>,
    /// <c>orderNotConfirmed</c>, <c>orderHasAssemblyTasks</c>, <c>assigneeNotAssignedToWarehouse</c>, …). An order
    /// outside the caller's edit access is reported as <c>orderNotFound</c>. A business failure of one order does
    /// not undo the others. 422 <c>userNotFound</c> or <c>assigneeCannotAssemble</c> (field <c>assigneeId</c>) for an
    /// unknown assignee or one without the assemble permission, 409 <c>entityLocked</c> when
    /// another request is changing one of the orders — nothing was written in either case.
    /// 403 is returned only for the request as a whole, when edit access is missing entirely.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-assign")]
    [Authorize]
    [ProducesResponseType<BatchAssignResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> BatchAssign(
        [FromBody] BatchAssignRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        IReadOnlySet<Guid> assigneeWarehouseIds;
        try
        {
            assigneeWarehouseIds = await orders.GetAssemblerWarehousesAsync(request.AssigneeId, "assigneeId", ct);
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }

        var orderIds = request.OrderIds.Distinct().ToList();
        await locks.LockManyAsync<Order>(orderIds, ct);

        var accessible         = await Rule.QueryAsync(User, AccessLevel.Edit, ct);
        var (loaded, nodeById) = await LoadBatchDetailsAsync(accessible, orderIds, ct);
        var assemblyBefore     = await assemblyChanges.CaptureAsync(loaded.Keys, ct);

        var assignedOrderIds = new List<Guid>();
        var failedItems      = new List<BatchAssignFailedItem>();
        var changes          = new List<(OrderDetailsDto before, string action)>();

        void Fail(Guid orderId, ErrorCode code, string message, int? number = null) =>
            failedItems.Add(new BatchAssignFailedItem
            {
                OrderId     = orderId,
                OrderNumber = number,
                Error       = AppProblems.MakeError(code, message),
            });

        foreach (var orderId in orderIds)
        {
            if (!loaded.TryGetValue(orderId, out var order))
            {
                Fail(orderId, ErrorCode.OrderNotFound, "Order not found.");
                continue;
            }

            if (order.WarehouseId is { } warehouseId && !assigneeWarehouseIds.Contains(warehouseId))
            {
                Fail(orderId, ErrorCode.AssigneeNotAssignedToWarehouse,
                    "Assignee is not assigned to the warehouse of this order.", order.Number);
                continue;
            }

            var beforeDto = MapDetails(order, nodeById);

            try
            {
                await orders.AssignOrderAsync(order, request.AssigneeId, ct);
                assignedOrderIds.Add(orderId);
                changes.Add((beforeDto, OrderActions.Assigned));
            }
            catch (ValidationException ex)
            {
                Fail(orderId, ex.ErrorCode, ex.Message, order.Number);
            }
        }

        await SaveBatchChangelogsAsync(changes, nodeById, ct);
        await PublishBatchAssemblyChangedAsync(assemblyBefore, assignedOrderIds, ct);

        return Ok(new BatchAssignResponse
        {
            AssignedOrderIds = assignedOrderIds,
            FailedItems      = failedItems,
        });
    }

    // ── POST /api/orders/batch-transition-status ──────────────────────────────

    /// <summary>Transition several orders to the same target status in one request, with partial-success semantics.</summary>
    /// <remarks>
    /// Body: <c>BatchTransitionStatusRequest</c> — <c>orderIds</c> (duplicates are collapsed) and
    /// <c>targetStatus</c>, the same one for every order. Each order is transitioned independently through
    /// <see cref="IOrderService.TransitionOrderStatusAsync"/> — same allowed transitions and side effects as the
    /// single-order <c>PUT /{id}/status</c> — and the endpoint always answers 200 with
    /// <c>BatchTransitionStatusResponse</c>: successful ids in <c>transitionedOrderIds</c>, the rest in
    /// <c>failedItems</c> as <c>{ orderId, orderNumber, error }</c> with the real error code (<c>orderNotFound</c>,
    /// <c>orderInvalidStatusTransition</c>, …). A business failure of one order does not undo the others:
    /// orders already transitioned stay transitioned when later ones fail. 409 <c>entityLocked</c> when
    /// another request is changing one of the orders — nothing was written.
    /// 403 is returned only for the request as a whole, when edit access is missing entirely. An order the
    /// caller cannot edit (outside their assigned warehouses) is reported as <c>orderNotFound</c> in
    /// <c>failedItems</c> rather than a distinct forbidden error, matching <see cref="LoadOrderWithEditAccessAsync"/>'s
    /// underlying access rule.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-transition-status")]
    [Authorize]
    [ProducesResponseType<BatchTransitionStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BatchTransitionStatus(
        [FromBody] BatchTransitionStatusRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        // ValidateOrderTransition reads order.AssemblyTasks (and its Fulfillments) to block Assembly → Confirmed
        // with a Done task and any → Canceled with existing fulfillments — the full detail include chain covers
        // that, and also gives the changelog snapshot below a complete OrderDetailsDto to diff against.
        var orderIds = request.OrderIds.Distinct().ToList();
        await locks.LockManyAsync<Order>(orderIds, ct);

        var accessible         = await Rule.QueryAsync(User, AccessLevel.Edit, ct);
        var (loaded, nodeById) = await LoadBatchDetailsAsync(accessible, orderIds, ct);
        var assemblyBefore     = await assemblyChanges.CaptureAsync(loaded.Keys, ct);

        var transitionedOrderIds = new List<Guid>();
        var failedItems          = new List<BatchTransitionStatusFailedItem>();
        var changes              = new List<(OrderDetailsDto before, string action)>();

        void Fail(Guid orderId, ErrorCode code, string message, int? number = null) =>
            failedItems.Add(new BatchTransitionStatusFailedItem
            {
                OrderId     = orderId,
                OrderNumber = number,
                Error       = AppProblems.MakeError(code, message),
            });

        // Only Assembly → Confirmed fails from inside a transaction: the rollback leaves its task deletes
        // pending and its inner saves accepted in the tracker, and the next order's save would flush them.
        async Task ResetTrackerAfterRollbackAsync(OrderStatus fromStatus, int failedIndex)
        {
            if (fromStatus != OrderStatus.Assembly || request.TargetStatus != OrderStatus.Confirmed)
                return;

            db.ChangeTracker.Clear();
            loaded = await LoadBatchOrdersAsync(accessible, orderIds.Skip(failedIndex + 1).ToList(), ct);
        }

        for (var i = 0; i < orderIds.Count; i++)
        {
            var orderId = orderIds[i];
            if (!loaded.TryGetValue(orderId, out var order))
            {
                Fail(orderId, ErrorCode.OrderNotFound, "Order not found.");
                continue;
            }

            var fromStatus = order.Status;
            var beforeDto  = MapDetails(order, nodeById);

            try
            {
                await orders.TransitionOrderStatusAsync(order, request.TargetStatus, ct);
                transitionedOrderIds.Add(orderId);
                changes.Add((beforeDto, ActionForTransition(fromStatus, request.TargetStatus)));
            }
            catch (ValidationException ex)
            {
                Fail(orderId, ex.ErrorCode, ex.Message, order.Number);
                await ResetTrackerAfterRollbackAsync(fromStatus, i);
            }
            catch (InventoryWriteConflictException)
            {
                Fail(orderId, ErrorCode.InventoryWriteConflict,
                    "Stock for this item was changed concurrently; nothing was written.", order.Number);
                await ResetTrackerAfterRollbackAsync(fromStatus, i);
            }
        }

        await SaveBatchChangelogsAsync(changes, nodeById, ct);
        await PublishBatchAssemblyChangedAsync(assemblyBefore, transitionedOrderIds, ct);

        return Ok(new BatchTransitionStatusResponse
        {
            TransitionedOrderIds = transitionedOrderIds,
            FailedItems          = failedItems,
        });
    }

    // ── POST /api/orders/batch-update-tags ────────────────────────────────────

    /// <summary>Add or remove one tag on several orders in one request, all or nothing. Allowed in any status.</summary>
    /// <remarks>
    /// Body: <c>BatchUpdateTagsRequest</c> — <c>ids</c> (duplicates are collapsed), <c>tagId</c> and
    /// <c>operation</c> (<c>add</c> / <c>remove</c>). Nothing is written unless every order passes: 422
    /// <c>tagNotFound</c> (field <c>tagId</c>) for an unknown tag, 404 <c>orderNotFound</c> when any order does not
    /// exist or lies outside the caller's edit access — args <c>count</c> (every rejected id) and
    /// <c>orderNumbers</c> (only those the caller can view, ascending). Orders that already have (or already lack) the tag are left
    /// untouched and get no changelog entry. Answers 204; 409 <c>entityLocked</c> when another request is
    /// changing one of the orders — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-update-tags")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> BatchUpdateTags(
        [FromBody] BatchUpdateTagsRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var tag = await db.OrderTags.FirstOrDefaultAsync(t => t.Id == request.TagId, ct);
        if (tag is null)
            return UnprocessableEntity("tagId", ErrorCode.TagNotFound, "Tag not found.");

        var orderIds = request.Ids.Distinct().ToList();
        await locks.LockManyAsync<Order>(orderIds, ct);

        var accessible         = await Rule.QueryAsync(User, AccessLevel.Edit, ct);
        var (loaded, nodeById) = await LoadBatchDetailsAsync(accessible, orderIds, ct);
        if (await BatchNotFoundAsync(orderIds, loaded, ct) is { } notFound)
            return notFound;

        var assemblyBefore  = await assemblyChanges.CaptureAsync(loaded.Keys, ct);
        var changedOrderIds = new List<Guid>();
        var changes         = new List<(OrderDetailsDto before, string action)>();

        foreach (var order in loaded.Values)
        {
            var existing = order.Tags.FirstOrDefault(t => t.Id == tag.Id);
            if ((existing is null) != (request.Operation == TagBatchOperation.Add))
                continue;

            changes.Add((MapDetails(order, nodeById), OrderActions.Updated));
            changedOrderIds.Add(order.Id);

            if (existing is null)
                order.Tags.Add(tag);
            else
                order.Tags.Remove(existing);
        }

        await db.SaveChangesAsync(ct);

        if (changes.Count > 0)
        {
            var changedIds = changes.Select(change => change.before.Id).ToList();
            var full = await DetailsQuery().Where(order => changedIds.Contains(order.Id)).ToDictionaryAsync(order => order.Id, ct);
            await changeLog.CompareAndSaveBatchToChangelog(changes.Select(change =>
                new ChangeLogChange<OrderDetailsDto>(change.before, MapDetails(full[change.before.Id], nodeById), change.action)), ct);
        }
        await PublishBatchAssemblyChangedAsync(assemblyBefore, changedOrderIds, ct);

        return NoContent();
    }

    // ── POST /api/orders/batch-set-analytics-exclusion ────────────────────────

    /// <summary>Exclude several Direct orders from analytics, or bring them back, all or nothing.</summary>
    /// <remarks>
    /// Body: <c>BatchSetAnalyticsExclusionRequest</c> — <c>orderIds</c> (duplicates are collapsed) and
    /// <c>excluded</c>. An excluded order drops out of every analytics figure of the Direct channel; stock,
    /// assembly and the forecast still count it. Allowed in any status. Nothing is written unless every order
    /// passes: 404 <c>orderNotFound</c> as in <c>batch-update-tags</c> (args <c>count</c>, <c>orderNumbers</c>),
    /// 422 <c>orderNotDirect</c> (args <c>orderNumbers</c>, ascending) when any order is not Direct. Orders
    /// already in the requested state are left untouched and get no changelog entry. Answers 204; 409
    /// <c>entityLocked</c> when another request is changing one of the orders — nothing was written.
    /// Requires <c>analytics.settings</c> and <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-set-analytics-exclusion")]
    [Authorize(Policy = Permissions.Analytics.Settings)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> BatchSetAnalyticsExclusion(
        [FromBody] BatchSetAnalyticsExclusionRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var orderIds = request.OrderIds.Distinct().ToList();
        await locks.LockManyAsync<Order>(orderIds, ct);

        var accessible         = await Rule.QueryAsync(User, AccessLevel.Edit, ct);
        var (loaded, nodeById) = await LoadBatchDetailsAsync(accessible, orderIds, ct);
        if (await BatchNotFoundAsync(orderIds, loaded, ct) is { } notFound)
            return notFound;

        var notDirect = loaded.Values
            .Where(o => o.Type != OrderType.Direct)
            .Select(o => o.Number)
            .Order()
            .ToList();
        if (notDirect.Count > 0)
            return Problem(AppProblems.Root(StatusCodes.Status422UnprocessableEntity, ErrorCode.OrderNotDirect,
                $"{notDirect.Count} of {orderIds.Count} orders are not Direct.",
                new Dictionary<string, object> { ["orderNumbers"] = notDirect }));

        var changes = new List<(OrderDetailsDto before, string action)>();
        foreach (var order in loaded.Values.Where(o => o.ExcludedFromAnalytics != request.Excluded))
        {
            changes.Add((MapDetails(order, nodeById), OrderActions.Updated));
            order.ExcludedFromAnalytics = request.Excluded;
        }

        await db.SaveChangesAsync(ct);
        await SaveBatchChangelogsAsync(changes, nodeById, ct);

        return NoContent();
    }

    // ── POST /api/orders/{id}/rebind ──────────────────────────────────────────

    /// <summary>Carry the cards' current mapping onto a Confirmed FBS order's lines and box components.</summary>
    /// <remarks>
    /// Each line whose catalog item differs from its card's mapping takes the mapped item, and its quantity
    /// moves from the old box component to the new one within the same box; the rest of the layout is kept.
    /// An order already in agreement answers 200 unchanged. Errors: 422 <c>orderIsExternal</c>,
    /// <c>orderNotFbs</c>, <c>orderNotConfirmed</c>, <c>marketplaceOrderCardNotMapped</c> (args <c>offerIds</c>)
    /// when a card of the order has no mapping — nothing was written. Returns 404 <c>orderNotFound</c>, 409
    /// <c>entityLocked</c> when another request is changing the order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPost("{id:guid}/rebind")]
    [Authorize]
    [ProducesResponseType<OrderDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Rebind(Guid id, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct, fullDetails: true);
        if (error is not null) return error;

        var beforeDto = await MapDetailsAsync(order!, ct);

        var result = await rebind.RebindWorkingOrdersAsync([order!], ct);
        if (result.Failures.TryGetValue(id, out var failure))
            return Problem(AppProblems.Root(StatusCodes.Status422UnprocessableEntity, failure));

        var full = await LoadOrderDetailsAsync(id, ct);
        var afterDto = await MapDetailsAsync(full!, ct);
        if (result.ReboundOrderIds.Count > 0)
            await changeLog.CompareAndSaveToChangelog(beforeDto, afterDto, OrderActions.Rebound);

        return Ok(afterDto);
    }

    // ── POST /api/orders/batch-rebind ─────────────────────────────────────────

    /// <summary>Rebind several FBS orders in one request, with partial-success semantics.</summary>
    /// <remarks>
    /// Body: <c>BatchRebindRequest</c> — <c>orderIds</c> (duplicates are collapsed). Each order is rebound as by
    /// <c>POST /{id}/rebind</c>, and the endpoint always answers 200 with <c>BatchRebindResponse</c>: orders with
    /// a line moved in <c>reboundOrderIds</c>, orders already in agreement in <c>unchangedOrderIds</c>, the rest
    /// in <c>failedItems</c> as <c>{ orderId, orderNumber, error }</c> (<c>orderNotFound</c>,
    /// <c>orderIsExternal</c>, <c>orderNotFbs</c>, <c>orderNotConfirmed</c>,
    /// <c>marketplaceOrderCardNotMapped</c>). A failed order does not undo the others. An order outside the
    /// caller's edit access is reported as <c>orderNotFound</c>. 409 <c>entityLocked</c> when another request
    /// is changing one of the orders — nothing was written.
    /// 403 is returned only for the request as a whole, when edit access is missing entirely.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [Transactional]
    [HttpPost("batch-rebind")]
    [Authorize]
    [ProducesResponseType<BatchRebindResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BatchRebind([FromBody] BatchRebindRequest request, CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } error)
            return error;

        var orderIds = request.OrderIds.Distinct().ToList();
        await locks.LockManyAsync<Order>(orderIds, ct);

        var accessible         = await Rule.QueryAsync(User, AccessLevel.Edit, ct);
        var (loaded, nodeById) = await LoadBatchDetailsAsync(accessible, orderIds, ct);
        var assemblyBefore     = await assemblyChanges.CaptureAsync(loaded.Keys, ct);
        var beforeDtos         = loaded.Values.ToDictionary(o => o.Id, o => MapDetails(o, nodeById));

        var result = await rebind.RebindWorkingOrdersAsync([.. loaded.Values], ct);

        var failedItems = new List<BatchRebindFailedItem>();
        var unchanged   = new List<Guid>();
        foreach (var orderId in orderIds)
        {
            if (!loaded.TryGetValue(orderId, out var order))
                failedItems.Add(new BatchRebindFailedItem
                {
                    OrderId = orderId,
                    Error   = AppProblems.MakeError(ErrorCode.OrderNotFound, "Order not found."),
                });
            else if (result.Failures.TryGetValue(orderId, out var failure))
                failedItems.Add(new BatchRebindFailedItem
                {
                    OrderId     = orderId,
                    OrderNumber = order.Number,
                    Error       = failure,
                });
            else if (!result.ReboundOrderIds.Contains(orderId))
                unchanged.Add(orderId);
        }

        await SaveBatchChangelogsAsync(
            [.. result.ReboundOrderIds.Select(id => (beforeDtos[id], OrderActions.Rebound))], nodeById, ct);
        await PublishBatchAssemblyChangedAsync(assemblyBefore, result.ReboundOrderIds, ct);

        return Ok(new BatchRebindResponse
        {
            ReboundOrderIds   = result.ReboundOrderIds,
            UnchangedOrderIds = unchanged,
            FailedItems       = failedItems,
        });
    }

    // ── POST /api/orders/{id}/boxes ───────────────────────────────────────────

    /// <summary>Add an empty box to the order.</summary>
    /// <remarks>
    /// Body: <c>CreateOrderBoxRequest</c> — <c>label</c>.
    /// Allowed in Draft, Confirmed and Assembly; any other status is 422 <c>orderInvalidStatusTransition</c>, and an
    /// FBS draft is 422 <c>orderIsMarketplaceDraft</c> — its box follows the posting.
    /// Permission depends on status: in Draft/Confirmed <c>orders.edit</c> / <c>orders.edit_assigned</c> or
    /// <c>orders.assemble_assigned</c> is enough, but in Assembly only <c>orders.assemble_assigned</c> is
    /// accepted — during assembly boxes are managed by the assembler, not the admin page.
    /// Callers without the unscoped <c>orders.edit</c> must be assigned to the order's warehouse
    /// (403 <c>orderNotAssignedToWarehouse</c>). Returns 404 <c>orderNotFound</c>, 409 <c>entityLocked</c> when
    /// another request is changing the order — nothing was written.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPost("{id:guid}/boxes")]
    [Authorize]
    [ProducesResponseType<OrderBoxDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> AddBox(Guid id, [FromBody] CreateOrderBoxRequest request, CancellationToken ct = default)
    {
        // In Assembly status: assembler can add boxes. In Draft/Confirmed: admin/editor only.
        var order = await BaseQuery().FirstOrDefaultAsync(o => o.Id == id, ct);
        if (order is null)
            return NotFound(ErrorCode.OrderNotFound, "Order not found.");

        var canEdit     = User.HasClaim("permission", Permissions.Orders.Edit)
                       || User.HasClaim("permission", Permissions.Orders.EditAssigned);
        var canAssemble = User.HasClaim("permission", Permissions.Orders.AssembleAssigned);

        if (!canEdit && !canAssemble)
            return Forbidden();

        if (order.Status == OrderStatus.Assembly && !canAssemble)
            return Forbidden();

        if (ExternalOrderError(order) is { } external)
            return external;

        if (MarketplaceDraftError(order) is { } draft)
            return draft;

        if (order.Status is not (OrderStatus.Draft or OrderStatus.Confirmed or OrderStatus.Assembly))
            return UnprocessableEntity("root", ErrorCode.OrderInvalidStatusTransition,
                "Boxes can only be added in Draft, Confirmed, or Assembly status.");

        var assignedIds = canEdit
            ? null
            : await scope.GetAssignedWarehouseIdsAsync(User, ct);

        if (assignedIds is not null && !IsAssignedTo(assignedIds, order))
            return Forbidden(ErrorCode.OrderNotAssignedToWarehouse, "You are not assigned to this order's warehouse.");

        var box = await orders.AddBoxAsync(order, request, ct);
        return CreatedAtAction(nameof(GetById), new { id = order.Id }, mapper.Map<OrderBoxDto>(box));
    }

    // ── PUT /api/orders/{id}/boxes/{boxId} ────────────────────────────────────

    /// <summary>Rename a box.</summary>
    /// <remarks>
    /// Body: <c>UpdateOrderBoxRequest</c> — <c>label</c>; the box contents are not touched, and no status
    /// restriction applies (the label stays editable even during Assembly). An FBS draft is the exception:
    /// 422 <c>orderIsMarketplaceDraft</c>, its box follows the posting.
    /// Returns 404 <c>orderNotFound</c> or <c>orderBoxNotFound</c>, 409 <c>entityLocked</c> when another
    /// request is changing the order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPut("{id:guid}/boxes/{boxId:guid}")]
    [Authorize]
    [ProducesResponseType<OrderBoxDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateBox(Guid id, Guid boxId, [FromBody] UpdateOrderBoxRequest request, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct);
        if (error is not null) return error;

        if (ExternalOrderError(order!) is { } external)
            return external;

        if (MarketplaceDraftError(order!) is { } draft)
            return draft;

        var box = await db.OrderBoxes.FirstOrDefaultAsync(b => b.Id == boxId && b.OrderId == id, ct);
        if (box is null)
            return NotFound(ErrorCode.OrderBoxNotFound, "Box not found.");

        await orders.UpdateBoxAsync(order!, box, request, ct);
        return Ok(mapper.Map<OrderBoxDto>(box));
    }

    // ── DELETE /api/orders/{id}/boxes/{boxId} ─────────────────────────────────

    /// <summary>Delete a box. Only an empty box can be deleted.</summary>
    /// <remarks>
    /// Returns 422 <c>validationError</c> if the box still has components, 422 <c>orderIsMarketplaceDraft</c> for an
    /// FBS draft, 404 <c>orderNotFound</c> or
    /// <c>orderBoxNotFound</c>, 409 <c>entityLocked</c> when another request is changing the order — nothing
    /// was written.
    /// Requires <c>orders.edit</c> / <c>orders.edit_assigned</c> or <c>orders.assemble_assigned</c>; while the
    /// order is in Assembly only <c>orders.assemble_assigned</c> is accepted.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpDelete("{id:guid}/boxes/{boxId:guid}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RemoveBox(Guid id, Guid boxId, CancellationToken ct = default)
    {
        var order = await BaseQuery().FirstOrDefaultAsync(o => o.Id == id, ct);
        if (order is null)
            return NotFound(ErrorCode.OrderNotFound, "Order not found.");

        var canEdit     = User.HasClaim("permission", Permissions.Orders.Edit)
                       || User.HasClaim("permission", Permissions.Orders.EditAssigned);
        var canAssemble = User.HasClaim("permission", Permissions.Orders.AssembleAssigned);

        if (!canEdit && !canAssemble)
            return Forbidden();

        if (order.Status == OrderStatus.Assembly && !canAssemble)
            return Forbidden();

        if (ExternalOrderError(order) is { } external)
            return external;

        if (MarketplaceDraftError(order) is { } draft)
            return draft;

        var box = await db.OrderBoxes.Include(b => b.Components)
            .FirstOrDefaultAsync(b => b.Id == boxId && b.OrderId == id, ct);
        if (box is null)
            return NotFound(ErrorCode.OrderBoxNotFound, "Box not found.");

        try
        {
            await orders.RemoveBoxAsync(order, box, ct);
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }

        return NoContent();
    }

    // ── POST /api/orders/{id}/boxes/{boxId}/components ────────────────────────

    /// <summary>Add a catalog item to a box, or overwrite its quantity if the box already holds that item.</summary>
    /// <remarks>
    /// Body: <c>UpsertOrderBoxComponentRequest</c> — <c>catalogItemId</c>, <c>quantity</c>. Upsert: an existing
    /// component for the same catalog item has its quantity replaced rather than summed.
    /// Allowed only in Draft or Confirmed — otherwise 422 <c>orderInvalidStatusTransition</c>.
    /// Returns 422 <c>catalogItemNotFound</c>, 404 <c>orderNotFound</c> or <c>orderBoxNotFound</c>, 409
    /// <c>entityLocked</c> when another request is changing the order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPost("{id:guid}/boxes/{boxId:guid}/components")]
    [Authorize]
    [ProducesResponseType<OrderBoxComponentDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> AddComponent(
        Guid id, Guid boxId, [FromBody] UpsertOrderBoxComponentRequest request, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct);
        if (error is not null) return error;

        if (ExternalOrderError(order!) is { } external)
            return external;

        if (CompositionLockedError(order!) is { } locked)
            return locked;

        if (order!.Status is not (OrderStatus.Draft or OrderStatus.Confirmed))
            return UnprocessableEntity("root", ErrorCode.OrderInvalidStatusTransition,
                "Components can only be added in Draft or Confirmed status.");

        var box = await db.OrderBoxes
            .Include(b => b.Components)
            .FirstOrDefaultAsync(b => b.Id == boxId && b.OrderId == id, ct);
        if (box is null)
            return NotFound(ErrorCode.OrderBoxNotFound, "Box not found.");

        var catalogItem = await db.CatalogItems.FindAsync([request.CatalogItemId], ct);
        if (catalogItem is null)
            return UnprocessableEntity("catalogItemId", ErrorCode.CatalogItemNotFound, "Catalog item not found.");

        var component = await orders.UpsertBoxComponentAsync(order!, box, request.CatalogItemId, request.Quantity, ct);
        await db.Entry(component).Reference(c => c.CatalogItem).LoadAsync(ct);
        await db.Entry(component.CatalogItem).Reference(c => c.Group).LoadAsync(ct);

        return CreatedAtAction(nameof(GetById), new { id }, mapper.Map<OrderBoxComponentDto>(component));
    }

    // ── PUT /api/orders/{id}/boxes/{boxId}/components/{cid} ──────────────────

    /// <summary>Change a box component's catalog item and quantity.</summary>
    /// <remarks>
    /// Body: <c>UpsertOrderBoxComponentRequest</c>. Allowed only in Draft or Confirmed — otherwise 422
    /// <c>orderInvalidStatusTransition</c>. Returns 422 <c>catalogItemNotFound</c> when switching to an unknown
    /// item, 404 <c>orderNotFound</c>, <c>orderBoxNotFound</c> or <c>orderBoxComponentNotFound</c>, 409
    /// <c>entityLocked</c> when another request is changing the order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPut("{id:guid}/boxes/{boxId:guid}/components/{cid:guid}")]
    [Authorize]
    [ProducesResponseType<OrderBoxComponentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateComponent(
        Guid id, Guid boxId, Guid cid, [FromBody] UpsertOrderBoxComponentRequest request, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct);
        if (error is not null) return error;

        if (ExternalOrderError(order!) is { } external)
            return external;

        if (CompositionLockedError(order!) is { } locked)
            return locked;

        if (order!.Status is not (OrderStatus.Draft or OrderStatus.Confirmed))
            return UnprocessableEntity("root", ErrorCode.OrderInvalidStatusTransition,
                "Components can only be updated in Draft or Confirmed status.");

        var component = await db.OrderBoxComponents
            .Include(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .FirstOrDefaultAsync(c => c.Id == cid && c.OrderBoxId == boxId, ct);
        if (component is null)
            return NotFound(ErrorCode.OrderBoxComponentNotFound, "Component not found.");

        var box = await db.OrderBoxes.FirstOrDefaultAsync(b => b.Id == boxId && b.OrderId == id, ct);
        if (box is null)
            return NotFound(ErrorCode.OrderBoxNotFound, "Box not found.");

        if (request.CatalogItemId != component.CatalogItemId)
        {
            var catalogItem = await db.CatalogItems.Include(ci => ci.Group)
                .FirstOrDefaultAsync(ci => ci.Id == request.CatalogItemId, ct);
            if (catalogItem is null)
                return UnprocessableEntity("catalogItemId", ErrorCode.CatalogItemNotFound, "Catalog item not found.");
            component.CatalogItem = catalogItem;
        }

        component.CatalogItemId = request.CatalogItemId;
        component.Quantity      = request.Quantity;
        await db.SaveChangesAsync(ct);

        return Ok(mapper.Map<OrderBoxComponentDto>(component));
    }

    // ── DELETE /api/orders/{id}/boxes/{boxId}/components/{cid} ───────────────

    /// <summary>Remove a component from a box.</summary>
    /// <remarks>
    /// Allowed only in Draft or Confirmed — otherwise 422 <c>orderInvalidStatusTransition</c>.
    /// Returns 404 <c>orderNotFound</c> or <c>orderBoxComponentNotFound</c>, 409 <c>entityLocked</c> when
    /// another request is changing the order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpDelete("{id:guid}/boxes/{boxId:guid}/components/{cid:guid}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RemoveComponent(
        Guid id, Guid boxId, Guid cid, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct);
        if (error is not null) return error;

        if (ExternalOrderError(order!) is { } external)
            return external;

        if (CompositionLockedError(order!) is { } locked)
            return locked;

        if (order!.Status is not (OrderStatus.Draft or OrderStatus.Confirmed))
            return UnprocessableEntity("root", ErrorCode.OrderInvalidStatusTransition,
                "Components can only be removed in Draft or Confirmed status.");

        var component = await db.OrderBoxComponents
            .FirstOrDefaultAsync(c => c.Id == cid && c.OrderBoxId == boxId && c.OrderBox.OrderId == id, ct);
        if (component is null)
            return NotFound(ErrorCode.OrderBoxComponentNotFound, "Component not found.");

        await orders.RemoveBoxComponentAsync(order!, component, ct);
        return NoContent();
    }

    // ── POST /api/orders/{id}/assembly-tasks ──────────────────────────────────

    /// <summary>Create an assembly task assigned to one employee, carrying a chosen split of the order's boxes and components.</summary>
    /// <remarks>
    /// Body: <c>CreateAssemblyTaskRequest</c> — <c>assignedToId</c>, <c>boxes[]</c> with
    /// <c>orderBoxId</c> and <c>components[]</c> (<c>catalogItemId</c>, <c>quantity</c>). The task starts as
    /// <c>Pending</c>. One order box may be split across several tasks, but the sum of a catalog item's
    /// quantities over all tasks may not exceed the quantity in the order box.
    /// Errors: 422 <c>orderNotAssembly</c> if the order is not in Assembly, 422 <c>orderBoxNotFound</c> for a box
    /// outside this order, 422 <c>orderBoxComponentNotFound</c> for an item absent from the box, 422
    /// <c>assemblyTaskQuantityExceedsAvailable</c> when the requested quantity exceeds what other tasks left
    /// free, 422 <c>userNotFound</c>, <c>assigneeCannotAssemble</c> or <c>assigneeNotAssignedToWarehouse</c> (field
    /// <c>assignedToId</c>) when the assignee is missing, lacks <c>orders.assemble_assigned</c> or is not assigned
    /// to the order's warehouse. Returns 404 <c>orderNotFound</c>, 409 <c>entityLocked</c> when another request is changing the
    /// order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPost("{id:guid}/assembly-tasks")]
    [Authorize]
    [ProducesResponseType<AssemblyTaskDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateAssemblyTask(
        Guid id, [FromBody] CreateAssemblyTaskRequest request, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct);
        if (error is not null) return error;

        try
        {
            var task = await orders.CreateAssemblyTaskAsync(order!, request, ct);
            if (request.AssignedToId.HasValue)
                await db.Entry(task).Reference(t => t.AssignedTo).LoadAsync(ct);
            foreach (var box in task.Boxes)
            {
                await db.Entry(box).Reference(b => b.OrderBox).LoadAsync(ct);
                foreach (var comp in box.Components)
                    await db.Entry(comp).Reference(c => c.CatalogItem).LoadAsync(ct);
            }
            return CreatedAtAction(nameof(GetById), new { id }, mapper.Map<AssemblyTaskDto>(task));
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }
    }

    // ── PUT /api/orders/{id}/assembly-tasks/{taskId} ──────────────────────────

    /// <summary>Reassign an assembly task to another employee.</summary>
    /// <remarks>
    /// Body: <c>UpdateAssemblyTaskRequest</c> — <c>assignedToId</c>; the task's boxes and components are not
    /// changed here. A new assignee is checked like in <c>POST assembly-tasks</c>: 422 <c>userNotFound</c>,
    /// <c>assigneeCannotAssemble</c> or <c>assigneeNotAssignedToWarehouse</c> (field <c>assignedToId</c>); keeping
    /// the current assignee or clearing it is not checked. Returns 422 <c>assemblyTaskAlreadyDone</c> once the
    /// task is <c>Done</c>, 404
    /// <c>orderNotFound</c> or <c>assemblyTaskNotFound</c>, 409 <c>entityLocked</c> when another request is
    /// changing the order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Task)]
    [LocksEntity<Order>]
    [HttpPut("{id:guid}/assembly-tasks/{taskId:guid}")]
    [Authorize]
    [ProducesResponseType<AssemblyTaskDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateAssemblyTask(
        Guid id, Guid taskId, [FromBody] UpdateAssemblyTaskRequest request, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct);
        if (error is not null) return error;

        var task = await db.AssemblyTasks
            .Include(t => t.AssignedTo)
            .Include(t => t.Boxes).ThenInclude(b => b.OrderBox)
            .Include(t => t.Boxes).ThenInclude(b => b.Components).ThenInclude(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(t => t.Boxes).ThenInclude(b => b.Components).ThenInclude(c => c.Fulfillments)
            .FirstOrDefaultAsync(t => t.Id == taskId && t.OrderId == id, ct);
        if (task is null)
            return NotFound(ErrorCode.AssemblyTaskNotFound, "Assembly task not found.");

        try
        {
            await orders.UpdateAssemblyTaskAsync(order!, task, request, ct);
            return Ok(mapper.Map<AssemblyTaskDto>(task));
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }
    }

    // ── DELETE /api/orders/{id}/assembly-tasks/{taskId} ───────────────────────

    /// <summary>Delete an assembly task, restoring the inventory of any fulfillments it already had.</summary>
    /// <remarks>
    /// Only possible while the order is in Assembly — otherwise 422 <c>assemblyTaskNotDeletable</c>.
    /// Deletion cascades to the task's boxes, components and fulfillments; picked stock is returned to its source
    /// nodes first. Returns 404 <c>orderNotFound</c> or <c>assemblyTaskNotFound</c>, 409
    /// <c>inventoryWriteConflict</c> when returning that stock loses to concurrent writes — nothing was
    /// written and the request can be repeated; 409 <c>entityLocked</c> when another request is changing the
    /// order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Task)]
    [LocksEntity<Order>]
    [HttpDelete("{id:guid}/assembly-tasks/{taskId:guid}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DeleteAssemblyTask(Guid id, Guid taskId, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct);
        if (error is not null) return error;

        var task = await db.AssemblyTasks.FirstOrDefaultAsync(t => t.Id == taskId && t.OrderId == id, ct);
        if (task is null)
            return NotFound(ErrorCode.AssemblyTaskNotFound, "Assembly task not found.");

        try
        {
            await orders.DeleteAssemblyTaskAsync(task, ct);
            return NoContent();
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }
        catch (InventoryWriteConflictException)
        {
            return Conflict(ErrorCode.InventoryWriteConflict,
                "Stock for this item was changed concurrently; nothing was written.");
        }
    }

    // ── PUT /api/orders/{id}/assembly-tasks/{taskId}/status ───────────────────

    /// <summary>Move an assembly task to another status.</summary>
    /// <remarks>
    /// Body: <c>TransitionAssemblyTaskStatusRequest</c> — <c>targetStatus</c>. Allowed transitions:
    /// <list type="bullet">
    ///   <item>Pending → InProgress</item>
    ///   <item>InProgress → Done</item>
    ///   <item>InProgress → Pending</item>
    ///   <item>Done → InProgress</item>
    /// </list>
    /// Anything else is 422 <c>orderInvalidStatusTransition</c>. Only allowed while the order itself is
    /// <c>Assembly</c> or <c>Assembled</c> — otherwise 422 <c>orderNotAssembly</c>. Completing the last remaining
    /// task of an Assembly-status order moves the order itself to <c>Assembled</c> only if every component of
    /// every task is fully fulfilled (not just every task Done) — a task can still be marked Done with components
    /// left unfulfilled, but the order then stays in <c>Assembly</c> until the shortfall is fulfilled and the
    /// check re-runs on a later task transition. Rolling a task back out of Done while the order is
    /// <c>Assembled</c> moves the order back to <c>Assembly</c>.
    /// Returns 404 <c>orderNotFound</c> or <c>assemblyTaskNotFound</c>, 409 <c>entityLocked</c> when another
    /// request is changing the order — nothing was written.
    /// Requires <c>orders.assemble_assigned</c>, <c>orders.edit</c> or <c>orders.edit_assigned</c>, plus an
    /// assignment to the order's warehouse in every case (403 <c>orderNotAssignedToWarehouse</c>).
    /// </remarks>
    [PublishesAssemblyChanged(AssemblyChangeScope.Task)]
    [LocksEntity<Order>]
    [HttpPut("{id:guid}/assembly-tasks/{taskId:guid}/status")]
    [Authorize]
    [ProducesResponseType<AssemblyTaskDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> TransitionTaskStatus(
        Guid id, Guid taskId, [FromBody] TransitionAssemblyTaskStatusRequest request, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithAssembleAccessAsync(id, ct);
        if (error is not null) return error;

        var task = await db.AssemblyTasks
            .Include(t => t.AssignedTo)
            .Include(t => t.Boxes).ThenInclude(b => b.OrderBox)
            .Include(t => t.Boxes).ThenInclude(b => b.Components).ThenInclude(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(t => t.Boxes).ThenInclude(b => b.Components).ThenInclude(c => c.Fulfillments)
            .FirstOrDefaultAsync(t => t.Id == taskId && t.OrderId == id, ct);
        if (task is null)
            return NotFound(ErrorCode.AssemblyTaskNotFound, "Assembly task not found.");

        try
        {
            var completedOrder = await TransitionTaskStatusWithChangelogAsync(task, request.TargetStatus, order!,
                publishRealtime: true, ct);
            if (!completedOrder)
                await realtime.PublishEntityChangedAsync(AppEntityType.Order, id, HttpContext, ct);

            return Ok(mapper.Map<AssemblyTaskDto>(task));
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }
    }

    private async Task<bool> TransitionTaskStatusWithChangelogAsync(
        AssemblyTask task, AssemblyTaskStatus target, Order order, bool publishRealtime, CancellationToken ct)
    {
        OrderDetailsDto? before = null;
        Dictionary<Guid, StoragePlaceNode>? nodeById = null;
        if (order.Status == OrderStatus.Assembly && task.Status == AssemblyTaskStatus.InProgress
            && target == AssemblyTaskStatus.Done
            && !await db.AssemblyTasks.AnyAsync(t => t.OrderId == order.Id && t.Id != task.Id
                && t.Status != AssemblyTaskStatus.Done, ct))
        {
            var full = await LoadOrderDetailsAsync(order.Id, ct);
            nodeById = await LoadWarehouseNodesAsync([order.WarehouseId], ct);
            before = MapDetails(full!, nodeById);
        }

        await orders.TransitionTaskStatusAsync(task, target, order, ct);
        if (before is null || order.Status != OrderStatus.Assembled)
            return false;

        await changeLog.CompareAndSaveBatchToChangelog(
            [new(before, MapDetails(order, nodeById!), OrderActions.Assembled, PublishRealtime: publishRealtime)], ct);
        return true;
    }

    // ── PUT .../boxes/{tbid}/components/{cid} (admin edit during assembly) ────

    /// <summary>Change the quantity a task must assemble for one of its box components.</summary>
    /// <remarks>
    /// Body: <c>UpdateAssemblyTaskBoxComponentRequest</c> — <c>quantity</c>. Admin-side correction of the split
    /// while assembly is running: allowed only in Assembly status, otherwise 422 <c>orderNotAssembly</c>.
    /// The new quantity may not exceed what the order box has left after the other tasks' allocations (this
    /// task's own current value is excluded from that sum) — 422 <c>assemblyTaskQuantityExceedsAvailable</c>.
    /// Returns 404 <c>orderNotFound</c> or <c>assemblyTaskBoxComponentNotFound</c>, 409 <c>entityLocked</c>
    /// when another request is changing the order — nothing was written.
    /// Requires <c>orders.edit</c> or <c>orders.edit_assigned</c>.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Task)]
    [LocksEntity<Order>]
    [HttpPut("{id:guid}/assembly-tasks/{taskId:guid}/boxes/{tbid:guid}/components/{cid:guid}")]
    [Authorize]
    [ProducesResponseType<AssemblyTaskBoxComponentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateTaskBoxComponent(
        Guid id, Guid taskId, Guid tbid, Guid cid,
        [FromBody] UpdateAssemblyTaskBoxComponentRequest request,
        CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithEditAccessAsync(id, ct);
        if (error is not null) return error;

        if (order!.Status != OrderStatus.Assembly)
            return UnprocessableEntity("root", ErrorCode.OrderNotAssembly,
                "Task components can only be edited during Assembly.");

        var component = await db.AssemblyTaskBoxComponents
            .Include(c => c.AssemblyTaskBox)
            .Include(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(c => c.Fulfillments)
            .FirstOrDefaultAsync(c => c.Id == cid && c.AssemblyTaskBoxId == tbid
                && c.AssemblyTaskBox.AssemblyTaskId == taskId && c.AssemblyTaskBox.AssemblyTask.OrderId == id, ct);
        if (component is null)
            return NotFound(ErrorCode.AssemblyTaskBoxComponentNotFound, "Task box component not found.");

        try
        {
            await orders.UpdateTaskBoxComponentAsync(component, request.Quantity, ct);
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }

        return Ok(mapper.Map<AssemblyTaskBoxComponentDto>(component));
    }

    // ── GET .../boxes/{tbid}/components/{cid}/move-targets (assembler only) ───

    /// <summary>List the order boxes a task component can be moved into — every box of the order except the one it currently sits in.</summary>
    /// <remarks>
    /// Only available in Assembly status (422 <c>orderNotAssembly</c>) and only to holders of
    /// <c>orders.assemble_assigned</c> assigned to the order's warehouse — <c>orders.edit</c> alone gets 403.
    /// Returns 404 <c>orderNotFound</c> or <c>assemblyTaskBoxComponentNotFound</c>.
    /// </remarks>
    [HttpGet("{id:guid}/assembly-tasks/{taskId:guid}/boxes/{tbid:guid}/components/{cid:guid}/move-targets")]
    [Authorize]
    [ProducesResponseType<IReadOnlyList<OrderBoxDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetTaskMoveTargets(
        Guid id, Guid taskId, Guid tbid, Guid cid, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithAssembleAccessAsync(id, ct);
        if (error is not null) return error;

        if (!User.HasClaim("permission", Permissions.Orders.AssembleAssigned))
            return Forbidden();

        if (order!.Status != OrderStatus.Assembly)
            return UnprocessableEntity("root", ErrorCode.OrderNotAssembly,
                "Moving components is only available during Assembly.");

        var component = await db.AssemblyTaskBoxComponents
            .Include(c => c.AssemblyTaskBox).ThenInclude(b => b.OrderBox)
            .FirstOrDefaultAsync(c => c.Id == cid && c.AssemblyTaskBoxId == tbid
                && c.AssemblyTaskBox.AssemblyTaskId == taskId && c.AssemblyTaskBox.AssemblyTask.OrderId == id, ct);
        if (component is null)
            return NotFound(ErrorCode.AssemblyTaskBoxComponentNotFound, "Task box component not found.");

        var targets = await orders.GetTaskMoveTargetsAsync(component, ct);
        return Ok(mapper.Map<IReadOnlyList<OrderBoxDto>>(targets));
    }

    // ── POST .../boxes/{tbid}/components/{cid}/move (assembler only) ──────────

    /// <summary>Move part or all of this task's allocation of a component into another box, or into a newly created one.</summary>
    /// <remarks>
    /// Body: <c>MoveTaskBoxComponentRequest</c> — <c>quantity</c> plus exactly one of <c>targetBoxId</c> or
    /// <c>newBoxLabel</c> (422 <c>validationError</c> if both or neither are given).
    /// The task's own component split and the order's overall composition are updated by the same amount at
    /// once; other tasks holding the same box/item are untouched. The movable amount is this task's unfulfilled
    /// remainder (<c>quantity</c> minus already confirmed fulfillments), not the box's total — 422
    /// <c>outOfRange</c> otherwise. A task box left empty by the move is deleted.
    /// Further errors: 422 <c>orderBoxNotFound</c> for a target box that does not exist or belongs to another
    /// order, 422 <c>validationError</c> if the target equals the source box, 422 <c>orderNotAssembly</c>
    /// outside Assembly status, 404 <c>orderNotFound</c> or <c>assemblyTaskBoxComponentNotFound</c>, 409
    /// <c>entityLocked</c> when another request is changing the order — nothing was written.
    /// Requires <c>orders.assemble_assigned</c> and an assignment to the order's warehouse; <c>orders.edit</c>
    /// alone gets 403.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Order)]
    [LocksEntity<Order>]
    [HttpPost("{id:guid}/assembly-tasks/{taskId:guid}/boxes/{tbid:guid}/components/{cid:guid}/move")]
    [Authorize]
    [ProducesResponseType<OrderDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> MoveTaskComponent(
        Guid id, Guid taskId, Guid tbid, Guid cid, [FromBody] MoveTaskBoxComponentRequest request, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithAssembleAccessAsync(id, ct);
        if (error is not null) return error;

        if (!User.HasClaim("permission", Permissions.Orders.AssembleAssigned))
            return Forbidden();

        if (order!.Status != OrderStatus.Assembly)
            return UnprocessableEntity("root", ErrorCode.OrderNotAssembly,
                "Moving components is only available during Assembly.");

        var component = await db.AssemblyTaskBoxComponents
            .Include(c => c.AssemblyTaskBox).ThenInclude(b => b.OrderBox)
            .Include(c => c.AssemblyTaskBox).ThenInclude(b => b.Components)
            .Include(c => c.Fulfillments)
            .FirstOrDefaultAsync(c => c.Id == cid && c.AssemblyTaskBoxId == tbid
                && c.AssemblyTaskBox.AssemblyTaskId == taskId && c.AssemblyTaskBox.AssemblyTask.OrderId == id, ct);
        if (component is null)
            return NotFound(ErrorCode.AssemblyTaskBoxComponentNotFound, "Task box component not found.");

        try
        {
            await orders.MoveTaskBoxComponentAsync(component, request, ct);
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }

        var full = await LoadOrderDetailsAsync(id, ct);
        return Ok(mapper.Map<OrderDetailsDto>(full));
    }

    // ── POST .../fulfillments ─────────────────────────────────────────────────

    /// <summary>Record that a task component was picked, deducting the stock from the warehouse immediately.</summary>
    /// <remarks>
    /// Body: <c>AddFulfillmentRequest</c> — exactly one of three shapes must be filled:
    /// <list type="bullet">
    ///   <item>Standard — <c>sourceNodeId</c> + <c>quantity</c></item>
    ///   <item>Unit — <c>unitInventoryItemId</c></item>
    ///   <item>Bundle — <c>bundleComponents[]</c>, one entry per resolved leaf</item>
    /// </list>
    /// Anything else is 422 <c>assemblyFulfillmentInvalidType</c>. For a <c>Variation</c> component the client
    /// must also send <c>resolvedCatalogItemId</c> (422 <c>required</c>), which is verified to be a member of the
    /// variation; in the Unit case it is taken from the instance instead.
    /// Inventory moves on write: Standard decrements the node's count, Unit detaches the instance. A Unit or
    /// Bundle fulfillment always counts as exactly one unit of progress, so N identical bundles need N
    /// fulfillments.
    /// Errors: 422 <c>assemblyComponentAlreadyFulfilled</c> when the component is already complete (re-checked
    /// against fresh state to absorb duplicate submits), 422 <c>insufficientInventory</c>,
    /// <c>unitInventoryItemNotFound</c>, <c>inventoryItemNodeMismatch</c>, <c>catalogItemNotFound</c>,
    /// 422 <c>orderNotAssembly</c> outside Assembly status, 404 <c>orderNotFound</c> or
    /// <c>assemblyTaskBoxComponentNotFound</c>, 409 <c>inventoryWriteConflict</c> when concurrent stock writes
    /// outlast the retry budget — nothing was written and the request can be repeated; 409
    /// <c>entityLocked</c> when another request is changing the order — nothing was written.
    /// Requires <c>orders.assemble_assigned</c>, <c>orders.edit</c> or <c>orders.edit_assigned</c>, plus an
    /// assignment to the order's warehouse in every case.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Task)]
    [LocksEntity<Order>]
    [HttpPost("{id:guid}/assembly-tasks/{taskId:guid}/boxes/{tbid:guid}/components/{cid:guid}/fulfillments")]
    [Authorize]
    [ProducesResponseType<AssemblyFulfillmentDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> AddFulfillment(
        Guid id, Guid taskId, Guid tbid, Guid cid,
        [FromBody] AddFulfillmentRequest request,
        CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithAssembleAccessAsync(id, ct);
        if (error is not null) return error;

        if (order!.Status != OrderStatus.Assembly)
            return UnprocessableEntity("root", ErrorCode.OrderNotAssembly,
                "Fulfillments can only be added during Assembly.");

        var component = await db.AssemblyTaskBoxComponents
            .Include(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(c => c.Fulfillments)
            .FirstOrDefaultAsync(c => c.Id == cid && c.AssemblyTaskBoxId == tbid
                && c.AssemblyTaskBox.AssemblyTaskId == taskId && c.AssemblyTaskBox.AssemblyTask.OrderId == id, ct);
        if (component is null)
            return NotFound(ErrorCode.AssemblyTaskBoxComponentNotFound, "Task box component not found.");

        try
        {
            var fulfillment = await orders.AddFulfillmentAsync(component, request, GetCurrentUserId(), ct);
            var nodeById = await LoadWarehouseNodesAsync([order.WarehouseId], ct);
            return CreatedAtAction(nameof(GetById), new { id },
                mapper.Map<AssemblyFulfillmentDto>(fulfillment, opts => opts.Items["nodeById"] = nodeById));
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }
        catch (InventoryWriteConflictException)
        {
            return Conflict(ErrorCode.InventoryWriteConflict,
                "Stock for this item was changed concurrently; nothing was written.");
        }
        catch (InsufficientInventoryException ex)
        {
            return UnprocessableEntity("root", ErrorCode.InsufficientInventory,
                $"Insufficient inventory at node '{ex.NodeId}': requested {ex.Requested}, available {ex.Available}.",
                ex.ToArgs());
        }
        catch (UnitInventoryItemNotFoundException)
        {
            return UnprocessableEntity("unitInventoryItemId", ErrorCode.UnitInventoryItemNotFound,
                "Unit inventory item not found.");
        }
        catch (InventoryItemNodeMismatchException)
        {
            return UnprocessableEntity("root", ErrorCode.InventoryItemNodeMismatch,
                "Item is not at the expected storage node.");
        }
        catch (AssemblyComponentAlreadyFulfilledException)
        {
            return UnprocessableEntity("root", ErrorCode.AssemblyComponentAlreadyFulfilled,
                "This component is already fully fulfilled.");
        }
    }

    // ── DELETE .../fulfillments/{fid} ─────────────────────────────────────────

    /// <summary>Undo a fulfillment, returning the picked stock to its source node.</summary>
    /// <remarks>
    /// Standard rows increment the node count back, Unit rows reattach the instance, Bundle rows restore every
    /// leaf. No status guard: this works whatever status the order is in.
    /// Returns 404 <c>orderNotFound</c> or <c>assemblyFulfillmentNotFound</c> (the fulfillment must belong to the
    /// component, task box and task named in the route), 409 <c>inventoryWriteConflict</c> when concurrent stock
    /// writes outlast the retry budget — nothing was returned and the request can be repeated; 409
    /// <c>entityLocked</c> when another request is changing the order — nothing was written.
    /// Requires <c>orders.assemble_assigned</c>, <c>orders.edit</c> or <c>orders.edit_assigned</c>, plus an
    /// assignment to the order's warehouse in every case.
    /// </remarks>
    [PublishesEntityChanged(AppEntityType.Order)]
    [PublishesAssemblyChanged(AssemblyChangeScope.Task)]
    [LocksEntity<Order>]
    [HttpDelete("{id:guid}/assembly-tasks/{taskId:guid}/boxes/{tbid:guid}/components/{cid:guid}/fulfillments/{fid:guid}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RemoveFulfillment(
        Guid id, Guid taskId, Guid tbid, Guid cid, Guid fid, CancellationToken ct = default)
    {
        var (order, error) = await LoadOrderWithAssembleAccessAsync(id, ct);
        if (error is not null) return error;

        var fulfillment = await db.AssemblyFulfillments
            .Include(f => f.TaskBoxComponent).ThenInclude(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(f => f.BundleComponents)
            .FirstOrDefaultAsync(f => f.Id == fid
                && f.TaskBoxComponent.Id == cid
                && f.TaskBoxComponent.AssemblyTaskBox.Id == tbid
                && f.TaskBoxComponent.AssemblyTaskBox.AssemblyTaskId == taskId
                && f.TaskBoxComponent.AssemblyTaskBox.AssemblyTask.OrderId == id, ct);

        if (fulfillment is null)
            return NotFound(ErrorCode.AssemblyFulfillmentNotFound, "Fulfillment not found.");

        try
        {
            await orders.RemoveFulfillmentAsync(fulfillment, ct);
            return NoContent();
        }
        catch (ValidationException ex)
        {
            return UnprocessableEntity(ex);
        }
        catch (InventoryWriteConflictException)
        {
            return Conflict(ErrorCode.InventoryWriteConflict,
                "Stock for this item was changed concurrently; nothing was written.");
        }
    }

    private async Task<bool> TryCompleteBatchAsync(
        IReadOnlyList<(Guid OrderId, Guid TaskId)> attempted, List<string> completedTaskIds, CancellationToken ct)
    {
        List<Guid> completed = [];
        try
        {
            await db.Database.ExecuteInTransactionAsync("orders.batch-fulfill.auto-complete", async () =>
            {
                var plan = await orders.PrepareBatchCompletionAsync(attempted, ct);
                completed = plan.Completed;
                var changes = new List<ChangeLogChange<OrderDetailsDto>>();
                if (plan.ClosingTasks.Count > 0)
                {
                    var full = await LoadBatchOrdersAsync(db.Orders, plan.ClosingTasks.Keys.ToArray(), ct);
                    var nodes = await LoadWarehouseNodesAsync(full.Values.Select(o => o.WarehouseId), ct);
                    foreach (var (orderId, task) in plan.ClosingTasks)
                    {
                        var order = full[orderId];
                        var before = MapDetails(order, nodes);
                        task.Status = AssemblyTaskStatus.Done;
                        order.Status = OrderStatus.Assembled;
                        order.AssembledAt = DateTime.UtcNow;
                        changes.Add(new(before, MapDetails(order, nodes), OrderActions.Assembled, PublishRealtime: false));
                    }
                }

                await db.SaveChangesAsync(ct);
                await changeLog.CompareAndSaveBatchToChangelog(changes, ct);
            }, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Retry each task in its own savepoint after the batch rolls back.
            return false;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        completedTaskIds.AddRange(completed.Select(id => id.ToString()));
        return true;
    }

    // ── POST /api/orders/assembly-tasks/batch-fulfill ─────────────────────────

    /// <summary>Record many fulfillments across several orders and tasks in one request, either all-or-nothing or with partial-success semantics.</summary>
    /// <remarks>
    /// Body: <c>BatchFulfillRequest</c> — <c>items[]</c> (<c>orderId</c>, <c>taskId</c>, <c>taskBoxId</c>,
    /// <c>componentId</c>, <c>fulfillment</c>), <c>autoCompleteTasks</c> and <c>allowPartialSuccess</c>.
    /// Items are processed grouped by
    /// order; the same <c>componentId</c> may appear several times, which is how N identical bundles are picked.
    /// Always answers 200 with <c>BatchFulfillResponse</c>: each failure lands in <c>failedItems</c> as
    /// <c>{ orderId, componentId, catalogItemName, error }</c> carrying the real error code
    /// (<c>orderNotFound</c>, <c>orderNotAssignedToWarehouse</c>, <c>orderNotAssembly</c>,
    /// <c>assemblyTaskBoxComponentNotFound</c>, <c>insufficientInventory</c>, <c>unitInventoryItemNotFound</c>,
    /// <c>inventoryItemNodeMismatch</c>, <c>assemblyComponentAlreadyFulfilled</c>, <c>inventoryWriteConflict</c>,
    /// …). Alongside it <c>insufficientInventoryErrors</c> folds just the <c>insufficientInventory</c> failures
    /// per catalog item and storage node into one <c>AppFieldError</c> each, summing the demand. Both lists
    /// report what went wrong, not what survived, so a rollback leaves them untouched.
    /// With <c>allowPartialSuccess: true</c> successful items are committed and a failed item undoes only
    /// itself. With <c>false</c> every item is still attempted so <c>failedItems</c> comes back complete, but
    /// a single failure rolls back every fulfillment and task transition of the request, empties
    /// <c>completedTaskIds</c> and publishes no change events.
    /// 409 <c>entityLocked</c> when another request is changing one of the orders — nothing was written.
    /// With <c>autoCompleteTasks: false</c> task statuses are never touched and <c>completedTaskIds</c> comes back
    /// empty. With <c>true</c>, every touched task is advanced Pending → InProgress, and InProgress → Done only
    /// when all of its components are fully fulfilled; only genuinely completed tasks are listed in
    /// <c>completedTaskIds</c>. That step is best-effort — failures there are swallowed and do not fail the
    /// request. Completing the last task still auto-moves the order to <c>Assembled</c>, but only once every
    /// component of every task in the order is fully fulfilled — see the assembly-task status endpoint.
    /// 403 is returned only for the request as a whole, when neither <c>orders.assemble_assigned</c> nor
    /// <c>orders.edit</c> / <c>orders.edit_assigned</c> is held; warehouse assignment is then checked per order.
    /// The route carries no id, so realtime change events are published explicitly for each affected order.
    /// </remarks>
    [Transactional]
    [HttpPost("assembly-tasks/batch-fulfill")]
    [Authorize]
    [ProducesResponseType<BatchFulfillResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BatchFulfill(
        [FromBody] BatchFulfillRequest request, CancellationToken ct = default)
    {
        var canAssemble = User.HasClaim("permission", Permissions.Orders.AssembleAssigned);
        var canEdit     = User.HasClaim("permission", Permissions.Orders.Edit)
                       || User.HasClaim("permission", Permissions.Orders.EditAssigned);

        if (!canAssemble && !canEdit)
            return Forbidden();

        var assignedWarehouseIds = await scope.GetAssignedWarehouseIdsAsync(User, ct);
        if (assignedWarehouseIds is null)
            return Unauthorized(ErrorCode.TokenInvalid, "Invalid token.");

        var requestedOrderIds = request.Items.Select(i => i.OrderId).Distinct().ToList();
        await locks.LockManyAsync<Order>(requestedOrderIds, ct);

        var completedTaskIds = new List<string>();
        var failedItems      = new List<BatchFulfillFailedItem>();
        var changedOrderIds  = new HashSet<Guid>();
        var assemblyBefore   = await assemblyChanges.CaptureAsync(requestedOrderIds, ct);

        var shortages = new Dictionary<(Guid NodeId, Guid CatalogItemId), List<InsufficientInventoryException>>();

        // Stock the batch asks of each node, counted over every attempt: the demand a successful position
        // took off the shelf is what makes the failures next to it look smaller than they were.
        var demand = new Dictionary<(Guid NodeId, Guid CatalogItemId), int>();

        void Fail(BatchFulfillItemRequest item, ErrorCode code, string message,
            IReadOnlyDictionary<string, object>? args = null, string catalogItemName = "") =>
            failedItems.Add(new BatchFulfillFailedItem
            {
                OrderId = item.OrderId,
                ComponentId = item.ComponentId,
                CatalogItemName = catalogItemName,
                Error = AppProblems.MakeError(code, message, args),
            });

        // The request transaction spans the whole batch and the per-fulfillment transactions inside the
        // service run as savepoints under it, so a failed item undoes only itself and the loop carries on
        // collecting the remaining failures. All-or-nothing mode adds a savepoint to undo the batch as a whole.
        const string batchSavepoint = "batch_fulfill";
        var requestTx = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Batch fulfill must run inside the request transaction.");
        if (!request.AllowPartialSuccess)
            await requestTx.CreateSavepointAsync(batchSavepoint, ct);

        var attempted = new List<(Guid OrderId, Guid TaskId)>();
        var batchOrders = await db.Orders.AsNoTracking().Where(o => requestedOrderIds.Contains(o.Id))
            .ToDictionaryAsync(o => o.Id, ct);
        var eligibleIds = batchOrders.Values
            .Where(o => o.Status == OrderStatus.Assembly && IsAssignedTo(assignedWarehouseIds, o))
            .Select(o => o.Id).ToArray();
        var componentIds = request.Items.Select(i => i.ComponentId).Distinct().ToArray();
        var components = await db.AssemblyTaskBoxComponents.AsNoTracking()
            .Where(c => componentIds.Contains(c.Id) && eligibleIds.Contains(c.AssemblyTaskBox.AssemblyTask.OrderId))
            .Include(c => c.CatalogItem).ThenInclude(ci => ci.Group)
            .Include(c => c.AssemblyTaskBox).ThenInclude(b => b.AssemblyTask)
            .ToDictionaryAsync(c => c.Id, ct);

        foreach (var orderGroup in request.Items.GroupBy(i => i.OrderId))
        {
            batchOrders.TryGetValue(orderGroup.Key, out var order);
            if (order is null)
            {
                foreach (var item in orderGroup)
                    Fail(item, ErrorCode.OrderNotFound, "Order not found.");
                continue;
            }

            if (!IsAssignedTo(assignedWarehouseIds, order))
            {
                foreach (var item in orderGroup)
                    Fail(item, ErrorCode.OrderNotAssignedToWarehouse, "Not assigned to this order's warehouse.");
                continue;
            }

            if (order.Status != OrderStatus.Assembly)
            {
                foreach (var item in orderGroup)
                    Fail(item, ErrorCode.OrderNotAssembly, "Order is not in Assembly status.");
                continue;
            }

            var attemptedTaskIds = new HashSet<Guid>();

            foreach (var item in orderGroup)
            {
                var itemName = "";

                // Demand is banked only once the position actually reached the shelves: a component rejected
                // before that (already fulfilled, malformed request) asks nothing of stock, now or on a retry.
                List<(Guid NodeId, Guid CatalogItemId, int Quantity)> stockDemand = [];
                var reachedStock = false;

                try
                {
                    if (!components.TryGetValue(item.ComponentId, out var component)
                        || component.AssemblyTaskBoxId != item.TaskBoxId
                        || component.AssemblyTaskBox.AssemblyTaskId != item.TaskId
                        || component.AssemblyTaskBox.AssemblyTask.OrderId != order.Id)
                    {
                        Fail(item, ErrorCode.AssemblyTaskBoxComponentNotFound, "Component not found.");
                        continue;
                    }

                    itemName = component.CatalogItem.FullName;

                    stockDemand = assemblyCheck.EnumerateStockDemand(
                        component.CatalogItemId, component.CatalogItem.Type, item.Fulfillment).ToList();

                    await orders.AddFulfillmentAsync(component, item.Fulfillment, GetCurrentUserId(), ct);
                    reachedStock = true;
                    attemptedTaskIds.Add(item.TaskId);
                    changedOrderIds.Add(order.Id);
                }
                catch (ValidationException ex)
                {
                    Fail(item, ex.ErrorCode, ex.Message, catalogItemName: itemName);
                }
                // The stock failures below surface from inside the fulfillment's rolled-back transaction, whose
                // saves the tracker still holds as accepted: nothing later in the loop reads tracked state it
                // did not just query, so dropping it all is cheaper than knowing which entries went stale.
                catch (InventoryWriteConflictException)
                {
                    reachedStock = true;
                    db.ChangeTracker.Clear();
                    Fail(item, ErrorCode.InventoryWriteConflict,
                        "Stock for this item was changed concurrently; nothing was written.",
                        catalogItemName: itemName);
                }
                catch (InsufficientInventoryException ex)
                {
                    reachedStock = true;
                    db.ChangeTracker.Clear();
                    Fail(item, ErrorCode.InsufficientInventory,
                        $"Insufficient inventory at node '{ex.NodeId}': requested {ex.Requested}, available {ex.Available}.",
                        ex.ToArgs(), itemName);

                    // Keyed on the exception's own item: a Bundle deducts per leaf, so the shortage
                    // belongs to the leaf rather than to the component being fulfilled.
                    if (!shortages.TryGetValue((ex.NodeId, ex.CatalogItemId), out var sameStock))
                        shortages[(ex.NodeId, ex.CatalogItemId)] = sameStock = [];

                    sameStock.Add(ex);
                }
                // Raised while deducting, unlike the same failure during Bundle assembly, which arrives as a
                // ValidationException before any stock is touched
                catch (UnitInventoryItemNotFoundException)
                {
                    reachedStock = true;
                    db.ChangeTracker.Clear();
                    Fail(item, ErrorCode.UnitInventoryItemNotFound, "Unit inventory item not found.", catalogItemName: itemName);
                }
                catch (InventoryItemNodeMismatchException)
                {
                    reachedStock = true;
                    db.ChangeTracker.Clear();
                    Fail(item, ErrorCode.InventoryItemNodeMismatch, "Item is not at the expected storage node.", catalogItemName: itemName);
                }
                catch (AssemblyComponentAlreadyFulfilledException)
                {
                    Fail(item, ErrorCode.AssemblyComponentAlreadyFulfilled, "Component is already fully fulfilled.", catalogItemName: itemName);
                }

                if (!reachedStock)
                    continue;

                foreach (var (nodeId, catalogItemId, quantity) in stockDemand)
                    demand[(nodeId, catalogItemId)] = demand.GetValueOrDefault((nodeId, catalogItemId)) + quantity;
            }

            db.ChangeTracker.Clear();
            if (request.AutoCompleteTasks)
                attempted.AddRange(attemptedTaskIds.Select(id => (order.Id, id)));
        }

        if (!request.AllowPartialSuccess && failedItems.Count > 0)
        {
            await requestTx.RollbackToSavepointAsync(batchSavepoint, ct);
            changedOrderIds.Clear();
        }
        else if (attempted.Count > 0)
        {
            if (!await TryCompleteBatchAsync(attempted, completedTaskIds, ct) && attempted.Count > 1)
            {
                foreach (var item in attempted)
                    await TryCompleteBatchAsync([item], completedTaskIds, ct);
            }
        }

        foreach (var orderId in changedOrderIds)
            await realtime.PublishEntityChangedAsync(AppEntityType.Order, orderId, HttpContext, ct);
        await PublishBatchAssemblyChangedAsync(assemblyBefore, changedOrderIds, ct);

        // Read after the transaction settled: the snapshot each exception carries was taken mid-batch, with
        // the stock already eaten by its neighbours — and under a rollback that stock is back on the shelf.
        var stockNow = await assemblyCheck.ReadStockAsync(shortages.Keys, ct);

        var insufficientInventoryErrors = shortages
            .OrderBy(shortage => shortage.Value[0].CatalogItemName, StringComparer.OrdinalIgnoreCase)
            .Select(shortage =>
            {
                var sample    = shortage.Value[0];
                var available = stockNow.GetValueOrDefault(shortage.Key);

                // A committed batch keeps what it picked, so only the rejected demand is still outstanding;
                // a rolled-back one gave everything back and owes the shelf its whole demand again.
                var requested = request.AllowPartialSuccess
                    ? shortage.Value.Sum(e => e.Requested)
                    : demand.GetValueOrDefault(shortage.Key);

                return AppProblems.MakeError(ErrorCode.InsufficientInventory,
                    $"Insufficient inventory at node '{sample.NodeId}': requested {requested}, available {available}.",
                    InsufficientInventoryException.MakeArgs(
                        sample.CatalogItemName, string.Join(" / ", sample.NodePath), requested, available));
            })
            .ToList();

        return Ok(new BatchFulfillResponse
        {
            CompletedTaskIds            = completedTaskIds,
            FailedItems                 = failedItems,
            InsufficientInventoryErrors = insufficientInventoryErrors,
        });
    }

    private enum OrderFacet { Status, Overdue, Warehouse, Source, MarketplaceStatus }

    private sealed record OrderFacetCell(
        OrderStatus Status,
        OrderOverdueKind? Overdue,
        Guid? WarehouseId,
        Guid? AccountId,
        MarketplaceType? MarketplaceType,
        MarketplaceOrderStatus? MarketplaceStatus,
        int Count);
}
