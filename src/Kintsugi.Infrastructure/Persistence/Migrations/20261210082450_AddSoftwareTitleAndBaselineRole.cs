using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSoftwareTitleAndBaselineRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // IP-1141. Every software title and baseline already stored was written for laptops, so each becomes an end-user
            // one and stops acting on servers; the servers' set starts empty. The default is the enum's name, not the "" EF
            // generates: Role is stored by name (SoftwareTitleConfiguration, BaselineConfiguration), and "" is no HostRole, so
            // every existing row would fail to load. The unique key gains the role, so a servers' title may share a name and
            // platform with an end-user one.
            migrationBuilder.DropIndex(
                name: "IX_software_titles_Name_Platform",
                schema: "patching",
                table: "software_titles");

            migrationBuilder.AddColumn<string>(
                name: "Role",
                schema: "patching",
                table: "software_titles",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "EndUserDevice");

            migrationBuilder.AddColumn<string>(
                name: "Role",
                schema: "patching",
                table: "baselines",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "EndUserDevice");

            migrationBuilder.CreateIndex(
                name: "IX_software_titles_Name_Platform_Role",
                schema: "patching",
                table: "software_titles",
                columns: new[] { "Name", "Platform", "Role" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Fails at the last step if a servers' title shares a name and platform with an end-user one: delete one first.
            migrationBuilder.DropIndex(
                name: "IX_software_titles_Name_Platform_Role",
                schema: "patching",
                table: "software_titles");

            migrationBuilder.DropColumn(
                name: "Role",
                schema: "patching",
                table: "software_titles");

            migrationBuilder.DropColumn(
                name: "Role",
                schema: "patching",
                table: "baselines");

            migrationBuilder.CreateIndex(
                name: "IX_software_titles_Name_Platform",
                schema: "patching",
                table: "software_titles",
                columns: new[] { "Name", "Platform" },
                unique: true);
        }
    }
}
