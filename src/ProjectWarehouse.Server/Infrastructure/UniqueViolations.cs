using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ProjectWarehouse.Server.Infrastructure;

/// <summary>
/// Recognises the unique violations the application reports as business outcomes. A violation counts only
/// when it names the expected index — anything else landing in the same save is a genuine failure and must
/// not be dressed up as a duplicate.
/// </summary>
public static class UniqueViolations
{
    private const string UnitInventoryNumberIndexName = "IX_InventoryItems_CatalogItemId_InventoryNumber";
    private const string TagNameIndexName = "IX_Tags_TagType_Name";
    private const string PresetNameIndexName = "IX_StockMovementReportPresets_Name";
    private const string OrganizationInnIndexName = "IX_Organizations_Inn";
    private const string UsernameIndexName = "UserNameIndex";

    /// <summary>The partial unique index behind "this inventory number is already taken for that catalog item".</summary>
    public static bool IsUnitInventoryNumber(Exception e) =>
        e is DbUpdateException { InnerException: PostgresException pg }
        && pg.SqlState == PostgresErrorCodes.UniqueViolation
        && pg.ConstraintName == UnitInventoryNumberIndexName;

    /// <summary>The unique index behind "a tag with this name already exists" (scoped per tag subtype).</summary>
    public static bool IsTagName(Exception e) =>
        e is DbUpdateException { InnerException: PostgresException pg }
        && pg.SqlState == PostgresErrorCodes.UniqueViolation
        && pg.ConstraintName == TagNameIndexName;

    /// <summary>The unique index behind "a movement report preset with this name already exists".</summary>
    public static bool IsStockMovementPresetName(Exception e) =>
        e is DbUpdateException { InnerException: PostgresException pg }
        && pg.SqlState == PostgresErrorCodes.UniqueViolation
        && pg.ConstraintName == PresetNameIndexName;

    /// <summary>The unique index behind "an organization with this INN already exists".</summary>
    public static bool IsOrganizationInn(Exception e) =>
        e is DbUpdateException { InnerException: PostgresException pg }
        && pg.SqlState == PostgresErrorCodes.UniqueViolation
        && pg.ConstraintName == OrganizationInnIndexName;

    public static bool IsUsername(Exception e) =>
        e is DbUpdateException { InnerException: PostgresException pg }
        && pg.SqlState == PostgresErrorCodes.UniqueViolation
        && pg.ConstraintName == UsernameIndexName;
}
