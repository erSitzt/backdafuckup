using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class CatchUpAfterFailures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "offline",
                table: "session_tasks",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "computer_catch_up_after_failures",
                table: "jobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Tries before this version that found the computer off, by the warning they ended with: the catch-up of the
            // current interval keeps working for them.
            migrationBuilder.Sql(
                "UPDATE session_tasks SET offline = true WHERE state = 'Warning' AND restore_point_id IS NULL " +
                "AND (error LIKE '% went offline: its agent on %' OR error LIKE '% is offline (its agent was last seen %');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "offline",
                table: "session_tasks");

            migrationBuilder.DropColumn(
                name: "computer_catch_up_after_failures",
                table: "jobs");
        }
    }
}
