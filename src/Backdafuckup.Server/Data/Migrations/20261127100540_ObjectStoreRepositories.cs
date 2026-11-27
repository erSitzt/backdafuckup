using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class ObjectStoreRepositories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "credential_id",
                table: "repositories",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "object_store",
                table: "repositories",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_repositories_credential_id",
                table: "repositories",
                column: "credential_id");

            migrationBuilder.AddForeignKey(
                name: "fk_repositories_credentials_credential_id",
                table: "repositories",
                column: "credential_id",
                principalTable: "credentials",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_repositories_credentials_credential_id",
                table: "repositories");

            migrationBuilder.DropIndex(
                name: "ix_repositories_credential_id",
                table: "repositories");

            migrationBuilder.DropColumn(
                name: "credential_id",
                table: "repositories");

            migrationBuilder.DropColumn(
                name: "object_store",
                table: "repositories");
        }
    }
}
