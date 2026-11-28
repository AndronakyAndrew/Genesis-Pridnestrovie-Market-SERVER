using GenesisMarket.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GenesisMarket.Infrastructure.Persistence.Configurations;

public sealed class ShopPinnedListingConfiguration : IEntityTypeConfiguration<ShopPinnedListing>
{
    public void Configure(EntityTypeBuilder<ShopPinnedListing> b)
    {
        b.ToTable("shop_pinned_listings", t =>
            t.HasCheckConstraint("ck_shop_pinned_listings_position", "\"Position\" BETWEEN 0 AND 2"));
        b.HasKey(x => x.Id);
        b.HasOne<BusinessProfile>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Listing>().WithMany().HasForeignKey(x => x.ListingId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.OwnerId, x.ListingId }).IsUnique()
            .HasDatabaseName("ux_shop_pinned_listings_owner_listing");
        b.HasIndex(x => new { x.OwnerId, x.Position }).IsUnique()
            .HasDatabaseName("ux_shop_pinned_listings_owner_position");
    }
}
