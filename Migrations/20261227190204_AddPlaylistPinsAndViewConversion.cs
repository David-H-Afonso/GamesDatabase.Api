using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GamesDatabase.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddPlaylistPinsAndViewConversion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "last_opened_at",
                table: "playlist",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "pinned",
                table: "playlist",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "playlist_created_at",
                table: "game_view",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Native DROP COLUMN avoids rebuilding the tables and losing the
            // SQLite AUTOINCREMENT high-water marks on a rehearsed downgrade.
            migrationBuilder.Sql("ALTER TABLE playlist DROP COLUMN last_opened_at;");
            migrationBuilder.Sql("ALTER TABLE playlist DROP COLUMN pinned;");
            migrationBuilder.Sql("ALTER TABLE game_view DROP COLUMN playlist_created_at;");
        }
    }
}
