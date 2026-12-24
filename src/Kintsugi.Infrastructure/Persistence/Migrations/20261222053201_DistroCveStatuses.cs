using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DistroCveStatuses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "distro_cve_statuses",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CveId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Distro = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Release = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SourcePackage = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FixedVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    FetchedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_distro_cve_statuses", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_distro_cve_statuses_CveId_Distro_Release_SourcePackage",
                schema: "patching",
                table: "distro_cve_statuses",
                columns: new[] { "CveId", "Distro", "Release", "SourcePackage" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "distro_cve_statuses",
                schema: "patching");
        }
    }
}
