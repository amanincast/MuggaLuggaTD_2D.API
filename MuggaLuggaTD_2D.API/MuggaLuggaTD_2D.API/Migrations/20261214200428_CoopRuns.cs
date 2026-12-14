using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class CoopRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CoopEndedAt",
                table: "PveRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CoopFightId",
                table: "PveRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CoopOutcome",
                table: "PveRuns",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "GlimmerPaid",
                table: "PveRuns",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PveRuns_CoopFightId_UserId",
                table: "PveRuns",
                columns: new[] { "CoopFightId", "UserId" },
                unique: true,
                filter: "\"CoopFightId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PveRuns_CoopFightId_UserId",
                table: "PveRuns");

            migrationBuilder.DropColumn(
                name: "CoopEndedAt",
                table: "PveRuns");

            migrationBuilder.DropColumn(
                name: "CoopFightId",
                table: "PveRuns");

            migrationBuilder.DropColumn(
                name: "CoopOutcome",
                table: "PveRuns");

            migrationBuilder.DropColumn(
                name: "GlimmerPaid",
                table: "PveRuns");
        }
    }
}
