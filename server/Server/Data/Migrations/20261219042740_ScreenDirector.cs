using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GSBC.ElvantoDisplay.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class ScreenDirector : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Directing",
                table: "Devices",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "DirectorService",
                table: "Devices",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Directing",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "DirectorService",
                table: "Devices");
        }
    }
}
