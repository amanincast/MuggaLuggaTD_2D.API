using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class UnderworldChronicle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LordsFelled",
                table: "SeasonResults",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RealmLords",
                table: "SeasonResults",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UnderworldRoad",
                table: "SeasonResults",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LordsFelled",
                table: "SeasonResults");

            migrationBuilder.DropColumn(
                name: "RealmLords",
                table: "SeasonResults");

            migrationBuilder.DropColumn(
                name: "UnderworldRoad",
                table: "SeasonResults");
        }
    }
}
