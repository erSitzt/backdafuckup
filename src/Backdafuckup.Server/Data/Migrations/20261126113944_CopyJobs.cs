using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class CopyJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "copied_from_id",
                table: "sql_backups",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "copy_job_id",
                table: "sql_backups",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "copy_job_id",
                table: "sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "copied_from_id",
                table: "restore_points",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "copy_job_id",
                table: "restore_points",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "copy_jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    source_job_ids = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    target_repository_id = table.Column<Guid>(type: "uuid", nullable: false),
                    mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    include_sql_backups = table.Column<bool>(type: "boolean", nullable: false),
                    schedule_kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    schedule_time_of_day = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    schedule_days_of_week = table.Column<int>(type: "integer", nullable: false),
                    schedule_time_zone_id = table.Column<string>(type: "text", nullable: false),
                    window = table.Column<string>(type: "jsonb", nullable: true),
                    max_m_bps = table.Column<int>(type: "integer", nullable: true),
                    retention_points = table.Column<int>(type: "integer", nullable: false),
                    retention_weekly = table.Column<int>(type: "integer", nullable: false),
                    retention_monthly = table.Column<int>(type: "integer", nullable: false),
                    retention_yearly = table.Column<int>(type: "integer", nullable: false),
                    created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_run_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_result = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    next_run_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    triggered_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    resume_pending = table.Column<bool>(type: "boolean", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_copy_jobs", x => x.id);
                    table.ForeignKey(
                        name: "fk_copy_jobs_repositories_target_repository_id",
                        column: x => x.target_repository_id,
                        principalTable: "repositories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "copy_job_items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    copy_job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_id = table.Column<Guid>(type: "uuid", nullable: true),
                    target_repository_id = table.Column<Guid>(type: "uuid", nullable: true),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    error = table.Column<string>(type: "text", nullable: true),
                    bytes = table.Column<long>(type: "bigint", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_copy_job_items", x => x.id);
                    table.ForeignKey(
                        name: "fk_copy_job_items_copy_jobs_copy_job_id",
                        column: x => x.copy_job_id,
                        principalTable: "copy_jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_sql_backups_copied_from_id",
                table: "sql_backups",
                column: "copied_from_id");

            migrationBuilder.CreateIndex(
                name: "ix_sql_backups_copy_job_id_vm_native_id_created_utc",
                table: "sql_backups",
                columns: new[] { "copy_job_id", "vm_native_id", "created_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_sessions_copy_job_id_state",
                table: "sessions",
                columns: new[] { "copy_job_id", "state" });

            migrationBuilder.CreateIndex(
                name: "ix_restore_points_copied_from_id",
                table: "restore_points",
                column: "copied_from_id");

            migrationBuilder.CreateIndex(
                name: "ix_restore_points_copy_job_id_vm_native_id_created_utc",
                table: "restore_points",
                columns: new[] { "copy_job_id", "vm_native_id", "created_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_copy_job_items_copy_job_id_kind_source_id",
                table: "copy_job_items",
                columns: new[] { "copy_job_id", "kind", "source_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_copy_job_items_target_repository_id_state",
                table: "copy_job_items",
                columns: new[] { "target_repository_id", "state" });

            migrationBuilder.CreateIndex(
                name: "ix_copy_jobs_name",
                table: "copy_jobs",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_copy_jobs_target_repository_id",
                table: "copy_jobs",
                column: "target_repository_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "copy_job_items");

            migrationBuilder.DropTable(
                name: "copy_jobs");

            migrationBuilder.DropIndex(
                name: "ix_sql_backups_copied_from_id",
                table: "sql_backups");

            migrationBuilder.DropIndex(
                name: "ix_sql_backups_copy_job_id_vm_native_id_created_utc",
                table: "sql_backups");

            migrationBuilder.DropIndex(
                name: "ix_sessions_copy_job_id_state",
                table: "sessions");

            migrationBuilder.DropIndex(
                name: "ix_restore_points_copied_from_id",
                table: "restore_points");

            migrationBuilder.DropIndex(
                name: "ix_restore_points_copy_job_id_vm_native_id_created_utc",
                table: "restore_points");

            migrationBuilder.DropColumn(
                name: "copied_from_id",
                table: "sql_backups");

            migrationBuilder.DropColumn(
                name: "copy_job_id",
                table: "sql_backups");

            migrationBuilder.DropColumn(
                name: "copy_job_id",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "copied_from_id",
                table: "restore_points");

            migrationBuilder.DropColumn(
                name: "copy_job_id",
                table: "restore_points");
        }
    }
}
