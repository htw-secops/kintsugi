using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InstalledApplicationPublisher : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Publisher",
                schema: "patching",
                table: "installed_applications",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<System.DateTimeOffset>(
                name: "RetainedPackagesUtc",
                schema: "patching",
                table: "software_inventory_receipts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WindowsPackagesJson",
                schema: "patching",
                table: "software_inventory_receipts",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WindowsPackagesJson",
                schema: "patching",
                table: "software_inventory_receipts");

            migrationBuilder.DropColumn(
                name: "RetainedPackagesUtc",
                schema: "patching",
                table: "software_inventory_receipts");

            migrationBuilder.DropColumn(
                name: "Publisher",
                schema: "patching",
                table: "installed_applications");
        }
    }
}
