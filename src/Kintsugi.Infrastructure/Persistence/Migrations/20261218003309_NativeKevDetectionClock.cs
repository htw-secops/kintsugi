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
            // Keep the old table and its date-only index untouched. Older releases read every
            // row there as a legacy snapshot and cannot filter a new policy during rollback.
            migrationBuilder.CreateTable(
                name: "native_kev_backlog_snapshots",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SnapshotDateUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Basis = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    DevicesOpen = table.Column<int>(type: "integer", nullable: false),
                    DevicesWithinTarget = table.Column<int>(type: "integer", nullable: false),
                    DevicesOverdue = table.Column<int>(type: "integer", nullable: false),
                    DevicesDueWithin24Hours = table.Column<int>(type: "integer", nullable: false),
                    OverdueNotSeen7Days = table.Column<int>(type: "integer", nullable: false),
                    TopCveId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    TopCveDevices = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_native_kev_backlog_snapshots", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_native_kev_backlog_snapshots_Basis_SnapshotDateUtc",
                schema: "patching",
                table: "native_kev_backlog_snapshots",
                columns: new[] { "Basis", "SnapshotDateUtc" },
                unique: true);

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

            migrationBuilder.DropTable(
                name: "native_kev_backlog_snapshots",
                schema: "patching");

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
