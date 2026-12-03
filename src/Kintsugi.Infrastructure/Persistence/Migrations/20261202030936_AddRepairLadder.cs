using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRepairLadder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Escalated",
                schema: "patching",
                table: "device_investigations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "EscalatedBecause",
                schema: "patching",
                table: "device_investigations",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Rung",
                schema: "patching",
                table: "device_investigations",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Investigations before the ladder asked for its first step (the device updates, IP-1005), so a device among them
            // that keeps crashing goes on to the second step rather than repeating the first. Each was alerted already.
            migrationBuilder.Sql("""UPDATE patching.device_investigations SET "Rung" = 1;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Escalated",
                schema: "patching",
                table: "device_investigations");

            migrationBuilder.DropColumn(
                name: "EscalatedBecause",
                schema: "patching",
                table: "device_investigations");

            migrationBuilder.DropColumn(
                name: "Rung",
                schema: "patching",
                table: "device_investigations");
        }
    }
}
