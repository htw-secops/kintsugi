using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddKevCallersAndFindingFoundUtc : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FoundUtc",
                schema: "patching",
                table: "host_kev_findings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KevCallers",
                schema: "patching",
                table: "asset_register_settings",
                type: "character varying(5100)",
                maxLength: 5100,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FoundUtc",
                schema: "patching",
                table: "host_kev_findings");

            migrationBuilder.DropColumn(
                name: "KevCallers",
                schema: "patching",
                table: "asset_register_settings");
        }
    }
}
