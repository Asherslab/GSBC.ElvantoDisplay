using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GSBC.ElvantoDisplay.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Roster : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RosterAways",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PersonId = table.Column<string>(type: "text", nullable: false),
                    PersonName = table.Column<string>(type: "text", nullable: false),
                    From = table.Column<DateOnly>(type: "date", nullable: false),
                    To = table.Column<DateOnly>(type: "date", nullable: false),
                    Note = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RosterAways", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RosterPeople",
                columns: table => new
                {
                    PersonId = table.Column<string>(type: "text", nullable: false),
                    PersonName = table.Column<string>(type: "text", nullable: false),
                    MaxPerMonth = table.Column<int>(type: "integer", nullable: true),
                    OnHold = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RosterPeople", x => x.PersonId);
                });

            migrationBuilder.CreateTable(
                name: "RosterPicks",
                columns: table => new
                {
                    Slot = table.Column<string>(type: "text", nullable: false),
                    PositionId = table.Column<string>(type: "text", nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    PersonId = table.Column<string>(type: "text", nullable: false),
                    PersonName = table.Column<string>(type: "text", nullable: false),
                    Auto = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RosterPicks", x => new { x.Slot, x.PositionId });
                });

            migrationBuilder.CreateTable(
                name: "RosterSkips",
                columns: table => new
                {
                    Slot = table.Column<string>(type: "text", nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RosterSkips", x => x.Slot);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RosterAways_PersonId",
                table: "RosterAways",
                column: "PersonId");

            migrationBuilder.CreateIndex(
                name: "IX_RosterPicks_Date",
                table: "RosterPicks",
                column: "Date");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RosterAways");

            migrationBuilder.DropTable(
                name: "RosterPeople");

            migrationBuilder.DropTable(
                name: "RosterPicks");

            migrationBuilder.DropTable(
                name: "RosterSkips");
        }
    }
}
