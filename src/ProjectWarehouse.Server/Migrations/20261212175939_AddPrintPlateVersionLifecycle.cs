using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectWarehouse.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddPrintPlateVersionLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "RetiredAt",
                table: "PrintPlateVersions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LastVersionNumber",
                table: "PrintPlates",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.Sql("""
                UPDATE "PrintPlates" AS plate
                SET "LastVersionNumber" = versions.last_number
                FROM (
                    SELECT "PlateId", MAX("Number") AS last_number
                    FROM "PrintPlateVersions"
                    GROUP BY "PlateId"
                ) AS versions
                WHERE plate."Id" = versions."PlateId";

                WITH publications AS (
                    SELECT "Id", LEAD("PublishedAt") OVER (
                        PARTITION BY "PlateId" ORDER BY "PublishedAt", "Number"
                    ) AS retired_at
                    FROM "PrintPlateVersions"
                    WHERE "PublishedAt" IS NOT NULL
                )
                UPDATE "PrintPlateVersions" AS version
                SET "RetiredAt" = publications.retired_at
                FROM publications
                WHERE version."Id" = publications."Id" AND publications.retired_at IS NOT NULL;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_PrintPlateVersions_PlateId",
                table: "PrintPlateVersions",
                column: "PlateId",
                unique: true,
                filter: "\"PublishedAt\" IS NOT NULL AND \"RetiredAt\" IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PrintPlateVersions_RetiredRequiresPublication",
                table: "PrintPlateVersions",
                sql: "\"RetiredAt\" IS NULL OR \"PublishedAt\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PrintPlateVersions_PlateId",
                table: "PrintPlateVersions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PrintPlateVersions_RetiredRequiresPublication",
                table: "PrintPlateVersions");

            migrationBuilder.DropColumn(
                name: "RetiredAt",
                table: "PrintPlateVersions");

            migrationBuilder.DropColumn(
                name: "LastVersionNumber",
                table: "PrintPlates");
        }
    }
}
