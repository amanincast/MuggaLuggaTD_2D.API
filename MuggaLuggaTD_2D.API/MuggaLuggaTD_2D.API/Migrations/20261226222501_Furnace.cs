using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class Furnace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FurnaceBests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: true),
                    RealmName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    SeasonNumber = table.Column<int>(type: "integer", nullable: false),
                    Deepest = table.Column<int>(type: "integer", nullable: false),
                    DeepestAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Checkpoint = table.Column<int>(type: "integer", nullable: false),
                    SecondLookAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FirstUniqueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FurnaceBests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FurnaceBests_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_FurnaceBests_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "FurnaceRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    PartyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HeroesJson = table.Column<string>(type: "text", nullable: false),
                    SeasonNumber = table.Column<int>(type: "integer", nullable: false),
                    Day = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartWave = table.Column<int>(type: "integer", nullable: false),
                    HeldWave = table.Column<int>(type: "integer", nullable: false),
                    Paid = table.Column<bool>(type: "boolean", nullable: false),
                    LastAsked = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    LastAnswerJson = table.Column<string>(type: "text", nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastHeldAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FurnaceRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FurnaceRuns_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WorkshopRanks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    Piece = table.Column<int>(type: "integer", nullable: false),
                    Rank = table.Column<int>(type: "integer", nullable: false),
                    SeasonNumber = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkshopRanks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkshopRanks_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FurnaceBests_GameInstanceId_UserId_SeasonNumber",
                table: "FurnaceBests",
                columns: new[] { "GameInstanceId", "UserId", "SeasonNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FurnaceBests_UserId",
                table: "FurnaceBests",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_FurnaceRuns_GameInstanceId_UserId",
                table: "FurnaceRuns",
                columns: new[] { "GameInstanceId", "UserId" },
                unique: true,
                filter: "\"EndedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_FurnaceRuns_GameInstanceId_UserId_Day",
                table: "FurnaceRuns",
                columns: new[] { "GameInstanceId", "UserId", "Day" });

            migrationBuilder.CreateIndex(
                name: "IX_WorkshopRanks_GameInstanceId_UserId_Piece",
                table: "WorkshopRanks",
                columns: new[] { "GameInstanceId", "UserId", "Piece" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FurnaceBests");

            migrationBuilder.DropTable(
                name: "FurnaceRuns");

            migrationBuilder.DropTable(
                name: "WorkshopRanks");
        }
    }
}
