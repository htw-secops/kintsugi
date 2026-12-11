using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddHostRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // IP-1128. Every host already registered is an end-user device until its agent says otherwise, which an agent
            // built with IP-1128 does at its next check-in. The default is the enum's name, not the "" EF generates: Role is
            // stored by name (HostConfiguration), and "" is no HostRole, so every existing row would fail to load.
            migrationBuilder.AddColumn<string>(
                name: "Role",
                schema: "patching",
                table: "hosts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "EndUserDevice");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Role",
                schema: "patching",
                table: "hosts");
        }
    }
}
