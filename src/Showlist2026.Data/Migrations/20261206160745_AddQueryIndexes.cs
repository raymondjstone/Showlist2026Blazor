using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Showlist2026.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddQueryIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Show_needsupdate",
                table: "Show",
                column: "needsupdate");

            migrationBuilder.CreateIndex(
                name: "IX_Show_showid",
                table: "Show",
                column: "showid");

            migrationBuilder.CreateIndex(
                name: "IX_Show_Wanted",
                table: "Show",
                column: "Wanted");

            migrationBuilder.CreateIndex(
                name: "IX_Episode_AirDateOffset2",
                table: "Episode",
                column: "AirDateOffset2");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Show_needsupdate",
                table: "Show");

            migrationBuilder.DropIndex(
                name: "IX_Show_showid",
                table: "Show");

            migrationBuilder.DropIndex(
                name: "IX_Show_Wanted",
                table: "Show");

            migrationBuilder.DropIndex(
                name: "IX_Episode_AirDateOffset2",
                table: "Episode");
        }
    }
}
