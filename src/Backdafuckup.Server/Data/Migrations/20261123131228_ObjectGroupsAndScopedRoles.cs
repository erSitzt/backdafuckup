using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Backdafuckup.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class ObjectGroupsAndScopedRoles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "object_groups",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_object_groups", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "object_group_members",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    native_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    instance = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_object_group_members", x => x.id);
                    table.ForeignKey(
                        name: "fk_object_group_members_object_groups_group_id",
                        column: x => x.group_id,
                        principalTable: "object_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "object_group_rules",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    value = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_object_group_rules", x => x.id);
                    table.ForeignKey(
                        name: "fk_object_group_rules_object_groups_group_id",
                        column: x => x.group_id,
                        principalTable: "object_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "scoped_role_assignments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_scoped_role_assignments", x => x.id);
                    table.ForeignKey(
                        name: "fk_scoped_role_assignments_asp_net_users_user_id",
                        column: x => x.user_id,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_scoped_role_assignments_object_groups_group_id",
                        column: x => x.group_id,
                        principalTable: "object_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_object_group_members_group_id",
                table: "object_group_members",
                column: "group_id");

            migrationBuilder.CreateIndex(
                name: "ix_object_group_rules_group_id",
                table: "object_group_rules",
                column: "group_id");

            migrationBuilder.CreateIndex(
                name: "ix_object_groups_name",
                table: "object_groups",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_scoped_role_assignments_group_id",
                table: "scoped_role_assignments",
                column: "group_id");

            migrationBuilder.CreateIndex(
                name: "ix_scoped_role_assignments_user_id_role_group_id",
                table: "scoped_role_assignments",
                columns: new[] { "user_id", "role", "group_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "object_group_members");

            migrationBuilder.DropTable(
                name: "object_group_rules");

            migrationBuilder.DropTable(
                name: "scoped_role_assignments");

            migrationBuilder.DropTable(
                name: "object_groups");
        }
    }
}
