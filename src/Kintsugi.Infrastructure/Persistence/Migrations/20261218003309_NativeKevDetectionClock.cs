using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class NativeKevDetectionClock : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Basis",
                schema: "patching",
                table: "kev_backlog_snapshots",
                type: "character varying(48)",
                maxLength: 48,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DevicesDueWithin24Hours",
                schema: "patching",
                table: "kev_backlog_snapshots",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "InstalledVersion",
                schema: "patching",
                table: "host_kev_exposures",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Product",
                schema: "patching",
                table: "host_kev_exposures",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ApplicabilityCheckedUtc",
                schema: "patching",
                table: "cpe_assessments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ReconfirmationPending",
                schema: "patching",
                table: "cpe_mappings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "kev_exposure_refresh",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    SyncedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ValidUntilUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Findings = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_kev_exposure_refresh", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "kev_exposure_refresh",
                schema: "patching");

            migrationBuilder.DropColumn(
                name: "Basis",
                schema: "patching",
                table: "kev_backlog_snapshots");

            migrationBuilder.DropColumn(
                name: "DevicesDueWithin24Hours",
                schema: "patching",
                table: "kev_backlog_snapshots");

            migrationBuilder.DropColumn(
                name: "InstalledVersion",
                schema: "patching",
                table: "host_kev_exposures");

            migrationBuilder.DropColumn(
                name: "Product",
                schema: "patching",
                table: "host_kev_exposures");

            migrationBuilder.DropColumn(
                name: "ApplicabilityCheckedUtc",
                schema: "patching",
                table: "cpe_assessments");

            migrationBuilder.DropColumn(
                name: "ReconfirmationPending",
                schema: "patching",
                table: "cpe_mappings");
        }
    }
}
