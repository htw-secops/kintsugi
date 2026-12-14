using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSnipeItSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "snipe_it_settings",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Url = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Token = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    DryRun = table.Column<bool>(type: "boolean", nullable: false),
                    AllowNextRun = table.Column<bool>(type: "boolean", nullable: false),
                    AutoIncrementTags = table.Column<bool>(type: "boolean", nullable: false),
                    NewAssetStatusId = table.Column<int>(type: "integer", nullable: true),
                    LaptopCategoryId = table.Column<int>(type: "integer", nullable: true),
                    DesktopCategoryId = table.Column<int>(type: "integer", nullable: true),
                    TabletCategoryId = table.Column<int>(type: "integer", nullable: true),
                    FieldsetId = table.Column<int>(type: "integer", nullable: true),
                    FieldMapJson = table.Column<string>(type: "text", nullable: false),
                    TabletPatternsJson = table.Column<string>(type: "text", nullable: false),
                    LastRunUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastRunJson = table.Column<string>(type: "text", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_snipe_it_settings", x => x.Id);
                });

            // One Snipe-IT connection (IP-1136): the warranty lookup's stored address and token move here, so the
            // warranty fallback and the asset sync present the same token. The new row is switched off, in dry run,
            // with nothing mapped and the script's tablet patterns. The warranty_settings columns are left as they are
            // (no longer read) so the copy can be checked after deploy; a later migration drops them.
            migrationBuilder.Sql(@"
INSERT INTO patching.snipe_it_settings
    (""Id"", ""Url"", ""Token"", ""Enabled"", ""DryRun"", ""AllowNextRun"", ""AutoIncrementTags"",
     ""FieldMapJson"", ""TabletPatternsJson"", ""CreatedAtUtc"")
SELECT gen_random_uuid(), w.""SnipeItUrl"", w.""SnipeItToken"", false, true, false, false,
       '{}',
       '[""Surface Pro"",""Surface Pro 10 for Business"",""Surface Pro 10 with 5G for Business"",""Surface Pro 4"",""Surface Pro 7"",""Surface Pro 7+"",""Surface Pro 8"",""Surface Pro 9""]',
       now()
FROM (SELECT ""SnipeItUrl"", ""SnipeItToken"" FROM patching.warranty_settings
      WHERE ""SnipeItUrl"" IS NOT NULL OR ""SnipeItToken"" IS NOT NULL
      ORDER BY ""CreatedAtUtc"" LIMIT 1) w;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "snipe_it_settings",
                schema: "patching");
        }
    }
}
