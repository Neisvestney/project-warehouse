using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class RemovePrintPlateFullCycleDuration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HasPrintOnlyDuration",
                table: "PrintPlateVersions");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "HasPrintOnlyDuration",
                table: "PrintPlateVersions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql("""
                UPDATE "PrintPlateVersions"
                SET "HasPrintOnlyDuration" = TRUE
                WHERE "DurationMinutes" IS NOT NULL;
                """);
        }
    }
}
