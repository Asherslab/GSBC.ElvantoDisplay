using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GSBC.ElvantoDisplay.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Subtasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ParentId",
                table: "ChecklistTasks",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChecklistTasks_ParentId",
                table: "ChecklistTasks",
                column: "ParentId");

            migrationBuilder.AddForeignKey(
                name: "FK_ChecklistTasks_ChecklistTasks_ParentId",
                table: "ChecklistTasks",
                column: "ParentId",
                principalTable: "ChecklistTasks",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            // Steps (2026-12-09, a few hours) become sub-tasks, with their ticks, before their tables go.
            migrationBuilder.Sql("""
                INSERT INTO "ChecklistTasks" ("Id", "ServiceTypeId", "ServiceId", "StationId", "Phase", "Order", "Title", "NeedsCheck", "CreatedAt", "ParentId")
                SELECT s."Id", t."ServiceTypeId", t."ServiceId", t."StationId", t."Phase", s."Order", s."Title", false, t."CreatedAt", t."Id"
                FROM "ChecklistSteps" s JOIN "ChecklistTasks" t ON t."Id" = s."TaskId";
                INSERT INTO "TaskTicks" ("ServiceId", "TaskId", "Title", "StationId", "DoneAt", "DoneBy")
                SELECT k."ServiceId", k."StepId", s."Title", t."StationId", k."DoneAt", k."DoneBy"
                FROM "StepTicks" k JOIN "ChecklistSteps" s ON s."Id" = k."StepId" JOIN "ChecklistTasks" t ON t."Id" = s."TaskId";
                """);

            migrationBuilder.DropTable(
                name: "ChecklistSteps");

            migrationBuilder.DropTable(
                name: "StepTicks");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ChecklistTasks_ChecklistTasks_ParentId",
                table: "ChecklistTasks");

            migrationBuilder.DropIndex(
                name: "IX_ChecklistTasks_ParentId",
                table: "ChecklistTasks");

            migrationBuilder.DropColumn(
                name: "ParentId",
                table: "ChecklistTasks");

            migrationBuilder.CreateTable(
                name: "ChecklistSteps",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Order = table.Column<int>(type: "integer", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChecklistSteps", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChecklistSteps_ChecklistTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "ChecklistTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StepTicks",
                columns: table => new
                {
                    ServiceId = table.Column<string>(type: "text", nullable: false),
                    StepId = table.Column<Guid>(type: "uuid", nullable: false),
                    DoneAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DoneBy = table.Column<string>(type: "text", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StepTicks", x => new { x.ServiceId, x.StepId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChecklistSteps_TaskId",
                table: "ChecklistSteps",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "IX_StepTicks_ServiceId_TaskId",
                table: "StepTicks",
                columns: new[] { "ServiceId", "TaskId" });
        }
    }
}
