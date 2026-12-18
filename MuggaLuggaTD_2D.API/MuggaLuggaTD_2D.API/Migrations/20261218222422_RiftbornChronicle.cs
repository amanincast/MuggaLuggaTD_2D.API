using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class RiftbornChronicle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RiftbornRoad",
                table: "SeasonResults",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SovereignFalls",
                table: "SeasonResults",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RiftbornRoad",
                table: "SeasonResults");

            migrationBuilder.DropColumn(
                name: "SovereignFalls",
                table: "SeasonResults");
        }
    }
}
