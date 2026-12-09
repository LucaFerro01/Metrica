using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Metrica.Analytics.Migrations
{
    /// <inheritdoc />
    public partial class InitialAnalyticsSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "analytics");

            migrationBuilder.CreateTable(
                name: "activities",
                schema: "analytics",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    external_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    activity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sport = table.Column<string>(type: "text", nullable: false),
                    start_time = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    elapsed_seconds = table.Column<double>(type: "double precision", nullable: false),
                    moving_seconds = table.Column<double>(type: "double precision", nullable: false),
                    distance_meters = table.Column<double>(type: "double precision", nullable: false),
                    elevation_gain_meters = table.Column<double>(type: "double precision", nullable: true),
                    avg_heart_rate = table.Column<double>(type: "double precision", nullable: true),
                    max_heart_rate = table.Column<double>(type: "double precision", nullable: true),
                    avg_power_watts = table.Column<double>(type: "double precision", nullable: true),
                    avg_cadence = table.Column<double>(type: "double precision", nullable: true),
                    laps = table.Column<string>(type: "jsonb", nullable: false),
                    time_offset_seconds = table.Column<double[]>(type: "double precision[]", nullable: false),
                    heart_rate = table.Column<double?[]>(type: "double precision[]", nullable: true),
                    power_watts = table.Column<double?[]>(type: "double precision[]", nullable: true),
                    speed_mps = table.Column<double?[]>(type: "double precision[]", nullable: true),
                    latitude = table.Column<double?[]>(type: "double precision[]", nullable: true),
                    longitude = table.Column<double?[]>(type: "double precision[]", nullable: true),
                    altitude_meters = table.Column<double?[]>(type: "double precision[]", nullable: true),
                    source_updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_event_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_activities", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "activity_tombstones",
                schema: "analytics",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    external_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_activity_tombstones", x => new { x.user_id, x.source, x.external_id });
                });

            migrationBuilder.CreateTable(
                name: "inbox",
                schema: "analytics",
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
                name: "load_settings",
                schema: "analytics",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    ctl_days = table.Column<int>(type: "integer", nullable: false, defaultValue: 42),
                    atl_days = table.Column<int>(type: "integer", nullable: false, defaultValue: 7)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_load_settings", x => x.user_id);
                });

            migrationBuilder.CreateTable(
                name: "profile_values",
                schema: "analytics",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    valid_from = table.Column<DateOnly>(type: "date", nullable: false),
                    value_number = table.Column<double>(type: "double precision", nullable: true),
                    value_text = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_profile_values", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "recompute_jobs",
                schema: "analytics",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    from_date = table.Column<DateOnly>(type: "date", nullable: true),
                    to_date = table.Column<DateOnly>(type: "date", nullable: true),
                    algorithm_version = table.Column<int>(type: "integer", nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    cursor_start_time = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cursor_activity_id = table.Column<Guid>(type: "uuid", nullable: true),
                    processed_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_recompute_jobs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "threshold_proposals",
                schema: "analytics",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    value_number = table.Column<double>(type: "double precision", nullable: false),
                    basis = table.Column<string>(type: "jsonb", nullable: false),
                    basis_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    confidence = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    status = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_threshold_proposals", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "zone_overrides",
                schema: "analytics",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    metric = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    boundaries = table.Column<double[]>(type: "double precision[]", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_zone_overrides", x => new { x.user_id, x.metric });
                });

            migrationBuilder.CreateTable(
                name: "activity_metrics",
                schema: "analytics",
                columns: table => new
                {
                    activity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    algorithm_version = table.Column<int>(type: "integer", nullable: false),
                    computed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    sport = table.Column<string>(type: "text", nullable: false),
                    tss = table.Column<double>(type: "double precision", nullable: true),
                    tss_method = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    normalized_power = table.Column<double>(type: "double precision", nullable: true),
                    intensity_factor = table.Column<double>(type: "double precision", nullable: true),
                    pace_per_100m = table.Column<double>(type: "double precision", nullable: true),
                    vo2max_sample = table.Column<double>(type: "double precision", nullable: true),
                    vo2max_method = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    energy_kj = table.Column<double>(type: "double precision", nullable: true),
                    energy_method = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    zone_seconds = table.Column<string>(type: "jsonb", nullable: false),
                    omitted = table.Column<string>(type: "jsonb", nullable: false),
                    anomalies = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_activity_metrics", x => x.activity_id);
                    table.ForeignKey(
                        name: "fk_activity_metrics_activity",
                        column: x => x.activity_id,
                        principalSchema: "analytics",
                        principalTable: "activities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "best_efforts",
                schema: "analytics",
                columns: table => new
                {
                    activity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    window_key = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sport = table.Column<string>(type: "text", nullable: false),
                    value = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_best_efforts", x => new { x.activity_id, x.kind, x.window_key });
                    table.ForeignKey(
                        name: "fk_best_efforts_activity",
                        column: x => x.activity_id,
                        principalSchema: "analytics",
                        principalTable: "activities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_activities_user_activity",
                schema: "analytics",
                table: "activities",
                columns: new[] { "user_id", "activity_id" });

            migrationBuilder.CreateIndex(
                name: "ix_activities_user_start",
                schema: "analytics",
                table: "activities",
                columns: new[] { "user_id", "start_time" });

            migrationBuilder.CreateIndex(
                name: "ux_activities_user_source_external",
                schema: "analytics",
                table: "activities",
                columns: new[] { "user_id", "source", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_activity_metrics_user_day",
                schema: "analytics",
                table: "activity_metrics",
                columns: new[] { "user_id", "day" });

            migrationBuilder.CreateIndex(
                name: "ix_best_efforts_user_kind_window",
                schema: "analytics",
                table: "best_efforts",
                columns: new[] { "user_id", "kind", "window_key" });

            migrationBuilder.CreateIndex(
                name: "ux_profile_values_user_kind_from",
                schema: "analytics",
                table: "profile_values",
                columns: new[] { "user_id", "kind", "valid_from" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_recompute_jobs_user_state",
                schema: "analytics",
                table: "recompute_jobs",
                columns: new[] { "user_id", "state" });

            migrationBuilder.CreateIndex(
                name: "ux_threshold_proposals_user_kind_basis",
                schema: "analytics",
                table: "threshold_proposals",
                columns: new[] { "user_id", "kind", "basis_hash" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "activity_metrics",
                schema: "analytics");

            migrationBuilder.DropTable(
                name: "activity_tombstones",
                schema: "analytics");

            migrationBuilder.DropTable(
                name: "best_efforts",
                schema: "analytics");

            migrationBuilder.DropTable(
                name: "inbox",
                schema: "analytics");

            migrationBuilder.DropTable(
                name: "load_settings",
                schema: "analytics");

            migrationBuilder.DropTable(
                name: "profile_values",
                schema: "analytics");

            migrationBuilder.DropTable(
                name: "recompute_jobs",
                schema: "analytics");

            migrationBuilder.DropTable(
                name: "threshold_proposals",
                schema: "analytics");

            migrationBuilder.DropTable(
                name: "zone_overrides",
                schema: "analytics");

            migrationBuilder.DropTable(
                name: "activities",
                schema: "analytics");
        }
    }
}
