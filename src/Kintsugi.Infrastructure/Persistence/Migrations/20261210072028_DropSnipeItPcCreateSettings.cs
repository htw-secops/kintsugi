using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// IP-1138: the Snipe-IT sync no longer creates a PC asset (a PC Snipe lacks is listed "Not in Snipe"), so the two
    /// settings that only served that create go: whether Snipe numbers tags itself, and the status for a new PC asset.
    /// The categories, tablet patterns and fieldset stay, because a matched PC's model change can still create a model.
    /// </summary>
    public partial class DropSnipeItPcCreateSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoIncrementTags",
                schema: "patching",
                table: "snipe_it_settings");

            migrationBuilder.DropColumn(
                name: "NewAssetStatusId",
                schema: "patching",
                table: "snipe_it_settings");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AutoIncrementTags",
                schema: "patching",
                table: "snipe_it_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "NewAssetStatusId",
                schema: "patching",
                table: "snipe_it_settings",
                type: "integer",
                nullable: true);
        }
    }
}
