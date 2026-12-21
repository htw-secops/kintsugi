using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GuardSignedUserCopies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SignedUserCopiesUtc",
                schema: "patching",
                table: "kev_exposure_refresh",
                type: "timestamp with time zone",
                nullable: true);

            // Cover an existing ledger too, including held products that do
            // not appear in the most recent reading. No change to its age.
            migrationBuilder.Sql("""
                UPDATE patching.kev_exposure_refresh
                SET "SignedUserCopiesUtc" = "SyncedAtUtc"
                WHERE EXISTS (
                    SELECT 1 FROM patching.host_kev_exposures
                    WHERE "ProductsJson" @> '[{"SignedUserCopy":true}]'::jsonb
                );
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_kev_refresh_signed_user_copies",
                schema: "patching",
                table: "kev_exposure_refresh",
                sql: "\"SignedUserCopiesUtc\" IS NULL OR \"SignedUserCopiesUtc\" = \"SyncedAtUtc\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Keep the check and removal in one transaction with no intervening refresh.
            migrationBuilder.Sql("""
                LOCK TABLE patching.kev_exposure_refresh IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM patching.kev_exposure_refresh WHERE "SignedUserCopiesUtc" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Cannot remove signed user copy protection while findings are open or held';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_kev_refresh_signed_user_copies",
                schema: "patching",
                table: "kev_exposure_refresh");

            migrationBuilder.DropColumn(
                name: "SignedUserCopiesUtc",
                schema: "patching",
                table: "kev_exposure_refresh");
        }
    }
}
