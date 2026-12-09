using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class RepositoryEncryption : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "encryption_fingerprint",
                table: "repositories",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "encryption_key_id",
                table: "repositories",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_repositories_encryption_key_id",
                table: "repositories",
                column: "encryption_key_id");

            migrationBuilder.AddForeignKey(
                name: "fk_repositories_tape_keys_encryption_key_id",
                table: "repositories",
                column: "encryption_key_id",
                principalTable: "tape_keys",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_repositories_tape_keys_encryption_key_id",
                table: "repositories");

            migrationBuilder.DropIndex(
                name: "ix_repositories_encryption_key_id",
                table: "repositories");

            migrationBuilder.DropColumn(
                name: "encryption_fingerprint",
                table: "repositories");

            migrationBuilder.DropColumn(
                name: "encryption_key_id",
                table: "repositories");
        }
    }
}
