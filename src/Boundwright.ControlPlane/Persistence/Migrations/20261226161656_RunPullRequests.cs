using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Boundwright.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261226161656_RunPullRequests : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "run_pull_requests",
            schema: "control_plane",
            columns: table => new
            {
                RunId = table.Column<long>(type: "bigint", nullable: false),
                BranchHeadSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                PullRequestNumber = table.Column<int>(type: "integer", nullable: true),
                PullRequestUrl = table.Column<string>(type: "character varying(800)", maxLength: 800, nullable: true),
                PullRequestHeadSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                CheckState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AttemptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                UnavailableReason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_run_pull_requests", x => x.RunId);
                table.ForeignKey(
                    name: "FK_run_pull_requests_agent_runs_RunId",
                    column: x => x.RunId,
                    principalSchema: "control_plane",
                    principalTable: "agent_runs",
                    principalColumn: "RunId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_run_pull_requests_NextAttemptAt",
            schema: "control_plane",
            table: "run_pull_requests",
            column: "NextAttemptAt",
            filter: "\"NextAttemptAt\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "run_pull_requests",
            schema: "control_plane");
    }
}
