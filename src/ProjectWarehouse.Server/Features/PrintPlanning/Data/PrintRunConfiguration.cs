using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Data;

public sealed class PrintRunConfiguration : IEntityTypeConfiguration<PrintRun>
{
    public void Configure(EntityTypeBuilder<PrintRun> builder)
    {
        builder.HasOne(run => run.Warehouse).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(run => run.Printer).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(run => run.PlateVersion).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(run => run.GCodeFile).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.Property(run => run.GCodeMetadata).HasColumnType("jsonb");
        builder.Property(run => run.GCodeSha256).HasMaxLength(64);
        builder.HasMany(run => run.ActualOutputs).WithOne().HasForeignKey(output => output.RunId);
        builder.Property(run => run.RemoteFileName).HasMaxLength(73);
        builder.Property(run => run.RemoteStartError).HasColumnType("jsonb");
        builder.HasIndex(run => run.PrinterId, "IX_PrintRuns_OccupiedPrinter").IsUnique()
            .HasFilter("\"StartedAt\" IS NOT NULL AND \"BedReleasedAt\" IS NULL");
        builder.HasIndex(run => run.StartedAt, "IX_PrintRuns_ActiveRemote")
            .HasFilter("\"RemoteFileName\" IS NOT NULL AND \"StartedAt\" IS NOT NULL AND \"Outcome\" IS NULL");
        builder.HasIndex(run => new { run.WarehouseId, run.CreatedAt });
    }
}
