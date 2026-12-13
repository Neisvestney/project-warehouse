using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddWarehousePrintSettingsAndFlashForge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PrintSettings",
                table: "Warehouses",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ObservedPrintingAt",
                table: "PrintRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RemoteFileName",
                table: "PrintRuns",
                type: "character varying(73)",
                maxLength: 73,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteNeedsReview",
                table: "PrintRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteStartUnconfirmed",
                table: "PrintRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "GatewayId",
                table: "PrintPrinters",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Ip",
                table: "PrintPrinters",
                type: "character varying(15)",
                maxLength: 15,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PreparationMinutes",
                table: "PrintPrinters",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedCheckCode",
                table: "PrintPrinters",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SerialNumber",
                table: "PrintPrinters",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HasPrintOnlyDuration",
                table: "PrintPlateVersions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_PrintRuns_ActiveRemote",
                table: "PrintRuns",
                column: "StartedAt",
                filter: "\"RemoteFileName\" IS NOT NULL AND \"StartedAt\" IS NOT NULL AND \"Outcome\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PrintPrinters_GatewayId",
                table: "PrintPrinters",
                column: "GatewayId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintPrinters_SerialNumber",
                table: "PrintPrinters",
                column: "SerialNumber",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_PrintPrinters_WarehouseGateways_GatewayId",
                table: "PrintPrinters",
                column: "GatewayId",
                principalTable: "WarehouseGateways",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PrintPrinters_WarehouseGateways_GatewayId",
                table: "PrintPrinters");

            migrationBuilder.DropIndex(
                name: "IX_PrintRuns_ActiveRemote",
                table: "PrintRuns");

            migrationBuilder.DropIndex(
                name: "IX_PrintPrinters_GatewayId",
                table: "PrintPrinters");

            migrationBuilder.DropIndex(
                name: "IX_PrintPrinters_SerialNumber",
                table: "PrintPrinters");

            migrationBuilder.DropColumn(
                name: "PrintSettings",
                table: "Warehouses");

            migrationBuilder.DropColumn(
                name: "ObservedPrintingAt",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "RemoteFileName",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "RemoteNeedsReview",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "RemoteStartUnconfirmed",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "GatewayId",
                table: "PrintPrinters");

            migrationBuilder.DropColumn(
                name: "Ip",
                table: "PrintPrinters");

            migrationBuilder.DropColumn(
                name: "PreparationMinutes",
                table: "PrintPrinters");

            migrationBuilder.DropColumn(
                name: "ProtectedCheckCode",
                table: "PrintPrinters");

            migrationBuilder.DropColumn(
                name: "SerialNumber",
                table: "PrintPrinters");

            migrationBuilder.DropColumn(
                name: "HasPrintOnlyDuration",
                table: "PrintPlateVersions");
        }
    }
}
