using System;
using Microsoft.EntityFrameworkCore.Migrations;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddPrintGCodeMetadataAndPrinterFiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<PrintGCodeMetadata>(
                name: "GCodeMetadata",
                table: "PrintRuns",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<PrintGCodeMetadata>(
                name: "GCodeMetadata",
                table: "PrintPlateVersions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PrinterGCodeFiles",
                columns: table => new
                {
                    PrinterId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrinterSerialNumber = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    UploadedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastUsedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrinterGCodeFiles", x => new { x.PrinterId, x.PrinterSerialNumber, x.Sha256 });
                    table.ForeignKey(
                        name: "FK_PrinterGCodeFiles_PrintPrinters_PrinterId",
                        column: x => x.PrinterId,
                        principalTable: "PrintPrinters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PrinterGCodeFiles");

            migrationBuilder.DropColumn(
                name: "GCodeMetadata",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "GCodeMetadata",
                table: "PrintPlateVersions");
        }
    }
}
