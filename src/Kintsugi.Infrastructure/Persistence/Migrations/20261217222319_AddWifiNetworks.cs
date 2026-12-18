using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWifiNetworks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "wifi_networks",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Ssid = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Security = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Passphrase = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    Hidden = table.Column<bool>(type: "boolean", nullable: false),
                    Windows = table.Column<bool>(type: "boolean", nullable: false),
                    MacOs = table.Column<bool>(type: "boolean", nullable: false),
                    Linux = table.Column<bool>(type: "boolean", nullable: false),
                    Everyone = table.Column<bool>(type: "boolean", nullable: false),
                    AssignedHostIds = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    Replaces = table.Column<List<string>>(type: "text[]", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    Signature = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    CreatedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    UpdatedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_wifi_networks", x => x.Id);
                });

            // Unique ignoring case, because a Windows profile is named by its SSID and those names ignore case. EF's fluent
            // API cannot express an expression index, so it is SQL here and deliberately absent from the model snapshot.
            migrationBuilder.Sql("CREATE UNIQUE INDEX \"IX_wifi_networks_lower_Ssid\" ON patching.wifi_networks (lower(\"Ssid\"));");

            migrationBuilder.CreateTable(
                name: "host_wifi_states",
                schema: "patching",
                columns: table => new
                {
                    HostId = table.Column<Guid>(type: "uuid", nullable: false),
                    WifiNetworkId = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    Detail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ReportedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastJoinedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastJoinedRevision = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_host_wifi_states", x => new { x.HostId, x.WifiNetworkId });
                    table.ForeignKey(
                        name: "FK_host_wifi_states_hosts_HostId",
                        column: x => x.HostId,
                        principalSchema: "patching",
                        principalTable: "hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_host_wifi_states_wifi_networks_WifiNetworkId",
                        column: x => x.WifiNetworkId,
                        principalSchema: "patching",
                        principalTable: "wifi_networks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_host_wifi_states_WifiNetworkId",
                schema: "patching",
                table: "host_wifi_states",
                column: "WifiNetworkId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "host_wifi_states",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "wifi_networks",
                schema: "patching");
        }
    }
}
