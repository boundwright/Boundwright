using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Boundwright.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226205032_TaskIterations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_agent_runs_TaskId_RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.AddColumn<string>(
            name: "IterationRole",
            schema: "control_plane",
            table: "agent_runs",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "Round",
            schema: "control_plane",
            table: "agent_runs",
            type: "bigint",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "task_iterations",
            schema: "control_plane",
            columns: table => new
            {
                TaskId = table.Column<long>(type: "bigint", nullable: false),
                RequirementsRevision = table.Column<long>(type: "bigint", nullable: false),
                Round = table.Column<long>(type: "bigint", nullable: false),
                DevRunId = table.Column<long>(type: "bigint", nullable: false),
                ReviewerRunId = table.Column<long>(type: "bigint", nullable: true),
                PullRequestNumber = table.Column<int>(type: "integer", nullable: true),
                ReviewTargetSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Verdict = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Outcome = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_task_iterations", x => new { x.TaskId, x.RequirementsRevision, x.Round });
                table.ForeignKey(
                    name: "FK_task_iterations_agent_runs_DevRunId",
                    column: x => x.DevRunId,
                    principalSchema: "control_plane",
                    principalTable: "agent_runs",
                    principalColumn: "RunId",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_task_iterations_agent_runs_ReviewerRunId",
                    column: x => x.ReviewerRunId,
                    principalSchema: "control_plane",
                    principalTable: "agent_runs",
                    principalColumn: "RunId",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_task_iterations_task_revisions_TaskId_RequirementsRevision",
                    columns: x => new { x.TaskId, x.RequirementsRevision },
                    principalSchema: "control_plane",
                    principalTable: "task_revisions",
                    principalColumns: new[] { "TaskId", "RequirementsRevision" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_TaskId_RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "TaskId", "RequirementsRevision" },
            unique: true,
            filter: "\"Round\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_TaskId_RequirementsRevision_Round_IterationRole",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "TaskId", "RequirementsRevision", "Round", "IterationRole" },
            unique: true,
            filter: "\"Round\" IS NOT NULL");

        migrationBuilder.AddCheckConstraint(
            name: "CK_agent_runs_IterationRoundAndRole",
            schema: "control_plane",
            table: "agent_runs",
            sql: "((\"Round\" IS NULL AND \"IterationRole\" IS NULL) OR (\"Round\" IS NOT NULL AND \"IterationRole\" IS NOT NULL))");

        migrationBuilder.CreateIndex(
            name: "IX_task_iterations_DevRunId",
            schema: "control_plane",
            table: "task_iterations",
            column: "DevRunId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_task_iterations_Outcome_UpdatedAt",
            schema: "control_plane",
            table: "task_iterations",
            columns: new[] { "Outcome", "UpdatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_task_iterations_ReviewerRunId",
            schema: "control_plane",
            table: "task_iterations",
            column: "ReviewerRunId",
            unique: true,
            filter: "\"ReviewerRunId\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "task_iterations",
            schema: "control_plane");

        migrationBuilder.DropIndex(
            name: "IX_agent_runs_TaskId_RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropIndex(
            name: "IX_agent_runs_TaskId_RequirementsRevision_Round_IterationRole",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropCheckConstraint(
            name: "CK_agent_runs_IterationRoundAndRole",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "IterationRole",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.DropColumn(
            name: "Round",
            schema: "control_plane",
            table: "agent_runs");

        migrationBuilder.CreateIndex(
            name: "IX_agent_runs_TaskId_RequirementsRevision",
            schema: "control_plane",
            table: "agent_runs",
            columns: new[] { "TaskId", "RequirementsRevision" },
            unique: true);
    }
}
