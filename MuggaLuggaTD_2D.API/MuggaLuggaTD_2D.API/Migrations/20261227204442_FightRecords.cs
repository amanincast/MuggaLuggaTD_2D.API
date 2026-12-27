using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class FightRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FightRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: true),
                    SeasonNumber = table.Column<int>(type: "integer", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FightKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    LocationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Tier = table.Column<int>(type: "integer", nullable: false),
                    Level = table.Column<int>(type: "integer", nullable: false),
                    Empower = table.Column<int>(type: "integer", nullable: false),
                    Seconds = table.Column<double>(type: "double precision", nullable: false),
                    WavesCleared = table.Column<int>(type: "integer", nullable: false),
                    WavesNeeded = table.Column<int>(type: "integer", nullable: false),
                    CoopPlayers = table.Column<int>(type: "integer", nullable: true),
                    CoopHeroes = table.Column<int>(type: "integer", nullable: true),
                    CoopGuest = table.Column<bool>(type: "boolean", nullable: true),
                    Dealt = table.Column<long>(type: "bigint", nullable: false),
                    Taken = table.Column<long>(type: "bigint", nullable: false),
                    Healed = table.Column<long>(type: "bigint", nullable: false),
                    Overheal = table.Column<long>(type: "bigint", nullable: false),
                    Mitigated = table.Column<long>(type: "bigint", nullable: false),
                    Absorbed = table.Column<long>(type: "bigint", nullable: false),
                    Downs = table.Column<int>(type: "integer", nullable: false),
                    Dodges = table.Column<int>(type: "integer", nullable: false),
                    Kills = table.Column<int>(type: "integer", nullable: false),
                    HeroesJson = table.Column<string>(type: "jsonb", nullable: false),
                    GameVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FormatVersion = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FightRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FightRecords_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_FightRecords_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FightRecords_FightKind_Level_GameVersion",
                table: "FightRecords",
                columns: new[] { "FightKind", "Level", "GameVersion" });

            migrationBuilder.CreateIndex(
                name: "IX_FightRecords_GameInstanceId",
                table: "FightRecords",
                column: "GameInstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_FightRecords_RunId",
                table: "FightRecords",
                column: "RunId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FightRecords_UserId_RecordedAt",
                table: "FightRecords",
                columns: new[] { "UserId", "RecordedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FightRecords");
        }
    }
}
