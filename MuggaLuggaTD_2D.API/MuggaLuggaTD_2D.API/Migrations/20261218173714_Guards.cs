using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class Guards : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AutoGuardSince",
                table: "PlayerParties",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutoStewardId",
                table: "PlayerParties",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AutoTargetTroubleId",
                table: "PlayerParties",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Trouble",
                table: "AutoFightReports",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "UnseenFrom",
                table: "KingdomTendings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "UnseenUntil",
                table: "KingdomTendings",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoGuardSince",
                table: "PlayerParties");

            migrationBuilder.DropColumn(
                name: "AutoStewardId",
                table: "PlayerParties");

            migrationBuilder.DropColumn(
                name: "AutoTargetTroubleId",
                table: "PlayerParties");

            migrationBuilder.DropColumn(
                name: "Trouble",
                table: "AutoFightReports");

            migrationBuilder.DropColumn(
                name: "UnseenFrom",
                table: "KingdomTendings");

            migrationBuilder.DropColumn(
                name: "UnseenUntil",
                table: "KingdomTendings");
        }
    }
}
