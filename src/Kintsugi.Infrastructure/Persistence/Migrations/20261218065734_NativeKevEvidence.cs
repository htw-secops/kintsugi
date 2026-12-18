using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class NativeKevEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "KevValidatedUtc",
                schema: "patching",
                table: "vulnerability_settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AffectedBeforeVersion",
                schema: "patching",
                table: "vulnerability_matches",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "VersionProvenUtc",
                schema: "patching",
                table: "vulnerability_matches",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "PartialCveIds",
                schema: "patching",
                table: "package_assessments",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PartialEvidenceUtc",
                schema: "patching",
                table: "package_assessments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ResolutionCheckedUtc",
                schema: "patching",
                table: "package_assessments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Coverage",
                schema: "patching",
                table: "native_kev_backlog_snapshots",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SourceSyncedAtUtc",
                schema: "patching",
                table: "native_kev_backlog_snapshots",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Coverage",
                schema: "patching",
                table: "kev_exposure_refresh",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EvidenceSource",
                schema: "patching",
                table: "host_kev_exposures",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FixedVersion",
                schema: "patching",
                table: "host_kev_exposures",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Kb",
                schema: "patching",
                table: "host_kev_exposures",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProductsJson",
                schema: "patching",
                table: "host_kev_exposures",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutomaticCve",
                schema: "patching",
                table: "forced_patch_runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutomaticRequester",
                schema: "patching",
                table: "forced_patch_runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Product",
                schema: "patching",
                table: "cve_not_affected",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Vendor",
                schema: "patching",
                table: "cve_not_affected",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "Versions",
                schema: "patching",
                table: "cve_not_affected",
                type: "text[]",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "kev_device_clocks",
                schema: "patching",
                columns: table => new
                {
                    DeviceKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Cve = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    FirstSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastManagedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_kev_device_clocks", x => new { x.DeviceKey, x.Cve });
                });

            // Preserve the first detection even if the older registration is deleted before
            // the first new inventory. No timestamps are invented for pre-upgrade inventories.
            migrationBuilder.Sql("""
                INSERT INTO patching.kev_device_clocks ("DeviceKey", "Cve", "FirstSeenUtc", "LastManagedUtc")
                SELECT upper(encode(sha256(convert_to(upper(btrim(h."SerialNumber")), 'UTF8')), 'hex')),
                       e."Cve", min(e."FirstSeenUtc"), max(e."LastSeenUtc")
                FROM patching.host_kev_exposures e JOIN patching.hosts h ON h."Id" = e."HostId"
                WHERE btrim(h."SerialNumber") <> ''
                GROUP BY upper(btrim(h."SerialNumber")), e."Cve"
                """);

            migrationBuilder.CreateTable(
                name: "software_inventory_receipts",
                schema: "patching",
                columns: table => new
                {
                    HostId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperatingSystemUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ApplicationsUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PackagesUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AdditionalVersionsJson = table.Column<string>(type: "jsonb", nullable: true),
                    AllUserProfilesScanned = table.Column<bool>(type: "boolean", nullable: true),
                    ApplicationsComplete = table.Column<bool>(type: "boolean", nullable: true),
                    PackagesComplete = table.Column<bool>(type: "boolean", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_software_inventory_receipts", x => x.HostId);
                    table.ForeignKey(
                        name: "FK_software_inventory_receipts_hosts_HostId",
                        column: x => x.HostId,
                        principalSchema: "patching",
                        principalTable: "hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "kev_device_clocks",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "software_inventory_receipts",
                schema: "patching");

            migrationBuilder.DropColumn(
                name: "KevValidatedUtc",
                schema: "patching",
                table: "vulnerability_settings");

            migrationBuilder.DropColumn(
                name: "AffectedBeforeVersion",
                schema: "patching",
                table: "vulnerability_matches");

            migrationBuilder.DropColumn(
                name: "VersionProvenUtc",
                schema: "patching",
                table: "vulnerability_matches");

            migrationBuilder.DropColumn(
                name: "PartialCveIds",
                schema: "patching",
                table: "package_assessments");

            migrationBuilder.DropColumn(
                name: "PartialEvidenceUtc",
                schema: "patching",
                table: "package_assessments");

            migrationBuilder.DropColumn(
                name: "ResolutionCheckedUtc",
                schema: "patching",
                table: "package_assessments");

            migrationBuilder.DropColumn(
                name: "Coverage",
                schema: "patching",
                table: "native_kev_backlog_snapshots");

            migrationBuilder.DropColumn(
                name: "SourceSyncedAtUtc",
                schema: "patching",
                table: "native_kev_backlog_snapshots");

            migrationBuilder.DropColumn(
                name: "Coverage",
                schema: "patching",
                table: "kev_exposure_refresh");

            migrationBuilder.DropColumn(
                name: "EvidenceSource",
                schema: "patching",
                table: "host_kev_exposures");

            migrationBuilder.DropColumn(
                name: "FixedVersion",
                schema: "patching",
                table: "host_kev_exposures");

            migrationBuilder.DropColumn(
                name: "Kb",
                schema: "patching",
                table: "host_kev_exposures");

            migrationBuilder.DropColumn(
                name: "ProductsJson",
                schema: "patching",
                table: "host_kev_exposures");

            migrationBuilder.DropColumn(
                name: "AutomaticCve",
                schema: "patching",
                table: "forced_patch_runs");

            migrationBuilder.DropColumn(
                name: "AutomaticRequester",
                schema: "patching",
                table: "forced_patch_runs");

            migrationBuilder.DropColumn(
                name: "Product",
                schema: "patching",
                table: "cve_not_affected");

            migrationBuilder.DropColumn(
                name: "Vendor",
                schema: "patching",
                table: "cve_not_affected");

            migrationBuilder.DropColumn(
                name: "Versions",
                schema: "patching",
                table: "cve_not_affected");
        }
    }
}
