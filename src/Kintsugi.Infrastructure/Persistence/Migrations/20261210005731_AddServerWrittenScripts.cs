using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddServerWrittenScripts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "server_written_scripts",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Platform = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_server_written_scripts", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_server_written_scripts_Sha256",
                schema: "patching",
                table: "server_written_scripts",
                column: "Sha256",
                unique: true);

            // Texts production's package-manager buckets have been signed on, each matched to a build's output by running
            // that build's PackageManagerCatalog.CurrentScriptFor. The first five were live until 10 Dec 2026 12:11 AEDT:
            // winget as main wrote it from 1e3649b0 (27 Nov) to 8ea6f5c2 (9 Dec); Homebrew, Chocolatey, Flatpak and Snap
            // as f532c5a4 (19 Nov) wrote them. Then an administrator took and signed main 2e3633d0's (the next six,
            // App Store's unchanged), which are live as this table is made. Without them the first deploy would leave
            // every bucket waiting for a person.
            migrationBuilder.Sql(@"
                INSERT INTO patching.server_written_scripts (""Id"", ""Sha256"", ""Platform"", ""CreatedAtUtc"") VALUES
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a01', '861b21b65699a9252e8c799aaa9ab224ed4a99e68fa23232cfc82add1f62a3c9', 'pm:winget', TIMESTAMPTZ '2026-11-27 01:51:00+00'),
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a02', '51be258fede7b63a13aa0c07a3a06c60f96d0546ada70fcb96643c3e72715ab2', 'pm:Homebrew', TIMESTAMPTZ '2026-11-19 04:41:00+00'),
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a03', '0c086048d33ba6e814865cb17ab73875bdfd8911ecf35844196fcca9e78b05ab', 'pm:Chocolatey', TIMESTAMPTZ '2026-11-19 04:41:00+00'),
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a04', 'a6082f3ac6ce8d183a679ef9ec92d0317dbad6bbc1ccbc9b7ca0d0a5b6bee316', 'pm:Flatpak', TIMESTAMPTZ '2026-11-19 04:41:00+00'),
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a05', 'efe1d1b2eab0c26783e935476c83774a8bc8d546f4fe7bdcdcb769d2b6e9c9bc', 'pm:Snap', TIMESTAMPTZ '2026-11-19 04:41:00+00'),
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a06', '488a34453927206fa7f74861db67172137e7d57134f10ced811c172dcf7017fe', 'pm:winget', TIMESTAMPTZ '2026-12-10 00:06:27+00'),
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a07', '28c5866dfbe85f51625a45a51756ee4bb14f9c15be11b2b00ea4ffee7a8d63dd', 'pm:Homebrew', TIMESTAMPTZ '2026-12-10 00:06:27+00'),
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a08', 'dce7bb24c8d6c1a223d24cee4e33e5db45ae5905ebcc84558a5b5f0835fe5162', 'pm:Chocolatey', TIMESTAMPTZ '2026-12-10 00:06:27+00'),
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a09', '46d5c9c69565876aa023b99db1920f20abe2cf8bb0e13ecc57ed71b48c815117', 'pm:Flatpak', TIMESTAMPTZ '2026-12-10 00:06:27+00'),
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a10', '18c939c0582d167d9c9f1b8a677c54848d27f139e2bf84133c905d6f9af433f9', 'pm:Snap', TIMESTAMPTZ '2026-12-10 00:06:27+00'),
                ('6f1c2b1e-5a0d-4c5e-9a51-0d6c1e0b9a11', '67411d3801e3554ca3eebe9bfd3deddfcc7ffac5b01ab561c61a50fe65c18c89', 'pm:App Store', TIMESTAMPTZ '2026-12-10 00:06:27+00');
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "server_written_scripts",
                schema: "patching");
        }
    }
}
