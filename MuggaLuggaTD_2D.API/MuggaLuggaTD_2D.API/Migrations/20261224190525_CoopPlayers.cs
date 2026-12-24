using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class CoopPlayers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CoopHeroes",
                table: "PveRuns",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CoopPlayers",
                table: "PveRuns",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CoopHeroes",
                table: "PveRuns");

            migrationBuilder.DropColumn(
                name: "CoopPlayers",
                table: "PveRuns");
        }
    }
}
