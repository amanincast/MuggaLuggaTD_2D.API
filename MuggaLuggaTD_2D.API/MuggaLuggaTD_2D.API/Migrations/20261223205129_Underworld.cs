using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class Underworld : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "UnderworldJson",
                table: "PveRuns",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "UnderworldRegions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    SeasonNumber = table.Column<int>(type: "integer", nullable: false),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    Region = table.Column<int>(type: "integer", nullable: false),
                    Refill = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Freed = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Step = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Losses = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    DropsJson = table.Column<string>(type: "text", nullable: true),
                    TopDropsJson = table.Column<string>(type: "text", nullable: true),
                    FirstFreedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    GateBrokeAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UnderworldRegions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_UnderworldRegions_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_UnderworldRegions_GameInstanceId_SeasonNumber_UserId_Region",
                table: "UnderworldRegions",
                columns: new[] { "GameInstanceId", "SeasonNumber", "UserId", "Region" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UnderworldRegions");

            migrationBuilder.DropColumn(
                name: "UnderworldJson",
                table: "PveRuns");
        }
    }
}
