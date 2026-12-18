using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class RiftbornRoads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Road",
                table: "RiftbornTravellers",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "RoadGivenAt",
                table: "RiftbornTravellers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RiftbornJson",
                table: "PveRuns",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RiftbornRegions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TravellerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Region = table.Column<int>(type: "integer", nullable: false),
                    Refill = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Freed = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Step = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Losses = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    DropsJson = table.Column<string>(type: "text", nullable: true),
                    FirstFreedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LordFellAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RiftbornRegions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RiftbornRegions_RiftbornTravellers_TravellerId",
                        column: x => x.TravellerId,
                        principalTable: "RiftbornTravellers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RiftbornRegions_TravellerId_Region",
                table: "RiftbornRegions",
                columns: new[] { "TravellerId", "Region" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RiftbornRegions");

            migrationBuilder.DropColumn(
                name: "Road",
                table: "RiftbornTravellers");

            migrationBuilder.DropColumn(
                name: "RoadGivenAt",
                table: "RiftbornTravellers");

            migrationBuilder.DropColumn(
                name: "RiftbornJson",
                table: "PveRuns");
        }
    }
}
