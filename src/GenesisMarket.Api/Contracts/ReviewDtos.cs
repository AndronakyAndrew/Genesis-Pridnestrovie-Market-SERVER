using System.ComponentModel.DataAnnotations;

namespace GenesisMarket.Api.Contracts;

/// <summary>
/// Создание отзыва о продавце по объявлению. Целевой пользователь (продавец)
/// определяется сервером по владельцу объявления — клиент его не задаёт.
/// </summary>
public record CreateReviewRequest(
    [Required] Guid ListingId,
    [Range(1, 5)] int Rating,
    [Required, MinLength(1), MaxLength(1000)] string Text);

/// <summary>Редактирование отзыва (в течение 24 часов после публикации).</summary>
public record UpdateReviewRequest(
    [Range(1, 5)] int Rating,
    [Required, MinLength(1), MaxLength(1000)] string Text);

/// <summary>
/// Отзыв в публичной выдаче. Автор представлен именем/аватаром из профиля,
/// не email. <see cref="IsEditable"/> — можно ли редактировать (автор + окно 24ч).
/// </summary>
public record ReviewResponse(
    Guid Id,
    Guid ListingId,
    /// <summary>
    /// «ID профиля» автора вместо Guid: по нему строится ссылка на его профиль.
    /// Guid автора наружу не отдаём — это UUID v7, то есть дата регистрации.
    /// </summary>
    string AuthorPublicCode,
    string AuthorName,
    string? AuthorAvatarUrl,
    int Rating,
    string Text,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt,
    bool IsEditable,
    ReviewReplyDto? Reply = null);

/// <summary>Один серверный ответ продавца на отзыв.</summary>
public record ReviewReplyDto(string Text, DateTimeOffset RepliedAt);

/// <summary>Создание или замена ответа продавца.</summary>
public record ShopReviewReplyRequest(
    string? Text);

public record ShopReviewItemDto(
    Guid Id,
    string AuthorName,
    int Rating,
    string Text,
    DateTimeOffset CreatedAt,
    ShopReviewListingDto? Listing,
    ReviewReplyDto? Reply);

public record ShopReviewListingDto(Guid Id, string Title, decimal? Price);

public record ShopReviewSummaryDto(
    double? Average,
    int Count,
    IReadOnlyDictionary<string, int> Distribution,
    int AnsweredCount,
    int UnansweredCount,
    int? RecommendPercent,
    double? ResponseTime,
    double? DescriptionAccuracy,
    double? PackagingQuality);

public record ShopReviewsPageResponse(
    IReadOnlyList<ShopReviewItemDto> Items,
    int Page,
    int PageSize,
    ShopReviewSummaryDto Summary);

/// <summary>Страница отзывов о продавце (курсорная пагинация, скрытые не отдаются).</summary>
public record ReviewsPageResponse(
    IReadOnlyList<ReviewResponse> Items,
    string? NextCursor,
    bool HasMore);
