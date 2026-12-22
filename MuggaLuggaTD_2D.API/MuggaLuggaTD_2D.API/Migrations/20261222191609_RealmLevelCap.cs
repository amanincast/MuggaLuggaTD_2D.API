using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class RealmLevelCap : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "EarnedAtLift1",
                table: "PlayerGold",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "EarnedAtLift2",
                table: "PlayerGold",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "EarnedAtLift3",
                table: "PlayerGold",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LevelLift1At",
                table: "GameInstances",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LevelLift2At",
                table: "GameInstances",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LevelLift3At",
                table: "GameInstances",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LevelLifts",
                table: "GameInstances",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EarnedAtLift1",
                table: "PlayerGold");

            migrationBuilder.DropColumn(
                name: "EarnedAtLift2",
                table: "PlayerGold");

            migrationBuilder.DropColumn(
                name: "EarnedAtLift3",
                table: "PlayerGold");

            migrationBuilder.DropColumn(
                name: "LevelLift1At",
                table: "GameInstances");

            migrationBuilder.DropColumn(
                name: "LevelLift2At",
                table: "GameInstances");

            migrationBuilder.DropColumn(
                name: "LevelLift3At",
                table: "GameInstances");

            migrationBuilder.DropColumn(
                name: "LevelLifts",
                table: "GameInstances");
        }
    }
}
