using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Boundwright.ControlPlane.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261228100930_TelegramIntake : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "telegram_poller_leases",
            schema: "control_plane",
            columns: table => new
            {
                BotId = table.Column<long>(type: "bigint", nullable: false),
                OwnerId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Generation = table.Column<long>(type: "bigint", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_telegram_poller_leases", x => x.BotId);
            });

        migrationBuilder.CreateTable(
            name: "telegram_poller_offsets",
            schema: "control_plane",
            columns: table => new
            {
                BotId = table.Column<long>(type: "bigint", nullable: false),
                NextUpdateId = table.Column<long>(type: "bigint", nullable: false),
                HighestObservedUpdateId = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_telegram_poller_offsets", x => x.BotId);
            });

        migrationBuilder.CreateTable(
            name: "telegram_retryable_updates",
            schema: "control_plane",
            columns: table => new
            {
                BotId = table.Column<long>(type: "bigint", nullable: false),
                UpdateId = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_telegram_retryable_updates", x => new { x.BotId, x.UpdateId });
            });

        migrationBuilder.CreateTable(
            name: "telegram_refusals",
            schema: "control_plane",
            columns: table => new
            {
                RefusalId = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                BotId = table.Column<long>(type: "bigint", nullable: false),
                ChatId = table.Column<long>(type: "bigint", nullable: false),
                SenderNumericId = table.Column<long>(type: "bigint", nullable: false),
                MessageId = table.Column<long>(type: "bigint", nullable: true),
                Decision = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_telegram_refusals", x => x.RefusalId);
            });

        migrationBuilder.CreateTable(
            name: "telegram_updates",
            schema: "control_plane",
            columns: table => new
            {
                BotId = table.Column<long>(type: "bigint", nullable: false),
                UpdateId = table.Column<long>(type: "bigint", nullable: false),
                ChatId = table.Column<long>(type: "bigint", nullable: false),
                SenderNumericId = table.Column<long>(type: "bigint", nullable: false),
                PollerGeneration = table.Column<long>(type: "bigint", nullable: false),
                MessageId = table.Column<long>(type: "bigint", nullable: true),
                TaskId = table.Column<long>(type: "bigint", nullable: true),
                OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_telegram_updates", x => new { x.BotId, x.UpdateId });
            });

        migrationBuilder.CreateIndex(
            name: "IX_telegram_updates_BotId_UpdateId",
            schema: "control_plane",
            table: "telegram_updates",
            columns: new[] { "BotId", "UpdateId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "telegram_poller_leases",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "telegram_poller_offsets",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "telegram_refusals",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "telegram_retryable_updates",
            schema: "control_plane");

        migrationBuilder.DropTable(
            name: "telegram_updates",
            schema: "control_plane");
    }
}
