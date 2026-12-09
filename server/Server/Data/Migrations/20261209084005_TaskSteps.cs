using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GSBC.ElvantoDisplay.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class TaskSteps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChecklistSteps",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Order = table.Column<int>(type: "integer", nullable: false),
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
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    DoneAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DoneBy = table.Column<string>(type: "text", nullable: false)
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

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChecklistSteps");

            migrationBuilder.DropTable(
                name: "StepTicks");
        }
    }
}
