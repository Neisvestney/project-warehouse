using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Data;

public sealed class PrintDemandConfiguration : IEntityTypeConfiguration<PrintDemand>
{
    public void Configure(EntityTypeBuilder<PrintDemand> builder)
    {
        builder.HasOne(demand => demand.Warehouse).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(demand => demand.CatalogItem).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(demand => new { demand.WarehouseId, demand.ClosedAt });
    }
}
