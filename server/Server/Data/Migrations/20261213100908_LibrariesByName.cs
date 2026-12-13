using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GSBC.ElvantoDisplay.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class LibrariesByName : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Songs_LibraryUuid_Uuid",
                table: "Songs");

            migrationBuilder.CreateIndex(
                name: "IX_Songs_Library_Uuid",
                table: "Songs",
                columns: new[] { "Library", "Uuid" },
                unique: true);

            // The chosen libraries were saved by uuid, which ProPresenter 21 makes up afresh every time it starts: keep them by
            // the names their songs were copied under. One never copied has no name to go by, and its uuid is dead anyway.
            migrationBuilder.Sql("""
                UPDATE "SongSettings" s SET "Libraries" = COALESCE(
                    (SELECT array_agg(DISTINCT x."Library" ORDER BY x."Library") FROM "Songs" x WHERE x."LibraryUuid" = ANY (s."Libraries")),
                    '{}');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Songs_Library_Uuid",
                table: "Songs");

            migrationBuilder.CreateIndex(
                name: "IX_Songs_LibraryUuid_Uuid",
                table: "Songs",
                columns: new[] { "LibraryUuid", "Uuid" },
                unique: true);
        }
    }
}
