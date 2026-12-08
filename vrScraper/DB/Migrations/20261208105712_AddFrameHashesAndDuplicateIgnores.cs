using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace vrScraper.DB.Migrations
{
    /// <inheritdoc />
    public partial class AddFrameHashesAndDuplicateIgnores : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "FramesHashedUtc",
                table: "VideoItems",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DuplicateIgnores",
                columns: table => new
                {
                    VideoIdA = table.Column<long>(type: "INTEGER", nullable: false),
                    VideoIdB = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DuplicateIgnores", x => new { x.VideoIdA, x.VideoIdB });
                    table.ForeignKey(
                        name: "FK_DuplicateIgnores_VideoItems_VideoIdA",
                        column: x => x.VideoIdA,
                        principalTable: "VideoItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DuplicateIgnores_VideoItems_VideoIdB",
                        column: x => x.VideoIdB,
                        principalTable: "VideoItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VideoFrameHashes",
                columns: table => new
                {
                    VideoId = table.Column<long>(type: "INTEGER", nullable: false),
                    FrameIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    Hash = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VideoFrameHashes", x => new { x.VideoId, x.FrameIndex });
                    table.ForeignKey(
                        name: "FK_VideoFrameHashes_VideoItems_VideoId",
                        column: x => x.VideoId,
                        principalTable: "VideoItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DuplicateIgnores_VideoIdB",
                table: "DuplicateIgnores",
                column: "VideoIdB");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DuplicateIgnores");

            migrationBuilder.DropTable(
                name: "VideoFrameHashes");

            migrationBuilder.DropColumn(
                name: "FramesHashedUtc",
                table: "VideoItems");
        }
    }
}
