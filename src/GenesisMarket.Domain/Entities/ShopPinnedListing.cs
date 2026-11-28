using GenesisMarket.Domain.Common;

namespace GenesisMarket.Domain.Entities;

/// <summary>Позиция объявления в витрине магазина.</summary>
public sealed class ShopPinnedListing : BaseEntity
{
    public Guid OwnerId { get; set; }
    public Guid ListingId { get; set; }
    public int Position { get; set; }
}
