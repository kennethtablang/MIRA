using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mira.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SecondCopy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MirrorPath",
                table: "StoredFiles",
                type: "TEXT",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "MirroredAt",
                table: "StoredFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MirrorDeletions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Path = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MirrorDeletions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StoredFiles_MirrorPath",
                table: "StoredFiles",
                column: "MirrorPath");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MirrorDeletions");

            migrationBuilder.DropIndex(
                name: "IX_StoredFiles_MirrorPath",
                table: "StoredFiles");

            migrationBuilder.DropColumn(
                name: "MirrorPath",
                table: "StoredFiles");

            migrationBuilder.DropColumn(
                name: "MirroredAt",
                table: "StoredFiles");
        }
    }
}
