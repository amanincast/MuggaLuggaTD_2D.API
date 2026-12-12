using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuggaLuggaTD_2D.API.Migrations
{
    /// <inheritdoc />
    public partial class PveRunRiftEmpower : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AttemptKey",
                table: "PveRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RiftEmpower",
                table: "PveRuns",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RiftEmpowerPaidJson",
                table: "PveRuns",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AttemptKey",
                table: "PveRuns");

            migrationBuilder.DropColumn(
                name: "RiftEmpower",
                table: "PveRuns");

            migrationBuilder.DropColumn(
                name: "RiftEmpowerPaidJson",
                table: "PveRuns");
        }
    }
}
