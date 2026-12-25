using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Models.Orders;
using ProjectWarehouse.Server.Models.Receipts;

namespace ProjectWarehouse.Server.Services;

public class OrderService(ApplicationDbContext db, IInventoryService inventory, ICatalogService catalog) : IOrderService
{
    // ── Order lifecycle ───────────────────────────────────────────────────────

    public async Task<Order> CreateDirectOrderAsync(
        CreateDirectOrderRequest request,
        Guid? createdById,
        CancellationToken ct = default)
    {
        var order = new Order
        {
            Id               = Guid.NewGuid(),
            Type             = OrderType.Direct,
            Status           = OrderStatus.Draft,
            WarehouseId      = request.WarehouseId,
            Notes            = request.Notes,
            PlannedShipmentAt = request.PlannedShipmentAt,
            CreatedById      = createdById,
            CreatedAt        = DateTime.UtcNow,
        };

        db.Orders.Add(order);
        await db.SaveChangesAsync(ct);

        return order;
    }

    /// <summary>
    /// An external order records something the marketplace did without WMS: there is no stock behind it and
    /// nothing to assemble, so everything that would claim work on it is refused. Notes and tags stay editable.
    /// </summary>
    public static void EnsureNotExternal(Order order)
    {
        if (order.IsExternal)
            throw new ValidationException("root", ErrorCode.OrderIsExternal,
                "This order was imported from the marketplace and is not handled by WMS.");
    }

    /// <summary>
    /// An FBS draft belongs to the sync: it follows the posting until the working import confirms it, and its
    /// composition and box are rebuilt on every encounter. Notes, tags and attachments stay editable.
    /// </summary>
    public static void EnsureNotMarketplaceDraft(Order order)
    {
        if (order is { Type: OrderType.FBS, IsExternal: false, Status: OrderStatus.Draft })
            throw new ValidationException("root", ErrorCode.OrderIsMarketplaceDraft,
                "This FBS order is a draft driven by the marketplace sync.");
    }

    public async Task UpdateOrderAsync(Order order, UpdateOrderRequest request, CancellationToken ct = default)
    {
        order.Notes            = request.Notes;
        order.PlannedShipmentAt = request.PlannedShipmentAt;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteOrderAsync(Order order, CancellationToken ct = default)
    {
        EnsureNotMarketplaceDraft(order);

        if (order.Status != OrderStatus.Draft)
            throw new ValidationException("root", ErrorCode.OrderNotDraft, "Only Draft orders can be deleted.");

        db.Orders.Remove(order);
        await db.SaveChangesAsync(ct);
    }

    public async Task TransitionOrderStatusAsync(Order order, OrderStatus targetStatus, CancellationToken ct = default)
    {
        EnsureNotExternal(order);
        EnsureNotMarketplaceDraft(order);
        ValidateOrderTransition(order, targetStatus);

        if (order.Status == OrderStatus.Assembly && targetStatus == OrderStatus.Confirmed)
        {
            var tasks = await db.AssemblyTasks
                .Where(t => t.OrderId == order.Id)
                .Include(t => t.Boxes).ThenInclude(b => b.Components).ThenInclude(c => c.CatalogItem)
                .Include(t => t.Boxes).ThenInclude(b => b.Components).ThenInclude(c => c.Fulfillments)
                    .ThenInclude(f => f.BundleComponents)
                .AsSingleQuery()
                .ToListAsync(ct);

            // The restored stock, the deleted tasks and the new status are one fact: a failure partway
            // through would hand the warehouse back some of the goods while the tasks still claim them.
            await db.Database.ExecuteInTransactionAsync("orders.assembly.rollback", async () =>
            {
                foreach (var task in tasks)
                    await RestoreAndDeleteTaskAsync(task, ct);

                order.Status = targetStatus;
                order.AssemblyStartedAt = null;
                await db.SaveChangesAsync(ct);
            }, ct);

            return;
        }

        if (order.Status == OrderStatus.Canceled)
        {
            // Tasks from an order canceled mid-assembly stay visible while it is Canceled; a revived order
            // starts over, otherwise self-assigning it again would stack a second task on the stale one.
            // Canceled carries no fulfillments, so there is no stock to restore.
            var staleTasks = await db.AssemblyTasks
                .Where(t => t.OrderId == order.Id)
                .ToListAsync(ct);
            db.AssemblyTasks.RemoveRange(staleTasks);
        }

        if (order.Status == OrderStatus.Assembly && targetStatus == OrderStatus.Assembled)
        {
            // Manual escape hatch for the same condition the auto-transition enforces in
            // TransitionTaskStatusAsync: without it, an order that fell short of Assembled only
            // because a fulfillment was missing when the last task turned Done would have no way
            // back in short of rolling that task Done → InProgress → Done again.
            // Queried fresh rather than off order.AssemblyTasks — that navigation is only populated
            // because the current caller loads with fullDetails: true, which this method has no way
            // to enforce or verify.
            var tasks = await db.AssemblyTasks
                .Where(t => t.OrderId == order.Id)
                .Select(t => t.Status)
                .ToListAsync(ct);
            var allTasksDone = tasks.Count > 0 && tasks.All(s => s == AssemblyTaskStatus.Done);
            if (!allTasksDone || !await IsOrderFullyFulfilledAsync(order.Id, ct))
                throw new ValidationException("targetStatus", ErrorCode.OrderInvalidStatusTransition,
                    "Cannot transition to Assembled: not every task is Done and fully fulfilled.");
        }

        switch (targetStatus)
        {
            case OrderStatus.Draft:
                order.ConfirmedAt = null;
                order.AssemblyStartedAt = null;
                break;
            case OrderStatus.Confirmed:
                order.ConfirmedAt = DateTime.UtcNow;
                order.AssemblyStartedAt = null;
                break;
            case OrderStatus.Assembly:
                order.AssemblyStartedAt = DateTime.UtcNow;
                break;
            case OrderStatus.Canceled:
                order.CanceledAt = DateTime.UtcNow;
                break;
            case OrderStatus.Assembled when order.Status == OrderStatus.Shipped:
                order.ShippedAt = null;
                break;
            case OrderStatus.Assembled:
                order.AssembledAt = DateTime.UtcNow;
                break;
            case OrderStatus.Shipped:
                order.ShippedAt = DateTime.UtcNow;
                break;
        }

        if (order.Status == OrderStatus.Canceled)
            order.CanceledAt = null;

        order.Status = targetStatus;
        await db.SaveChangesAsync(ct);
    }

    public async Task AssignOrderAsync(Order order, Guid assigneeId, CancellationToken ct = default)
    {
        EnsureNotExternal(order);

        if (order.Status != OrderStatus.Confirmed)
            throw new ValidationException("root", ErrorCode.OrderNotConfirmed,
                "Only Confirmed orders can be assigned.");

        if (await db.AssemblyTasks.AnyAsync(t => t.OrderId == order.Id, ct))
            throw new ValidationException("root", ErrorCode.OrderHasAssemblyTasks,
                "Order already has assembly tasks.");

        // Load boxes with components
        var boxes = await db.OrderBoxes
            .Include(b => b.Components)
            .Where(b => b.OrderId == order.Id)
            .ToListAsync(ct);

        order.Status = OrderStatus.Assembly;
        order.AssemblyStartedAt = DateTime.UtcNow;

        var task = new AssemblyTask
        {
            Id           = Guid.NewGuid(),
            OrderId      = order.Id,
            AssignedToId = assigneeId,
            Status       = AssemblyTaskStatus.Pending,
        };

        foreach (var box in boxes)
        {
            var taskBox = new AssemblyTaskBox
            {
                Id              = Guid.NewGuid(),
                AssemblyTaskId  = task.Id,
                OrderBoxId      = box.Id,
            };

            foreach (var comp in box.Components)
            {
                taskBox.Components.Add(new AssemblyTaskBoxComponent
                {
                    Id                = Guid.NewGuid(),
                    AssemblyTaskBoxId = taskBox.Id,
                    CatalogItemId     = comp.CatalogItemId,
                    Quantity          = comp.Quantity,
                });
            }

            task.Boxes.Add(taskBox);
        }

        db.AssemblyTasks.Add(task);
        await db.SaveChangesAsync(ct);
    }

    // ── Box management ────────────────────────────────────────────────────────

    public async Task<OrderBox> AddBoxAsync(Order order, CreateOrderBoxRequest request, CancellationToken ct = default)
    {
        EnsureNotExternal(order);
        EnsureNotMarketplaceDraft(order);

        if (order.Status is not (OrderStatus.Draft or OrderStatus.Confirmed or OrderStatus.Assembly))
            throw new ValidationException("root", ErrorCode.OrderInvalidStatusTransition,
                "Boxes can only be added in Draft, Confirmed, or Assembly status.");

        var box = new OrderBox
        {
            Id      = Guid.NewGuid(),
            OrderId = order.Id,
            Label   = request.Label,
        };

        db.OrderBoxes.Add(box);
        await db.SaveChangesAsync(ct);

        return box;
    }

    public async Task UpdateBoxAsync(Order order, OrderBox box, UpdateOrderBoxRequest request, CancellationToken ct = default)
    {
        EnsureNotExternal(order);
        EnsureNotMarketplaceDraft(order);

        box.Label = request.Label;
        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveBoxAsync(Order order, OrderBox box, CancellationToken ct = default)
    {
        EnsureNotExternal(order);
        EnsureNotMarketplaceDraft(order);

        if (box.Components.Any())
            throw new ValidationException("root", ErrorCode.ValidationError, "Cannot remove a non-empty box.");

        db.OrderBoxes.Remove(box);
        await db.SaveChangesAsync(ct);
    }

    public async Task<OrderBoxComponent> UpsertBoxComponentAsync(
        Order order, OrderBox box, Guid catalogItemId, int quantity, CancellationToken ct = default)
    {
        EnsureNotExternal(order);

        var existing = box.Components.FirstOrDefault(c => c.CatalogItemId == catalogItemId);
        if (existing is not null)
        {
            existing.Quantity = quantity;
            await db.SaveChangesAsync(ct);
            return existing;
        }

        var component = new OrderBoxComponent
        {
            Id            = Guid.NewGuid(),
            OrderBoxId    = box.Id,
            CatalogItemId = catalogItemId,
            Quantity      = quantity,
        };

        db.OrderBoxComponents.Add(component);
        await db.SaveChangesAsync(ct);

        return component;
    }

    public async Task RemoveBoxComponentAsync(Order order, OrderBoxComponent component, CancellationToken ct = default)
    {
        EnsureNotExternal(order);

        db.OrderBoxComponents.Remove(component);
        await db.SaveChangesAsync(ct);
    }

    // ── Assembly task management ──────────────────────────────────────────────

    public async Task<AssemblyTask> CreateAssemblyTaskAsync(
        Order order, CreateAssemblyTaskRequest request, CancellationToken ct = default)
    {
        EnsureNotExternal(order);

        if (order.Status != OrderStatus.Assembly)
            throw new ValidationException("root", ErrorCode.OrderNotAssembly,
                "Assembly tasks can only be created when the order is in Assembly status.");

        if (request.AssignedToId is { } assigneeId)
            await EnsureCanAssembleAsync(assigneeId, order.WarehouseId, "assignedToId", ct);

        var task = new AssemblyTask
        {
            Id           = Guid.NewGuid(),
            OrderId      = order.Id,
            AssignedToId = request.AssignedToId,
            Status       = AssemblyTaskStatus.Pending,
        };

        for (var i = 0; i < request.Boxes.Count; i++)
        {
            var boxReq = request.Boxes[i];
            var prefix = $"boxes[{i}]";

            var orderBox = await db.OrderBoxes.FirstOrDefaultAsync(b => b.Id == boxReq.OrderBoxId && b.OrderId == order.Id, ct)
                ?? throw new ValidationException($"{prefix}.orderBoxId", ErrorCode.OrderBoxNotFound,
                    $"Order box '{boxReq.OrderBoxId}' not found in this order.");

            var taskBox = new AssemblyTaskBox
            {
                Id             = Guid.NewGuid(),
                AssemblyTaskId = task.Id,
                OrderBoxId     = orderBox.Id,
            };

            for (var j = 0; j < boxReq.Components.Count; j++)
            {
                var compReq = boxReq.Components[j];

                var available = await GetAvailableQuantityAsync(orderBox.Id, compReq.CatalogItemId, excludeTaskId: null, ct);
                if (available is null)
                    throw new ValidationException($"{prefix}.components[{j}].catalogItemId", ErrorCode.OrderBoxComponentNotFound,
                        $"Catalog item '{compReq.CatalogItemId}' not found in box '{orderBox.Id}'.");
                if (compReq.Quantity > available)
                    throw new ValidationException($"{prefix}.components[{j}].quantity", ErrorCode.AssemblyTaskQuantityExceedsAvailable,
                        $"Requested quantity {compReq.Quantity} exceeds available quantity {available} for this catalog item in this box.");

                taskBox.Components.Add(new AssemblyTaskBoxComponent
                {
                    Id                = Guid.NewGuid(),
                    AssemblyTaskBoxId = taskBox.Id,
                    CatalogItemId     = compReq.CatalogItemId,
                    Quantity          = compReq.Quantity,
                });
            }

            task.Boxes.Add(taskBox);
        }

        db.AssemblyTasks.Add(task);
        await db.SaveChangesAsync(ct);

        return task;
    }

    public async Task<IReadOnlySet<Guid>> GetAssemblerWarehousesAsync(
        Guid assigneeId, string field, CancellationToken ct = default)
    {
        var canAssemble = UserQueryExtensions.HasPermission(Permissions.Orders.AssembleAssigned);
        var assignee = await db.Users
            .Where(u => u.Id == assigneeId)
            .Select(u => new
            {
                CanAssemble  = db.Users.Where(x => x.Id == u.Id).Any(canAssemble),
                WarehouseIds = u.AssignedWarehouses.Select(w => w.Id).ToList(),
            })
            .FirstOrDefaultAsync(ct)
            ?? throw new ValidationException(field, ErrorCode.UserNotFound, "Assignee not found.");

        if (!assignee.CanAssemble)
            throw new ValidationException(field, ErrorCode.AssigneeCannotAssemble,
                "Assignee lacks the permission to assemble orders.");

        return assignee.WarehouseIds.ToHashSet();
    }

    private async Task EnsureCanAssembleAsync(Guid assigneeId, Guid? warehouseId, string field, CancellationToken ct)
    {
        var warehouseIds = await GetAssemblerWarehousesAsync(assigneeId, field, ct);

        if (warehouseId is { } w && !warehouseIds.Contains(w))
            throw new ValidationException(field, ErrorCode.AssigneeNotAssignedToWarehouse,
                "Assignee is not assigned to the warehouse of this order.");
    }

    public async Task UpdateAssemblyTaskAsync(
        Order order, AssemblyTask task, UpdateAssemblyTaskRequest request, CancellationToken ct = default)
    {
        if (task.Status == AssemblyTaskStatus.Done)
            throw new ValidationException("root", ErrorCode.AssemblyTaskAlreadyDone,
                "Cannot update a completed assembly task.");

        if (request.AssignedToId is { } assigneeId && assigneeId != task.AssignedToId)
            await EnsureCanAssembleAsync(assigneeId, order.WarehouseId, "assignedToId", ct);

        task.AssignedToId = request.AssignedToId;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAssemblyTaskAsync(AssemblyTask task, CancellationToken ct = default)
    {
        var order = await db.Orders.FindAsync([task.OrderId], ct)
            ?? throw new ValidationException("root", ErrorCode.OrderNotFound, "Order not found.");

        if (order.Status != OrderStatus.Assembly)
            throw new ValidationException("root", ErrorCode.AssemblyTaskNotDeletable,
                "Assembly tasks can only be deleted when the order is in Assembly status.");

        var fullTask = await db.AssemblyTasks
            .Include(t => t.Boxes).ThenInclude(b => b.Components).ThenInclude(c => c.CatalogItem)
            .Include(t => t.Boxes).ThenInclude(b => b.Components).ThenInclude(c => c.Fulfillments)
                .ThenInclude(f => f.BundleComponents)
            .AsSingleQuery()
            .FirstAsync(t => t.Id == task.Id, ct);

        await db.Database.ExecuteInTransactionAsync("orders.assembly_task.delete", async () =>
        {
            await RestoreAndDeleteTaskAsync(fullTask, ct);
            await db.SaveChangesAsync(ct);
        }, ct);
    }

    public async Task TransitionTaskStatusAsync(
        AssemblyTask task, AssemblyTaskStatus targetStatus, Order order, CancellationToken ct = default)
    {
        // Assembly tasks only make sense while the order is being assembled or just finished assembly.
        // Without this, rolling a task out of Done on an order that has since moved to Shipped (or beyond)
        // would silently desync the task from the order — the order stays Shipped while a task reopens.
        if (order.Status is not (OrderStatus.Assembly or OrderStatus.Assembled))
            throw new ValidationException("root", ErrorCode.OrderNotAssembly,
                "Assembly task status can only change while the order is in Assembly or Assembled status.");

        var valid = (task.Status, targetStatus) switch
        {
            (AssemblyTaskStatus.Pending,    AssemblyTaskStatus.InProgress) => true,
            (AssemblyTaskStatus.InProgress, AssemblyTaskStatus.Done)       => true,
            (AssemblyTaskStatus.InProgress, AssemblyTaskStatus.Pending)    => true,
            (AssemblyTaskStatus.Done,       AssemblyTaskStatus.InProgress) => true,
            _                                                              => false,
        };

        if (!valid)
            throw new ValidationException("targetStatus", ErrorCode.OrderInvalidStatusTransition,
                $"Cannot transition task from {task.Status} to {targetStatus}.");

        var wasDone = task.Status == AssemblyTaskStatus.Done;
        task.Status = targetStatus;

        if (targetStatus == AssemblyTaskStatus.Done)
        {
            // Auto-transition order to Assembled once every task is Done AND every component of the
            // order is actually fully picked — a task can be marked Done with items left unfulfilled
            // (see IsTaskFullyFulfilledAsync callers), so task status alone is not enough.
            var allDone = await db.AssemblyTasks
                .Where(t => t.OrderId == order.Id && t.Id != task.Id)
                .AllAsync(t => t.Status == AssemblyTaskStatus.Done, ct);

            if (allDone && order.Status == OrderStatus.Assembly
                && await IsOrderFullyFulfilledAsync(order.Id, ct))
            {
                order.Status = OrderStatus.Assembled;
                order.AssembledAt = DateTime.UtcNow;
            }
        }
        else if (wasDone && order.Status == OrderStatus.Assembled)
        {
            // Rolling a completed task back out of Done reopens assembly on the order
            order.Status = OrderStatus.Assembly;
            order.AssembledAt = null;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Untracked on purpose: a rolled-back fulfillment stays in the change tracker as saved, and identity
    /// resolution would keep counting it here long after the row is gone from the database.
    /// </summary>
    public async Task<bool> IsTaskFullyFulfilledAsync(Guid taskId, CancellationToken ct = default)
    {
        var components = await db.AssemblyTaskBoxComponents
            .AsNoTracking()
            .Where(c => c.AssemblyTaskBox.AssemblyTaskId == taskId)
            .Include(c => c.Fulfillments)
                .ThenInclude(f => f.BundleComponents)
            .AsSingleQuery()
            .ToListAsync(ct);

        return components.Count > 0
            && components.All(c => CountFulfilledQty(c.Fulfillments) >= c.Quantity);
    }

    public async Task<(List<Guid> Completed, Dictionary<Guid, AssemblyTask> ClosingTasks)> PrepareBatchCompletionAsync(
        IReadOnlyList<(Guid OrderId, Guid TaskId)> attempted, CancellationToken ct)
    {
        var orderIds = attempted.Select(x => x.OrderId).Distinct().ToArray();
        var tasks = await db.AssemblyTasks.Where(t => orderIds.Contains(t.OrderId))
            .ToDictionaryAsync(t => t.Id, ct);
        var components = await db.AssemblyTaskBoxComponents.AsNoTracking()
            .Where(c => orderIds.Contains(c.AssemblyTaskBox.AssemblyTask.OrderId))
            .Include(c => c.AssemblyTaskBox)
            .Include(c => c.Fulfillments).ThenInclude(f => f.BundleComponents)
            .AsSingleQuery().ToListAsync(ct);
        var ready = components.GroupBy(c => c.AssemblyTaskBox.AssemblyTaskId)
            .Where(g => g.All(c => CountFulfilledQty(c.Fulfillments) >= c.Quantity))
            .Select(g => g.Key).ToHashSet();
        var incompleteOrders = components.Where(c => !ready.Contains(c.AssemblyTaskBox.AssemblyTaskId))
            .Select(c => tasks[c.AssemblyTaskBox.AssemblyTaskId].OrderId).ToHashSet();
        var remaining = tasks.Values.Where(t => t.Status != AssemblyTaskStatus.Done)
            .CountBy(t => t.OrderId).ToDictionary();

        var completed = new List<Guid>();
        var closingTasks = new Dictionary<Guid, AssemblyTask>();
        foreach (var (orderId, taskId) in attempted)
        {
            var task = tasks[taskId];
            if (task.Status == AssemblyTaskStatus.Pending)
                task.Status = AssemblyTaskStatus.InProgress;
            if (!ready.Contains(taskId)) continue;

            completed.Add(taskId);
            if (task.Status != AssemblyTaskStatus.InProgress) continue;

            // Keep the last task in progress until the order's before snapshot is captured.
            if (--remaining[orderId] == 0 && !incompleteOrders.Contains(orderId))
                closingTasks.Add(orderId, task);
            else
                task.Status = AssemblyTaskStatus.Done;
        }
        return (completed, closingTasks);
    }

    /// <inheritdoc cref="IsTaskFullyFulfilledAsync" />
    private async Task<bool> IsOrderFullyFulfilledAsync(Guid orderId, CancellationToken ct)
    {
        var components = await db.AssemblyTaskBoxComponents
            .AsNoTracking()
            .Where(c => c.AssemblyTaskBox.AssemblyTask.OrderId == orderId)
            .Include(c => c.Fulfillments)
                .ThenInclude(f => f.BundleComponents)
            .AsSingleQuery()
            .ToListAsync(ct);

        return components.Count > 0
            && components.All(c => CountFulfilledQty(c.Fulfillments) >= c.Quantity);
    }

    public async Task UpdateTaskBoxComponentAsync(
        AssemblyTaskBoxComponent component, int quantity, CancellationToken ct = default)
    {
        var available = await GetAvailableQuantityAsync(
            component.AssemblyTaskBox.OrderBoxId, component.CatalogItemId,
            excludeTaskId: component.AssemblyTaskBox.AssemblyTaskId, ct);

        if (quantity > available)
            throw new ValidationException("quantity", ErrorCode.AssemblyTaskQuantityExceedsAvailable,
                $"Requested quantity {quantity} exceeds available quantity {available} for this catalog item in this box.");

        component.Quantity = quantity;
        await db.SaveChangesAsync(ct);
    }

    // ── Task-scoped box/component moves (Assembly, assembler-only) ─────────────

    /// <summary>Returns all order boxes except the one the given task box component currently sits in.</summary>
    public async Task<IReadOnlyList<OrderBox>> GetTaskMoveTargetsAsync(
        AssemblyTaskBoxComponent component, CancellationToken ct = default)
    {
        return await db.OrderBoxes
            .Where(b => b.OrderId == component.AssemblyTaskBox.OrderBox.OrderId
                     && b.Id != component.AssemblyTaskBox.OrderBoxId)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Moves part or all of a task's own allocation of a component to another box.
    /// Updates both the assembly task's own component split (AssemblyTaskBoxComponent) and the
    /// order's overall composition (OrderBoxComponent) — the move only affects this task's allocation,
    /// other tasks referencing the same OrderBox/CatalogItem are untouched.
    /// </summary>
    public async Task MoveTaskBoxComponentAsync(
        AssemblyTaskBoxComponent component, MoveTaskBoxComponentRequest request, CancellationToken ct = default)
    {
        var hasTarget = request.TargetBoxId.HasValue;
        var hasNew    = !string.IsNullOrEmpty(request.NewBoxLabel);

        if (hasTarget == hasNew)
            throw new ValidationException("root", ErrorCode.ValidationError,
                "Exactly one of TargetBoxId or NewBoxLabel must be provided.");

        var fulfilledQty = CountFulfilledQty(component.Fulfillments);
        var movable = component.Quantity - fulfilledQty;

        if (request.Quantity <= 0 || request.Quantity > movable)
            throw new ValidationException("quantity", ErrorCode.OutOfRange,
                $"Cannot move {request.Quantity}: only {movable} unfulfilled unit(s) available in this task.");

        var sourceOrderBoxId = component.AssemblyTaskBox.OrderBoxId;
        var taskId            = component.AssemblyTaskBox.AssemblyTaskId;
        var catalogItemId     = component.CatalogItemId;
        var orderId           = component.AssemblyTaskBox.OrderBox.OrderId;

        // 1) Resolve/create the target OrderBox
        OrderBox targetOrderBox;
        if (hasNew)
        {
            targetOrderBox = new OrderBox { Id = Guid.NewGuid(), OrderId = orderId, Label = request.NewBoxLabel };
            db.OrderBoxes.Add(targetOrderBox);
        }
        else
        {
            targetOrderBox = await db.OrderBoxes
                .Include(b => b.Components)
                .FirstOrDefaultAsync(b => b.Id == request.TargetBoxId!.Value, ct)
                ?? throw new ValidationException("targetBoxId", ErrorCode.OrderBoxNotFound, "Target box not found.");

            if (targetOrderBox.OrderId != orderId)
                throw new ValidationException("targetBoxId", ErrorCode.OrderBoxNotFound,
                    "Target box does not belong to the same order.");

            if (targetOrderBox.Id == sourceOrderBoxId)
                throw new ValidationException("targetBoxId", ErrorCode.ValidationError,
                    "Target box must be different from the source box.");
        }

        // 2) Update the order's overall composition (OrderBoxComponent)
        var sourceOrderComp = await db.OrderBoxComponents
            .FirstOrDefaultAsync(c => c.OrderBoxId == sourceOrderBoxId && c.CatalogItemId == catalogItemId, ct)
            ?? throw new ValidationException("root", ErrorCode.OrderBoxComponentNotFound, "Source order box component not found.");

        sourceOrderComp.Quantity -= request.Quantity;
        if (sourceOrderComp.Quantity == 0)
            db.OrderBoxComponents.Remove(sourceOrderComp);

        var targetOrderComp = hasNew ? null : targetOrderBox.Components.FirstOrDefault(c => c.CatalogItemId == catalogItemId);
        if (targetOrderComp is not null)
        {
            targetOrderComp.Quantity += request.Quantity;
        }
        else
        {
            db.OrderBoxComponents.Add(new OrderBoxComponent
            {
                Id            = Guid.NewGuid(),
                OrderBoxId    = targetOrderBox.Id,
                CatalogItemId = catalogItemId,
                Quantity      = request.Quantity,
            });
        }

        // 3) Update this task's own allocation (AssemblyTaskBoxComponent)
        var targetTaskBox = await db.AssemblyTaskBoxes
            .Include(b => b.Components)
            .FirstOrDefaultAsync(b => b.AssemblyTaskId == taskId && b.OrderBoxId == targetOrderBox.Id, ct);

        if (targetTaskBox is null)
        {
            targetTaskBox = new AssemblyTaskBox { Id = Guid.NewGuid(), AssemblyTaskId = taskId, OrderBoxId = targetOrderBox.Id };
            db.AssemblyTaskBoxes.Add(targetTaskBox);
        }

        var targetTaskComp = targetTaskBox.Components.FirstOrDefault(c => c.CatalogItemId == catalogItemId);
        if (targetTaskComp is not null)
        {
            targetTaskComp.Quantity += request.Quantity;
        }
        else
        {
            db.AssemblyTaskBoxComponents.Add(new AssemblyTaskBoxComponent
            {
                Id                = Guid.NewGuid(),
                AssemblyTaskBoxId = targetTaskBox.Id,
                CatalogItemId     = catalogItemId,
                Quantity          = request.Quantity,
            });
        }

        var sourceTaskBox = component.AssemblyTaskBox;
        component.Quantity -= request.Quantity;
        if (component.Quantity == 0)
        {
            db.AssemblyTaskBoxComponents.Remove(component);
            if (sourceTaskBox.Components.All(c => c.Id == component.Id))
                db.AssemblyTaskBoxes.Remove(sourceTaskBox);
        }

        await db.SaveChangesAsync(ct);
    }

    // ── Fulfillments ──────────────────────────────────────────────────────────

    public async Task<AssemblyFulfillment> AddFulfillmentAsync(
        AssemblyTaskBoxComponent component,
        AddFulfillmentRequest request,
        Guid? createdById,
        CancellationToken ct = default)
    {
        // Re-check against freshly-loaded fulfillment state (not the possibly-stale
        // navigation on the passed-in component) to guard against duplicate/concurrent
        // calls re-fulfilling a component that's already fully satisfied.
        var existingFulfillments = await db.AssemblyFulfillments
            .Where(f => f.TaskBoxComponentId == component.Id)
            .Select(f => new { f.Quantity, f.UnitInventoryItemId, HasBundleComponents = f.BundleComponents.Count > 0 })
            .ToListAsync(ct);

        var alreadyFulfilled = existingFulfillments.Sum(f =>
            f.UnitInventoryItemId.HasValue || f.HasBundleComponents ? 1 : f.Quantity);

        if (alreadyFulfilled >= component.Quantity)
            throw new AssemblyComponentAlreadyFulfilledException(component.Id);

        var isBundleMode1 = request.BundleComponents is { Count: > 0 };
        var isUnit        = request.UnitInventoryItemId.HasValue;
        var isStandard    = !isBundleMode1 && !isUnit && request.Quantity > 0;

        var setCount = (isBundleMode1 ? 1 : 0) + (isUnit ? 1 : 0) + (isStandard ? 1 : 0);
        if (setCount != 1)
            throw new ValidationException("root", ErrorCode.AssemblyFulfillmentInvalidType,
                "Exactly one fulfillment type must be specified: Standard (sourceNodeId+quantity), Unit (unitInventoryItemId), or Bundle (bundleComponents).");

        var isVariation = component.CatalogItem.Type == CatalogItemType.Variation;

        // For a Variation the client picks a concrete member; everything else resolves to itself.
        // A plain Bundle deducts per leaf, so it needs no resolved item at all.
        Guid? resolvedCatalogItemId = null;
        if (!isVariation)
        {
            resolvedCatalogItemId = isBundleMode1 ? null : component.CatalogItemId;
        }
        else if (!isUnit)
        {
            if (!request.ResolvedCatalogItemId.HasValue)
                throw new ValidationException("resolvedCatalogItemId", ErrorCode.Required,
                    "ResolvedCatalogItemId is required when fulfilling a Variation component.");

            var resolvedType = await db.CatalogItems
                .Where(c => c.Id == request.ResolvedCatalogItemId.Value)
                .Select(c => (CatalogItemType?)c.Type)
                .FirstOrDefaultAsync(ct)
                ?? throw new ValidationException("resolvedCatalogItemId", ErrorCode.CatalogItemNotFound,
                    "Resolved catalog item not found.");

            var expectedType = isBundleMode1 ? CatalogItemType.Bundle : CatalogItemType.Standard;
            if (resolvedType != expectedType)
                throw new ValidationException("resolvedCatalogItemId", ErrorCode.AssemblyFulfillmentInvalidType,
                    $"Resolved catalog item must be of type {expectedType} for this fulfillment scenario.");

            if (!await catalog.IsVariationMemberAsync(component.CatalogItemId, request.ResolvedCatalogItemId.Value, ct))
                throw new ValidationException("resolvedCatalogItemId", ErrorCode.CatalogItemNotVariationMember,
                    "Resolved catalog item is not a member of this variation.");

            // Kept even for Bundle (where deduction is per leaf) so the UI can still show the choice.
            resolvedCatalogItemId = request.ResolvedCatalogItemId;
        }

        var fulfillment = new AssemblyFulfillment
        {
            Id                    = Guid.NewGuid(),
            TaskBoxComponentId    = component.Id,
            ResolvedCatalogItemId = resolvedCatalogItemId,
            CreatedById           = createdById,
        };

        var context = await MovementContextForComponentAsync(component.Id, ct);

        if (isStandard)
        {
            if (!request.SourceNodeId.HasValue)
                throw new ValidationException("sourceNodeId", ErrorCode.Required, "SourceNodeId is required for Standard fulfillment.");

            fulfillment.SourceNodeId  = request.SourceNodeId;
            fulfillment.Quantity      = request.Quantity;

            db.AssemblyFulfillments.Add(fulfillment);

            await db.Database.ExecuteInTransactionAsync("orders.fulfillment.standard", async () =>
            {
                await db.SaveChangesAsync(ct);

                await inventory.RemoveStandardItemsFromNodeAsync(
                    request.SourceNodeId.Value,
                    fulfillment.ResolvedCatalogItemId!.Value,
                    request.Quantity,
                    action: InventoryActions.SpentOnOrder,
                    context: context,
                    ct: ct);
            }, ct);
        }
        else if (isUnit)
        {
            if (!request.SourceNodeId.HasValue)
                throw new ValidationException("sourceNodeId", ErrorCode.Required, "SourceNodeId is required for Unit fulfillment.");

            var unitItem = await db.InventoryItems.OfType<UnitInventoryItem>()
                .FirstOrDefaultAsync(u => u.Id == request.UnitInventoryItemId, ct)
                ?? throw new ValidationException("unitInventoryItemId", ErrorCode.UnitInventoryItemNotFound, "Unit inventory item not found.");

            if (isVariation &&
                !await catalog.IsVariationMemberAsync(component.CatalogItemId, unitItem.CatalogItemId, ct))
                throw new ValidationException("unitInventoryItemId", ErrorCode.CatalogItemNotVariationMember,
                    "The unit inventory item's catalog entry is not a member of this variation.");

            fulfillment.SourceNodeId         = request.SourceNodeId;
            fulfillment.UnitInventoryItemId  = request.UnitInventoryItemId;
            fulfillment.UnitInventoryNumber  = unitItem.InventoryNumber;

            // The item itself is authoritative about which catalog entry was picked.
            fulfillment.ResolvedCatalogItemId = unitItem.CatalogItemId;

            db.AssemblyFulfillments.Add(fulfillment);

            await db.Database.ExecuteInTransactionAsync("orders.fulfillment.unit", async () =>
            {
                await db.SaveChangesAsync(ct);

                await inventory.DetachUnitItemAsync(
                    request.UnitInventoryItemId!.Value,
                    request.SourceNodeId.Value,
                    action: InventoryActions.SpentOnOrder,
                    context: context,
                    ct: ct);
            }, ct);
        }
        else // Bundle
        {
            fulfillment.SourceNodeId = null;

            foreach (var compReq in request.BundleComponents!)
            {
                if (compReq.UnitInventoryItemId.HasValue)
                {
                    var unitItem = await db.InventoryItems.OfType<UnitInventoryItem>()
                        .FirstOrDefaultAsync(u => u.Id == compReq.UnitInventoryItemId, ct)
                        ?? throw new ValidationException("bundleComponents.unitInventoryItemId",
                            ErrorCode.UnitInventoryItemNotFound, "Unit inventory item not found.");

                    fulfillment.BundleComponents.Add(new AssemblyFulfillmentBundleComponent
                    {
                        Id                  = Guid.NewGuid(),
                        FulfillmentId       = fulfillment.Id,
                        CatalogItemId       = compReq.CatalogItemId,
                        SourceNodeId        = compReq.SourceNodeId,
                        UnitInventoryItemId = compReq.UnitInventoryItemId,
                        UnitInventoryNumber = unitItem.InventoryNumber,
                    });
                }
                else
                {
                    fulfillment.BundleComponents.Add(new AssemblyFulfillmentBundleComponent
                    {
                        Id            = Guid.NewGuid(),
                        FulfillmentId = fulfillment.Id,
                        CatalogItemId = compReq.CatalogItemId,
                        SourceNodeId  = compReq.SourceNodeId,
                        Quantity      = compReq.Quantity,
                    });
                }
            }

            // Tracked only once every component resolved: a lookup failing above would otherwise leave the
            // fulfillment Added for a batch caller's next save to flush without any stock taken.
            db.AssemblyFulfillments.Add(fulfillment);

            await db.Database.ExecuteInTransactionAsync("orders.fulfillment.bundle", async () =>
            {
                await db.SaveChangesAsync(ct);

                // Deduct inventory for each bundle component; tx rolls back on any failure
                foreach (var bundleComp in fulfillment.BundleComponents)
                {
                    if (bundleComp.UnitInventoryItemId.HasValue)
                    {
                        await inventory.DetachUnitItemAsync(
                            bundleComp.UnitInventoryItemId.Value,
                            bundleComp.SourceNodeId,
                            action: InventoryActions.SpentOnOrder,
                            context: context,
                            ct: ct);
                    }
                    else
                    {
                        await inventory.RemoveStandardItemsFromNodeAsync(
                            bundleComp.SourceNodeId,
                            bundleComp.CatalogItemId,
                            bundleComp.Quantity,
                            action: InventoryActions.SpentOnOrder,
                            context: context,
                            ct: ct);
                    }
                }
            }, ct);
        }

        return fulfillment;
    }

    /// <summary>
    /// Returns the picked stock and drops the fulfillment row. Both halves share one transaction:
    /// split across two commits, a failure in between would leave the stock back on the node with the
    /// fulfillment still standing, and a repeated undo would return it a second time.
    /// </summary>
    public async Task RemoveFulfillmentAsync(AssemblyFulfillment fulfillment, CancellationToken ct = default)
    {
        var context = await MovementContextForComponentAsync(fulfillment.TaskBoxComponentId, ct);

        await db.Database.ExecuteInTransactionAsync("orders.fulfillment.remove", async () =>
        {
            await RestoreFulfillmentInventoryAsync(fulfillment, context, ct);
            db.AssemblyFulfillments.Remove(fulfillment);
            await db.SaveChangesAsync(ct);
        }, ct);
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    private async Task<StockMovementContext> MovementContextForComponentAsync(Guid taskBoxComponentId, CancellationToken ct) =>
        new(OrderId: await db.AssemblyTaskBoxComponents
            .Where(c => c.Id == taskBoxComponentId)
            .Select(c => c.AssemblyTaskBox.AssemblyTask.OrderId)
            .FirstAsync(ct));

    private async Task RestoreFulfillmentInventoryAsync(
        AssemblyFulfillment fulfillment, StockMovementContext context, CancellationToken ct)
    {
        // Determine type and restore inventory
        if (fulfillment.BundleComponents.Count > 0)
        {
            // Bundle — restore each component
            foreach (var comp in fulfillment.BundleComponents)
            {
                if (comp.UnitInventoryItemId.HasValue)
                {
                    await inventory.ReattachUnitItemAsync(
                        comp.UnitInventoryItemId.Value,
                        comp.SourceNodeId,
                        action: InventoryActions.CancelledFulfillment,
                        context: context,
                        ct: ct);
                }
                else if (!string.IsNullOrEmpty(comp.UnitInventoryNumber))
                {
                    // Legacy row from before the detach/reattach refactor — the item was
                    // hard-deleted, so recreate it from the snapshot instead.
                    await inventory.PlaceUnitItemToNodeAsync(
                        comp.SourceNodeId,
                        comp.CatalogItemId,
                        comp.UnitInventoryNumber,
                        action: InventoryActions.CancelledFulfillment,
                        context: context,
                        ct: ct);
                }
                else
                {
                    await inventory.AddStandardItemsToNodeAsync(
                        comp.SourceNodeId,
                        comp.CatalogItemId,
                        comp.Quantity,
                        action: InventoryActions.CancelledFulfillment,
                        context: context,
                        ct: ct);
                }
            }
        }
        else if (fulfillment.UnitInventoryItemId.HasValue)
        {
            // Unit — reattach the same item to its original node
            await inventory.ReattachUnitItemAsync(
                fulfillment.UnitInventoryItemId.Value,
                fulfillment.SourceNodeId!.Value,
                action: InventoryActions.CancelledFulfillment,
                context: context,
                ct: ct);
        }
        else if (!string.IsNullOrEmpty(fulfillment.UnitInventoryNumber))
        {
            // Legacy row from before the detach/reattach refactor — the item was
            // hard-deleted, so recreate it from the snapshot instead.
            await inventory.PlaceUnitItemToNodeAsync(
                fulfillment.SourceNodeId!.Value,
                RestoreTargetCatalogItemId(fulfillment),
                fulfillment.UnitInventoryNumber,
                action: InventoryActions.CancelledFulfillment,
                context: context,
                ct: ct);
        }
        else if (fulfillment.Quantity > 0 && fulfillment.SourceNodeId.HasValue)
        {
            // Standard
            await inventory.AddStandardItemsToNodeAsync(
                fulfillment.SourceNodeId.Value,
                RestoreTargetCatalogItemId(fulfillment),
                fulfillment.Quantity,
                action: InventoryActions.CancelledFulfillment,
                context: context,
                ct: ct);
        }
    }

    /// <summary>Pre-migration rows have no resolved item; they were deducted from the component's own item, so they go back the same way.</summary>
    private static Guid RestoreTargetCatalogItemId(AssemblyFulfillment fulfillment) =>
        fulfillment.ResolvedCatalogItemId ?? fulfillment.TaskBoxComponent.CatalogItemId;

    /// <summary>Restores inventory for every fulfillment under the task, then removes the task (cascades boxes/components/fulfillments). Does not call SaveChanges.</summary>
    private async Task RestoreAndDeleteTaskAsync(AssemblyTask task, CancellationToken ct)
    {
        var context = new StockMovementContext(OrderId: task.OrderId);

        foreach (var box in task.Boxes)
            foreach (var comp in box.Components)
                foreach (var fulfillment in comp.Fulfillments.ToList())
                    await RestoreFulfillmentInventoryAsync(fulfillment, context, ct);

        db.AssemblyTasks.Remove(task);
    }

    /// <summary>Same counting convention as the frontend's countFulfilledQty: a Unit/Bundle fulfillment always counts as 1, Standard counts by Quantity.</summary>
    internal static int CountFulfilledQty(IEnumerable<AssemblyFulfillment> fulfillments)
    {
        var sum = 0;
        foreach (var f in fulfillments)
            sum += (f.UnitInventoryItemId.HasValue || f.BundleComponents.Count > 0) ? 1 : f.Quantity;
        return sum;
    }

    /// <summary>OrderBoxComponent.Quantity minus what's already allocated to OTHER assembly tasks for the same box+item. Null if the catalog item isn't in this box at all.</summary>
    private async Task<int?> GetAvailableQuantityAsync(
        Guid orderBoxId, Guid catalogItemId, Guid? excludeTaskId, CancellationToken ct)
    {
        var boxComponent = await db.OrderBoxComponents
            .FirstOrDefaultAsync(c => c.OrderBoxId == orderBoxId && c.CatalogItemId == catalogItemId, ct);
        if (boxComponent is null)
            return null;

        var allocatedElsewhere = await db.AssemblyTaskBoxComponents
            .Where(c => c.AssemblyTaskBox.OrderBoxId == orderBoxId
                     && c.CatalogItemId == catalogItemId
                     && (excludeTaskId == null || c.AssemblyTaskBox.AssemblyTaskId != excludeTaskId))
            .SumAsync(c => (int?)c.Quantity, ct) ?? 0;

        return boxComponent.Quantity - allocatedElsewhere;
    }

    private static void ValidateOrderTransition(Order order, OrderStatus target)
    {
        var valid = (order.Status, target) switch
        {
            (OrderStatus.Draft,     OrderStatus.Confirmed)  => true,
            (OrderStatus.Draft,     OrderStatus.Canceled)   => true,
            // an FBS draft belongs to the sync, so a working order never goes back to one
            (OrderStatus.Confirmed, OrderStatus.Draft)      => order.Type != OrderType.FBS,
            (OrderStatus.Confirmed, OrderStatus.Assembly)   => true,
            (OrderStatus.Confirmed, OrderStatus.Canceled)   => true,
            (OrderStatus.Assembly,  OrderStatus.Confirmed)  => true,
            (OrderStatus.Assembly,  OrderStatus.Assembled)  => true,
            (OrderStatus.Assembly,  OrderStatus.Canceled)   => true,
            (OrderStatus.Assembled, OrderStatus.Shipped)    => true,
            (OrderStatus.Shipped,   OrderStatus.Assembled)  => true,
            // No Fulfillments check needed here: Canceled is only reachable when none exist.
            (OrderStatus.Canceled,  OrderStatus.Draft)      => order.Type == OrderType.Direct,
            (OrderStatus.Canceled,  OrderStatus.Confirmed)  => order.Type is OrderType.FboSupply or OrderType.FBS,
            _                                               => false,
        };

        if (!valid)
            throw new ValidationException("targetStatus", ErrorCode.OrderInvalidStatusTransition,
                $"Cannot transition order from {order.Status} to {target}.");

        // Rollback Assembly → Confirmed only if no tasks are Done
        if (order.Status == OrderStatus.Assembly && target == OrderStatus.Confirmed)
        {
            var hasDoneTask = order.AssemblyTasks.Any(t => t.Status == AssemblyTaskStatus.Done);
            if (hasDoneTask)
                throw new ValidationException("targetStatus", ErrorCode.OrderInvalidStatusTransition,
                    "Cannot roll back to Confirmed: one or more assembly tasks are already completed.");
        }

        // Cancel only if no Fulfillments exist
        if (target == OrderStatus.Canceled)
        {
            var hasFulfillments = order.AssemblyTasks
                .SelectMany(t => t.Boxes)
                .SelectMany(b => b.Components)
                .SelectMany(c => c.Fulfillments)
                .Any();

            if (hasFulfillments)
                throw new ValidationException("targetStatus", ErrorCode.OrderHasFulfillments,
                    "Cannot cancel: remove all fulfillments before canceling.");
        }
    }
}
