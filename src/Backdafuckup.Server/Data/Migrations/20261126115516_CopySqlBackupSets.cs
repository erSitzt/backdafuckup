using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class CopySqlBackupSets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_sql_backup_sets_backup_set_uuid",
                table: "sql_backup_sets");

            migrationBuilder.AddColumn<Guid>(
                name: "copy_job_id",
                table: "sql_backup_sets",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_sql_backup_sets_backup_set_uuid",
                table: "sql_backup_sets",
                column: "backup_set_uuid",
                unique: true,
                filter: "copy_job_id IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_sql_backup_sets_backup_set_uuid_copy_job_id",
                table: "sql_backup_sets",
                columns: new[] { "backup_set_uuid", "copy_job_id" },
                unique: true,
                filter: "copy_job_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_sql_backup_sets_backup_set_uuid",
                table: "sql_backup_sets");

            migrationBuilder.DropIndex(
                name: "ix_sql_backup_sets_backup_set_uuid_copy_job_id",
                table: "sql_backup_sets");

            migrationBuilder.DropColumn(
                name: "copy_job_id",
                table: "sql_backup_sets");

            migrationBuilder.CreateIndex(
                name: "ix_sql_backup_sets_backup_set_uuid",
                table: "sql_backup_sets",
                column: "backup_set_uuid",
                unique: true);
        }
    }
}
