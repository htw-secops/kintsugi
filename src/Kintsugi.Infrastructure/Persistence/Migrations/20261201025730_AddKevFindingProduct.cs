using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddKevFindingProduct : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AppKey",
                schema: "patching",
                table: "host_kev_findings",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FixedVersion",
                schema: "patching",
                table: "host_kev_findings",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InstalledVersion",
                schema: "patching",
                table: "host_kev_findings",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Product",
                schema: "patching",
                table: "host_kev_findings",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AppKey",
                schema: "patching",
                table: "host_kev_findings");

            migrationBuilder.DropColumn(
                name: "FixedVersion",
                schema: "patching",
                table: "host_kev_findings");

            migrationBuilder.DropColumn(
                name: "InstalledVersion",
                schema: "patching",
                table: "host_kev_findings");

            migrationBuilder.DropColumn(
                name: "Product",
                schema: "patching",
                table: "host_kev_findings");
        }
    }
}
