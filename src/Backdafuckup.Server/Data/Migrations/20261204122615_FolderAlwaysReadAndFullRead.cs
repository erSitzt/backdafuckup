using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class FolderAlwaysReadAndFullRead : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "computer_always_read_masks",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "computer_full_read_days",
                table: "jobs",
                type: "integer",
                nullable: false,
                defaultValue: 7);

            // Existing jobs get the defaults new ones get (spec 2026-12-04-1144-folder-change-detection).
            migrationBuilder.Sql("UPDATE jobs SET computer_always_read_masks = E'*.ost\\n*.pst\\n*.sqlite\\n*.db';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "computer_always_read_masks",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "computer_full_read_days",
                table: "jobs");
        }
    }
}
