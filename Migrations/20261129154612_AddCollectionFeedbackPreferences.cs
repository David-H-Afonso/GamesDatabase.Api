using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GamesDatabase.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddCollectionFeedbackPreferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "color",
                table: "playlist_group",
                type: "TEXT",
                maxLength: 7,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "manual_completion_level",
                table: "game",
                type: "TEXT",
                maxLength: 9,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "daily_game_pick",
                columns: table => new
                {
                    user_id = table.Column<int>(type: "INTEGER", nullable: false),
                    day_number = table.Column<int>(type: "INTEGER", nullable: false),
                    filter_key = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    game_ids_json = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_daily_game_pick", x => new { x.user_id, x.day_number, x.filter_key });
                    table.ForeignKey(
                        name: "FK_daily_game_pick_user_user_id",
                        column: x => x.user_id,
                        principalTable: "user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "daily_game_pick");

            // SQLite supports native DROP COLUMN. An EF table rebuild would
            // reset the AUTOINCREMENT high-water mark to the largest live ID.
            migrationBuilder.Sql("ALTER TABLE playlist_group DROP COLUMN color;");
            migrationBuilder.Sql("ALTER TABLE game DROP COLUMN manual_completion_level;");
        }
    }
}
