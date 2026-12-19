using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InstalledFrameworkEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastFrameworkOfferUtc",
                schema: "patching",
                table: "hosts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FrameworkConfirmedUtc",
                schema: "patching",
                table: "host_kev_exposures",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InstalledOnBuild",
                schema: "patching",
                table: "host_update_history",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastFrameworkOfferUtc",
                schema: "patching",
                table: "hosts");

            migrationBuilder.DropColumn(
                name: "FrameworkConfirmedUtc",
                schema: "patching",
                table: "host_kev_exposures");

            migrationBuilder.DropColumn(
                name: "InstalledOnBuild",
                schema: "patching",
                table: "host_update_history");
        }
    }
}
