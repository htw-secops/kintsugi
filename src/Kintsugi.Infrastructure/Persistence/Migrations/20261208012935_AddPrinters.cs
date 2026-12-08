using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kintsugi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPrinters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "printer_driver_packages",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FileName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    UploadedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_printer_driver_packages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "printers",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Address = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    DriverPackageId = table.Column<Guid>(type: "uuid", nullable: false),
                    DriverName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Color = table.Column<bool>(type: "boolean", nullable: false),
                    Duplex = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Paper = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SecurePrint = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Replaces = table.Column<List<string>>(type: "text[]", nullable: false),
                    Office = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Networks = table.Column<List<string>>(type: "text[]", nullable: false),
                    NetworksActive = table.Column<bool>(type: "boolean", nullable: false),
                    AssignedHostIds = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    Signature = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    CreatedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    UpdatedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_printers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_printers_printer_driver_packages_DriverPackageId",
                        column: x => x.DriverPackageId,
                        principalSchema: "patching",
                        principalTable: "printer_driver_packages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "host_printer_states",
                schema: "patching",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrinterId = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Detail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ReportedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EverInstalled = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_host_printer_states", x => x.Id);
                    table.ForeignKey(
                        name: "FK_host_printer_states_hosts_HostId",
                        column: x => x.HostId,
                        principalSchema: "patching",
                        principalTable: "hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_host_printer_states_printers_PrinterId",
                        column: x => x.PrinterId,
                        principalSchema: "patching",
                        principalTable: "printers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_host_printer_states_HostId_PrinterId",
                schema: "patching",
                table: "host_printer_states",
                columns: new[] { "HostId", "PrinterId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_host_printer_states_PrinterId",
                schema: "patching",
                table: "host_printer_states",
                column: "PrinterId");

            migrationBuilder.CreateIndex(
                name: "IX_printer_driver_packages_Sha256",
                schema: "patching",
                table: "printer_driver_packages",
                column: "Sha256",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_printers_DriverPackageId",
                schema: "patching",
                table: "printers",
                column: "DriverPackageId");

            migrationBuilder.CreateIndex(
                name: "IX_printers_Name",
                schema: "patching",
                table: "printers",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "host_printer_states",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "printers",
                schema: "patching");

            migrationBuilder.DropTable(
                name: "printer_driver_packages",
                schema: "patching");
        }
    }
}
