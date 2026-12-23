using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mira.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AlbumsTrashHealth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Health",
                table: "StoredFiles",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "Unknown");

            migrationBuilder.AddColumn<DateTime>(
                name: "VerifiedAt",
                table: "StoredFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                table: "DeviceBackups",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsFavorite",
                table: "DeviceBackups",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "Albums",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DeviceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Albums", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Albums_Devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AlbumItems",
                columns: table => new
                {
                    AlbumId = table.Column<Guid>(type: "TEXT", nullable: false),
                    BackupId = table.Column<Guid>(type: "TEXT", nullable: false),
                    AddedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AlbumItems", x => new { x.AlbumId, x.BackupId });
                    table.ForeignKey(
                        name: "FK_AlbumItems_Albums_AlbumId",
                        column: x => x.AlbumId,
                        principalTable: "Albums",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AlbumItems_DeviceBackups_BackupId",
                        column: x => x.BackupId,
                        principalTable: "DeviceBackups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StoredFiles_VerifiedAt",
                table: "StoredFiles",
                column: "VerifiedAt");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceBackups_DeletedAt",
                table: "DeviceBackups",
                column: "DeletedAt");

            migrationBuilder.CreateIndex(
                name: "IX_AlbumItems_BackupId",
                table: "AlbumItems",
                column: "BackupId");

            migrationBuilder.CreateIndex(
                name: "IX_Albums_DeviceId",
                table: "Albums",
                column: "DeviceId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AlbumItems");

            migrationBuilder.DropTable(
                name: "Albums");

            migrationBuilder.DropIndex(
                name: "IX_StoredFiles_VerifiedAt",
                table: "StoredFiles");

            migrationBuilder.DropIndex(
                name: "IX_DeviceBackups_DeletedAt",
                table: "DeviceBackups");

            migrationBuilder.DropColumn(
                name: "Health",
                table: "StoredFiles");

            migrationBuilder.DropColumn(
                name: "VerifiedAt",
                table: "StoredFiles");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "DeviceBackups");

            migrationBuilder.DropColumn(
                name: "IsFavorite",
                table: "DeviceBackups");
        }
    }
}
