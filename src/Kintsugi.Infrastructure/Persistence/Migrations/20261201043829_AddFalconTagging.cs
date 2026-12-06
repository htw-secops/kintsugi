using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFalconTagging : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "falcon_tag_policy",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    ThresholdDays = table.Column<int>(type: "integer", nullable: false, defaultValue: 7),
                    MaxPercent = table.Column<int>(type: "integer", nullable: false, defaultValue: 10),
                    ConfirmCompliantHours = table.Column<int>(type: "integer", nullable: false, defaultValue: 24),
                    LastRunUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastRunTagged = table.Column<int>(type: "integer", nullable: true),
                    LastRunUntagged = table.Column<int>(type: "integer", nullable: true),
                    LastProblem = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    LastProblemUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_falcon_tag_policy", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "host_falcon_tags",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: false),
                    NonCompliantSinceUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompliantSinceUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    TaggedDeviceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    TaggedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_host_falcon_tags", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_host_falcon_tags_HostId",
                schema: "patching",
                table: "host_falcon_tags",
                column: "HostId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "falcon_tag_policy",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "host_falcon_tags",
                schema: "patching");
        }
    }
}
