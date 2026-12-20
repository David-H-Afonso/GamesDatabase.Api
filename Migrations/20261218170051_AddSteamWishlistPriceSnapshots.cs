using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GamesDatabase.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddSteamWishlistPriceSnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "steam_wishlist_price_snapshot",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    user_id = table.Column<int>(type: "INTEGER", nullable: false),
                    steam_app_id = table.Column<int>(type: "INTEGER", nullable: false),
                    provider = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    country = table.Column<string>(type: "TEXT", maxLength: 2, nullable: false),
                    status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    final_minor = table.Column<long>(type: "INTEGER", nullable: true),
                    initial_minor = table.Column<long>(type: "INTEGER", nullable: true),
                    currency = table.Column<string>(type: "TEXT", maxLength: 3, nullable: true),
                    discount_percent = table.Column<int>(type: "INTEGER", nullable: true),
                    is_free = table.Column<bool>(type: "INTEGER", nullable: true),
                    source_url = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    checked_at = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_steam_wishlist_price_snapshot", x => x.id);
                    table.CheckConstraint("CK_steam_wishlist_price_amount", "final_minor IS NULL OR final_minor >= 0");
                    table.CheckConstraint("CK_steam_wishlist_price_discount", "discount_percent IS NULL OR discount_percent BETWEEN 0 AND 100");
                    table.CheckConstraint("CK_steam_wishlist_price_status", "status IN ('ok', 'unavailable', 'error', 'unknown')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_steam_wishlist_price_snapshot_user_id_steam_app_id_country_checked_at",
                table: "steam_wishlist_price_snapshot",
                columns: new[] { "user_id", "steam_app_id", "country", "checked_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "steam_wishlist_price_snapshot");
        }
    }
}
