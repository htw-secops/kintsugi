using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SetWindowsPatchBaselineDecember2026 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // December 2026's cumulative update, KB5135566 (Patch Tuesday, the 8th), takes 26100, 26200 and 26300 to
            // revision 10248 alike: Microsoft's release notes are titled "OS Builds 26300.10248, 26200.10248 and
            // 26100.10248". Same form as November's row in AddWindowsPatchBaselines: midnight UTC on the release day,
            // grace left at 14 days. Without this, November's row stops vouching after BaselineCurrentDays
            // (WindowsPatchCompliance) and every Windows host reads UNKNOWN from 22 December.
            migrationBuilder.Sql(@"
                UPDATE patching.windows_patch_baselines
                SET ""MinUbr"" = 10248, ""EffectiveFromUtc"" = TIMESTAMPTZ '2026-12-08 00:00:00+00', ""UpdatedAtUtc"" = now()
                WHERE ""Build"" IN ('26100', '26200', '26300');
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Back to November 2026 (KB5132061, revision 9974), exactly as AddWindowsPatchBaselines seeded it.
            migrationBuilder.Sql(@"
                UPDATE patching.windows_patch_baselines
                SET ""MinUbr"" = 9974, ""EffectiveFromUtc"" = TIMESTAMPTZ '2026-11-10 00:00:00+00', ""UpdatedAtUtc"" = NULL
                WHERE ""Build"" IN ('26100', '26200', '26300');
            ");
        }
    }
}
