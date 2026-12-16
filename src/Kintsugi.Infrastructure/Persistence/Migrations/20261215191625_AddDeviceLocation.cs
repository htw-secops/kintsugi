using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDeviceLocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "LocationEnabledOverride",
                schema: "patching",
                table: "hosts",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LocationIntervalMinutesOverride",
                schema: "patching",
                table: "hosts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LocationStatus",
                schema: "patching",
                table: "hosts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LocationStatusDetail",
                schema: "patching",
                table: "hosts",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LocationStatusUtc",
                schema: "patching",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "host_locations",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: false),
                    CapturedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReceivedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Latitude = table.Column<double>(type: "double precision", nullable: false),
                    Longitude = table.Column<double>(type: "double precision", nullable: false),
                    AccuracyMetres = table.Column<double>(type: "double precision", nullable: false),
                    Source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Trigger = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_host_locations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_host_locations_hosts_HostId",
                        column: x => x.HostId,
                        principalSchema: "patching",
                        principalTable: "hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "location_settings",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    IntervalMinutes = table.Column<int>(type: "integer", nullable: false),
                    RetentionDays = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_location_settings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_host_locations_CapturedUtc",
                schema: "patching",
                table: "host_locations",
                column: "CapturedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_host_locations_HostId_CapturedUtc",
                schema: "patching",
                table: "host_locations",
                columns: new[] { "HostId", "CapturedUtc" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "host_locations",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "location_settings",
                schema: "patching");

            migrationBuilder.DropColumn(
                name: "LocationEnabledOverride",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "LocationIntervalMinutesOverride",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "LocationStatus",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "LocationStatusDetail",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "LocationStatusUtc",
                schema: "patching",
                table: "hosts");
        }
    }
}
