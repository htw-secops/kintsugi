using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFalconDevices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "LastSyncDevices",
                schema: "patching",
                table: "falcon_settings",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "falcon_devices",
                schema: "patching",
                columns: table => new
                {
                    DeviceId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Hostname = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Serial = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Platform = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ProductType = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    FirstSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Containment = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ReducedFunctionality = table.Column<bool>(type: "boolean", nullable: false),
                    AgentVersion = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_falcon_devices", x => x.DeviceId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_falcon_devices_Serial",
                schema: "patching",
                table: "falcon_devices",
                column: "Serial");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "falcon_devices",
                schema: "patching");

            migrationBuilder.DropColumn(
                name: "LastSyncDevices",
                schema: "patching",
                table: "falcon_settings");
        }
    }
}
