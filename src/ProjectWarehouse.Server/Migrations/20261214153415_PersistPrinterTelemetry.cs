using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class PersistPrinterTelemetry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DisconnectedAt",
                table: "WarehouseGateways",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ObservedActivity",
                table: "PrintPrinters",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ObservedConnection",
                table: "PrintPrinters",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "ObservedFileHash",
                table: "PrintPrinters",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ObservedFileName",
                table: "PrintPrinters",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StatusObservedAt",
                table: "PrintPrinters",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DisconnectedAt",
                table: "WarehouseGateways");

            migrationBuilder.DropColumn(
                name: "ObservedActivity",
                table: "PrintPrinters");

            migrationBuilder.DropColumn(
                name: "ObservedConnection",
                table: "PrintPrinters");

            migrationBuilder.DropColumn(
                name: "ObservedFileHash",
                table: "PrintPrinters");

            migrationBuilder.DropColumn(
                name: "ObservedFileName",
                table: "PrintPrinters");

            migrationBuilder.DropColumn(
                name: "StatusObservedAt",
                table: "PrintPrinters");
        }
    }
}
