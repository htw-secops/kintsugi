using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFalconLastSuccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastSuccessUtc",
                schema: "patching",
                table: "falcon_settings",
                type: "timestamp with time zone",
                nullable: true);

            // A sync that worked before this column existed is its own last success; a failed one has none to copy.
            migrationBuilder.Sql(
                "UPDATE patching.falcon_settings SET \"LastSuccessUtc\" = \"LastSyncUtc\" WHERE \"LastSyncStatus\" = 'ok';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastSuccessUtc",
                schema: "patching",
                table: "falcon_settings");
        }
    }
}
