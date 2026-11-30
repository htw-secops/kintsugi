using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddHostWindowsUpdateDiagnostics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "WuDeferQualityUpdates",
                schema: "patching",
                table: "hosts",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WuDeferQualityUpdatesDays",
                schema: "patching",
                table: "hosts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WuLastDetectUtc",
                schema: "patching",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "WuNoAutoUpdate",
                schema: "patching",
                table: "hosts",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "WuPauseFeatureUpdates",
                schema: "patching",
                table: "hosts",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "WuPauseQualityUpdates",
                schema: "patching",
                table: "hosts",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WuScanAtUtc",
                schema: "patching",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WuScanResultCode",
                schema: "patching",
                table: "hosts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WuScanUpdatesFound",
                schema: "patching",
                table: "hosts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WuTargetReleaseVersion",
                schema: "patching",
                table: "hosts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "WuUseWsusServer",
                schema: "patching",
                table: "hosts",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WuWsusServer",
                schema: "patching",
                table: "hosts",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WuDeferQualityUpdates",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuDeferQualityUpdatesDays",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuLastDetectUtc",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuNoAutoUpdate",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuPauseFeatureUpdates",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuPauseQualityUpdates",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuScanAtUtc",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuScanResultCode",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuScanUpdatesFound",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuTargetReleaseVersion",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuUseWsusServer",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "WuWsusServer",
                schema: "patching",
                table: "hosts");
        }
    }
}
