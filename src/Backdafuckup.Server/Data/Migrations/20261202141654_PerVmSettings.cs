using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class PerVmSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "settings_guest_credential_id",
                table: "job_objects",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "settings_guest_failure_policy",
                table: "job_objects",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "settings_guest_processing",
                table: "job_objects",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "settings_guest_processing_mode",
                table: "job_objects",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "settings_sql_credential_id",
                table: "job_objects",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "settings_sql_excluded_databases",
                table: "job_objects",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "settings_sql_log_backup",
                table: "job_objects",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "settings_sql_log_interval_minutes",
                table: "job_objects",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "settings_sql_snapshot_copy_only",
                table: "job_objects",
                type: "boolean",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_job_objects_settings_guest_credential_id",
                table: "job_objects",
                column: "settings_guest_credential_id");

            migrationBuilder.CreateIndex(
                name: "ix_job_objects_settings_sql_credential_id",
                table: "job_objects",
                column: "settings_sql_credential_id");

            migrationBuilder.AddForeignKey(
                name: "fk_job_objects_credentials_settings_guest_credential_id",
                table: "job_objects",
                column: "settings_guest_credential_id",
                principalTable: "credentials",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_job_objects_credentials_settings_sql_credential_id",
                table: "job_objects",
                column: "settings_sql_credential_id",
                principalTable: "credentials",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_job_objects_credentials_settings_guest_credential_id",
                table: "job_objects");

            migrationBuilder.DropForeignKey(
                name: "fk_job_objects_credentials_settings_sql_credential_id",
                table: "job_objects");

            migrationBuilder.DropIndex(
                name: "ix_job_objects_settings_guest_credential_id",
                table: "job_objects");

            migrationBuilder.DropIndex(
                name: "ix_job_objects_settings_sql_credential_id",
                table: "job_objects");

            migrationBuilder.DropColumn(
                name: "settings_guest_credential_id",
                table: "job_objects");

            migrationBuilder.DropColumn(
                name: "settings_guest_failure_policy",
                table: "job_objects");

            migrationBuilder.DropColumn(
                name: "settings_guest_processing",
                table: "job_objects");

            migrationBuilder.DropColumn(
                name: "settings_guest_processing_mode",
                table: "job_objects");

            migrationBuilder.DropColumn(
                name: "settings_sql_credential_id",
                table: "job_objects");

            migrationBuilder.DropColumn(
                name: "settings_sql_excluded_databases",
                table: "job_objects");

            migrationBuilder.DropColumn(
                name: "settings_sql_log_backup",
                table: "job_objects");

            migrationBuilder.DropColumn(
                name: "settings_sql_log_interval_minutes",
                table: "job_objects");

            migrationBuilder.DropColumn(
                name: "settings_sql_snapshot_copy_only",
                table: "job_objects");
        }
    }
}
