using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddVulnCheckKev : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "VulnCheckAddedUtc",
                schema: "patching",
                table: "vulnerabilities",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VulnCheckEvidence",
                schema: "patching",
                table: "vulnerabilities",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VulnCheckName",
                schema: "patching",
                table: "vulnerabilities",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VulnCheckProduct",
                schema: "patching",
                table: "vulnerabilities",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VulnCheckShortDescription",
                schema: "patching",
                table: "vulnerabilities",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VulnCheckVendorProject",
                schema: "patching",
                table: "vulnerabilities",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "VulnCheckAddedUtc",
                schema: "patching",
                table: "vulnerabilities");

            migrationBuilder.DropColumn(
                name: "VulnCheckEvidence",
                schema: "patching",
                table: "vulnerabilities");

            migrationBuilder.DropColumn(
                name: "VulnCheckName",
                schema: "patching",
                table: "vulnerabilities");

            migrationBuilder.DropColumn(
                name: "VulnCheckProduct",
                schema: "patching",
                table: "vulnerabilities");

            migrationBuilder.DropColumn(
                name: "VulnCheckShortDescription",
                schema: "patching",
                table: "vulnerabilities");

            migrationBuilder.DropColumn(
                name: "VulnCheckVendorProject",
                schema: "patching",
                table: "vulnerabilities");
        }
    }
}
