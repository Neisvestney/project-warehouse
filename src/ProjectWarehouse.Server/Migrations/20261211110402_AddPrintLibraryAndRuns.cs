using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddPrintLibraryAndRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PrintParts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintParts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PrintPlates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintPlates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PrintProductRecipes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintProductRecipes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PrintProductRecipes_CatalogItems_Id",
                        column: x => x.Id,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PrintPlateVersions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PlateId = table.Column<Guid>(type: "uuid", nullable: false),
                    Number = table.Column<int>(type: "integer", nullable: false),
                    FileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    DurationMinutes = table.Column<int>(type: "integer", nullable: true),
                    AnyPrinter = table.Column<bool>(type: "boolean", nullable: false),
                    PublishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintPlateVersions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PrintPlateVersions_DataFiles_FileId",
                        column: x => x.FileId,
                        principalTable: "DataFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PrintPlateVersions_PrintPlates_PlateId",
                        column: x => x.PlateId,
                        principalTable: "PrintPlates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PrintProductComponents",
                columns: table => new
                {
                    RecipeId = table.Column<Guid>(type: "uuid", nullable: false),
                    PartId = table.Column<Guid>(type: "uuid", nullable: false),
                    Quantity = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintProductComponents", x => new { x.RecipeId, x.PartId });
                    table.CheckConstraint("CK_PrintProductComponents_Quantity", "\"Quantity\" > 0");
                    table.ForeignKey(
                        name: "FK_PrintProductComponents_PrintParts_PartId",
                        column: x => x.PartId,
                        principalTable: "PrintParts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PrintProductComponents_PrintProductRecipes_RecipeId",
                        column: x => x.RecipeId,
                        principalTable: "PrintProductRecipes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PrintPlateOutputs",
                columns: table => new
                {
                    VersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PartId = table.Column<Guid>(type: "uuid", nullable: false),
                    Quantity = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintPlateOutputs", x => new { x.VersionId, x.PartId });
                    table.CheckConstraint("CK_PrintPlateOutputs_Quantity", "\"Quantity\" > 0");
                    table.ForeignKey(
                        name: "FK_PrintPlateOutputs_PrintParts_PartId",
                        column: x => x.PartId,
                        principalTable: "PrintParts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PrintPlateOutputs_PrintPlateVersions_VersionId",
                        column: x => x.VersionId,
                        principalTable: "PrintPlateVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PrintPlatePrinter",
                columns: table => new
                {
                    VersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrinterId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintPlatePrinter", x => new { x.VersionId, x.PrinterId });
                    table.ForeignKey(
                        name: "FK_PrintPlatePrinter_PrintPlateVersions_VersionId",
                        column: x => x.VersionId,
                        principalTable: "PrintPlateVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PrintPlatePrinter_PrintPrinters_PrinterId",
                        column: x => x.PrinterId,
                        principalTable: "PrintPrinters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PrintRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrinterId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlateVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Outcome = table.Column<int>(type: "integer", nullable: true),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BedReleasedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PrintRuns_PrintPlateVersions_PlateVersionId",
                        column: x => x.PlateVersionId,
                        principalTable: "PrintPlateVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PrintRuns_PrintPrinters_PrinterId",
                        column: x => x.PrinterId,
                        principalTable: "PrintPrinters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PrintRuns_Warehouses_WarehouseId",
                        column: x => x.WarehouseId,
                        principalTable: "Warehouses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PrintPlateOutputs_PartId",
                table: "PrintPlateOutputs",
                column: "PartId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintPlatePrinter_PrinterId",
                table: "PrintPlatePrinter",
                column: "PrinterId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintPlateVersions_FileId",
                table: "PrintPlateVersions",
                column: "FileId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintPlateVersions_PlateId_Number",
                table: "PrintPlateVersions",
                columns: new[] { "PlateId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrintProductComponents_PartId",
                table: "PrintProductComponents",
                column: "PartId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintRuns_OccupiedPrinter",
                table: "PrintRuns",
                column: "PrinterId",
                unique: true,
                filter: "\"StartedAt\" IS NOT NULL AND \"BedReleasedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PrintRuns_PlateVersionId",
                table: "PrintRuns",
                column: "PlateVersionId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintRuns_WarehouseId_CreatedAt",
                table: "PrintRuns",
                columns: new[] { "WarehouseId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PrintPlateOutputs");

            migrationBuilder.DropTable(
                name: "PrintPlatePrinter");

            migrationBuilder.DropTable(
                name: "PrintProductComponents");

            migrationBuilder.DropTable(
                name: "PrintRuns");

            migrationBuilder.DropTable(
                name: "PrintParts");

            migrationBuilder.DropTable(
                name: "PrintProductRecipes");

            migrationBuilder.DropTable(
                name: "PrintPlateVersions");

            migrationBuilder.DropTable(
                name: "PrintPlates");
        }
    }
}
