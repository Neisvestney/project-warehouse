using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddManualPrintRunSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "PlateVersionId",
                table: "PrintRuns",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<DateTime>(
                name: "AutoPlanShiftStartAt",
                table: "PrintRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CustomDurationMinutes",
                table: "PrintRuns",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "GCodeFileId",
                table: "PrintRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GCodeSha256",
                table: "PrintRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ManualPriority",
                table: "PrintRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_PrintRuns_GCodeFileId",
                table: "PrintRuns",
                column: "GCodeFileId");

            migrationBuilder.AddForeignKey(
                name: "FK_PrintRuns_DataFiles_GCodeFileId",
                table: "PrintRuns",
                column: "GCodeFileId",
                principalTable: "DataFiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PrintRuns_DataFiles_GCodeFileId",
                table: "PrintRuns");

            migrationBuilder.DropIndex(
                name: "IX_PrintRuns_GCodeFileId",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "AutoPlanShiftStartAt",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "CustomDurationMinutes",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "GCodeFileId",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "GCodeSha256",
                table: "PrintRuns");

            migrationBuilder.DropColumn(
                name: "ManualPriority",
                table: "PrintRuns");

            migrationBuilder.AlterColumn<Guid>(
                name: "PlateVersionId",
                table: "PrintRuns",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
