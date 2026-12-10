using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class ManagedProxyVms : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "managed_address",
                table: "proxies",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "managed_compute_resource_id",
                table: "proxies",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "managed_connection_id",
                table: "proxies",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "managed_datacenter_id",
                table: "proxies",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "managed_error",
                table: "proxies",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "managed_image_version",
                table: "proxies",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "managed_last_used_utc",
                table: "proxies",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "managed_seed_file",
                table: "proxies",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "managed_state",
                table: "proxies",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "managed_vm_id",
                table: "proxies",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "managed_proxies",
                table: "connections",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_proxies_managed_connection_id",
                table: "proxies",
                column: "managed_connection_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_proxies_managed_connection_id",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_address",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_compute_resource_id",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_connection_id",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_datacenter_id",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_error",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_image_version",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_last_used_utc",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_seed_file",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_state",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_vm_id",
                table: "proxies");

            migrationBuilder.DropColumn(
                name: "managed_proxies",
                table: "connections");
        }
    }
}
