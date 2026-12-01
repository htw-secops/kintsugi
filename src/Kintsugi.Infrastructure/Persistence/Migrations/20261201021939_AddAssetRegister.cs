using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAssetRegister : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DiskEncryption",
                schema: "patching",
                table: "hosts",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "asset_records",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SerialNumber = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    AssetTag = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Status = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    StatusSince = table.Column<DateOnly>(type: "date", nullable: true),
                    Site = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Office = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    OfficeLeaderShortName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    DeviceType = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RefreshDue = table.Column<DateOnly>(type: "date", nullable: true),
                    WarrantyEnd = table.Column<DateOnly>(type: "date", nullable: true),
                    AssetUrl = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    RegisterUrl = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ChecksJson = table.Column<string>(type: "text", nullable: false),
                    WorkflowsJson = table.Column<string>(type: "text", nullable: false),
                    ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_asset_records", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "asset_register_settings",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    EndpointUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    HealthAudience = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    HealthCallers = table.Column<string>(type: "character varying(5100)", maxLength: 5100, nullable: false, defaultValue: ""),
                    LastPullUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastPullStatus = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    LastPullCount = table.Column<int>(type: "integer", nullable: true),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_asset_register_settings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_asset_records_SerialNumber",
                schema: "patching",
                table: "asset_records",
                column: "SerialNumber",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "asset_records",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "asset_register_settings",
                schema: "patching");

            migrationBuilder.DropColumn(
                name: "DiskEncryption",
                schema: "patching",
                table: "hosts");
        }
    }
}
