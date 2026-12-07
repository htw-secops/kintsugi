using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWindowsDiskCleanup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The saved row gets the clean-up switched off, with NinjaOne's numbers ready for when it is switched on: 10 GB,
            // profiles unused for 15 days, Downloads untouched for 30. The model sets no default (HasDefaultValue(true) would
            // make EF leave a false out of an INSERT), so these are set here by hand, as the entity's initialisers set them for a
            // new row (PatchingPolicySettings).
            migrationBuilder.AddColumn<bool>(
                name: "WindowsDiskCleanupDeleteOldDownloads",
                schema: "patching",
                table: "patching_policy_settings",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "WindowsDiskCleanupDeleteProfiles",
                schema: "patching",
                table: "patching_policy_settings",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "WindowsDiskCleanupDownloadsDays",
                schema: "patching",
                table: "patching_policy_settings",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<bool>(
                name: "WindowsDiskCleanupEnabled",
                schema: "patching",
                table: "patching_policy_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "WindowsDiskCleanupFreeSpaceGb",
                schema: "patching",
                table: "patching_policy_settings",
                type: "integer",
                nullable: false,
                defaultValue: 10);

            migrationBuilder.AddColumn<int>(
                name: "WindowsDiskCleanupProfileDays",
                schema: "patching",
                table: "patching_policy_settings",
                type: "integer",
                nullable: false,
                defaultValue: 15);

            migrationBuilder.AddColumn<bool>(
                name: "WindowsDiskCleanupRemoveOrphanFolders",
                schema: "patching",
                table: "patching_policy_settings",
                type: "boolean",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WindowsDiskCleanupDeleteOldDownloads",
                schema: "patching",
                table: "patching_policy_settings");

            migrationBuilder.DropColumn(
                name: "WindowsDiskCleanupDeleteProfiles",
                schema: "patching",
                table: "patching_policy_settings");

            migrationBuilder.DropColumn(
                name: "WindowsDiskCleanupDownloadsDays",
                schema: "patching",
                table: "patching_policy_settings");

            migrationBuilder.DropColumn(
                name: "WindowsDiskCleanupEnabled",
                schema: "patching",
                table: "patching_policy_settings");

            migrationBuilder.DropColumn(
                name: "WindowsDiskCleanupFreeSpaceGb",
                schema: "patching",
                table: "patching_policy_settings");

            migrationBuilder.DropColumn(
                name: "WindowsDiskCleanupProfileDays",
                schema: "patching",
                table: "patching_policy_settings");

            migrationBuilder.DropColumn(
                name: "WindowsDiskCleanupRemoveOrphanFolders",
                schema: "patching",
                table: "patching_policy_settings");
        }
    }
}
