using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class WorldRarities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TopDropsJson",
                table: "RiftbornRegions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WorldRaritiesFromSeason",
                table: "GameInstances",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TopDropsJson",
                table: "RiftbornRegions");

            migrationBuilder.DropColumn(
                name: "WorldRaritiesFromSeason",
                table: "GameInstances");
        }
    }
}
