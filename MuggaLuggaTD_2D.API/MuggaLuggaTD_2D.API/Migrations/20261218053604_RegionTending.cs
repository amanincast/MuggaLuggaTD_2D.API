using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class RegionTending : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "KingdomTendings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    LastSeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OnlineSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReportedUpTo = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Arrivals = table.Column<string>(type: "jsonb", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KingdomTendings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KingdomTendings_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RegionTendings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    RegionId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    OwnerUserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    RegionSeed = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<string>(type: "jsonb", nullable: false),
                    NextAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RegionTendings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RegionTendings_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_KingdomTendings_GameInstanceId_UserId",
                table: "KingdomTendings",
                columns: new[] { "GameInstanceId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RegionTendings_GameInstanceId_OwnerUserId",
                table: "RegionTendings",
                columns: new[] { "GameInstanceId", "OwnerUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_RegionTendings_GameInstanceId_RegionId",
                table: "RegionTendings",
                columns: new[] { "GameInstanceId", "RegionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RegionTendings_NextAt",
                table: "RegionTendings",
                column: "NextAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KingdomTendings");

            migrationBuilder.DropTable(
                name: "RegionTendings");
        }
    }
}
