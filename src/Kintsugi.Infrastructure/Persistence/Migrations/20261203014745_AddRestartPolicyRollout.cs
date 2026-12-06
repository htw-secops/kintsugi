using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRestartPolicyRollout : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Rollout",
                schema: "patching",
                table: "restart_policy_settings",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                // A saved policy predates the rollout, so it was off everywhere but on hosts with a switch file. "" would
                // not read back as a RestartRollout and would break every read of the settings.
                defaultValue: "Off");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Rollout",
                schema: "patching",
                table: "restart_policy_settings");
        }
    }
}
