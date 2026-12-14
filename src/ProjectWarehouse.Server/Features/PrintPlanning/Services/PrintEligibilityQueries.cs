using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal static class PrintEligibilityQueries
{
    public static IQueryable<PrintProductRecipe> EligiblePrintRecipes(this ApplicationDbContext db, Guid warehouseId)
    {
        var versions = db.CompatiblePrintVersions(warehouseId);
        return db.PrintProductRecipes.Where(recipe => !recipe.CatalogItem.IsArchived && recipe.Components.Any() &&
            recipe.Components.All(part => versions.Any(version => version.Outputs.Any(output => output.PartId == part.PartId))));
    }

    public static IQueryable<PrintPlateVersion> ActivePrintVersions(this IQueryable<PrintPlateVersion> versions) =>
        versions.Where(version => version.PublishedAt != null && version.RetiredAt == null && !version.Plate.IsDisabled);

    public static IQueryable<PrintPlateVersion> CompatiblePrintVersions(this ApplicationDbContext db, Guid warehouseId) =>
        db.PrintPlateVersions.ActivePrintVersions().Where(version =>
            version.DurationMinutes > 0 &&
            (version.AnyPrinter
                ? db.PrintPrinters.Any(printer => printer.WarehouseId == warehouseId && printer.IsActive)
                : version.CompatiblePrinters.Any(link => link.Printer.WarehouseId == warehouseId && link.Printer.IsActive)));
}
