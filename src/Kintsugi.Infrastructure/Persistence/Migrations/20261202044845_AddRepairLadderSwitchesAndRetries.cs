using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRepairLadderSwitchesAndRetries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Every earlier investigation was its step's first try.
            migrationBuilder.AddColumn<int>(
                name: "Attempt",
                schema: "patching",
                table: "device_investigations",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "StepDetail",
                schema: "patching",
                table: "device_investigations",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StepOutcome",
                schema: "patching",
                table: "device_investigations",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            // True, by hand, as AddInvestigationHardwareCheck did for InstallDeviceUpdates: the row an administrator already
            // saved keeps the two ladder steps it has run without a switch until now, as a new row does. The model has no
            // default, so EF never leaves a false out of an INSERT.
            migrationBuilder.AddColumn<bool>(
                name: "ReinstallWindows",
                schema: "patching",
                table: "device_investigation_settings",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "RepairSystemFiles",
                schema: "patching",
                table: "device_investigation_settings",
                type: "boolean",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Attempt",
                schema: "patching",
                table: "device_investigations");

            migrationBuilder.DropColumn(
                name: "StepDetail",
                schema: "patching",
                table: "device_investigations");

            migrationBuilder.DropColumn(
                name: "StepOutcome",
                schema: "patching",
                table: "device_investigations");

            migrationBuilder.DropColumn(
                name: "ReinstallWindows",
                schema: "patching",
                table: "device_investigation_settings");

            migrationBuilder.DropColumn(
                name: "RepairSystemFiles",
                schema: "patching",
                table: "device_investigation_settings");
        }
    }
}
