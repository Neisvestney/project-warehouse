using System.Reflection;

namespace ProjectWarehouse.Server.Infrastructure;

public static class Permissions
{
    public static IReadOnlyList<string> All { get; } = typeof(Permissions)
        .GetNestedTypes()
        .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy))
        .Where(f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToList();

    public static class Users
    {
        public const string View                        = "users.view";
        public const string Create                      = "users.create";
        public const string EditProfile                 = "users.edit_profile";
        public const string Delete                      = "users.delete";
        public const string ManageRolesAndPermissions   = "users.manage_roles_and_permissions";
        public const string ManageAssignedWarehouses    = "users.manage_assigned_warehouses";
        public const string ResetPassword               = "users.reset_password";
    }

    public static class Roles
    {
        public const string View = "roles.view";
        public const string Edit = "roles.edit";
    }

    public static class Warehouses
    {
        public const string View         = "warehouses.view";
        public const string Edit         = "warehouses.edit";
        public const string ViewAssigned = "warehouses.view_assigned";
        public const string EditAssigned = "warehouses.edit_assigned";
    }

    public static class Catalog
    {
        public const string View = "catalog.view";
        public const string Edit = "catalog.edit";
    }

    /// <summary>
    /// Tag administration — the settings screen that renames and deletes tags of every kind. Creating a tag
    /// inline while editing a receipt or a catalog item stays with that module's own Edit permission: naming
    /// a tag on the fly is part of filling the form, while renaming one changes what everybody else sees.
    /// </summary>
    public static class Tags
    {
        public const string Manage = "tags.manage";
    }

    public static class ChangeLog
    {
        public const string View = "changelog.view";
    }

    /// <summary>
    /// Stock movement reports. Split from <see cref="Warehouses"/> because the breakdown by user makes
    /// this a supervisory readout, not just another view of inventory.
    /// </summary>
    public static class Statistics
    {
        public const string View         = "statistics.view";
        public const string ViewAssigned = "statistics.view_assigned";
    }

    public static class Transfers
    {
        public const string Execute         = "transfers.execute";
        public const string ExecuteAssigned = "transfers.execute_assigned";
    }

    public static class Writeoffs
    {
        public const string View         = "writeoffs.view";
        public const string Edit         = "writeoffs.edit";
        public const string ViewAssigned = "writeoffs.view_assigned";
        public const string EditAssigned = "writeoffs.edit_assigned";
    }

    public static class Stocktakes
    {
        public const string View         = "stocktakes.view";
        public const string Edit         = "stocktakes.edit";
        public const string ViewAssigned = "stocktakes.view_assigned";
        public const string EditAssigned = "stocktakes.edit_assigned";
    }

    public static class Receipts
    {
        public const string View            = "receipts.view";
        public const string Edit            = "receipts.edit";
        public const string ViewAssigned    = "receipts.view_assigned";
        public const string EditAssigned    = "receipts.edit_assigned";

        /// <summary>
        /// Allows processing (receiving + placement) for warehouses assigned to the user.
        /// Checked alongside warehouse assignment validation.
        /// </summary>
        public const string ProcessAssigned = "receipts.process_assigned";
    }

    public static class PrintPlanning
    {
        public const string View = "print_planning.view";
        public const string ViewAssigned = "print_planning.view_assigned";
        public const string Manage = "print_planning.manage";
        public const string ManageAssigned = "print_planning.manage_assigned";
        public const string ConfirmOutput = "print_planning.confirm_output";
        public const string ConfirmOutputAssigned = "print_planning.confirm_output_assigned";
    }

    public static class Orders
    {
        public const string View             = "orders.view";
        public const string Edit             = "orders.edit";
        public const string ViewAssigned     = "orders.view_assigned";
        public const string EditAssigned     = "orders.edit_assigned";

        /// <summary>Allows executing assembly tasks for warehouses assigned to the user.</summary>
        public const string AssembleAssigned = "orders.assemble_assigned";

        /// <summary>Allows taking a Confirmed order from an assigned warehouse without admin involvement.</summary>
        public const string SelfAssign       = "orders.self_assign";
    }

    /// <summary>
    /// Instance-wide technical readouts, not a business area. No Manage counterpart until something
    /// actually needs one — an unused permission is a checkbox in the roles matrix that grants nothing.
    /// </summary>
    public static class System
    {
        public const string View = "system.view";
    }

    /// <summary>
    /// No _assigned variants: a marketplace account belongs to the shop as a whole, not to a warehouse.
    /// Map and Sync are split from Edit so a merchandiser can work without touching API keys.
    /// Grant Map together with catalog.view and warehouses.view — the mapping pickers read both.
    /// </summary>
    public static class Integrations
    {
        public const string View = "integrations.view";
        public const string Edit = "integrations.edit";
        public const string Map  = "integrations.map";

        /// <summary>Allows triggering syncs. Split from Map so running imports does not imply re-mapping.</summary>
        public const string Sync = "integrations.sync";
    }

    /// <summary>
    /// Split from Integrations: an organization carries no API keys, and the marking codes that will hang off
    /// it are a separate area of responsibility.
    /// </summary>
    public static class Organizations
    {
        public const string View = "organizations.view";
        public const string Edit = "organizations.edit";
    }

    /// <summary>
    /// No _assigned variants: shops belong to the company, and scoping only the Direct channel by warehouse
    /// would produce channel shares that match no real cut. Settings are split from View because changing a
    /// boundary recolours the assortment for everyone who opens the section.
    /// </summary>
    public static class Analytics
    {
        public const string View     = "analytics.view";
        public const string Settings = "analytics.settings";
    }
}
