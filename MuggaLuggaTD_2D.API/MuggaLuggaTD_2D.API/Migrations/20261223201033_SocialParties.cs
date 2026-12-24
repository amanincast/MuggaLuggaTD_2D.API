using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class SocialParties : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FriendCodes",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "text", nullable: false),
                    Code = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FriendCodes", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_FriendCodes_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SocialParties",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaderId = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SocialParties", x => x.Id);
                    table.UniqueConstraint("AK_SocialParties_Id_GameInstanceId", x => new { x.Id, x.GameInstanceId });
                    table.ForeignKey(
                        name: "FK_SocialParties_AspNetUsers_LeaderId",
                        column: x => x.LeaderId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SocialParties_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SocialPartyInvites",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    FromUserId = table.Column<string>(type: "text", nullable: false),
                    ToUserId = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SocialPartyInvites", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SocialPartyInvites_AspNetUsers_FromUserId",
                        column: x => x.FromUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SocialPartyInvites_AspNetUsers_ToUserId",
                        column: x => x.ToUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SocialPartyInvites_GameInstances_GameInstanceId",
                        column: x => x.GameInstanceId,
                        principalTable: "GameInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SocialPartyMembers",
                columns: table => new
                {
                    GameInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    PartyId = table.Column<Guid>(type: "uuid", nullable: false),
                    JoinedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SocialPartyMembers", x => new { x.GameInstanceId, x.UserId });
                    table.ForeignKey(
                        name: "FK_SocialPartyMembers_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SocialPartyMembers_SocialParties_PartyId_GameInstanceId",
                        columns: x => new { x.PartyId, x.GameInstanceId },
                        principalTable: "SocialParties",
                        principalColumns: new[] { "Id", "GameInstanceId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FriendCodes_Code",
                table: "FriendCodes",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SocialParties_GameInstanceId_LeaderId",
                table: "SocialParties",
                columns: new[] { "GameInstanceId", "LeaderId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SocialParties_LeaderId",
                table: "SocialParties",
                column: "LeaderId");

            migrationBuilder.CreateIndex(
                name: "IX_SocialPartyInvites_FromUserId",
                table: "SocialPartyInvites",
                column: "FromUserId");

            migrationBuilder.CreateIndex(
                name: "IX_SocialPartyInvites_GameInstanceId_FromUserId_ToUserId",
                table: "SocialPartyInvites",
                columns: new[] { "GameInstanceId", "FromUserId", "ToUserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SocialPartyInvites_ToUserId_GameInstanceId",
                table: "SocialPartyInvites",
                columns: new[] { "ToUserId", "GameInstanceId" });

            migrationBuilder.CreateIndex(
                name: "IX_SocialPartyMembers_PartyId_GameInstanceId",
                table: "SocialPartyMembers",
                columns: new[] { "PartyId", "GameInstanceId" });

            migrationBuilder.CreateIndex(
                name: "IX_SocialPartyMembers_UserId",
                table: "SocialPartyMembers",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FriendCodes");

            migrationBuilder.DropTable(
                name: "SocialPartyInvites");

            migrationBuilder.DropTable(
                name: "SocialPartyMembers");

            migrationBuilder.DropTable(
                name: "SocialParties");
        }
    }
}
