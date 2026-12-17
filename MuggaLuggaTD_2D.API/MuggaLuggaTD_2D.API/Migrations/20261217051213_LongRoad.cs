using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class LongRoad : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RoadChapter",
                table: "SeasonResults",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ChaptersBefore",
                table: "FirstStepsProgress",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "KeepsAll",
                table: "FirstStepsProgress",
                type: "boolean",
                nullable: false,
                // For every row there is, and every one an older server still makes; this code always says which.
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "MarchesRegionId",
                table: "FirstStepsProgress",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MarchesTries",
                table: "FirstStepsProgress",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Road",
                table: "FirstStepsProgress",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "RoadWalked",
                table: "AspNetUsers",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Whoever has opened the path's chest, or another world, has finished chapter 4. Players whose path went with an
            // earlier season's close can't be told from those who never walked it.
            migrationBuilder.Sql(
                """
                UPDATE "AspNetUsers" AS u SET "RoadWalked" = 4 WHERE u."RoadWalked" < 4 AND (
                    EXISTS (SELECT 1 FROM "FirstStepsProgress" p WHERE p."UserId" = u."Id" AND p."ChestOpenedAt" IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM "PlayerOtherWorlds" w WHERE w."UserId" = u."Id"));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RoadChapter",
                table: "SeasonResults");

            migrationBuilder.DropColumn(
                name: "ChaptersBefore",
                table: "FirstStepsProgress");

            migrationBuilder.DropColumn(
                name: "KeepsAll",
                table: "FirstStepsProgress");

            migrationBuilder.DropColumn(
                name: "MarchesRegionId",
                table: "FirstStepsProgress");

            migrationBuilder.DropColumn(
                name: "MarchesTries",
                table: "FirstStepsProgress");

            migrationBuilder.DropColumn(
                name: "Road",
                table: "FirstStepsProgress");

            migrationBuilder.DropColumn(
                name: "RoadWalked",
                table: "AspNetUsers");
        }
    }
}
