using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddHostLastBoot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // IP-1131. Nullable with no default: an existing host has no boot time until its agent reports one, and the
            // Servers view shows that as unknown. Only a column is added, so a second run is refused by the migrations
            // history, never half-applied.
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastBootUtc",
                schema: "patching",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastBootUtc",
                schema: "patching",
                table: "hosts");
        }
    }
}
