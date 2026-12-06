using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace m4dModels.Migrations
{
    /// <summary>
    /// Makes PartnerUnmatchedTracks.Status a concurrency token (no schema change), and moves the
    /// pending fuzzy rows with no Apple Music or Spotify id, queued before the Found status (4)
    /// existed, to Found, as the drain now would.
    /// </summary>
    public partial class PartnerUnmatchedFound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "UPDATE PartnerUnmatchedTracks SET Status = 4 " +
                "WHERE Status = 0 AND Match = 'fuzzy' " +
                "AND (AppleMusicId IS NULL OR AppleMusicId = '') AND (SpotifyId IS NULL OR SpotifyId = '')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Code before this migration knows neither Found (4) nor Checked (5)
            migrationBuilder.Sql(
                "UPDATE PartnerUnmatchedTracks SET Status = 0, ResolvedBy = NULL, ResolvedAt = NULL, SongId = NULL " +
                "WHERE Status IN (4, 5)");
        }
    }
}
