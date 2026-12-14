using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class BossFightRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BossFightRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: true),
                    SeasonNumber = table.Column<int>(type: "integer", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    BossKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    BossKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FightKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Tier = table.Column<int>(type: "integer", nullable: false),
                    Level = table.Column<int>(type: "integer", nullable: false),
                    Empower = table.Column<int>(type: "integer", nullable: false),
                    Seconds = table.Column<double>(type: "double precision", nullable: false),
                    PhaseReached = table.Column<int>(type: "integer", nullable: false),
                    HeroesDowned = table.Column<int>(type: "integer", nullable: false),
                    SignaturesMet = table.Column<int>(type: "integer", nullable: false),
                    SignaturesMissed = table.Column<int>(type: "integer", nullable: false),
                    PartyLevels = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    GameVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FormatVersion = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BossFightRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BossFightRecords_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_BossFightRecords_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BossFightRecords_BossKey_Tier_GameVersion_Outcome",
                table: "BossFightRecords",
                columns: new[] { "BossKey", "Tier", "GameVersion", "Outcome" });

            migrationBuilder.CreateIndex(
                name: "IX_BossFightRecords_GameInstanceId",
                table: "BossFightRecords",
                column: "GameInstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_BossFightRecords_RunId",
                table: "BossFightRecords",
                column: "RunId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BossFightRecords_UserId_RecordedAt",
                table: "BossFightRecords",
                columns: new[] { "UserId", "RecordedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BossFightRecords");
        }
    }
}
