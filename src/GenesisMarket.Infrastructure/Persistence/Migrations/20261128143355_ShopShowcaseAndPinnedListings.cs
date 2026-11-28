using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GenesisMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ShopShowcaseAndPinnedListings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BannerUrl",
                table: "business_profiles",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DefaultSort",
                table: "business_profiles",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "new");

            migrationBuilder.AddColumn<bool>(
                name: "ShowContactsBlock",
                table: "business_profiles",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "ShowReviewsBlock",
                table: "business_profiles",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "shop_pinned_listings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    ListingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_shop_pinned_listings", x => x.Id);
                    table.CheckConstraint("ck_shop_pinned_listings_position", "\"Position\" BETWEEN 0 AND 2");
                    table.ForeignKey(
                        name: "FK_shop_pinned_listings_business_profiles_OwnerId",
                        column: x => x.OwnerId,
                        principalTable: "business_profiles",
                        principalColumn: "UserId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_shop_pinned_listings_listings_ListingId",
                        column: x => x.ListingId,
                        principalTable: "listings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_shop_pinned_listings_ListingId",
                table: "shop_pinned_listings",
                column: "ListingId");

            migrationBuilder.CreateIndex(
                name: "ux_shop_pinned_listings_owner_listing",
                table: "shop_pinned_listings",
                columns: new[] { "OwnerId", "ListingId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_shop_pinned_listings_owner_position",
                table: "shop_pinned_listings",
                columns: new[] { "OwnerId", "Position" },
                unique: true);

            migrationBuilder.Sql("""
                CREATE FUNCTION unpin_shop_listing_after_deactivation() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW."Status" <> 'active' OR NEW."DeletedAt" IS NOT NULL THEN
                        DELETE FROM shop_pinned_listings WHERE "ListingId" = NEW."Id";
                    END IF;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER trg_unpin_shop_listing_after_deactivation
                    AFTER UPDATE OF "Status", "DeletedAt" ON listings
                    FOR EACH ROW EXECUTE FUNCTION unpin_shop_listing_after_deactivation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_unpin_shop_listing_after_deactivation ON listings;
                DROP FUNCTION IF EXISTS unpin_shop_listing_after_deactivation();
                """);

            migrationBuilder.DropTable(
                name: "shop_pinned_listings");

            migrationBuilder.DropColumn(
                name: "BannerUrl",
                table: "business_profiles");

            migrationBuilder.DropColumn(
                name: "DefaultSort",
                table: "business_profiles");

            migrationBuilder.DropColumn(
                name: "ShowContactsBlock",
                table: "business_profiles");

            migrationBuilder.DropColumn(
                name: "ShowReviewsBlock",
                table: "business_profiles");
        }
    }
}
