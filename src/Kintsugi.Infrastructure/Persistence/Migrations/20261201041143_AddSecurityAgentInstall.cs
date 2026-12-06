using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSecurityAgentInstall : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "security_agent_install_jobs",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Platform = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    Error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    FlaggedForIt = table.Column<bool>(type: "boolean", nullable: false),
                    NotBeforeUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastStartedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    InstalledUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    VerifiedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RestartRequired = table.Column<bool>(type: "boolean", nullable: false),
                    InstallerId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_security_agent_install_jobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_security_agent_install_jobs_hosts_HostId",
                        column: x => x.HostId,
                        principalSchema: "patching",
                        principalTable: "hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "security_agent_install_policy",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    InstallsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    MaxInstallsPerHour = table.Column<int>(type: "integer", nullable: false, defaultValue: 20),
                    PinnedVersionWindows = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PinnedVersionMacOs = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PinnedVersionLinux = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProvisioningToken = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ExcludeTerms = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_security_agent_install_policy", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "security_agent_installers",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Platform = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    FileName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    Cached = table.Column<bool>(type: "boolean", nullable: false),
                    RejectedReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CachedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_security_agent_installers", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_security_agent_install_jobs_HostId_CreatedAtUtc",
                schema: "patching",
                table: "security_agent_install_jobs",
                columns: new[] { "HostId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_security_agent_install_jobs_Status",
                schema: "patching",
                table: "security_agent_install_jobs",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_security_agent_installers_Provider_Sha256",
                schema: "patching",
                table: "security_agent_installers",
                columns: new[] { "Provider", "Sha256" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "security_agent_install_jobs",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "security_agent_install_policy",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "security_agent_installers",
                schema: "patching");
        }
    }
}
