using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Data;

public sealed class WarehouseGatewayConfiguration : IEntityTypeConfiguration<WarehouseGateway>
{
    public void Configure(EntityTypeBuilder<WarehouseGateway> builder)
    {
        builder.Property(gateway => gateway.Name).HasMaxLength(WarehouseGateway.NameMaxLength);
        builder.Property(gateway => gateway.TokenHash).HasMaxLength(64).IsRequired();
        builder.HasIndex(gateway => gateway.TokenHash).IsUnique();
        builder.HasOne<Warehouse>().WithMany().HasForeignKey(gateway => gateway.WarehouseId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
