using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class JobFailoverToStandardBackup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "failover_to_standard_backup",
                table: "jobs",
                type: "boolean",
                nullable: false,
                defaultValue: true); // existing jobs keep failing over to the VM snapshot, as before
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "failover_to_standard_backup",
                table: "jobs");
        }
    }
}
