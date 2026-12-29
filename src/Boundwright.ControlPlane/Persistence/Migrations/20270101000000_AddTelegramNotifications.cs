using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Boundwright.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20270101000000_AddTelegramNotifications : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "telegram_notifications",
            schema: "control_plane",
            columns: table => new
            {
                NotificationId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                BotId = table.Column<long>(type: "bigint", nullable: false),
                ChatId = table.Column<long>(type: "bigint", nullable: false),
                TaskId = table.Column<long>(type: "bigint", nullable: false),
                RequirementsRevision = table.Column<long>(type: "bigint", nullable: false),
                Round = table.Column<long>(type: "bigint", nullable: false),
                PullRequestNumber = table.Column<int>(type: "integer", nullable: false),
                HeadSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Message = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                LastError = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                ClaimOwner = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                ClaimedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_telegram_notifications", x => x.NotificationId);
                table.ForeignKey(
                    name: "FK_telegram_notifications_task_revisions_TaskId_RequirementsRe~",
                    columns: x => new { x.TaskId, x.RequirementsRevision },
                    principalSchema: "control_plane",
                    principalTable: "task_revisions",
                    principalColumns: new[] { "TaskId", "RequirementsRevision" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_telegram_notifications_BotId_State_CreatedAt",
            schema: "control_plane",
            table: "telegram_notifications",
            columns: new[] { "BotId", "State", "CreatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_telegram_notifications_TaskId_RequirementsRevision",
            schema: "control_plane",
            table: "telegram_notifications",
            columns: new[] { "TaskId", "RequirementsRevision" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "telegram_notifications",
            schema: "control_plane");
    }
}
