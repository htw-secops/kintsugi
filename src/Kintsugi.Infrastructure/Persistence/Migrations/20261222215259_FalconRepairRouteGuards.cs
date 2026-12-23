using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FalconRepairRouteGuards : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_falcon_repair_routes_hosts_HostId",
                schema: "patching",
                table: "falcon_repair_routes");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReinstallAlertedUtc",
                schema: "patching",
                table: "falcon_repair_routes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ReinstallDone",
                schema: "patching",
                table: "falcon_repair_routes",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReinstallQueuedUtc",
                schema: "patching",
                table: "falcon_repair_routes",
                type: "timestamp with time zone",
                nullable: true);

            // Rows from before this column: nothing is owed on a route that finished or never took Falcon off. Safe to run twice.
            migrationBuilder.Sql(
                "UPDATE patching.falcon_repair_routes SET \"ReinstallDone\" = TRUE WHERE \"State\" = 'CleanedUp' OR (\"State\" = 'Failed' AND \"UninstalledUtc\" IS NULL);");

            migrationBuilder.CreateIndex(
                name: "ux_falcon_repair_routes_one_open_per_host",
                schema: "patching",
                table: "falcon_repair_routes",
                column: "HostId",
                unique: true,
                filter: "\"State\" <> 'CleanedUp' AND NOT (\"State\" = 'Failed' AND \"CleanupDone\" AND \"ReinstallDone\")");

            migrationBuilder.AddForeignKey(
                name: "FK_falcon_repair_routes_hosts_HostId",
                schema: "patching",
                table: "falcon_repair_routes",
                column: "HostId",
                principalSchema: "patching",
                principalTable: "hosts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_falcon_repair_routes_hosts_HostId",
                schema: "patching",
                table: "falcon_repair_routes");

            migrationBuilder.DropIndex(
                name: "ux_falcon_repair_routes_one_open_per_host",
                schema: "patching",
                table: "falcon_repair_routes");

            migrationBuilder.DropColumn(
                name: "ReinstallAlertedUtc",
                schema: "patching",
                table: "falcon_repair_routes");

            migrationBuilder.DropColumn(
                name: "ReinstallDone",
                schema: "patching",
                table: "falcon_repair_routes");

            migrationBuilder.DropColumn(
                name: "ReinstallQueuedUtc",
                schema: "patching",
                table: "falcon_repair_routes");

            migrationBuilder.AddForeignKey(
                name: "FK_falcon_repair_routes_hosts_HostId",
                schema: "patching",
                table: "falcon_repair_routes",
                column: "HostId",
                principalSchema: "patching",
                principalTable: "hosts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
