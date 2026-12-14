using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddBitLockerRecoveryKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "bitlocker_key_reveals",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    KeyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: true),
                    SerialNumber = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Hostname = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ProtectorId = table.Column<string>(type: "character varying(38)", maxLength: 38, nullable: false),
                    RevealedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevealedBy = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bitlocker_key_reveals", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "bitlocker_recovery_keys",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: true),
                    SerialNumber = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Hostname = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    MountPoint = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    ProtectorId = table.Column<string>(type: "character varying(38)", maxLength: 38, nullable: false),
                    ProtectedPassword = table.Column<string>(type: "text", nullable: false),
                    FirstEscrowedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSeenUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SupersededUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    HostRemovedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastRevealedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastRevealedBy = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bitlocker_recovery_keys", x => x.Id);
                    table.ForeignKey(
                        name: "FK_bitlocker_recovery_keys_hosts_HostId",
                        column: x => x.HostId,
                        principalSchema: "patching",
                        principalTable: "hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_bitlocker_key_reveals_KeyId",
                schema: "patching",
                table: "bitlocker_key_reveals",
                column: "KeyId");

            migrationBuilder.CreateIndex(
                name: "IX_bitlocker_key_reveals_RevealedUtc",
                schema: "patching",
                table: "bitlocker_key_reveals",
                column: "RevealedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_bitlocker_recovery_keys_HostId",
                schema: "patching",
                table: "bitlocker_recovery_keys",
                column: "HostId");

            migrationBuilder.CreateIndex(
                name: "IX_bitlocker_recovery_keys_SerialNumber_ProtectorId",
                schema: "patching",
                table: "bitlocker_recovery_keys",
                columns: new[] { "SerialNumber", "ProtectorId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bitlocker_key_reveals",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "bitlocker_recovery_keys",
                schema: "patching");
        }
    }
}
