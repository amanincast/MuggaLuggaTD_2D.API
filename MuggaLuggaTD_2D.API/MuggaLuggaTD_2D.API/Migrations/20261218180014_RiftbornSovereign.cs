using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class RiftbornSovereign : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RiftbornWakings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    SeasonNumber = table.Column<int>(type: "integer", nullable: false),
                    Number = table.Column<int>(type: "integer", nullable: false),
                    PlayersCounted = table.Column<int>(type: "integer", nullable: false),
                    CountedJson = table.Column<string>(type: "text", nullable: false),
                    Pool = table.Column<long>(type: "bigint", nullable: false),
                    Left = table.Column<long>(type: "bigint", nullable: false),
                    WokeAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Weeks = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    FellAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RiftbornWakings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RiftbornWakings_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RiftbornAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WakingId = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    BeganAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReportedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Total = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    Shards = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RiftbornAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RiftbornAttempts_RiftbornWakings_WakingId",
                        column: x => x.WakingId,
                        principalTable: "RiftbornWakings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RiftbornShares",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WakingId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    Amount = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    Week = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    WeekAmount = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    Attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ChestRarity = table.Column<short>(type: "smallint", nullable: true),
                    HoldsInfluence = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    ChestOpenedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RiftbornShares", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RiftbornShares_RiftbornWakings_WakingId",
                        column: x => x.WakingId,
                        principalTable: "RiftbornWakings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RiftbornAttempts_GameInstanceId_UserId_BeganAt",
                table: "RiftbornAttempts",
                columns: new[] { "GameInstanceId", "UserId", "BeganAt" });

            migrationBuilder.CreateIndex(
                name: "IX_RiftbornAttempts_RunId",
                table: "RiftbornAttempts",
                column: "RunId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RiftbornAttempts_WakingId",
                table: "RiftbornAttempts",
                column: "WakingId");

            migrationBuilder.CreateIndex(
                name: "IX_RiftbornShares_WakingId_UserId",
                table: "RiftbornShares",
                columns: new[] { "WakingId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RiftbornWakings_GameInstanceId_SeasonNumber_Number",
                table: "RiftbornWakings",
                columns: new[] { "GameInstanceId", "SeasonNumber", "Number" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RiftbornAttempts");

            migrationBuilder.DropTable(
                name: "RiftbornShares");

            migrationBuilder.DropTable(
                name: "RiftbornWakings");
        }
    }
}
