using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class KevInventoryReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IisWebServerInstalled",
                schema: "patching",
                table: "software_inventory_receipts",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LegacyPackagesUtc",
                schema: "patching",
                table: "software_inventory_receipts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OperatingSystemEvidenceUtc",
                schema: "patching",
                table: "software_inventory_receipts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RecentProfilesJson",
                schema: "patching",
                table: "software_inventory_receipts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UbuntuArchive",
                schema: "patching",
                table: "installed_packages",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "kev_coverage_review",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    SyncedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    GapsJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_kev_coverage_review", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "kev_coverage_review",
                schema: "patching");

            migrationBuilder.DropColumn(
                name: "IisWebServerInstalled",
                schema: "patching",
                table: "software_inventory_receipts");

            migrationBuilder.DropColumn(
                name: "LegacyPackagesUtc",
                schema: "patching",
                table: "software_inventory_receipts");

            migrationBuilder.DropColumn(
                name: "OperatingSystemEvidenceUtc",
                schema: "patching",
                table: "software_inventory_receipts");

            migrationBuilder.DropColumn(
                name: "RecentProfilesJson",
                schema: "patching",
                table: "software_inventory_receipts");

            migrationBuilder.DropColumn(
                name: "UbuntuArchive",
                schema: "patching",
                table: "installed_packages");
        }
    }
}
