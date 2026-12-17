using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SeedMoreManagedApplications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // More applications that another tool owns (see SeedDefaultManagedApplications, same rules): two
            // endpoint agents and Windows' own cumulative updates, which no upgrade script can or should handle.
            // They failed "Could not generate an upgrade script" on every host that has them. A name an administrator
            // already marked keeps its owner.
            migrationBuilder.Sql(@"
                INSERT INTO patching.managed_owners (""Id"", ""Name"", ""NormalizedName"", ""CreatedAtUtc"")
                SELECT gen_random_uuid(), 'Atera', 'atera', now()
                WHERE NOT EXISTS (SELECT 1 FROM patching.managed_owners WHERE ""NormalizedName"" = 'atera');
                INSERT INTO patching.managed_owners (""Id"", ""Name"", ""NormalizedName"", ""CreatedAtUtc"")
                SELECT gen_random_uuid(), 'Windows Update', 'windows update', now()
                WHERE NOT EXISTS (SELECT 1 FROM patching.managed_owners WHERE ""NormalizedName"" = 'windows update');
                INSERT INTO patching.managed_owners (""Id"", ""Name"", ""NormalizedName"", ""CreatedAtUtc"")
                SELECT gen_random_uuid(), 'NinjaOne', 'ninjaone', now()
                WHERE NOT EXISTS (SELECT 1 FROM patching.managed_owners WHERE ""NormalizedName"" = 'ninjaone');
                INSERT INTO patching.managed_applications (""Id"", ""ApplicationName"", ""NormalizedName"", ""Owner"", ""CreatedAtUtc"")
                SELECT gen_random_uuid(), 'NinjaRMMAgent', 'ninjarmmagent', 'NinjaOne', now()
                WHERE NOT EXISTS (SELECT 1 FROM patching.managed_applications WHERE ""NormalizedName"" = 'ninjarmmagent');
                INSERT INTO patching.managed_applications (""Id"", ""ApplicationName"", ""NormalizedName"", ""Owner"", ""CreatedAtUtc"")
                SELECT gen_random_uuid(), 'AteraAgent', 'ateraagent', 'Atera', now()
                WHERE NOT EXISTS (SELECT 1 FROM patching.managed_applications WHERE ""NormalizedName"" = 'ateraagent');
                INSERT INTO patching.managed_applications (""Id"", ""ApplicationName"", ""NormalizedName"", ""Owner"", ""CreatedAtUtc"")
                SELECT gen_random_uuid(), 'Update for x64-based Windows Systems*', 'update for x64-based windows systems*', 'Windows Update', now()
                WHERE NOT EXISTS (SELECT 1 FROM patching.managed_applications WHERE ""NormalizedName"" = 'update for x64-based windows systems*')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Only the rows this migration added: the same name AND the owner it gave. The owners stay on the list,
            // as in SeedDefaultManagedApplications.
            migrationBuilder.Sql(@"
                DELETE FROM patching.managed_applications AS a
                USING (VALUES
                    ('ninjarmmagent', 'NinjaOne'),
                    ('ateraagent', 'Atera'),
                    ('update for x64-based windows systems*', 'Windows Update')
                ) AS seed (""NormalizedName"", ""Owner"")
                WHERE a.""NormalizedName"" = seed.""NormalizedName"" AND a.""Owner"" = seed.""Owner"";");
        }
    }
}
