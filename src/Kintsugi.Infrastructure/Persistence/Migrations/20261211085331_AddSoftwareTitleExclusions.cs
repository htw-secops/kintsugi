using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSoftwareTitleExclusions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // IP-1179. Every existing title gets no exclusions, so each keeps exactly the hosts it had. The default is an
            // empty array, never NULL, which a NOT NULL column on a table with rows would refuse.
            migrationBuilder.AddColumn<List<Guid>>(
                name: "ExcludedHostIds",
                schema: "patching",
                table: "software_titles",
                type: "uuid[]",
                nullable: false,
                defaultValueSql: "'{}'::uuid[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExcludedHostIds",
                schema: "patching",
                table: "software_titles");
        }
    }
}
