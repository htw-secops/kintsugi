using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRestartPolicySettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "restart_department_rules",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Department = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Treatment = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DeadlineDays = table.Column<int>(type: "integer", nullable: true),
                    AdvanceNoticeHours = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_restart_department_rules", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "restart_policy_settings",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DeadlineDays = table.Column<int>(type: "integer", nullable: false),
                    QuietHours = table.Column<string>(type: "character varying(11)", maxLength: 11, nullable: false),
                    SnoozeOptions = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    BusyExtensionHours = table.Column<int>(type: "integer", nullable: false),
                    FinalWarningMinutes = table.Column<int>(type: "integer", nullable: false),
                    CountdownMinutes = table.Column<int>(type: "integer", nullable: false),
                    DeferDuringCalls = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_restart_policy_settings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_restart_department_rules_Department",
                schema: "patching",
                table: "restart_department_rules",
                column: "Department",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "restart_department_rules",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "restart_policy_settings",
                schema: "patching");
        }
    }
}
