using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddHostRunningKernel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // IP-1340. Nullable with no default: a host has no running kernel until its Linux agent reports one. Only a column is
            // added, so a second run is refused by the migrations history, never half-applied.
            migrationBuilder.AddColumn<string>(
                name: "RunningKernel",
                schema: "patching",
                table: "hosts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RunningKernel",
                schema: "patching",
                table: "hosts");
        }
    }
}
