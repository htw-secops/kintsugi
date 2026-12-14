using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddKevVendorProduct : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "KevProduct",
                schema: "patching",
                table: "vulnerabilities",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KevVendorProject",
                schema: "patching",
                table: "vulnerabilities",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "KevProduct",
                schema: "patching",
                table: "vulnerabilities");

            migrationBuilder.DropColumn(
                name: "KevVendorProject",
                schema: "patching",
                table: "vulnerabilities");
        }
    }
}
