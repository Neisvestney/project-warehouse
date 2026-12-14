using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddPrintRunOperatorStartedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "OperatorStartedAt",
                table: "PrintRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "PrintRuns"
                SET "OperatorStartedAt" = "StartedAt"
                WHERE "StartedAt" IS NOT NULL AND ("RemoteStartPending" OR "RemoteFileName" IS NULL);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OperatorStartedAt",
                table: "PrintRuns");
        }
    }
}
