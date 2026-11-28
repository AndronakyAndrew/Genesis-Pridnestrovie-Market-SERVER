using System.Text.Json;
using GenesisMarket.Domain.Enums;

namespace GenesisMarket.Api.Contracts;

public sealed record ShopTrustBadgeDto(string Key, string Label);

public sealed record ShopMeResponse(
    string PublicCode,
    string ShopName,
    string City,
    string? AvatarUrl,
    string? Description,
    bool IsInvitedStore,
    int ListingsCount,
    int FavoritesCount,
    double? RatingAverage,
    int? ReviewsCount,
    IReadOnlyList<ShopTrustBadgeDto> TrustBadges,
    bool HasOrganization,
    int PickupPointsCount,
    int PinnedCount);

public sealed record ShopListingCountsDto(
    int All,
    int Draft,
    int Review,
    int Active,
    int Sold,
    int Archived,
    int Rejected);

public sealed record ShopContactRevealsDto(int Total, int Last7d, int Last30d);
public sealed record ShopChecklistItemDto(string Key, bool? Done);

public sealed record ShopPreviewListingDto(
    Guid Id,
    string Title,
    decimal? Price,
    PriceType PriceType,
    string? ThumbnailUrl);

public sealed record ShopOverviewResponse(
    ShopListingCountsDto Counts,
    int WithoutPhotoCount,
    ShopContactRevealsDto ContactReveals,
    IReadOnlyList<ShopChecklistItemDto> Checklist,
    IReadOnlyList<ShopPreviewListingDto> PreviewListings);

public sealed record ShopShowcaseResponse(
    string DefaultSort,
    bool ShowContactsBlock,
    bool ShowReviewsBlock,
    string? BannerUrl,
    IReadOnlyList<Guid> PinnedListingIds);

public sealed record ShopShowcaseUpdateRequest(
    string? DefaultSort,
    bool? ShowContactsBlock,
    bool? ShowReviewsBlock);

public sealed record ShopPinnedListingsRequest(IReadOnlyList<Guid>? ListingIds);
public sealed record ShopPinnedListingsResponse(IReadOnlyList<Guid> PinnedListingIds);
public sealed record ShopBannerResponse(string BannerUrl);

public sealed record ShopListingItemDto(
    Guid Id,
    string? PublicCode,
    string Title,
    string Category,
    decimal? Price,
    PriceType PriceType,
    string Status,
    string City,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ArchivesAt,
    bool HasPhoto,
    string? ThumbnailUrl);

public sealed record ShopListingsResponse(
    IReadOnlyList<ShopListingItemDto> Items,
    int Total,
    int Page,
    int PageSize,
    ShopListingCountsDto Counts,
    decimal ActiveFixedPriceTotal);

public sealed record ShopBulkActionRequest(IReadOnlyList<Guid>? Ids);

public sealed record ShopBulkActionItemDto(
    Guid Id,
    bool Ok,
    string? Reason,
    string? Status,
    DateTimeOffset? RetryAt);

public sealed record ShopBulkActionResponse(IReadOnlyList<ShopBulkActionItemDto> Items);

public sealed record ShopPickupPointsRequest
{
    public IReadOnlyList<ShopPickupPointInput>? Points { get; init; }

    /// <summary>Undefined when omitted, null when explicitly cleared, string when set.</summary>
    public JsonElement ConditionsNote { get; init; }
}

public sealed record ShopPickupPointInput(
    Guid? Id,
    string? City,
    string? Address,
    string? Note,
    bool IsMain,
    bool IsActive,
    PickupHoursDto? Hours);

public sealed record ShopPickupPointDto(
    Guid Id,
    string City,
    string Address,
    string? Note,
    bool IsMain,
    bool IsActive,
    PickupHoursDto? Hours,
    bool? OpenNow,
    string? ClosesAt,
    string? OpensAt);

public sealed record PickupHoursDto(
    IReadOnlyList<PickupDayHoursDto>? Days,
    string? BreakFrom,
    string? BreakTo);

public sealed record PickupDayHoursDto(int Day, bool Closed, string? From, string? To);

public sealed record ShopPickupPointsResponse(
    IReadOnlyList<ShopPickupPointDto> Points,
    string? ConditionsNote);

public sealed record ShopLinksDto(string? Instagram, string? Website);
