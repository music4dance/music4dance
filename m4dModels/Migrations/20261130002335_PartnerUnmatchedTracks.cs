using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace m4dModels.Migrations
{
    /// <inheritdoc />
    public partial class PartnerUnmatchedTracks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PartnerUnmatchedTracks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TrackKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Isrc = table.Column<string>(type: "nvarchar(12)", maxLength: 12, nullable: true),
                    AppleMusicId = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    SpotifyId = table.Column<string>(type: "nvarchar(22)", maxLength: 22, nullable: true),
                    Title = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Artist = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    DurationSeconds = table.Column<int>(type: "int", nullable: true),
                    Match = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    CandidateSongIds = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    ClientId = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Requests = table.Column<int>(type: "int", nullable: false),
                    FirstSeen = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LastSeen = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    ResolvedBy = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    SongId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PartnerUnmatchedTracks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PartnerUnmatchedTracks_Status",
                table: "PartnerUnmatchedTracks",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_PartnerUnmatchedTracks_TrackKey",
                table: "PartnerUnmatchedTracks",
                column: "TrackKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PartnerUnmatchedTracks");
        }
    }
}
