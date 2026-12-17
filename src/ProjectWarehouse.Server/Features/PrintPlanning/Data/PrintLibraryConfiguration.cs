using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Data;

public sealed class PrintLibraryConfiguration :
    IEntityTypeConfiguration<PrintPart>,
    IEntityTypeConfiguration<PrintProductRecipe>,
    IEntityTypeConfiguration<PrintProductComponent>,
    IEntityTypeConfiguration<PrintPlate>,
    IEntityTypeConfiguration<PrintPlateVersion>,
    IEntityTypeConfiguration<PrintPlateOutput>,
    IEntityTypeConfiguration<PrintPlatePrinter>
{
    public void Configure(EntityTypeBuilder<PrintPart> builder)
    {
        builder.Property(part => part.Name).HasMaxLength(PrintPart.NameMaxLength);
    }

    public void Configure(EntityTypeBuilder<PrintProductRecipe> builder)
    {
        builder.HasOne(recipe => recipe.CatalogItem).WithOne()
            .HasForeignKey<PrintProductRecipe>(recipe => recipe.Id).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(recipe => recipe.Components).WithOne()
            .HasForeignKey(component => component.RecipeId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<PrintProductComponent> builder)
    {
        builder.ToTable("PrintProductComponents", table =>
            table.HasCheckConstraint("CK_PrintProductComponents_Quantity", "\"Quantity\" > 0"));
        builder.HasKey(component => new { component.RecipeId, component.PartId });
        builder.HasOne(component => component.Part).WithMany().OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<PrintPlate> builder)
    {
        builder.Property(plate => plate.Name).HasMaxLength(PrintPlate.NameMaxLength);
        builder.HasMany(plate => plate.Versions).WithOne(version => version.Plate)
            .HasForeignKey(version => version.PlateId).OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<PrintPlateVersion> builder)
    {
        builder.ToTable("PrintPlateVersions", table => table.HasCheckConstraint(
            "CK_PrintPlateVersions_RetiredRequiresPublication", "\"RetiredAt\" IS NULL OR \"PublishedAt\" IS NOT NULL"));
        builder.Property(version => version.GCodeMetadata).HasColumnType("jsonb");
        builder.Property(version => version.Sha256).HasMaxLength(64).IsFixedLength();
        builder.HasIndex(version => new { version.PlateId, version.Number }).IsUnique();
        builder.HasIndex(version => version.PlateId).IsUnique()
            .HasFilter("\"PublishedAt\" IS NOT NULL AND \"RetiredAt\" IS NULL");
        builder.HasOne(version => version.File).WithMany().OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(version => version.Outputs).WithOne()
            .HasForeignKey(output => output.VersionId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(version => version.CompatiblePrinters).WithOne()
            .HasForeignKey(compatibility => compatibility.VersionId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<PrintPlateOutput> builder)
    {
        builder.ToTable("PrintPlateOutputs", table =>
            table.HasCheckConstraint("CK_PrintPlateOutputs_Quantity", "\"Quantity\" > 0"));
        builder.HasKey(output => new { output.VersionId, output.PartId });
        builder.HasOne(output => output.Part).WithMany().OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<PrintPlatePrinter> builder)
    {
        builder.HasKey(compatibility => new { compatibility.VersionId, compatibility.PrinterId });
        builder.HasOne(compatibility => compatibility.Printer).WithMany().OnDelete(DeleteBehavior.Restrict);
    }
}
