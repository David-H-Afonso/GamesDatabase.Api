using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GamesDatabase.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddSteamWishlistAnalysisJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "steam_wishlist_analysis_gate",
                columns: table => new
                {
                    id = table.Column<int>(type: "INTEGER", nullable: false),
                    next_allowed_at = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_steam_wishlist_analysis_gate", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "steam_wishlist_analysis_job",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    user_id = table.Column<int>(type: "INTEGER", nullable: false),
                    active_user_id = table.Column<int>(type: "INTEGER", nullable: true),
                    client_request_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    request_hash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    country = table.Column<string>(type: "TEXT", maxLength: 2, nullable: false),
                    state = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    items_json = table.Column<string>(type: "TEXT", nullable: false),
                    cancel_requested = table.Column<bool>(type: "INTEGER", nullable: false),
                    revision = table.Column<long>(type: "INTEGER", nullable: false),
                    created_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    updated_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    finished_at = table.Column<DateTime>(type: "TEXT", nullable: true),
                    next_attempt_at = table.Column<DateTime>(type: "TEXT", nullable: true),
                    lease_owner = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    lease_until = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_steam_wishlist_analysis_job", x => x.id);
                    table.CheckConstraint("CK_steam_wishlist_job_active_owner", "active_user_id IS NULL OR active_user_id = user_id");
                    table.ForeignKey(
                        name: "FK_steam_wishlist_analysis_job_user_user_id",
                        column: x => x.user_id,
                        principalTable: "user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "steam_wishlist_analysis_gate",
                columns: new[] { "id", "next_allowed_at" },
                values: new object[] { 1, new DateTime(1970, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) });

            migrationBuilder.CreateIndex(
                name: "IX_steam_wishlist_analysis_job_active_user_id",
                table: "steam_wishlist_analysis_job",
                column: "active_user_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_steam_wishlist_analysis_job_active_user_id_next_attempt_at",
                table: "steam_wishlist_analysis_job",
                columns: new[] { "active_user_id", "next_attempt_at" });

            migrationBuilder.CreateIndex(
                name: "IX_steam_wishlist_analysis_job_user_id_client_request_id",
                table: "steam_wishlist_analysis_job",
                columns: new[] { "user_id", "client_request_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "steam_wishlist_analysis_gate");

            migrationBuilder.DropTable(
                name: "steam_wishlist_analysis_job");
        }
    }
}
