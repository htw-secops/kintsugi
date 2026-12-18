using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    public partial class StoreFullOsvAdvisories : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "CveIds",
                schema: "patching",
                table: "osv_advisories",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(1024)",
                oldMaxLength: 1024);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A previous application release can read text. Never truncate the cache to
            // force a schema downgrade when it already contains a longer advisory.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM patching.osv_advisories WHERE length("CveIds") > 1024) THEN
                        RAISE EXCEPTION 'Cannot narrow OSV advisory lists without losing CVE identifiers';
                    END IF;
                END $$;
                """);
            migrationBuilder.AlterColumn<string>(
                name: "CveIds",
                schema: "patching",
                table: "osv_advisories",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "text");
        }
    }
}
