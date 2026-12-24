using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GamesDatabase.Api.Migrations;

public partial class AddSteamGridDbArtworkDismissals : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "steamgriddb_artwork_dismissal",
            columns: table => new
            {
                user_id = table.Column<int>(type: "INTEGER", nullable: false),
                steamgriddb_id = table.Column<int>(type: "INTEGER", nullable: false),
                role = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                asset_id = table.Column<int>(type: "INTEGER", nullable: false),
                created_at = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey(
                    "PK_steamgriddb_artwork_dismissal",
                    x => new { x.user_id, x.steamgriddb_id, x.role, x.asset_id });
                table.CheckConstraint(
                    "CK_sgdb_artwork_dismissal_role",
                    "role IN ('logo', 'hero', 'cover')");
                table.ForeignKey(
                    name: "FK_steamgriddb_artwork_dismissal_user_user_id",
                    column: x => x.user_id,
                    principalTable: "user",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "steamgriddb_artwork_dismissal");
    }
}
