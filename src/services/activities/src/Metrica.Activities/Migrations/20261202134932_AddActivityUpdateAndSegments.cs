using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Metrica.Activities.Migrations
{
    /// <inheritdoc />
    public partial class AddActivityUpdateAndSegments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "source_updated_at",
                schema: "activities",
                table: "activities",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "activity_segment_efforts",
                schema: "activities",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    activity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    external_segment_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    distance_meters = table.Column<double>(type: "double precision", nullable: false),
                    elapsed_seconds = table.Column<double>(type: "double precision", nullable: false),
                    start_offset_seconds = table.Column<double>(type: "double precision", nullable: false),
                    end_offset_seconds = table.Column<double>(type: "double precision", nullable: false),
                    pr_rank = table.Column<short>(type: "smallint", nullable: true),
                    kom_rank = table.Column<short>(type: "smallint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_activity_segment_efforts", x => x.id);
                    table.ForeignKey(
                        name: "fk_activity_segment_efforts_activities_activity_id",
                        column: x => x.activity_id,
                        principalSchema: "activities",
                        principalTable: "activities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "activity_source_revocations",
                schema: "activities",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_activity_source_revocations", x => new { x.user_id, x.source });
                });

            migrationBuilder.CreateTable(
                name: "activity_tombstones",
                schema: "activities",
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

            migrationBuilder.CreateIndex(
                name: "ix_activity_segment_efforts_activity_id",
                schema: "activities",
                table: "activity_segment_efforts",
                column: "activity_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "activity_segment_efforts",
                schema: "activities");

            migrationBuilder.DropTable(
                name: "activity_source_revocations",
                schema: "activities");

            migrationBuilder.DropTable(
                name: "activity_tombstones",
                schema: "activities");

            migrationBuilder.DropColumn(
                name: "source_updated_at",
                schema: "activities",
                table: "activities");
        }
    }
}
