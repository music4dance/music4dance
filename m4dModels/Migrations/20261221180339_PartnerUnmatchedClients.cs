using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace m4dModels.Migrations
{
    /// <summary>
    /// Adds PartnerUnmatchedClients, each client's own lookups of an unmatched track, for the
    /// partner's read-only lookups page, and starts the unmatched tracks afresh. The existing rows
    /// had no per-client counts and some listed candidates the resolver no longer returns (from
    /// before #501); the partner API was only on test, so they're deleted rather than backfilled.
    /// </summary>
    public partial class PartnerUnmatchedClients : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM PartnerUnmatchedTracks");

            migrationBuilder.CreateTable(
                name: "PartnerUnmatchedClients",
                columns: table => new
                {
                    TrackId = table.Column<int>(type: "int", nullable: false),
                    ClientId = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Requests = table.Column<int>(type: "int", nullable: false),
                    FirstSeen = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LastSeen = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PartnerUnmatchedClients", x => new { x.TrackId, x.ClientId });
                    table.ForeignKey(
                        name: "FK_PartnerUnmatchedClients_PartnerUnmatchedTracks_TrackId",
                        column: x => x.TrackId,
                        principalTable: "PartnerUnmatchedTracks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PartnerUnmatchedClients_ClientId",
                table: "PartnerUnmatchedClients",
                column: "ClientId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PartnerUnmatchedClients");
        }
    }
}
