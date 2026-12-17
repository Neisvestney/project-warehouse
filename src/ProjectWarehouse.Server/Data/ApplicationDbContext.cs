using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Infrastructure;

namespace ProjectWarehouse.Server.Data;

public class ApplicationDbContext : IdentityDbContext<
    ApplicationUser,
    ApplicationRole,
    Guid,
    IdentityUserClaim<Guid>,
    ApplicationUserRole,
    IdentityUserLogin<Guid>,
    IdentityRoleClaim<Guid>,
    IdentityUserToken<Guid>>
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<UserPermission> UserPermissions => Set<UserPermission>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<ChangeLogEntry> ChangeLogEntries => Set<ChangeLogEntry>();

    public DbSet<DataFile> DataFiles => Set<DataFile>();

    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<CatalogItem> CatalogItems => Set<CatalogItem>();
    public DbSet<CatalogItemTag> CatalogItemTags => Set<CatalogItemTag>();
    public DbSet<ReceiptTag> ReceiptTags => Set<ReceiptTag>();
    public DbSet<OrderTag> OrderTags => Set<OrderTag>();
    public DbSet<WriteoffTag> WriteoffTags => Set<WriteoffTag>();
    public DbSet<StocktakeTag> StocktakeTags => Set<StocktakeTag>();
    public DbSet<CatalogItemImage> CatalogItemImages => Set<CatalogItemImage>();
    public DbSet<CatalogItemVariationMember> CatalogItemVariationMembers => Set<CatalogItemVariationMember>();
    public DbSet<BundleComponent> BundleComponents => Set<BundleComponent>();

    public DbSet<InventoryItem> InventoryItems => Set<InventoryItem>();

    public DbSet<Warehouse> Warehouses => Set<Warehouse>();
    public DbSet<Printer> PrintPrinters => Set<Printer>();
    public DbSet<PrinterGCodeFile> PrinterGCodeFiles => Set<PrinterGCodeFile>();
    public DbSet<WarehouseGateway> WarehouseGateways => Set<WarehouseGateway>();
    public DbSet<PrintPart> PrintParts => Set<PrintPart>();
    public DbSet<PrintProductRecipe> PrintProductRecipes => Set<PrintProductRecipe>();
    public DbSet<PrintPlate> PrintPlates => Set<PrintPlate>();
    public DbSet<PrintPlateVersion> PrintPlateVersions => Set<PrintPlateVersion>();
    public DbSet<PrintRun> PrintRuns => Set<PrintRun>();
    public DbSet<PrintShift> PrintShifts => Set<PrintShift>();
    public DbSet<PrintShiftRevision> PrintShiftRevisions => Set<PrintShiftRevision>();
    public DbSet<PrintDemand> PrintDemands => Set<PrintDemand>();
    public DbSet<PrintPartStock> PrintPartStocks => Set<PrintPartStock>();
    public DbSet<PrintAssemblyRelease> PrintAssemblyReleases => Set<PrintAssemblyRelease>();
    public DbSet<PrintDailyReceipt> PrintDailyReceipts => Set<PrintDailyReceipt>();
    public DbSet<StoragePlace> StoragePlaces => Set<StoragePlace>();
    public DbSet<StoragePlaceNode> StoragePlacesNodes => Set<StoragePlaceNode>();
    public DbSet<StoragePlaceNodeItemsGroup> StoragePlacesNodesItemsGroups => Set<StoragePlaceNodeItemsGroup>();

    public DbSet<StockMovement> StockMovements => Set<StockMovement>();
    public DbSet<StockMovementReportPreset> StockMovementReportPresets => Set<StockMovementReportPreset>();
    public DbSet<CatalogItemStockWarning> CatalogItemStockWarnings => Set<CatalogItemStockWarning>();
    public DbSet<AnalyticsSettings> AnalyticsSettings => Set<AnalyticsSettings>();

    public DbSet<Receipt> Receipts => Set<Receipt>();
    public DbSet<ReceiptItem> ReceiptItems => Set<ReceiptItem>();
    public DbSet<ReceiptItemPlacement> ReceiptItemPlacements => Set<ReceiptItemPlacement>();
    public DbSet<ReceiptImage> ReceiptImages => Set<ReceiptImage>();

    public DbSet<Writeoff> Writeoffs => Set<Writeoff>();
    public DbSet<WriteoffItem> WriteoffItems => Set<WriteoffItem>();
    public DbSet<WriteoffImage> WriteoffImages => Set<WriteoffImage>();

    public DbSet<Stocktake> Stocktakes => Set<Stocktake>();
    public DbSet<StocktakeNode> StocktakeNodes => Set<StocktakeNode>();
    public DbSet<StocktakeItem> StocktakeItems => Set<StocktakeItem>();
    public DbSet<StocktakeImage> StocktakeImages => Set<StocktakeImage>();

    public DbSet<Organization> Organizations => Set<Organization>();

    public DbSet<MarketplaceAccount> MarketplaceAccounts => Set<MarketplaceAccount>();
    public DbSet<MarketplaceWarehouse> MarketplaceWarehouses => Set<MarketplaceWarehouse>();
    public DbSet<MarketplaceCard> MarketplaceCards => Set<MarketplaceCard>();
    public DbSet<MarketplaceSyncRun> MarketplaceSyncRuns => Set<MarketplaceSyncRun>();
    public DbSet<MarketplaceOrder> MarketplaceOrders => Set<MarketplaceOrder>();
    public DbSet<MarketplaceSupply> MarketplaceSupplies => Set<MarketplaceSupply>();
    public DbSet<MarketplaceParcel> MarketplaceParcels => Set<MarketplaceParcel>();
    public DbSet<MarketplaceParcelItem> MarketplaceParcelItems => Set<MarketplaceParcelItem>();
    public DbSet<MarketplaceReturn> MarketplaceReturns => Set<MarketplaceReturn>();
    public DbSet<MarketplaceAccrual> MarketplaceAccruals => Set<MarketplaceAccrual>();
    public DbSet<MarketplaceAutoMapRule> MarketplaceAutoMapRules => Set<MarketplaceAutoMapRule>();

    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderMarketplaceItem> OrderMarketplaceItems => Set<OrderMarketplaceItem>();
    public DbSet<OrderBox> OrderBoxes => Set<OrderBox>();
    public DbSet<OrderBoxComponent> OrderBoxComponents => Set<OrderBoxComponent>();
    public DbSet<AssemblyTask> AssemblyTasks => Set<AssemblyTask>();
    public DbSet<AssemblyTaskBox> AssemblyTaskBoxes => Set<AssemblyTaskBox>();
    public DbSet<AssemblyTaskBoxComponent> AssemblyTaskBoxComponents => Set<AssemblyTaskBoxComponent>();
    public DbSet<AssemblyFulfillment> AssemblyFulfillments => Set<AssemblyFulfillment>();
    public DbSet<AssemblyFulfillmentBundleComponent> AssemblyFulfillmentBundleComponents =>
        Set<AssemblyFulfillmentBundleComponent>();
    public DbSet<OrderImage> OrderImages => Set<OrderImage>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfiguration(new PrinterConfiguration());
        builder.ApplyConfiguration(new WarehouseGatewayConfiguration());
        var printLibrary = new PrintLibraryConfiguration();
        builder.ApplyConfiguration<PrintPart>(printLibrary);
        builder.ApplyConfiguration<PrintProductRecipe>(printLibrary);
        builder.ApplyConfiguration<PrintProductComponent>(printLibrary);
        builder.ApplyConfiguration<PrintPlate>(printLibrary);
        builder.ApplyConfiguration<PrintPlateVersion>(printLibrary);
        builder.ApplyConfiguration<PrintPlateOutput>(printLibrary);
        builder.ApplyConfiguration<PrintPlatePrinter>(printLibrary);
        builder.ApplyConfiguration(new PrintRunConfiguration());
        builder.Entity<PrinterGCodeFile>(file =>
        {
            file.HasKey(entry => new { entry.PrinterId, entry.PrinterSerialNumber, entry.Sha256 });
            file.Property(entry => entry.PrinterSerialNumber).HasMaxLength(128);
            file.Property(entry => entry.Sha256).HasMaxLength(64);
            file.HasOne<Printer>().WithMany().HasForeignKey(entry => entry.PrinterId);
        });
        var shifts = new PrintShiftConfiguration();
        builder.ApplyConfiguration<PrintShift>(shifts);
        builder.ApplyConfiguration<PrintShiftRevision>(shifts);
        builder.ApplyConfiguration(new PrintDemandConfiguration());
        var printOutput = new PrintOutputConfiguration();
        builder.ApplyConfiguration<PrintRunOutput>(printOutput);
        builder.ApplyConfiguration<PrintPartStock>(printOutput);
        builder.ApplyConfiguration<PrintAssemblyRelease>(printOutput);
        builder.ApplyConfiguration<PrintAssemblyComponent>(printOutput);
        builder.ApplyConfiguration<PrintDailyReceipt>(printOutput);

        builder.HasPostgresExtension("pg_trgm");

        var textMapping = new StringTypeMapping("text", DbType.String);
        builder.HasDbFunction(SearchExtensions.NormalizeMethod)
            .HasTranslation(args => new SqlFunctionExpression(
                "translate",
                [
                    args[0],
                    new SqlConstantExpression(SearchExtensions.HomoglyphsFrom, typeof(string), textMapping),
                    new SqlConstantExpression(SearchExtensions.HomoglyphsTo, typeof(string), textMapping),
                ],
                nullable: true,
                argumentsPropagateNullability: [true, false, false],
                typeof(string),
                textMapping));

        builder.Entity<ApplicationUser>(e =>
        {
            e.HasMany(x => x.AssignedWarehouses).WithMany(x => x.AssignedUsers);

            e.HasOne(x => x.AvatarFile)
                .WithMany()
                .HasForeignKey(x => x.AvatarFileId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ApplicationUserRole>(e =>
        {
            e.HasOne(x => x.User).WithMany(x => x.UserRoles).HasForeignKey(x => x.UserId);
            e.HasOne(x => x.Role).WithMany(x => x.UserRoles).HasForeignKey(x => x.RoleId);
        });

        builder.Entity<RolePermission>(e =>
        {
            e.HasKey(x => new { x.RoleId, x.Permission });
            e.HasOne(x => x.Role).WithMany(x => x.RolePermissions).HasForeignKey(x => x.RoleId);
        });

        builder.Entity<UserPermission>(e =>
        {
            e.HasKey(x => new { x.UserId, x.Permission });
            e.HasOne(x => x.User).WithMany(x => x.UserPermissions).HasForeignKey(x => x.UserId);
        });

        builder.Entity<RefreshToken>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne(x => x.User).WithMany(x => x.RefreshTokens).HasForeignKey(x => x.UserId);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.ExpiresAt);
            e.Ignore(x => x.IsRevoked);
            e.Ignore(x => x.IsExpired);
            e.Ignore(x => x.IsActive);
        });

        builder.Entity<ChangeLogEntry>(e =>
        {
            e.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<Tag>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100);
            e.HasDiscriminator<string>("TagType")
                .HasValue<CatalogItemTag>("CatalogItem")
                .HasValue<ReceiptTag>("Receipt")
                .HasValue<OrderTag>("Order")
                .HasValue<WriteoffTag>("Writeoff")
                .HasValue<StocktakeTag>("Stocktake");

            // Scoped by TagType: every subtype is a separate name pool.
            e.HasIndex("TagType", nameof(Tag.Name)).IsUnique();
        });

        builder.Entity<CatalogItem>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasMany(x => x.GroupChildren)
                .WithOne(x => x.Group)
                .HasForeignKey(x => x.GroupId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasMany(x => x.Tags)
                .WithMany(x => x.Items)
                .UsingEntity("CatalogItemTagLinks");

            // Restrict, never Cascade: deleting a file must not delete the item that uses it
            e.HasOne(x => x.MainImageFile)
                .WithMany()
                .HasForeignKey(x => x.MainImageFileId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CatalogItemImage>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.CatalogItem)
                .WithMany(x => x.Images)
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.DataFile)
                .WithMany()
                .HasForeignKey(x => x.DataFileId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.CatalogItemId, x.Order });
        });

        builder.Entity<CatalogItemVariationMember>(e =>
        {
            e.HasKey(x => new { x.ItemId, x.VariationId });

            e.HasOne(x => x.Item)
                .WithMany(x => x.VariationMemberships)
                .HasForeignKey(x => x.ItemId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.Variation)
                .WithMany(x => x.VariationMembers)
                .HasForeignKey(x => x.VariationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<BundleComponent>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.Bundle)
                .WithMany(x => x.BundleComponents)
                .HasForeignKey(x => x.BundleId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.Component)
                .WithMany()
                .HasForeignKey(x => x.ComponentId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.BundleId, x.Order });
        });

        builder.Entity<ItemsGroup>(e => { e.HasKey(x => x.Id); });

        builder.Entity<StoragePlaceNodeItemsGroup>(e =>
        {
            // One group per (node, item): the unique index is what makes a racing insert fail loudly
            // instead of producing a second row that splits the same stock in two.
            e.HasIndex(x => new { x.StoragePlaceNodeId, x.CatalogItemId }).IsUnique();

            // Maps to the PostgreSQL xmin system column, so Count updates are checked optimistically.
            e.Property<uint>("Version").IsRowVersion();

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.StoragePlaceNode)
                .WithMany(x => x.ItemsGroups)
                .HasForeignKey(x => x.StoragePlaceNodeId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CatalogItemStockWarning>(e =>
        {
            e.HasKey(x => new { x.CatalogItemId, x.WarehouseId });

            // A report setting, not history: when either side goes, the override has nothing left to mean.
            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.Warehouse)
                .WithMany()
                .HasForeignKey(x => x.WarehouseId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<StockMovement>(e =>
        {
            e.HasKey(x => x.Id);

            e.Property(x => x.Action).HasMaxLength(64);
            e.Property(x => x.UnitInventoryNumber).HasMaxLength(128);

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Restrict);

            // Location and author are audit references — deleting a warehouse must not erase its history
            e.HasOne(x => x.StoragePlaceNode)
                .WithMany()
                .HasForeignKey(x => x.StoragePlaceNodeId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.StoragePlace)
                .WithMany()
                .HasForeignKey(x => x.StoragePlaceId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.Warehouse)
                .WithMany()
                .HasForeignKey(x => x.WarehouseId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.UnitInventoryItem)
                .WithMany()
                .HasForeignKey(x => x.UnitInventoryItemId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.Receipt)
                .WithMany()
                .HasForeignKey(x => x.ReceiptId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.Order)
                .WithMany()
                .HasForeignKey(x => x.OrderId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.Writeoff)
                .WithMany()
                .HasForeignKey(x => x.WriteoffId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.Stocktake)
                .WithMany()
                .HasForeignKey(x => x.StocktakeId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<StockMovementReportPreset>(e =>
        {
            e.HasKey(x => x.Id);

            e.Property(x => x.Name).HasMaxLength(100);
            e.HasIndex(x => x.Name).IsUnique();

            // Partial unique index: at most one default, enforced by the database rather than by a
            // read-then-write that two concurrent saves would both pass.
            e.HasIndex(x => x.IsDefault).IsUnique().HasFilter("\"IsDefault\"");

            // Presets are shared, so two people editing at once is the normal case, not the edge one.
            // Maps to the PostgreSQL xmin system column — no extra column in the table.
            e.Property<uint>("Version").IsRowVersion();

            // A collection of a complex type is also a candidate for EF's owned-collection discovery,
            // and [Column] alone does not settle that.
            e.Property(x => x.Metrics).HasColumnType("jsonb");

            e.HasOne(x => x.UpdatedBy)
                .WithMany()
                .HasForeignKey(x => x.UpdatedById)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<AnalyticsSettings>(e =>
        {
            e.HasKey(x => x.Id);

            e.Property(x => x.AbcBoundaryA).HasPrecision(5, 1);
            e.Property(x => x.AbcBoundaryB).HasPrecision(5, 1);
            e.Property(x => x.XyzBoundaryX).HasPrecision(5, 1);
            e.Property(x => x.XyzBoundaryY).HasPrecision(5, 1);

            // Shared by everyone, so a save must not silently overwrite one made since the form was opened.
            e.Property<uint>("Version").IsRowVersion();

            e.HasOne(x => x.UpdatedBy)
                .WithMany()
                .HasForeignKey(x => x.UpdatedById)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            // Seeded so every write is an update guarded by xmin; two first saves cannot race on an insert.
            e.HasData(new AnalyticsSettings { Id = Domain.AnalyticsSettings.SingletonId });
        });

        builder.Entity<InventoryItem>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasDiscriminator<string>("Type")
                .HasValue<UnitInventoryItem>("Unit");

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.StoragePlaceNode)
                .WithMany(x => x.InventoryItems)
                .HasForeignKey(x => x.StoragePlaceNodeId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Partial unique index: inventory number must be unique per catalog item among Unit items only.
        builder.Entity<UnitInventoryItem>(e =>
        {
            e.HasIndex(x => new { x.CatalogItemId, x.InventoryNumber })
                .IsUnique()
                .HasFilter("\"Type\" = 'Unit'");
        });

        builder.Entity<Warehouse>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.WorkSchedule)
                .HasConversion(
                    schedule => System.Text.Json.JsonSerializer.Serialize(schedule, (System.Text.Json.JsonSerializerOptions?)null),
                    json => System.Text.Json.JsonSerializer.Deserialize<WarehouseWorkSchedule>(json, (System.Text.Json.JsonSerializerOptions?)null))
                .HasColumnType("jsonb");
            e.Property(x => x.PrintSettings)
                .HasConversion(
                    settings => System.Text.Json.JsonSerializer.Serialize(settings, (System.Text.Json.JsonSerializerOptions?)null),
                    json => System.Text.Json.JsonSerializer.Deserialize<WarehousePrintSettings>(json, (System.Text.Json.JsonSerializerOptions?)null))
                .HasColumnType("jsonb");
            e.Property(x => x.PrintMix)
                .HasConversion(
                    mix => System.Text.Json.JsonSerializer.Serialize(mix, (System.Text.Json.JsonSerializerOptions?)null),
                    json => System.Text.Json.JsonSerializer.Deserialize<WarehousePrintMixItem[]>(json, (System.Text.Json.JsonSerializerOptions?)null))
                .HasColumnType("jsonb")
                .Metadata.SetValueComparer(new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<WarehousePrintMixItem[]?>(
                    (left, right) => left == right || left != null && right != null && left.SequenceEqual(right),
                    mix => mix == null ? 0 : mix.Aggregate(0, (hash, row) => HashCode.Combine(hash, row)),
                    mix => mix == null ? null : mix.ToArray()));
            e.HasMany(x => x.StoragePlaces).WithOne(x => x.Warehouse).HasForeignKey(x => x.WarehouseId);
            e.OwnsMany(x => x.LayoutObjects, lo => { lo.ToJson(); });
            e.HasOne(x => x.DefaultStoragePlaceNode)
                .WithMany()
                .HasForeignKey(x => x.DefaultStoragePlaceNodeId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<StoragePlace>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasMany(x => x.StoragePlaceNodes).WithOne(x => x.RootStoragePlace)
                .HasForeignKey(x => x.RootStoragePlaceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<StoragePlaceNode>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne(x => x.ParentNode).WithMany(x => x.ChildrenNodes).HasForeignKey(x => x.ParentNodeId);
        });

        builder.Entity<Receipt>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Number).ValueGeneratedOnAdd();
            e.HasIndex(x => x.Number).IsUnique();

            e.HasOne(x => x.Warehouse)
                .WithMany()
                .HasForeignKey(x => x.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.CreatedBy)
                .WithMany()
                .HasForeignKey(x => x.CreatedById)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasMany(x => x.Tags)
                .WithMany(x => x.Receipts)
                .UsingEntity("ReceiptTagLinks");
        });

        builder.Entity<ReceiptImage>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.Receipt)
                .WithMany(x => x.Images)
                .HasForeignKey(x => x.ReceiptId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.DataFile)
                .WithMany()
                .HasForeignKey(x => x.DataFileId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.ReceiptId, x.Order });
        });

        builder.Entity<ReceiptItem>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ReceiptId, x.CatalogItemId }).IsUnique().HasFilter("\"IsProductionOutput\"");

            e.HasOne(x => x.Receipt)
                .WithMany(x => x.Items)
                .HasForeignKey(x => x.ReceiptId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.ReceiptId, x.Order });
        });

        builder.Entity<ReceiptItemPlacement>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.ReceiptItem)
                .WithMany(x => x.Placements)
                .HasForeignKey(x => x.ReceiptItemId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.StoragePlaceNode)
                .WithMany()
                .HasForeignKey(x => x.StoragePlaceNodeId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.UnitInventoryItem)
                .WithMany()
                .HasForeignKey(x => x.UnitInventoryItemId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<Writeoff>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Number).ValueGeneratedOnAdd();
            e.HasIndex(x => x.Number).IsUnique();

            e.HasOne(x => x.Warehouse)
                .WithMany()
                .HasForeignKey(x => x.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.CreatedBy)
                .WithMany()
                .HasForeignKey(x => x.CreatedById)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasMany(x => x.Tags)
                .WithMany(x => x.Writeoffs)
                .UsingEntity("WriteoffTagLinks");
        });

        builder.Entity<WriteoffImage>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.Writeoff)
                .WithMany(x => x.Images)
                .HasForeignKey(x => x.WriteoffId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.DataFile)
                .WithMany()
                .HasForeignKey(x => x.DataFileId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.WriteoffId, x.Order });
        });

        builder.Entity<WriteoffItem>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.Writeoff)
                .WithMany(x => x.Items)
                .HasForeignKey(x => x.WriteoffId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.SourceNode)
                .WithMany()
                .HasForeignKey(x => x.SourceNodeId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.UnitInventoryItem)
                .WithMany()
                .HasForeignKey(x => x.UnitInventoryItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(x => new { x.WriteoffId, x.Order });
        });

        builder.Entity<Stocktake>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Number).ValueGeneratedOnAdd();
            e.HasIndex(x => x.Number).IsUnique();

            e.HasOne(x => x.Warehouse)
                .WithMany()
                .HasForeignKey(x => x.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.CreatedBy)
                .WithMany()
                .HasForeignKey(x => x.CreatedById)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasMany(x => x.Tags)
                .WithMany(x => x.Stocktakes)
                .UsingEntity("StocktakeTagLinks");
        });

        builder.Entity<StocktakeImage>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.Stocktake)
                .WithMany(x => x.Images)
                .HasForeignKey(x => x.StocktakeId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.DataFile)
                .WithMany()
                .HasForeignKey(x => x.DataFileId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.StocktakeId, x.Order });
        });

        builder.Entity<StocktakeNode>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.StocktakeId, x.StoragePlaceNodeId }).IsUnique();

            e.HasOne(x => x.Stocktake)
                .WithMany(x => x.Nodes)
                .HasForeignKey(x => x.StocktakeId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.StoragePlaceNode)
                .WithMany()
                .HasForeignKey(x => x.StoragePlaceNodeId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<StocktakeItem>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.InventoryNumber).HasMaxLength(128);

            // Every cell save looks a serial up across all counts; without this it seq-scans the whole history
            e.HasIndex(x => x.InventoryNumber);

            e.HasOne(x => x.StocktakeNode)
                .WithMany(x => x.Items)
                .HasForeignKey(x => x.StocktakeNodeId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.UnitInventoryItem)
                .WithMany()
                .HasForeignKey(x => x.UnitInventoryItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<Order>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Number).ValueGeneratedOnAdd();
            e.HasIndex(x => x.Number).IsUnique();

            // optional at the schema level for external orders only; OrderService requires it for the rest
            e.HasOne(x => x.Warehouse)
                .WithMany()
                .HasForeignKey(x => x.WarehouseId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.CreatedBy)
                .WithMany()
                .HasForeignKey(x => x.CreatedById)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasMany(x => x.Tags)
                .WithMany(x => x.Orders)
                .UsingEntity("OrderTagLinks");
        });

        builder.Entity<OrderImage>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.OwnerOrder)
                .WithMany(x => x.Images)
                .HasForeignKey(x => x.OrderId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.DataFile)
                .WithMany()
                .HasForeignKey(x => x.DataFileId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.OrderId, x.Order });
        });

        builder.Entity<OrderMarketplaceItem>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.Order)
                .WithMany(x => x.MarketplaceItems)
                .HasForeignKey(x => x.OrderId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.MarketplaceCard)
                .WithMany()
                .HasForeignKey(x => x.MarketplaceCardId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            // SetNull, not Restrict: the snapshot is a reporting reference, and a deleted catalog item
            // must not block the order row from surviving with its money intact
            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.Property(x => x.CustomerPrice).HasPrecision(18, 2);
            e.Property(x => x.Price).HasPrecision(18, 2);
            e.Property(x => x.OldPrice).HasPrecision(18, 2);
            e.Property(x => x.DiscountValue).HasPrecision(18, 2);
            e.Property(x => x.Payout).HasPrecision(18, 2);
            e.Property(x => x.CommissionAmount).HasPrecision(18, 2);
        });

        builder.Entity<OrderBox>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.Order)
                .WithMany(x => x.Boxes)
                .HasForeignKey(x => x.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<OrderBoxComponent>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.OrderBox)
                .WithMany(x => x.Components)
                .HasForeignKey(x => x.OrderBoxId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AssemblyTask>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.Order)
                .WithMany(x => x.AssemblyTasks)
                .HasForeignKey(x => x.OrderId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.AssignedTo)
                .WithMany()
                .HasForeignKey(x => x.AssignedToId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<AssemblyTaskBox>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.AssemblyTask)
                .WithMany(x => x.Boxes)
                .HasForeignKey(x => x.AssemblyTaskId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.OrderBox)
                .WithMany()
                .HasForeignKey(x => x.OrderBoxId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AssemblyTaskBoxComponent>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.AssemblyTaskBox)
                .WithMany(x => x.Components)
                .HasForeignKey(x => x.AssemblyTaskBoxId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AssemblyFulfillment>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.TaskBoxComponent)
                .WithMany(x => x.Fulfillments)
                .HasForeignKey(x => x.TaskBoxComponentId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.SourceNode)
                .WithMany()
                .HasForeignKey(x => x.SourceNodeId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.UnitInventoryItem)
                .WithMany()
                .HasForeignKey(x => x.UnitInventoryItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.ResolvedCatalogItem)
                .WithMany()
                .HasForeignKey(x => x.ResolvedCatalogItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.CreatedBy)
                .WithMany()
                .HasForeignKey(x => x.CreatedById)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<AssemblyFulfillmentBundleComponent>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.Fulfillment)
                .WithMany(x => x.BundleComponents)
                .HasForeignKey(x => x.FulfillmentId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.SourceNode)
                .WithMany()
                .HasForeignKey(x => x.SourceNodeId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.UnitInventoryItem)
                .WithMany()
                .HasForeignKey(x => x.UnitInventoryItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<Organization>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.CreatedBy)
                .WithMany()
                .HasForeignKey(x => x.CreatedById)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(x => x.Inn).IsUnique();
        });

        builder.Entity<MarketplaceAccount>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.CreatedBy)
                .WithMany()
                .HasForeignKey(x => x.CreatedById)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            // Restrict: deleting an organization with linked accounts is refused up front with a 409
            e.HasOne(x => x.Organization)
                .WithMany(x => x.Accounts)
                .HasForeignKey(x => x.OrganizationId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            e.Property(x => x.ShortName).HasMaxLength(32);

            e.HasIndex(x => new { x.Type, x.ExternalCampaignId }).IsUnique()
                .HasFilter("\"ExternalCampaignId\" IS NOT NULL");

            e.HasIndex(x => x.Type);
        });

        builder.Entity<MarketplaceWarehouse>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.MarketplaceAccount)
                .WithMany(x => x.Warehouses)
                .HasForeignKey(x => x.MarketplaceAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            // Restrict, not SetNull: deleting a mapped WMS warehouse must be blocked, not silently unmapped
            e.HasOne(x => x.Warehouse)
                .WithMany(x => x.MarketplaceWarehouses)
                .HasForeignKey(x => x.WarehouseId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.MarketplaceAccountId, x.ExternalId }).IsUnique();
            e.HasIndex(x => x.WarehouseId);
        });

        builder.Entity<MarketplaceCard>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.MarketplaceAccount)
                .WithMany(x => x.Cards)
                .HasForeignKey(x => x.MarketplaceAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.CatalogItem)
                .WithMany(x => x.MarketplaceCards)
                .HasForeignKey(x => x.CatalogItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            e.Property(x => x.Price).HasPrecision(18, 2);

            e.HasIndex(x => new { x.MarketplaceAccountId, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.MarketplaceAccountId, x.OfferId });
            // postings carry sku, never product_id, so order sync resolves cards through this index
            e.HasIndex(x => new { x.MarketplaceAccountId, x.Sku });
            e.HasIndex(x => x.CatalogItemId);
        });

        builder.Entity<MarketplaceAutoMapRule>(e =>
        {
            e.HasKey(x => x.Id);

            // Restrict: a rule pointing at a deleted item would silently stop mapping anything.
            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.IsEnabled, x.Priority }).IsDescending(false, true);
            e.HasIndex(x => x.CatalogItemId);
        });

        builder.Entity<MarketplaceSyncRun>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.MarketplaceAccount)
                .WithMany(x => x.SyncRuns)
                .HasForeignKey(x => x.MarketplaceAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.TriggeredBy)
                .WithMany()
                .HasForeignKey(x => x.TriggeredById)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(x => new { x.MarketplaceAccountId, x.QueuedAt })
                .IsDescending(false, true);

            // Explicit, unlike the single AppFieldError above: a collection of a complex type is also a
            // candidate for EF's owned-collection discovery, and [Column] alone does not settle that.
            e.Property(x => x.SkippedOrders).HasColumnType("jsonb");
        });

        builder.Entity<MarketplaceOrder>(e =>
        {
            // Shared primary key with Order: strictly 1:1, never addressed on its own
            e.HasKey(x => x.OrderId);
            e.Property(x => x.OrderId).ValueGeneratedNever();

            e.HasOne(x => x.Order)
                .WithOne(x => x.MarketplaceOrder)
                .HasForeignKey<MarketplaceOrder>(x => x.OrderId)
                .OnDelete(DeleteBehavior.Cascade);

            // Restrict: cascading here would delete orders along with their assembly history and
            // stock movements. The controller turns the conflict into 409 marketplaceAccountHasOrders.
            e.HasOne(x => x.MarketplaceAccount)
                .WithMany(x => x.Orders)
                .HasForeignKey(x => x.MarketplaceAccountId)
                .OnDelete(DeleteBehavior.Restrict);

            // SetNull: an empty supply deleted on the marketplace takes no posting with it
            e.HasOne(x => x.Supply)
                .WithMany(x => x.Orders)
                .HasForeignKey(x => x.SupplyId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(x => new { x.MarketplaceAccountId, x.PostingNumber }).IsUnique();
            e.HasIndex(x => new { x.MarketplaceAccountId, x.Status });
            e.HasIndex(x => new { x.MarketplaceAccountId, x.WarehouseExternalId });
            e.HasIndex(x => new { x.MarketplaceAccountId, x.Rid });
            e.HasIndex(x => new { x.MarketplaceAccountId, x.LabelBarcode });
            e.HasIndex(x => x.SupplyId);
        });

        builder.Entity<MarketplaceSupply>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.MarketplaceAccount)
                .WithMany(x => x.Supplies)
                .HasForeignKey(x => x.MarketplaceAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.MarketplaceAccountId, x.ExternalId }).IsUnique();
            // the supply picker lists the newest first
            e.HasIndex(x => x.CreatedAt).IsDescending();
        });

        builder.Entity<MarketplaceParcel>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.MarketplaceOrder)
                .WithMany(x => x.Parcels)
                .HasForeignKey(x => x.MarketplaceOrderId)
                .OnDelete(DeleteBehavior.Cascade);

            // SetNull: the packer may delete the box, the marketplace's place does not go with it
            e.HasOne(x => x.OrderBox)
                .WithMany()
                .HasForeignKey(x => x.OrderBoxId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.LabelFile)
                .WithMany()
                .HasForeignKey(x => x.LabelFileId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.MarketplaceOrderId, x.Index }).IsUnique();
            // the label cache GC sweeps by fetch time
            e.HasIndex(x => x.LabelFetchedAt);
        });

        builder.Entity<MarketplaceParcelItem>(e =>
        {
            e.HasKey(x => new { x.MarketplaceParcelId, x.OrderMarketplaceItemId });

            e.HasOne(x => x.MarketplaceParcel)
                .WithMany(x => x.Items)
                .HasForeignKey(x => x.MarketplaceParcelId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.OrderMarketplaceItem)
                .WithMany()
                .HasForeignKey(x => x.OrderMarketplaceItemId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MarketplaceReturn>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.MarketplaceAccount)
                .WithMany()
                .HasForeignKey(x => x.MarketplaceAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            // SetNull throughout: the return keeps its PostingNumber and marketplace data without the links
            e.HasOne(x => x.Order)
                .WithMany(x => x.MarketplaceReturns)
                .HasForeignKey(x => x.OrderId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.OrderMarketplaceItem)
                .WithMany(x => x.MarketplaceReturns)
                .HasForeignKey(x => x.OrderMarketplaceItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.Property(x => x.Price).HasPrecision(18, 2);

            e.HasIndex(x => new { x.MarketplaceAccountId, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.MarketplaceAccountId, x.PostingNumber });
            // accruals of a return shipped back to the seller find their posting by it
            e.HasIndex(x => new { x.MarketplaceAccountId, x.SourceExternalId });
        });

        builder.Entity<MarketplaceAccrual>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.MarketplaceAccount)
                .WithMany()
                .HasForeignKey(x => x.MarketplaceAccountId)
                .OnDelete(DeleteBehavior.Cascade);

            // SetNull throughout, as for returns: the row keeps its UnitNumber and amount without the links
            e.HasOne(x => x.Order)
                .WithMany(x => x.MarketplaceAccruals)
                .HasForeignKey(x => x.OrderId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.OrderMarketplaceItem)
                .WithMany(x => x.MarketplaceAccruals)
                .HasForeignKey(x => x.OrderMarketplaceItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.CatalogItem)
                .WithMany()
                .HasForeignKey(x => x.CatalogItemId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);

            e.Property(x => x.Amount).HasPrecision(18, 2);

            e.Property(x => x.PlatformDiscountAmount).HasPrecision(18, 2);

            e.HasIndex(x => new { x.MarketplaceAccountId, x.ExternalId, x.LineNo }).IsUnique();
            e.HasIndex(x => new { x.MarketplaceAccountId, x.Date });
            e.HasIndex(x => new { x.MarketplaceAccountId, x.UnitNumber });
            e.HasIndex(x => new { x.MarketplaceAccountId, x.ExemplarId });
        });

        builder.Entity<DataFile>(e =>
        {
            e.HasKey(x => x.Id);

            e.Property(x => x.StorageKey).HasMaxLength(256);
            e.Property(x => x.OriginalFileName).HasMaxLength(256);
            e.Property(x => x.ContentType).HasMaxLength(128);

            e.HasIndex(x => x.StorageKey).IsUnique();
            e.HasIndex(x => x.CreatedAt);

            e.HasOne(x => x.CreatedBy)
                .WithMany()
                .HasForeignKey(x => x.CreatedById)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // Npgsql requires DateTime values with Kind=Utc for "timestamp with time zone" columns.
        // Values coming from JSON model binding are deserialized with Kind=Unspecified, which
        // otherwise throws at save time. Treat unspecified/local kinds as UTC transparently.
        var utcConverter = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
            v => v.Kind == DateTimeKind.Utc ? v : DateTime.SpecifyKind(v, DateTimeKind.Utc),
            v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        foreach (var entityType in builder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTime) || property.ClrType == typeof(DateTime?))
                    property.SetValueConverter(utcConverter);
            }
        }
    }
}
