using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSnipeItMonitors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MonitorCategoryId",
                schema: "patching",
                table: "snipe_it_settings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MonitorFieldsetId",
                schema: "patching",
                table: "snipe_it_settings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MonitorStatusId",
                schema: "patching",
                table: "snipe_it_settings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MonitorTagPrefix",
                schema: "patching",
                table: "snipe_it_settings",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MonitorUserColumn",
                schema: "patching",
                table: "snipe_it_settings",
                type: "character varying(191)",
                maxLength: 191,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OfficeNetworksJson",
                schema: "patching",
                table: "snipe_it_settings",
                type: "text",
                nullable: false,
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MonitorCategoryId",
                schema: "patching",
                table: "snipe_it_settings");

            migrationBuilder.DropColumn(
                name: "MonitorFieldsetId",
                schema: "patching",
                table: "snipe_it_settings");

            migrationBuilder.DropColumn(
                name: "MonitorStatusId",
                schema: "patching",
                table: "snipe_it_settings");

            migrationBuilder.DropColumn(
                name: "MonitorTagPrefix",
                schema: "patching",
                table: "snipe_it_settings");

            migrationBuilder.DropColumn(
                name: "MonitorUserColumn",
                schema: "patching",
                table: "snipe_it_settings");

            migrationBuilder.DropColumn(
                name: "OfficeNetworksJson",
                schema: "patching",
                table: "snipe_it_settings");
        }
    }
}
