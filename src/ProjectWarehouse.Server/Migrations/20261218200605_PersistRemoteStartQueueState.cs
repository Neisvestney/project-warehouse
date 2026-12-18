using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class PersistRemoteStartQueueState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "RemoteUnavailableSince",
                table: "PrintRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RemoteUploadAttempts",
                table: "PrintRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "RemoteUploadRetryAt",
                table: "PrintRuns",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RemoteUnavailableSince",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "RemoteUploadAttempts",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "RemoteUploadRetryAt",
                table: "PrintRuns");
        }
    }
}
