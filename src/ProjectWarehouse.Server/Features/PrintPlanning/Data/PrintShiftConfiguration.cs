using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Data;

public sealed class PrintShiftConfiguration : IEntityTypeConfiguration<PrintShift>, IEntityTypeConfiguration<PrintShiftRevision>
{
    public void Configure(EntityTypeBuilder<PrintShift> builder)
    {
        builder.HasIndex(x => new { x.WarehouseId, x.Date }).IsUnique();
        builder.HasOne<Warehouse>().WithMany().HasForeignKey(x => x.WarehouseId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(x => x.InitialPlanJson).HasColumnType("jsonb");
        builder.Property(x => x.CurrentPlanJson).HasColumnType("jsonb");
        builder.Property(x => x.Revision).IsConcurrencyToken();
        builder.Property(x => x.PreliminaryAt).IsConcurrencyToken();
        builder.HasMany(x => x.Revisions).WithOne().HasForeignKey(x => x.ShiftId);
    }

    public void Configure(EntityTypeBuilder<PrintShiftRevision> builder)
    {
        builder.HasKey(x => new { x.ShiftId, x.Number });
        builder.Property(x => x.PlanJson).HasColumnType("jsonb");
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.Restrict);
    }
}
