using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Metrica.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AddStravaConnectionStatus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "status",
                schema: "identity",
                table: "strava_connections",
                type: "text",
                nullable: false,
                defaultValue: "active");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "status",
                schema: "identity",
                table: "strava_connections");
        }
    }
}
