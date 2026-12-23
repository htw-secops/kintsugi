using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFalconRepairRoute : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BypassReason",
                schema: "patching",
                table: "security_agent_install_jobs",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "falcon_repair_routes",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    GroupId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    PolicyId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    FalconDeviceIdBefore = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SensorVersionBefore = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RequestedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    RequestedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StateChangedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ProtectionOffUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UninstallCollectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    UninstalledUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReinstallJobId = table.Column<Guid>(type: "uuid", nullable: true),
                    FailedFrom = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    CleanupDone = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_falcon_repair_routes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_falcon_repair_routes_hosts_HostId",
                        column: x => x.HostId,
                        principalSchema: "patching",
                        principalTable: "hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_falcon_repair_routes_HostId_RequestedAtUtc",
                schema: "patching",
                table: "falcon_repair_routes",
                columns: new[] { "HostId", "RequestedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "falcon_repair_routes",
                schema: "patching");

            migrationBuilder.DropColumn(
                name: "BypassReason",
                schema: "patching",
                table: "security_agent_install_jobs");
        }
    }
}
