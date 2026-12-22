using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FalconConnectionState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "InstallEnabled",
                schema: "patching",
                table: "host_security_agents",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ConnectionAlertSent",
                schema: "patching",
                table: "falcon_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "FailedPasses",
                schema: "patching",
                table: "falcon_settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastConnectedUtc",
                schema: "patching",
                table: "falcon_settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastErrorUtc",
                schema: "patching",
                table: "falcon_settings",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InstallEnabled",
                schema: "patching",
                table: "host_security_agents");

            migrationBuilder.DropColumn(
                name: "ConnectionAlertSent",
                schema: "patching",
                table: "falcon_settings");

            migrationBuilder.DropColumn(
                name: "FailedPasses",
                schema: "patching",
                table: "falcon_settings");

            migrationBuilder.DropColumn(
                name: "LastConnectedUtc",
                schema: "patching",
                table: "falcon_settings");

            migrationBuilder.DropColumn(
                name: "LastErrorUtc",
                schema: "patching",
                table: "falcon_settings");
        }
    }
}
