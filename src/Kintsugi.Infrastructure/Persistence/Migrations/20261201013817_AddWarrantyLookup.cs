using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWarrantyLookup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WarrantyCheckedUtc",
                schema: "patching",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WarrantyEndsUtc",
                schema: "patching",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WarrantySource",
                schema: "patching",
                table: "hosts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "warranty_settings",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    HpClientId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    HpClientSecret = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    SurfaceTenantId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SurfaceClientId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SurfaceClientSecret = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    SurfaceSubscriptionKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    SnipeItUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    SnipeItToken = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    SurfaceEnrolledUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastRunUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastRunSummary = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_warranty_settings", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "warranty_settings",
                schema: "patching");

            migrationBuilder.DropColumn(
                name: "WarrantyCheckedUtc",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WarrantyEndsUtc",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WarrantySource",
                schema: "patching",
                table: "hosts");
        }
    }
}
