using System.Security.Claims;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal static class PrintPlanningAccess
{
    internal static readonly string[] ViewAll =
        [Permissions.PrintPlanning.View, Permissions.PrintPlanning.Manage, Permissions.PrintPlanning.ConfirmOutput];

    internal static readonly string[] ViewAssigned =
        [Permissions.PrintPlanning.ViewAssigned, Permissions.PrintPlanning.ManageAssigned,
            Permissions.PrintPlanning.ConfirmOutputAssigned];

    internal static readonly string[] EditAll = [Permissions.PrintPlanning.Manage];
    internal static readonly string[] EditAssigned = [Permissions.PrintPlanning.ManageAssigned];
    internal static readonly string[] ConfirmAll = [Permissions.PrintPlanning.ConfirmOutput];
    internal static readonly string[] ConfirmAssigned = [Permissions.PrintPlanning.ConfirmOutputAssigned];
}

public sealed class PrintRunAccessRule(ApplicationDbContext db, AccessScope scope)
    : WarehouseScopedRule<PrintRun>(
        db, scope, AppEntityType.PrintRun, PrintPlanningAccess.ViewAll, PrintPlanningAccess.ViewAssigned,
        PrintPlanningAccess.EditAll, PrintPlanningAccess.EditAssigned, run => run.WarehouseId,
        ErrorCode.PrintRunNotAssignedToWarehouse, "You are not assigned to the warehouse of this print run.");

public sealed class PrintLibraryAccessRule<T>(ApplicationDbContext db, AccessScope scope, AppEntityType entityType)
    : EntityAccessRule<T>(entityType) where T : class
{
    public override async Task<AccessVerdict> PrecheckAsync(
        ClaimsPrincipal user, AccessLevel level, CancellationToken ct = default)
    {
        if (AccessScope.HasAny(user, level == AccessLevel.View ? PrintPlanningAccess.ViewAll : PrintPlanningAccess.EditAll))
            return AccessVerdict.Allow;

        if (level != AccessLevel.View || !AccessScope.HasAny(user, PrintPlanningAccess.ViewAssigned))
            return AccessVerdict.NoPermission;

        return (await scope.GetAssignedWarehouseIdsAsync(user, ct)) switch
        {
            null => AccessVerdict.TokenInvalid,
            { Count: > 0 } => AccessVerdict.Allow,
            _ => AccessVerdict.NoPermission,
        };
    }

    public override async Task<IQueryable<T>> QueryAsync(
        ClaimsPrincipal user, AccessLevel level, CancellationToken ct = default) =>
        (await PrecheckAsync(user, level, ct)).Allowed ? db.Set<T>() : db.Set<T>().Where(_ => false);

    public override Task<AccessVerdict> CheckAsync(
        ClaimsPrincipal user, AccessLevel level, T entity, CancellationToken ct = default) =>
        PrecheckAsync(user, level, ct);

    public override Task<AccessVerdict> CheckWarehouseAsync(
        ClaimsPrincipal user, AccessLevel level, Guid warehouseId, CancellationToken ct = default) =>
        PrecheckAsync(user, level, ct);
}
