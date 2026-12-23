using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSnipeItAssetSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "snipe_it_assets",
                schema: "patching",
                columns: table => new
                {
                    AssetId = table.Column<int>(type: "integer", nullable: false),
                    Serial = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    AssetTag = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ModelName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    StatusName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    StatusType = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Archived = table.Column<bool>(type: "boolean", nullable: false),
                    CategoryId = table.Column<int>(type: "integer", nullable: true),
                    CheckedOut = table.Column<bool>(type: "boolean", nullable: false),
                    PulledUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_snipe_it_assets", x => x.AssetId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_snipe_it_assets_Serial",
                schema: "patching",
                table: "snipe_it_assets",
                column: "Serial");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "snipe_it_assets",
                schema: "patching");
        }
    }
}
