using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddPrintOutput : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsUnplanned",
                table: "Receipts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql("""
                UPDATE "Receipts" r SET "IsUnplanned" = TRUE
                WHERE r."Status" IN (2, 3, 4) AND r."CreatedAt" = r."StartedAt"
                  AND NOT EXISTS (SELECT 1 FROM "ReceiptItems" i WHERE i."ReceiptId" = r."Id" AND i."PlannedCount" <> 0);
                """);

            migrationBuilder.AddColumn<bool>(
                name: "IsProductionOutput",
                table: "ReceiptItems",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "InspectedAt",
                table: "PrintRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PrintAssemblyReleases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uuid", nullable: false),
                    CatalogItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    Quantity = table.Column<int>(type: "integer", nullable: false),
                    AssembledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LocalDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ReceiptItemId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReceiptItemOffset = table.Column<int>(type: "integer", nullable: true),
                    TransferredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintAssemblyReleases", x => x.Id);
                    table.CheckConstraint("CK_PrintAssemblyReleases_Quantity", "\"Quantity\" > 0");
                    table.ForeignKey(
                        name: "FK_PrintAssemblyReleases_CatalogItems_CatalogItemId",
                        column: x => x.CatalogItemId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PrintAssemblyReleases_ReceiptItems_ReceiptItemId",
                        column: x => x.ReceiptItemId,
                        principalTable: "ReceiptItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PrintAssemblyReleases_Warehouses_WarehouseId",
                        column: x => x.WarehouseId,
                        principalTable: "Warehouses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PrintDailyReceipts",
                columns: table => new
                {
                    WarehouseId = table.Column<Guid>(type: "uuid", nullable: false),
                    LocalDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ReceiptId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintDailyReceipts", x => new { x.WarehouseId, x.LocalDate });
                    table.ForeignKey(
                        name: "FK_PrintDailyReceipts_Receipts_ReceiptId",
                        column: x => x.ReceiptId,
                        principalTable: "Receipts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PrintDailyReceipts_Warehouses_WarehouseId",
                        column: x => x.WarehouseId,
                        principalTable: "Warehouses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PrintPartStocks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uuid", nullable: false),
                    PartId = table.Column<Guid>(type: "uuid", nullable: false),
                    Quantity = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintPartStocks", x => x.Id);
                    table.CheckConstraint("CK_PrintPartStocks_Quantity", "\"Quantity\" >= 0");
                    table.ForeignKey(
                        name: "FK_PrintPartStocks_PrintParts_PartId",
                        column: x => x.PartId,
                        principalTable: "PrintParts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PrintPartStocks_Warehouses_WarehouseId",
                        column: x => x.WarehouseId,
                        principalTable: "Warehouses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PrintRunOutputs",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    PartId = table.Column<Guid>(type: "uuid", nullable: false),
                    GoodCount = table.Column<int>(type: "integer", nullable: false),
                    RejectedCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintRunOutputs", x => new { x.RunId, x.PartId });
                    table.CheckConstraint("CK_PrintRunOutputs_Counts", "\"GoodCount\" >= 0 AND \"RejectedCount\" >= 0");
                    table.ForeignKey(
                        name: "FK_PrintRunOutputs_PrintParts_PartId",
                        column: x => x.PartId,
                        principalTable: "PrintParts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PrintRunOutputs_PrintRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "PrintRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PrintAssemblyComponents",
                columns: table => new
                {
                    ReleaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    PartId = table.Column<Guid>(type: "uuid", nullable: false),
                    Quantity = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintAssemblyComponents", x => new { x.ReleaseId, x.PartId });
                    table.CheckConstraint("CK_PrintAssemblyComponents_Quantity", "\"Quantity\" > 0");
                    table.ForeignKey(
                        name: "FK_PrintAssemblyComponents_PrintAssemblyReleases_ReleaseId",
                        column: x => x.ReleaseId,
                        principalTable: "PrintAssemblyReleases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PrintAssemblyComponents_PrintParts_PartId",
                        column: x => x.PartId,
                        principalTable: "PrintParts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReceiptItems_ReceiptId_CatalogItemId",
                table: "ReceiptItems",
                columns: new[] { "ReceiptId", "CatalogItemId" },
                unique: true,
                filter: "\"IsProductionOutput\"");

            migrationBuilder.CreateIndex(
                name: "IX_PrintAssemblyComponents_PartId",
                table: "PrintAssemblyComponents",
                column: "PartId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintAssemblyReleases_CatalogItemId",
                table: "PrintAssemblyReleases",
                column: "CatalogItemId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintAssemblyReleases_ReceiptItemId",
                table: "PrintAssemblyReleases",
                column: "ReceiptItemId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintAssemblyReleases_WarehouseId_AssembledAt",
                table: "PrintAssemblyReleases",
                columns: new[] { "WarehouseId", "AssembledAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PrintAssemblyReleases_WarehouseId_RequestId",
                table: "PrintAssemblyReleases",
                columns: new[] { "WarehouseId", "RequestId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrintDailyReceipts_ReceiptId",
                table: "PrintDailyReceipts",
                column: "ReceiptId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrintPartStocks_PartId",
                table: "PrintPartStocks",
                column: "PartId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintPartStocks_WarehouseId_PartId",
                table: "PrintPartStocks",
                columns: new[] { "WarehouseId", "PartId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrintRunOutputs_PartId",
                table: "PrintRunOutputs",
                column: "PartId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsUnplanned",
                table: "Receipts");

            migrationBuilder.DropTable(
                name: "PrintAssemblyComponents");

            migrationBuilder.DropTable(
                name: "PrintDailyReceipts");

            migrationBuilder.DropTable(
                name: "PrintPartStocks");

            migrationBuilder.DropTable(
                name: "PrintRunOutputs");

            migrationBuilder.DropTable(
                name: "PrintAssemblyReleases");

            migrationBuilder.DropIndex(
                name: "IX_ReceiptItems_ReceiptId_CatalogItemId",
                table: "ReceiptItems");

            migrationBuilder.DropColumn(
                name: "IsProductionOutput",
                table: "ReceiptItems");

            migrationBuilder.DropColumn(
                name: "InspectedAt",
                table: "PrintRuns");
        }
    }
}
