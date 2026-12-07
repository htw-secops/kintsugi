using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ConvertRestartDeadlineToHours : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "DeadlineDays",
                schema: "patching",
                table: "restart_policy_settings",
                newName: "DeadlineHours");

            migrationBuilder.RenameColumn(
                name: "DeadlineDays",
                schema: "patching",
                table: "restart_department_rules",
                newName: "DeadlineHours");

            // The saved deadlines were days; the same deadline in hours, so nothing restarts sooner or later than it did.
            migrationBuilder.Sql("""UPDATE patching.restart_policy_settings SET "DeadlineHours" = "DeadlineHours" * 24;""");
            migrationBuilder.Sql("""UPDATE patching.restart_department_rules SET "DeadlineHours" = "DeadlineHours" * 24 WHERE "DeadlineHours" IS NOT NULL;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Back to whole days, rounded up and held to the old two-day floor, which the older code refuses to save below.
            migrationBuilder.Sql("""UPDATE patching.restart_policy_settings SET "DeadlineHours" = GREATEST(2, ("DeadlineHours" + 23) / 24);""");
            migrationBuilder.Sql("""UPDATE patching.restart_department_rules SET "DeadlineHours" = GREATEST(2, ("DeadlineHours" + 23) / 24) WHERE "DeadlineHours" IS NOT NULL;""");

            migrationBuilder.RenameColumn(
                name: "DeadlineHours",
                schema: "patching",
                table: "restart_policy_settings",
                newName: "DeadlineDays");

            migrationBuilder.RenameColumn(
                name: "DeadlineHours",
                schema: "patching",
                table: "restart_department_rules",
                newName: "DeadlineDays");
        }
    }
}
