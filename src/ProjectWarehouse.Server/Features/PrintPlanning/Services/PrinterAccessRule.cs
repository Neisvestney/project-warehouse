using System.Security.Claims;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public sealed class PrinterAccessRule(ApplicationDbContext db, AccessScope scope)
    : WarehouseScopedRule<Printer>(
        db, scope, AppEntityType.Printer,
        viewAll: PrintPlanningAccess.ViewAll,
        viewAssigned: PrintPlanningAccess.ViewAssigned,
        editAll: PrintPlanningAccess.EditAll,
        editAssigned: PrintPlanningAccess.EditAssigned,
        warehouse: printer => printer.WarehouseId,
        ErrorCode.PrinterNotAssignedToWarehouse,
        "You are not assigned to the warehouse of this printer.")
{
    public async Task<IQueryable<Warehouse>> QueryWarehousesAsync(
        ClaimsPrincipal user, AccessLevel level, CancellationToken ct)
    {
        var (all, assigned) = PermissionsFor(level);
        if (AccessScope.HasAny(user, all))
            return Db.Warehouses;

        var ids = AccessScope.HasAny(user, assigned) ? await Scope.GetAssignedWarehouseIdsAsync(user, ct) : null;
        return ids is null ? Db.Warehouses.Where(_ => false) : Db.Warehouses.Where(warehouse => ids.Contains(warehouse.Id));
    }
}
