using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddManageWindowsUpdate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // False for the saved row: no PC's Windows Update policy changes until an administrator switches it on.
            migrationBuilder.AddColumn<bool>(
                name: "ManageWindowsUpdate",
                schema: "patching",
                table: "patching_policy_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ManageWindowsUpdate",
                schema: "patching",
                table: "patching_policy_settings");
        }
    }
}
