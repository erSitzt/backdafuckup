using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddComputers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "computer_catch_up",
                table: "jobs",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "computer_copy_only",
                table: "jobs",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "computer_exclude_usb_disks",
                table: "jobs",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "computer_low_priority",
                table: "jobs",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "computer_max_mbps",
                table: "jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "computer_mode",
                table: "jobs",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "EntireComputer");

            migrationBuilder.AddColumn<int>(
                name: "computer_wait_online_minutes",
                table: "jobs",
                type: "integer",
                nullable: false,
                defaultValue: 10);

            migrationBuilder.AddColumn<Guid>(
                name: "computer_id",
                table: "agents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "machine_guid",
                table: "agents",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "computers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    native_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    agent_id = table.Column<Guid>(type: "uuid", nullable: true),
                    machine_guid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    smbios_uuid = table.Column<string>(type: "text", nullable: true),
                    bios_serial = table.Column<string>(type: "text", nullable: true),
                    manufacturer = table.Column<string>(type: "text", nullable: true),
                    model = table.Column<string>(type: "text", nullable: true),
                    product_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    os_name = table.Column<string>(type: "text", nullable: true),
                    origin = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    added_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_descriptor = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_computers", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_agents_computer_id",
                table: "agents",
                column: "computer_id");

            migrationBuilder.CreateIndex(
                name: "ix_computers_machine_guid",
                table: "computers",
                column: "machine_guid");

            migrationBuilder.CreateIndex(
                name: "ix_computers_native_id",
                table: "computers",
                column: "native_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "computers");

            migrationBuilder.DropIndex(
                name: "ix_agents_computer_id",
                table: "agents");

            migrationBuilder.DropColumn(
                name: "computer_catch_up",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "computer_copy_only",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "computer_exclude_usb_disks",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "computer_low_priority",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "computer_max_mbps",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "computer_mode",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "computer_wait_online_minutes",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "computer_id",
                table: "agents");

            migrationBuilder.DropColumn(
                name: "machine_guid",
                table: "agents");
        }
    }
}
