using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFalconKevFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "falcon_settings",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    ClientId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ClientSecret = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ApiBaseUrl = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    GraceHours = table.Column<int>(type: "integer", nullable: false, defaultValue: 48),
                    LastSyncUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSyncStatus = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    LastSyncFindings = table.Column<int>(type: "integer", nullable: true),
                    LastSyncUnmatched = table.Column<int>(type: "integer", nullable: true),
                    LastSyncStale = table.Column<int>(type: "integer", nullable: true),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_falcon_settings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "host_kev_findings",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Source = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    FindingId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: true),
                    Cve = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Kb = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Remediation = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    DeviceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SourceHostname = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    FirstSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompliantSinceUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_host_kev_findings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_host_kev_findings_hosts_HostId",
                        column: x => x.HostId,
                        principalSchema: "patching",
                        principalTable: "hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_host_kev_findings_HostId",
                schema: "patching",
                table: "host_kev_findings",
                column: "HostId");

            migrationBuilder.CreateIndex(
                name: "IX_host_kev_findings_Source_FindingId",
                schema: "patching",
                table: "host_kev_findings",
                columns: new[] { "Source", "FindingId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "falcon_settings",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "host_kev_findings",
                schema: "patching");
        }
    }
}
