using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace vrScraper.DB.Migrations
{
    /// <inheritdoc />
    public partial class AddDuplicateMergeAndQuality : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "BitrateKbps",
                table: "VideoItems",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "DuplicateOfId",
                table: "VideoItems",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Fps",
                table: "VideoItems",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_VideoItems_DuplicateOfId",
                table: "VideoItems",
                column: "DuplicateOfId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_VideoItems_DuplicateOfId",
                table: "VideoItems");

            migrationBuilder.DropColumn(
                name: "BitrateKbps",
                table: "VideoItems");

            migrationBuilder.DropColumn(
                name: "DuplicateOfId",
                table: "VideoItems");

            migrationBuilder.DropColumn(
                name: "Fps",
                table: "VideoItems");
        }
    }
}
