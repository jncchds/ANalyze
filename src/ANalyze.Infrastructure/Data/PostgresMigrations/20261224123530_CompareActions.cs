using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ANalyze.Infrastructure.Data.PostgresMigrations
{
    /// <inheritdoc />
    public partial class CompareActions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "badmemberpaths",
                table: "archivelistings",
                type: "text",
                nullable: true,
                collation: "C");

            migrationBuilder.AddColumn<int>(
                name: "badmembers",
                table: "archivelistings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "testedat",
                table: "archivelistings",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "testerror",
                table: "archivelistings",
                type: "text",
                nullable: true,
                collation: "C");

            migrationBuilder.AddColumn<bool>(
                name: "replacetarget",
                table: "actionitems",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "targetrootid",
                table: "actionitems",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "backuponlyfiles",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    localrootid = table.Column<int>(type: "integer", nullable: false),
                    localrelpath = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    size = table.Column<long>(type: "bigint", nullable: false),
                    hash = table.Column<string>(type: "text", nullable: true, collation: "C")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_backuponlyfiles", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_backuponlyfiles_localrootid_localrelpath",
                table: "backuponlyfiles",
                columns: new[] { "localrootid", "localrelpath" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "backuponlyfiles");

            migrationBuilder.DropColumn(
                name: "badmemberpaths",
                table: "archivelistings");

            migrationBuilder.DropColumn(
                name: "badmembers",
                table: "archivelistings");

            migrationBuilder.DropColumn(
                name: "testedat",
                table: "archivelistings");

            migrationBuilder.DropColumn(
                name: "testerror",
                table: "archivelistings");

            migrationBuilder.DropColumn(
                name: "replacetarget",
                table: "actionitems");

            migrationBuilder.DropColumn(
                name: "targetrootid",
                table: "actionitems");
        }
    }
}
