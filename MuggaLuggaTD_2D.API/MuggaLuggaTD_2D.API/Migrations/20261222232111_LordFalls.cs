using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <summary>
    /// Who felled a world's last lord themselves (worlds-story §4.4). Whoever had a part in a fall of the Sovereign this season, when the
    /// realm's shared fight was the only one, has felled it.
    /// </summary>
    public partial class LordFalls : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LordFalls",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    SeasonNumber = table.Column<int>(type: "integer", nullable: false),
                    World = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    FellAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    GivenUp = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LordFalls", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LordFalls_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LordFalls_GameInstanceId_SeasonNumber_World_UserId",
                table: "LordFalls",
                columns: new[] { "GameInstanceId", "SeasonNumber", "World", "UserId" },
                unique: true);

            // One row each, at the first fall they had a part in; given up by whoever has left the realm since, as leaving now does:
            // that has always deleted their attempts and kept their shares.
            migrationBuilder.Sql("""
                INSERT INTO "LordFalls" ("Id", "GameInstanceId", "SeasonNumber", "World", "UserId", "FellAt", "GivenUp")
                SELECT gen_random_uuid(), w."GameInstanceId", w."SeasonNumber", 'riftborn', s."UserId", min(w."FellAt"),
                       bool_and(NOT EXISTS (SELECT 1 FROM "RiftbornAttempts" a WHERE a."WakingId" = w."Id" AND a."UserId" = s."UserId"))
                FROM "RiftbornShares" s
                JOIN "RiftbornWakings" w ON w."Id" = s."WakingId"
                JOIN "GameInstances" g ON g."Id" = w."GameInstanceId" AND g."SeasonNumber" = w."SeasonNumber"
                WHERE w."FellAt" IS NOT NULL AND s."Amount" > 0
                GROUP BY w."GameInstanceId", w."SeasonNumber", s."UserId";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LordFalls");
        }
    }
}
