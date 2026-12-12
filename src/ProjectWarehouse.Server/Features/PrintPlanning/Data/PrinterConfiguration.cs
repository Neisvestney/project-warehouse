using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Data;

public sealed class PrinterConfiguration : IEntityTypeConfiguration<Printer>
{
    public void Configure(EntityTypeBuilder<Printer> builder)
    {
        builder.HasKey(printer => printer.Id);
        builder.Property(printer => printer.Name).HasMaxLength(Printer.NameMaxLength);
        builder.Property(printer => printer.Model).HasMaxLength(Printer.ModelMaxLength);
        builder.HasOne(printer => printer.Warehouse).WithMany()
            .HasForeignKey(printer => printer.WarehouseId).OnDelete(DeleteBehavior.Restrict);
    }
}
