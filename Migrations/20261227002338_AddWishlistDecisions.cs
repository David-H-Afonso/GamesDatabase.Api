using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GamesDatabase.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddWishlistDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "decision_json",
                table: "steam_wishlist_item",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "header_image_url",
                table: "steam_wishlist_item",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "owned_at",
                table: "steam_wishlist_item",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "decision_json",
                table: "steam_wishlist_item");

            migrationBuilder.DropColumn(
                name: "header_image_url",
                table: "steam_wishlist_item");

            migrationBuilder.DropColumn(
                name: "owned_at",
                table: "steam_wishlist_item");
        }
    }
}
