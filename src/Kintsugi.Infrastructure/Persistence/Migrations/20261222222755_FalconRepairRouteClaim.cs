using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FalconRepairRouteClaim : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UninstallClaimedUtc",
                schema: "patching",
                table: "falcon_repair_routes",
                type: "timestamp with time zone",
                nullable: true);

            // xmin is Postgres' own row-version system column: it exists on every table, so there is nothing to add (the model maps it as the concurrency token).
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UninstallClaimedUtc",
                schema: "patching",
                table: "falcon_repair_routes");

        }
    }
}
