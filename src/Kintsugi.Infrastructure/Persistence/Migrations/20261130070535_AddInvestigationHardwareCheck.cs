using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddInvestigationHardwareCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Actions",
                schema: "patching",
                table: "log_collections",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "HardwareCheck",
                schema: "patching",
                table: "log_collections",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "HardwareJson",
                schema: "patching",
                table: "log_collections",
                type: "character varying(40000)",
                maxLength: 40000,
                nullable: true);

            // InstallDeviceUpdates true, by hand: the row an administrator already saved gets the updates switched on, as a new
            // row does; ScheduleMemoryTest stays false, as a new row's does (DeviceInvestigationSettings says why). The model
            // deliberately has no default, so EF never leaves a false out of an INSERT.
            migrationBuilder.AddColumn<bool>(
                name: "InstallDeviceUpdates",
                schema: "patching",
                table: "device_investigation_settings",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "ScheduleMemoryTest",
                schema: "patching",
                table: "device_investigation_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Actions",
                schema: "patching",
                table: "log_collections");

            migrationBuilder.DropColumn(
                name: "HardwareCheck",
                schema: "patching",
                table: "log_collections");

            migrationBuilder.DropColumn(
                name: "HardwareJson",
                schema: "patching",
                table: "log_collections");

            migrationBuilder.DropColumn(
                name: "InstallDeviceUpdates",
                schema: "patching",
                table: "device_investigation_settings");

            migrationBuilder.DropColumn(
                name: "ScheduleMemoryTest",
                schema: "patching",
                table: "device_investigation_settings");
        }
    }
}
