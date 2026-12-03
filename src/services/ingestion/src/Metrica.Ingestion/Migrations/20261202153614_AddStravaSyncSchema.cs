using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Metrica.Ingestion.Migrations
{
    /// <inheritdoc />
    public partial class AddStravaSyncSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "inbox",
                schema: "ingestion",
                columns: table => new
                {
                    message_id = table.Column<Guid>(type: "uuid", nullable: false),
                    consumer = table.Column<string>(type: "text", nullable: false),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inbox", x => new { x.consumer, x.message_id });
                });

            migrationBuilder.CreateTable(
                name: "strava_activity_state",
                schema: "ingestion",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    external_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_strava_activity_state", x => new { x.user_id, x.external_id });
                });

            migrationBuilder.CreateTable(
                name: "strava_rate_usage",
                schema: "ingestion",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false),
                    window_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    usage_15min = table.Column<int>(type: "integer", nullable: false),
                    limit_15min = table.Column<int>(type: "integer", nullable: false),
                    usage_day = table.Column<int>(type: "integer", nullable: false),
                    limit_day = table.Column<int>(type: "integer", nullable: false),
                    paused_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_strava_rate_usage", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "strava_sync_state",
                schema: "ingestion",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sync_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    window_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    window_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    next_page = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    found_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    imported_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    failed_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    last_connection_event_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_strava_sync_state", x => x.user_id);
                });

            migrationBuilder.CreateTable(
                name: "sync_jobs",
                schema: "ingestion",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    sync_id = table.Column<Guid>(type: "uuid", nullable: true),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    payload = table.Column<string>(type: "text", nullable: false),
                    priority = table.Column<short>(type: "smallint", nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    locked_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    dedup_key = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    last_error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_jobs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "webhook_events",
                schema: "ingestion",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    dedup_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    owner_id = table.Column<long>(type: "bigint", nullable: false),
                    object_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    object_id = table.Column<long>(type: "bigint", nullable: false),
                    aspect_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    event_time = table.Column<long>(type: "bigint", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_webhook_events", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_sync_jobs_state_priority_next_attempt_at",
                schema: "ingestion",
                table: "sync_jobs",
                columns: new[] { "state", "priority", "next_attempt_at" });

            migrationBuilder.CreateIndex(
                name: "ix_sync_jobs_sync_id",
                schema: "ingestion",
                table: "sync_jobs",
                column: "sync_id");

            migrationBuilder.CreateIndex(
                name: "ix_sync_jobs_user_id",
                schema: "ingestion",
                table: "sync_jobs",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ux_sync_jobs_dedup_key_queued",
                schema: "ingestion",
                table: "sync_jobs",
                column: "dedup_key",
                unique: true,
                filter: "state = 'queued'");

            migrationBuilder.CreateIndex(
                name: "ux_webhook_events_dedup_key",
                schema: "ingestion",
                table: "webhook_events",
                column: "dedup_key",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "inbox",
                schema: "ingestion");

            migrationBuilder.DropTable(
                name: "strava_activity_state",
                schema: "ingestion");

            migrationBuilder.DropTable(
                name: "strava_rate_usage",
                schema: "ingestion");

            migrationBuilder.DropTable(
                name: "strava_sync_state",
                schema: "ingestion");

            migrationBuilder.DropTable(
                name: "sync_jobs",
                schema: "ingestion");

            migrationBuilder.DropTable(
                name: "webhook_events",
                schema: "ingestion");
        }
    }
}
