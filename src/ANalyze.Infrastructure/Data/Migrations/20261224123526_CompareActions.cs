using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ANalyze.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class CompareActions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BadMemberPaths",
                table: "ArchiveListings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BadMembers",
                table: "ArchiveListings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TestError",
                table: "ArchiveListings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "TestedAt",
                table: "ArchiveListings",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ReplaceTarget",
                table: "ActionItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "TargetRootId",
                table: "ActionItems",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "BackupOnlyFiles",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LocalRootId = table.Column<int>(type: "INTEGER", nullable: false),
                    LocalRelPath = table.Column<string>(type: "TEXT", nullable: false),
                    Size = table.Column<long>(type: "INTEGER", nullable: false),
                    Hash = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupOnlyFiles", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BackupOnlyFiles_LocalRootId_LocalRelPath",
                table: "BackupOnlyFiles",
                columns: new[] { "LocalRootId", "LocalRelPath" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BackupOnlyFiles");

            migrationBuilder.DropColumn(
                name: "BadMemberPaths",
                table: "ArchiveListings");

            migrationBuilder.DropColumn(
                name: "BadMembers",
                table: "ArchiveListings");

            migrationBuilder.DropColumn(
                name: "TestError",
                table: "ArchiveListings");

            migrationBuilder.DropColumn(
                name: "TestedAt",
                table: "ArchiveListings");

            migrationBuilder.DropColumn(
                name: "ReplaceTarget",
                table: "ActionItems");

            migrationBuilder.DropColumn(
                name: "TargetRootId",
                table: "ActionItems");
        }
    }
}
