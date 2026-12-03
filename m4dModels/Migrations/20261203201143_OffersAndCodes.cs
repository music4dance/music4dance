using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace m4dModels.Migrations
{
    /// <inheritdoc />
    public partial class OffersAndCodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Offers",
                columns: table => new
                {
                    Id = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    Instructions = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    RedeemUrl = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true),
                    PartnerClientId = table.Column<string>(type: "nvarchar(40)", nullable: true),
                    CodeSource = table.Column<int>(type: "int", nullable: false),
                    SharedCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    SharedLink = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true),
                    Redemption = table.Column<int>(type: "int", nullable: false),
                    Effect = table.Column<int>(type: "int", nullable: false),
                    GrantMonths = table.Column<int>(type: "int", nullable: true),
                    GrantLevel = table.Column<int>(type: "int", nullable: true),
                    Eligibility = table.Column<int>(type: "int", nullable: false),
                    MinLevel = table.Column<int>(type: "int", nullable: true),
                    SubscribedFrom = table.Column<DateOnly>(type: "date", nullable: true),
                    SubscribedTo = table.Column<DateOnly>(type: "date", nullable: true),
                    ClaimLimit = table.Column<int>(type: "int", nullable: false),
                    StartsAt = table.Column<DateOnly>(type: "date", nullable: true),
                    EndsAt = table.Column<DateOnly>(type: "date", nullable: true),
                    Status = table.Column<int>(type: "int", nullable: false),
                    LowStockThreshold = table.Column<int>(type: "int", nullable: true),
                    LowStockEmailed = table.Column<int>(type: "int", nullable: true),
                    ShowTeaser = table.Column<bool>(type: "bit", nullable: false),
                    Created = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CreatedBy = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Offers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Offers_PartnerClients_PartnerClientId",
                        column: x => x.PartnerClientId,
                        principalTable: "PartnerClients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "OfferCodes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    OfferId = table.Column<string>(type: "nvarchar(64)", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Batch = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    ExpiresAt = table.Column<DateOnly>(type: "date", nullable: true),
                    Status = table.Column<int>(type: "int", nullable: false),
                    ImportedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ImportedBy = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    RedeemedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RedeemedByUserId = table.Column<string>(type: "nvarchar(450)", nullable: true),
                    PurchaseSessionId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OfferCodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OfferCodes_AspNetUsers_RedeemedByUserId",
                        column: x => x.RedeemedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_OfferCodes_Offers_OfferId",
                        column: x => x.OfferId,
                        principalTable: "Offers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OfferClaims",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    OfferId = table.Column<string>(type: "nvarchar(64)", nullable: false),
                    OfferCodeId = table.Column<int>(type: "int", nullable: true),
                    UserId = table.Column<string>(type: "nvarchar(450)", nullable: true),
                    Email = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    LimitKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ClaimedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Source = table.Column<int>(type: "int", nullable: false),
                    UserMarkedUsed = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ViewCount = table.Column<int>(type: "int", nullable: false),
                    LastViewedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RevokedBy = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    Note = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OfferClaims", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OfferClaims_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_OfferClaims_OfferCodes_OfferCodeId",
                        column: x => x.OfferCodeId,
                        principalTable: "OfferCodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OfferClaims_Offers_OfferId",
                        column: x => x.OfferId,
                        principalTable: "Offers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OfferClaims_OfferCodeId",
                table: "OfferClaims",
                column: "OfferCodeId");

            migrationBuilder.CreateIndex(
                name: "IX_OfferClaims_OfferId_UserId_LimitKey",
                table: "OfferClaims",
                columns: new[] { "OfferId", "UserId", "LimitKey" },
                unique: true,
                filter: "[UserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OfferClaims_UserId",
                table: "OfferClaims",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_OfferCodes_OfferId_Code",
                table: "OfferCodes",
                columns: new[] { "OfferId", "Code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OfferCodes_OfferId_Status",
                table: "OfferCodes",
                columns: new[] { "OfferId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_OfferCodes_RedeemedByUserId",
                table: "OfferCodes",
                column: "RedeemedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Offers_PartnerClientId",
                table: "Offers",
                column: "PartnerClientId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OfferClaims");

            migrationBuilder.DropTable(
                name: "OfferCodes");

            migrationBuilder.DropTable(
                name: "Offers");
        }
    }
}
