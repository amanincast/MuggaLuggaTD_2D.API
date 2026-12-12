using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class CompanyOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PledgedIdsJson",
                table: "PlayerParties",
                type: "text",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<DateTime>(
                name: "PurposeAt",
                table: "PlayerParties",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PurposeSiteId",
                table: "PlayerParties",
                type: "character varying(96)",
                maxLength: 96,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PledgedIdsJson",
                table: "PlayerParties");

            migrationBuilder.DropColumn(
                name: "PurposeAt",
                table: "PlayerParties");

            migrationBuilder.DropColumn(
                name: "PurposeSiteId",
                table: "PlayerParties");
        }
    }
}
