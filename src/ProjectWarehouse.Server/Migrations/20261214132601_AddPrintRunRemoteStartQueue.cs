using Microsoft.EntityFrameworkCore.Migrations;
using ProjectWarehouse.Server.Models;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddPrintRunRemoteStartQueue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<AppFieldError>(
                name: "RemoteStartError",
                table: "PrintRuns",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteStartPending",
                table: "PrintRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RemoteStartError",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "RemoteStartPending",
                table: "PrintRuns");
        }
    }
}
