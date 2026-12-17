using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class SeasonFullReset : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "ExperienceEarned",
                table: "PlayerGold",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FullResetSeason",
                table: "GameInstances",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExperienceEarned",
                table: "PlayerGold");

            migrationBuilder.DropColumn(
                name: "FullResetSeason",
                table: "GameInstances");
        }
    }
}
