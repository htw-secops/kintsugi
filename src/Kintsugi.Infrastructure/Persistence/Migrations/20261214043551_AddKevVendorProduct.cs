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
                name: "KevName",
                schema: "patching",
                table: "vulnerabilities",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KevProduct",
                schema: "patching",
                table: "vulnerabilities",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KevVendorProject",
                schema: "patching",
                table: "vulnerabilities",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "KevName",
                schema: "patching",
                table: "vulnerabilities");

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
