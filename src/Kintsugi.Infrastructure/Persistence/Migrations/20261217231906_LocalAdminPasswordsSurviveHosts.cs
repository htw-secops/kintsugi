using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LocalAdminPasswordsSurviveHosts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_local_admin_passwords_hosts_HostId",
                schema: "patching",
                table: "local_admin_passwords");

            migrationBuilder.DropIndex(
                name: "IX_local_admin_passwords_HostId_GenerationId",
                schema: "patching",
                table: "local_admin_passwords");

            migrationBuilder.AlterColumn<Guid>(
                name: "HostId",
                schema: "patching",
                table: "local_admin_passwords",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "HostRemovedUtc",
                schema: "patching",
                table: "local_admin_passwords",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Hostname",
                schema: "patching",
                table: "local_admin_passwords",
                type: "character varying(255)",
                maxLength: 255,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "SerialNumber",
                schema: "patching",
                table: "local_admin_passwords",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            // Rows escrowed before this migration copy their host's serial number and hostname now: the columns are new, and a
            // row is found by serial from here on. Safe to run twice: it only touches rows still blank.
            migrationBuilder.Sql(
                """
                UPDATE patching.local_admin_passwords p
                SET "SerialNumber" = h."SerialNumber", "Hostname" = h."Hostname"
                FROM patching.hosts h
                WHERE h."Id" = p."HostId" AND p."SerialNumber" = '';
                """);

            migrationBuilder.CreateTable(
                name: "local_admin_password_reveals",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: true),
                    SerialNumber = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Hostname = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    AccountName = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    PasswordId = table.Column<Guid>(type: "uuid", nullable: false),
                    GenerationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RevealedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevealedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_local_admin_password_reveals", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_local_admin_passwords_HostId",
                schema: "patching",
                table: "local_admin_passwords",
                column: "HostId");

            migrationBuilder.CreateIndex(
                name: "IX_local_admin_passwords_SerialNumber_GenerationId",
                schema: "patching",
                table: "local_admin_passwords",
                columns: new[] { "SerialNumber", "GenerationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_local_admin_password_reveals_PasswordId",
                schema: "patching",
                table: "local_admin_password_reveals",
                column: "PasswordId");

            migrationBuilder.CreateIndex(
                name: "IX_local_admin_password_reveals_RevealedUtc",
                schema: "patching",
                table: "local_admin_password_reveals",
                column: "RevealedUtc");

            migrationBuilder.AddForeignKey(
                name: "FK_local_admin_passwords_hosts_HostId",
                schema: "patching",
                table: "local_admin_passwords",
                column: "HostId",
                principalSchema: "patching",
                principalTable: "hosts",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_local_admin_passwords_hosts_HostId",
                schema: "patching",
                table: "local_admin_passwords");

            migrationBuilder.DropTable(
                name: "local_admin_password_reveals",
                schema: "patching");

            migrationBuilder.DropIndex(
                name: "IX_local_admin_passwords_HostId",
                schema: "patching",
                table: "local_admin_passwords");

            migrationBuilder.DropIndex(
                name: "IX_local_admin_passwords_SerialNumber_GenerationId",
                schema: "patching",
                table: "local_admin_passwords");

            migrationBuilder.DropColumn(
                name: "HostRemovedUtc",
                schema: "patching",
                table: "local_admin_passwords");

            migrationBuilder.DropColumn(
                name: "Hostname",
                schema: "patching",
                table: "local_admin_passwords");

            migrationBuilder.DropColumn(
                name: "SerialNumber",
                schema: "patching",
                table: "local_admin_passwords");

            migrationBuilder.AlterColumn<Guid>(
                name: "HostId",
                schema: "patching",
                table: "local_admin_passwords",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_local_admin_passwords_HostId_GenerationId",
                schema: "patching",
                table: "local_admin_passwords",
                columns: new[] { "HostId", "GenerationId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_local_admin_passwords_hosts_HostId",
                schema: "patching",
                table: "local_admin_passwords",
                column: "HostId",
                principalSchema: "patching",
                principalTable: "hosts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
