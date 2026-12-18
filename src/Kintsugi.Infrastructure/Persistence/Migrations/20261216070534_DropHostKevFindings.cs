using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DropHostKevFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "host_kev_findings",
                schema: "patching");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "host_kev_findings",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AppKey = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    CompliantSinceUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Cve = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DeviceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ExprtRating = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    FindingId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    FirstSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FixedVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    FoundUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    HostId = table.Column<Guid>(type: "uuid", nullable: true),
                    InstalledVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Kb = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    LastSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Product = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Remediation = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Source = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SourceHostname = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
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
    }
}
