using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ClearUndeliveredRemovalRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Until this release the check-in answer carried removalRequested only inside "host", while every agent
            // reads it at the top level (RegisterHostResponse in each agent), so no removal ever reached an agent and
            // removed hosts kept checking in, hidden. CreateHostResult now puts it where the agents read it, so every
            // request still set would uninstall a machine an administrator removed weeks ago at its next check-in.
            // Clear them first: those rows stay removed (DeletedAtUtc is untouched) and are simply never told to go.
            // Migrations run before the API serves (Program.cs, ApplyMigrationsAsync), so no check-in sees one.
            migrationBuilder.Sql(@"UPDATE patching.hosts SET ""RemovalRequested"" = false WHERE ""RemovalRequested"";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Deliberately nothing: setting the flags again would uninstall every one of those machines at once.
        }
    }
}
