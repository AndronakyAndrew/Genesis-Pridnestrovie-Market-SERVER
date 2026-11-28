using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using GenesisMarket.Api.Contracts;
using GenesisMarket.Api.Security;
using GenesisMarket.Domain.Enums;
using GenesisMarket.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace GenesisMarket.Api.Controllers;

[Authorize]
[Route("api/shop/reviews")]
public sealed class ShopReviewsController(AppDbContext db) : ApiControllerBase
{
    private const int DefaultPageSize = 20;
    private const int MaxPageSize = 50;

    [HttpGet]
    public async Task<ActionResult<ShopReviewsPageResponse>> GetReviews(
        [FromQuery] string? filter, [FromQuery] int page = 1,
        [FromQuery] int? pageSize = null, CancellationToken ct = default)
    {
        var ownerId = CurrentUserId()!.Value;
        if (!await IsBusinessAsync(ownerId, ct))
            return BusinessRequired();
        if (page < 1 || pageSize is < 1)
            return ProblemWithCode("Номер страницы и размер страницы должны быть положительными числами.",
                "validation_failed", StatusCodes.Status400BadRequest);

        var normalizedFilter = string.IsNullOrWhiteSpace(filter) ? "all" : filter;
        if (normalizedFilter is not ("all" or "unanswered" or "rating5" or "rating4"))
            return ProblemWithCode("Неизвестный фильтр отзывов.", "invalid_review_filter", StatusCodes.Status400BadRequest);

        var allReviews = db.Reviews.AsNoTracking()
            .Where(r => r.TargetUserId == ownerId && !r.IsHidden);

        var aggregate = await allReviews
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                Average = g.Average(r => (double?)r.Rating),
                AnsweredCount = g.Count(r => r.ReplyText != null && r.RepliedAt != null)
            })
            .SingleOrDefaultAsync(ct);
        var distributionRows = await allReviews
            .GroupBy(r => r.Rating)
            .Select(g => new { Rating = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var count = aggregate?.Count ?? 0;
        var answeredCount = aggregate?.AnsweredCount ?? 0;
        var distribution = Enumerable.Range(1, 5)
            .ToDictionary(rating => rating.ToString(), rating => distributionRows
                .Where(row => row.Rating == rating).Select(row => row.Count).FirstOrDefault());
        var summary = new ShopReviewSummaryDto(
            aggregate?.Average,
            count,
            distribution,
            answeredCount,
            count - answeredCount,
            RecommendPercent: null,
            ResponseTime: null,
            DescriptionAccuracy: null,
            PackagingQuality: null);

        var reviews = normalizedFilter switch
        {
            "unanswered" => allReviews.Where(r => r.ReplyText == null || r.RepliedAt == null),
            "rating5" => allReviews.Where(r => r.Rating == 5),
            "rating4" => allReviews.Where(r => r.Rating == 4),
            _ => allReviews
        };
        var size = Math.Min(pageSize ?? DefaultPageSize, MaxPageSize);
        var offset = ((long)page - 1) * size;
        if (offset > int.MaxValue)
            return ProblemWithCode("Номер страницы слишком велик.", "validation_failed", StatusCodes.Status400BadRequest);
        var rows = await reviews
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Skip((int)offset)
            .Take(size)
            .Select(r => new ReviewRow(
                r.Id,
                r.Author!.Profile!.DisplayName,
                r.Rating,
                r.Text,
                r.CreatedAt,
                r.ListingId,
                r.ReplyText,
                r.RepliedAt))
            .ToListAsync(ct);

        // Resolve listings separately: a soft-deleted listing is omitted by the
        // global filter, while the review itself must remain visible.
        var listingIds = rows.Select(r => r.ListingId).Distinct().ToArray();
        var listings = await db.Listings.AsNoTracking()
            .Where(l => listingIds.Contains(l.Id))
            .Select(l => new ListingRow(l.Id, l.Title, l.Price))
            .ToDictionaryAsync(l => l.Id, ct);

        var items = rows.Select(row => new ShopReviewItemDto(
            row.Id,
            row.AuthorName,
            row.Rating,
            row.Text,
            row.CreatedAt,
            listings.TryGetValue(row.ListingId, out var listing)
                ? new ShopReviewListingDto(listing.Id, listing.Title, listing.Price)
                : null,
            BuildReply(row.ReplyText, row.RepliedAt))).ToList();

        return Ok(new ShopReviewsPageResponse(items, page, size, summary));
    }

    [HttpPut("{id:guid}/reply")]
    [EnableRateLimiting(RateLimitPolicies.CreateListing)]
    public async Task<ActionResult<ReviewReplyDto>> PutReply(
        Guid id, ShopReviewReplyRequest request, CancellationToken ct)
    {
        var ownerId = CurrentUserId()!.Value;
        if (!await IsBusinessAsync(ownerId, ct))
            return BusinessRequired();

        var review = await db.Reviews.FirstOrDefaultAsync(
            r => r.Id == id && r.TargetUserId == ownerId && !r.IsHidden, ct);
        if (review is null)
            return ReviewNotFound();

        var text = Normalize(request.Text);
        if (text.Length is < 1 or > 1000)
            return ProblemWithCode("Ответ должен содержать от 1 до 1000 символов.",
                "invalid_reply_text", StatusCodes.Status400BadRequest);

        var now = DateTimeOffset.UtcNow;
        review.ReplyText = text;
        review.RepliedAt = now;
        review.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        return Ok(new ReviewReplyDto(HtmlEncoder.Default.Encode(text), now));
    }

    [HttpDelete("{id:guid}/reply")]
    [EnableRateLimiting(RateLimitPolicies.CreateListing)]
    public async Task<IActionResult> DeleteReply(Guid id, CancellationToken ct)
    {
        var ownerId = CurrentUserId()!.Value;
        if (!await IsBusinessAsync(ownerId, ct))
            return BusinessRequired();

        var review = await db.Reviews.FirstOrDefaultAsync(
            r => r.Id == id && r.TargetUserId == ownerId && !r.IsHidden, ct);
        if (review is null)
            return ReviewNotFound();

        if (review.ReplyText is null && review.RepliedAt is null)
            return NoContent();

        review.ReplyText = null;
        review.RepliedAt = null;
        review.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private Task<bool> IsBusinessAsync(Guid userId, CancellationToken ct) =>
        db.BusinessProfiles.AnyAsync(x => x.UserId == userId && x.AccountType == AccountType.Business, ct);

    private ObjectResult BusinessRequired() =>
        ProblemWithCode("Функция доступна только бизнес-аккаунту.", "business_account_required", StatusCodes.Status403Forbidden);

    private ObjectResult ReviewNotFound() =>
        ProblemWithCode("Отзыв не найден.", "not_found", StatusCodes.Status404NotFound);

    private ObjectResult ProblemWithCode(string title, string code, int status)
    {
        var problem = new ProblemDetails { Status = status, Title = title };
        problem.Extensions["code"] = code;
        return new ObjectResult(problem) { StatusCode = status };
    }

    private static string Normalize(string? value) =>
        Regex.Replace((value ?? string.Empty).Trim(), @"\s+", " ");

    private static ReviewReplyDto? BuildReply(string? text, DateTimeOffset? repliedAt) =>
        text is null || repliedAt is null
            ? null
            : new ReviewReplyDto(HtmlEncoder.Default.Encode(text), repliedAt.Value);

    private sealed record ReviewRow(
        Guid Id, string AuthorName, int Rating, string Text, DateTimeOffset CreatedAt,
        Guid ListingId, string? ReplyText, DateTimeOffset? RepliedAt);

    private sealed record ListingRow(Guid Id, string Title, decimal? Price);
}
