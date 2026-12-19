using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class BaseSieges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BaseSieges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    SeasonNumber = table.Column<int>(type: "integer", nullable: false),
                    RegionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RegionSeed = table.Column<int>(type: "integer", nullable: false),
                    AttackerUserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    DefenderUserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HeroIdsJson = table.Column<string>(type: "text", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    BeganAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    HoldEndsAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Strength = table.Column<long>(type: "bigint", nullable: false),
                    Power = table.Column<double>(type: "double precision", nullable: false),
                    PriceGold = table.Column<long>(type: "bigint", nullable: false),
                    PriceGoods = table.Column<string>(type: "jsonb", nullable: false),
                    RefundDue = table.Column<bool>(type: "boolean", nullable: false),
                    RequestId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Frozen = table.Column<string>(type: "jsonb", nullable: false),
                    BrokenPieceIds = table.Column<string>(type: "text", nullable: false),
                    ReportJson = table.Column<string>(type: "jsonb", nullable: true),
                    AttackerPoints = table.Column<int>(type: "integer", nullable: true),
                    DefenderPoints = table.Column<int>(type: "integer", nullable: true),
                    ShieldUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BaseSieges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BaseSieges_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "BaseSiegeHeroes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    HeroId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SiegeId = table.Column<Guid>(type: "uuid", nullable: false),
                    RestsUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BaseSiegeHeroes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BaseSiegeHeroes_BaseSieges_SiegeId",
                        column: x => x.SiegeId,
                        principalTable: "BaseSieges",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_BaseSiegeHeroes_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BaseSiegeHeroes_GameInstanceId_UserId_HeroId",
                table: "BaseSiegeHeroes",
                columns: new[] { "GameInstanceId", "UserId", "HeroId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BaseSiegeHeroes_SiegeId",
                table: "BaseSiegeHeroes",
                column: "SiegeId");

            migrationBuilder.CreateIndex(
                name: "IX_BaseSieges_GameInstanceId_AttackerUserId_RequestId",
                table: "BaseSieges",
                columns: new[] { "GameInstanceId", "AttackerUserId", "RequestId" },
                unique: true,
                filter: "\"RequestId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_BaseSieges_GameInstanceId_DefenderUserId_ResolvedAt",
                table: "BaseSieges",
                columns: new[] { "GameInstanceId", "DefenderUserId", "ResolvedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BaseSieges_GameInstanceId_RegionId_ShieldUntil",
                table: "BaseSieges",
                columns: new[] { "GameInstanceId", "RegionId", "ShieldUntil" },
                filter: "\"ShieldUntil\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_BaseSieges_HoldEndsAt",
                table: "BaseSieges",
                column: "HoldEndsAt",
                filter: "\"State\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_BaseSieges_LiveAttacker",
                table: "BaseSieges",
                columns: new[] { "GameInstanceId", "SeasonNumber", "AttackerUserId" },
                unique: true,
                filter: "\"State\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_BaseSieges_LiveRegion",
                table: "BaseSieges",
                columns: new[] { "GameInstanceId", "SeasonNumber", "RegionId" },
                unique: true,
                filter: "\"State\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_BaseSieges_RefundDue",
                table: "BaseSieges",
                column: "RefundDue",
                filter: "\"RefundDue\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BaseSiegeHeroes");

            migrationBuilder.DropTable(
                name: "BaseSieges");
        }
    }
}
