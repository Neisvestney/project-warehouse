using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Data;

public sealed class PrintOutputConfiguration :
    IEntityTypeConfiguration<PrintRunOutput>,
    IEntityTypeConfiguration<PrintPartStock>,
    IEntityTypeConfiguration<PrintAssemblyRelease>,
    IEntityTypeConfiguration<PrintAssemblyComponent>,
    IEntityTypeConfiguration<PrintDailyReceipt>
{
    public void Configure(EntityTypeBuilder<PrintRunOutput> builder)
    {
        builder.HasKey(output => new { output.RunId, output.PartId });
        builder.HasOne(output => output.Part).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("PrintRunOutputs", table => table.HasCheckConstraint(
            "CK_PrintRunOutputs_Counts", "\"GoodCount\" >= 0 AND \"RejectedCount\" >= 0"));
    }

    public void Configure(EntityTypeBuilder<PrintPartStock> builder)
    {
        builder.HasIndex(stock => new { stock.WarehouseId, stock.PartId }).IsUnique();
        builder.HasOne<Warehouse>().WithMany().HasForeignKey(stock => stock.WarehouseId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(stock => stock.Part).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("PrintPartStocks", table => table.HasCheckConstraint(
            "CK_PrintPartStocks_Quantity", "\"Quantity\" >= 0"));
    }

    public void Configure(EntityTypeBuilder<PrintAssemblyRelease> builder)
    {
        builder.HasIndex(release => new { release.WarehouseId, release.RequestId }).IsUnique();
        builder.HasIndex(release => new { release.WarehouseId, release.AssembledAt });
        builder.HasOne<Warehouse>().WithMany().HasForeignKey(release => release.WarehouseId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(release => release.CatalogItem).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(release => release.ReceiptItem).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(release => release.Components).WithOne().HasForeignKey(component => component.ReleaseId);
        builder.ToTable("PrintAssemblyReleases", table => table.HasCheckConstraint(
            "CK_PrintAssemblyReleases_Quantity", "\"Quantity\" > 0"));
    }

    public void Configure(EntityTypeBuilder<PrintAssemblyComponent> builder)
    {
        builder.HasKey(component => new { component.ReleaseId, component.PartId });
        builder.HasOne(component => component.Part).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("PrintAssemblyComponents", table => table.HasCheckConstraint(
            "CK_PrintAssemblyComponents_Quantity", "\"Quantity\" > 0"));
    }

    public void Configure(EntityTypeBuilder<PrintDailyReceipt> builder)
    {
        builder.HasKey(daily => new { daily.WarehouseId, daily.LocalDate });
        builder.HasIndex(daily => daily.ReceiptId).IsUnique();
        builder.HasOne<Warehouse>().WithMany().HasForeignKey(daily => daily.WarehouseId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Receipt>().WithMany().HasForeignKey(daily => daily.ReceiptId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
