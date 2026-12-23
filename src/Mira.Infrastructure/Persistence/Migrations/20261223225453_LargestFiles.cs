using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mira.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LargestFiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_StoredFiles_SizeBytes_Id",
                table: "StoredFiles",
                columns: new[] { "SizeBytes", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StoredFiles_SizeBytes_Id",
                table: "StoredFiles");
        }
    }
}
