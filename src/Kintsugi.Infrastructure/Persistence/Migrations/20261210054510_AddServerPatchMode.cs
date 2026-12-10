using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddServerPatchMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // IP-1130. Every host already registered starts in Manual: a server patches nothing until an administrator
            // says so. The default is the enum's name, not the "" EF generates, for AddHostRole's reason: PatchMode is
            // stored by name (HostConfiguration), and "" is no ServerPatchMode, so every existing row would fail to load.
            // Only columns are added, so a second run is refused by the migrations history, never half-applied.
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastServerRunFinishedUtc",
                schema: "patching",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PatchMode",
                schema: "patching",
                table: "hosts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Manual");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PatchRunRequestedUtc",
                schema: "patching",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PatchWindowDay",
                schema: "patching",
                table: "hosts",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PatchWindowHours",
                schema: "patching",
                table: "hosts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "PatchWindowStart",
                schema: "patching",
                table: "hosts",
                type: "time without time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PatchWindowTimeZone",
                schema: "patching",
                table: "hosts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastServerRunFinishedUtc",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "PatchMode",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "PatchRunRequestedUtc",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "PatchWindowDay",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "PatchWindowHours",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "PatchWindowStart",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "PatchWindowTimeZone",
                schema: "patching",
                table: "hosts");
        }
    }
}
