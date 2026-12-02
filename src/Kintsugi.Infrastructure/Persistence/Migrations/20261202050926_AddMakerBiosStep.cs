using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMakerBiosStep : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "InstallMakerBios",
                schema: "patching",
                table: "device_investigation_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // The maker BIOS step goes in as step 2, so the system repair is now 3 and the repair install 4. A device whose
            // last step was one of those carries on from where it was rather than repeating it (or skipping it).
            migrationBuilder.Sql("""UPDATE patching.device_investigations SET "Rung" = "Rung" + 1 WHERE "Rung" >= 2;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""UPDATE patching.device_investigations SET "Rung" = "Rung" - 1 WHERE "Rung" >= 3;""");

            migrationBuilder.DropColumn(
                name: "InstallMakerBios",
                schema: "patching",
                table: "device_investigation_settings");
        }
    }
}
