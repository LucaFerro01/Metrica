using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Metrica.TrainingPlan.Migrations
{
    /// <inheritdoc />
    public partial class InitialTrainingPlanSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "training_plan");

            migrationBuilder.CreateTable(
                name: "activity_facts",
                schema: "training_plan",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false),
                    external_id = table.Column<string>(type: "text", nullable: false),
                    activity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sport = table.Column<string>(type: "text", nullable: false),
                    start_time = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    moving_seconds = table.Column<double>(type: "double precision", nullable: true),
                    elapsed_seconds = table.Column<double>(type: "double precision", nullable: true),
                    distance_meters = table.Column<double>(type: "double precision", nullable: true),
                    last_event_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_activity_facts", x => x.id);
                    table.CheckConstraint("ck_activity_facts_sport", "sport IN ('run', 'ride', 'swim', 'other')");
                });

            migrationBuilder.CreateTable(
                name: "inbox",
                schema: "training_plan",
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
                name: "plans",
                schema: "training_plan",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    sport = table.Column<string>(type: "text", nullable: false),
                    goal_name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    goal_date = table.Column<DateOnly>(type: "date", nullable: true),
                    start_date = table.Column<DateOnly>(type: "date", nullable: true),
                    document = table.Column<string>(type: "jsonb", nullable: false),
                    schema_version = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_plans", x => x.id);
                    table.CheckConstraint("ck_plans_sport", "sport IN ('run', 'ride', 'swim', 'multisport')");
                });

            migrationBuilder.CreateTable(
                name: "workout_templates",
                schema: "training_plan",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    sport = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    document = table.Column<string>(type: "jsonb", nullable: false),
                    schema_version = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_workout_templates", x => x.id);
                    table.CheckConstraint("ck_workout_templates_sport", "sport IN ('run', 'ride', 'swim', 'multisport')");
                });

            migrationBuilder.CreateTable(
                name: "calendar_entries",
                schema: "training_plan",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    sport = table.Column<string>(type: "text", nullable: false),
                    title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    document = table.Column<string>(type: "jsonb", nullable: false),
                    schema_version = table.Column<int>(type: "integer", nullable: false),
                    plan_id = table.Column<Guid>(type: "uuid", nullable: true),
                    phase = table.Column<string>(type: "text", nullable: true),
                    edited_by_user = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_calendar_entries", x => x.id);
                    table.CheckConstraint("ck_calendar_entries_sport", "sport IN ('run', 'ride', 'swim', 'multisport')");
                    table.ForeignKey(
                        name: "fk_calendar_entries_plans_plan_id",
                        column: x => x.plan_id,
                        principalSchema: "training_plan",
                        principalTable: "plans",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "matches",
                schema: "training_plan",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    calendar_entry_id = table.Column<Guid>(type: "uuid", nullable: false),
                    activity_fact_id = table.Column<Guid>(type: "uuid", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    dissolved_reason = table.Column<string>(type: "text", nullable: true),
                    score = table.Column<double>(type: "double precision", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_matches", x => x.id);
                    table.CheckConstraint("ck_matches_state", "state IN ('automatic', 'manual', 'dissolved')");
                    table.ForeignKey(
                        name: "fk_matches_activity_facts_activity_fact_id",
                        column: x => x.activity_fact_id,
                        principalSchema: "training_plan",
                        principalTable: "activity_facts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_matches_calendar_entries_calendar_entry_id",
                        column: x => x.calendar_entry_id,
                        principalSchema: "training_plan",
                        principalTable: "calendar_entries",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_activity_facts_activity",
                schema: "training_plan",
                table: "activity_facts",
                column: "activity_id");

            migrationBuilder.CreateIndex(
                name: "ix_activity_facts_user_day_sport",
                schema: "training_plan",
                table: "activity_facts",
                columns: new[] { "user_id", "day", "sport" });

            migrationBuilder.CreateIndex(
                name: "ux_activity_facts_user_source_external",
                schema: "training_plan",
                table: "activity_facts",
                columns: new[] { "user_id", "source", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_calendar_entries_plan",
                schema: "training_plan",
                table: "calendar_entries",
                column: "plan_id");

            migrationBuilder.CreateIndex(
                name: "ix_calendar_entries_user_day",
                schema: "training_plan",
                table: "calendar_entries",
                columns: new[] { "user_id", "day" });

            migrationBuilder.CreateIndex(
                name: "ux_matches_activity_active",
                schema: "training_plan",
                table: "matches",
                column: "activity_fact_id",
                unique: true,
                filter: "state IN ('automatic', 'manual')");

            migrationBuilder.CreateIndex(
                name: "ux_matches_entry_active",
                schema: "training_plan",
                table: "matches",
                column: "calendar_entry_id",
                unique: true,
                filter: "state IN ('automatic', 'manual')");

            migrationBuilder.CreateIndex(
                name: "ux_matches_entry_activity",
                schema: "training_plan",
                table: "matches",
                columns: new[] { "calendar_entry_id", "activity_fact_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_plans_user",
                schema: "training_plan",
                table: "plans",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_workout_templates_user_sport",
                schema: "training_plan",
                table: "workout_templates",
                columns: new[] { "user_id", "sport" });

            migrationBuilder.CreateIndex(
                name: "ix_workout_templates_user_updated",
                schema: "training_plan",
                table: "workout_templates",
                columns: new[] { "user_id", "updated_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "inbox",
                schema: "training_plan");

            migrationBuilder.DropTable(
                name: "matches",
                schema: "training_plan");

            migrationBuilder.DropTable(
                name: "workout_templates",
                schema: "training_plan");

            migrationBuilder.DropTable(
                name: "activity_facts",
                schema: "training_plan");

            migrationBuilder.DropTable(
                name: "calendar_entries",
                schema: "training_plan");

            migrationBuilder.DropTable(
                name: "plans",
                schema: "training_plan");
        }
    }
}
