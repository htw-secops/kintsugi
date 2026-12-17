using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLocalAdminLaps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "host_local_admins",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: false),
                    Eligible = table.Column<bool>(type: "boolean", nullable: false),
                    State = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Account = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    LastRotatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Proof = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    ConsolePath = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    LocalAdmins = table.Column<List<string>>(type: "text[]", nullable: false),
                    LegacyPresent = table.Column<List<string>>(type: "text[]", nullable: false),
                    RotateDueUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastReportUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ConfirmedGenerationId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_host_local_admins", x => x.Id);
                    table.ForeignKey(
                        name: "FK_host_local_admins_hosts_HostId",
                        column: x => x.HostId,
                        principalSchema: "patching",
                        principalTable: "hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "laps_settings",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PilotHostIds = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    AccountName = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    RetireAccounts = table.Column<List<string>>(type: "text[]", nullable: false),
                    AllowRetire = table.Column<bool>(type: "boolean", nullable: false),
                    RotateAfterDays = table.Column<int>(type: "integer", nullable: false),
                    RotateAfterRevealHours = table.Column<int>(type: "integer", nullable: false),
                    KmsKeyVersion = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    PublicKeyPem = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    KeyAlgorithm = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PolicySignature = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    UpdatedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_laps_settings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "local_admin_passwords",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: false),
                    GenerationId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccountName = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    KeyVersion = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Ciphertext = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ConfirmedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_local_admin_passwords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_local_admin_passwords_hosts_HostId",
                        column: x => x.HostId,
                        principalSchema: "patching",
                        principalTable: "hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_host_local_admins_HostId",
                schema: "patching",
                table: "host_local_admins",
                column: "HostId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_local_admin_passwords_HostId_GenerationId",
                schema: "patching",
                table: "local_admin_passwords",
                columns: new[] { "HostId", "GenerationId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "host_local_admins",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "laps_settings",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "local_admin_passwords",
                schema: "patching");
        }
    }
}
