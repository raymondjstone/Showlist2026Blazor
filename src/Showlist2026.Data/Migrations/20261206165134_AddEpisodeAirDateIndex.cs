using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Showlist2026.Data.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// Guarded SQL, like AddPerformanceIndexes: the index is created only if absent, so a
    /// database where it was added by hand doesn't fail at startup with error 1913.
    /// </remarks>
    public partial class AddEpisodeAirDateIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Episode_AirDateOffset2' AND object_id = OBJECT_ID('Episode'))
                CREATE NONCLUSTERED INDEX [IX_Episode_AirDateOffset2] ON [dbo].[Episode] ([AirDateOffset2]);
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS [IX_Episode_AirDateOffset2] ON [dbo].[Episode];");
        }
    }
}
