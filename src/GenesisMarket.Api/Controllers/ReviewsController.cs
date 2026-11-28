using System.Globalization;
using System.Text.Json;
using System.Text.Encodings.Web;
using GenesisMarket.Api.Auth;
using GenesisMarket.Api.Contracts;
using GenesisMarket.Api.Listings;
using GenesisMarket.Api.Moderation;
using GenesisMarket.Api.Profiles;
using GenesisMarket.Api.Security;
using GenesisMarket.Domain.Entities;
using GenesisMarket.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GenesisMarket.Api.Controllers;

/// <summary>
/// Отзывы о продавцах — ядро слоя доверия. Оставить отзыв можно только после
/// реального раскрытия контактов по объявлению; один отзыв на пару (автор,
/// объявление); нельзя оценить сам себя. Агрегат рейтинга у продавца
/// (<c>AverageRating</c>/<c>ReviewsCount</c>) пересчитывается триггером БД
/// в той же транзакции, что и запись/редактирование/скрытие отзыва.
/// </summary>
[Route("api/reviews")]
public class ReviewsController(AppDbContext db, IPublicCodeResolver publicCodes) : ApiControllerBase
{
    private const int DefaultLimit = 20;
    private const int MaxLimit = 50;

    /// <summary>Маркер сортировки курсора отзывов (свежие сверху).</summary>
    private const string CursorToken = "rev";

    /// <summary>Окно, в течение которого автор может редактировать свой отзыв.</summary>
    private static readonly TimeSpan EditWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// Оставить отзыв о продавце по объявлению. Требует, чтобы автор ранее
    /// раскрывал контакты по этому объявлению (анти-накрутка). Дубликат по паре
    /// (автор, объявление) — 409. Отзыв самому себе — 400.
    /// </summary>
    [Authorize]
    [HttpPost]
    public async Task<ActionResult<ReviewResponse>> Create(CreateReviewRequest request, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;

        var listing = await db.Listings.AsNoTracking()
            .Where(l => l.Id == request.ListingId)
            .Select(l => new { l.OwnerId })
            .FirstOrDefaultAsync(ct);

        if (listing is null)
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        if (listing.OwnerId == userId)
            return Problem(title: "Нельзя оставить отзыв на собственное объявление",
                statusCode: StatusCodes.Status400BadRequest);

        // Гейт анти-накрутки: отзыв возможен только после реального раскрытия
        // контактов ЭТИМ пользователем по ЭТОМУ объявлению (журнал ContactReveals).
        var contacted = await db.ContactReveals
            .AnyAsync(r => r.ListingId == request.ListingId && r.ViewerUserId == userId, ct);
        if (!contacted)
            return Problem(
                title: "Отзыв можно оставить только после запроса контактов продавца по этому объявлению",
                statusCode: StatusCodes.Status403Forbidden);

        var text = request.Text.Trim();
        if (text.Length == 0)
            return Problem(title: "Текст отзыва не может быть пустым",
                statusCode: StatusCodes.Status400BadRequest);

        var review = new Review
        {
            ListingId = request.ListingId,
            AuthorId = userId,
            TargetUserId = listing.OwnerId,
            Rating = request.Rating,
            Text = text
        };
        db.Reviews.Add(review);

        // Уведомление адресату отзыва — через outbox в той же транзакции (SaveChanges).
        // Только id отзыва: адресата, оценку и текст обработчик достанет из БД.
        db.OutboxMessages.Add(new OutboxMessage
        {
            Type = OutboxMessage.NewReview,
            Payload = JsonSerializer.Serialize(new { reviewId = review.Id })
        });

        try
        {
            // Триггер reviews_rating_sync пересчитывает агрегат продавца в этой же транзакции.
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" })
        {
            return Problem(title: "Вы уже оставили отзыв по этому объявлению",
                statusCode: StatusCodes.Status409Conflict);
        }

        var author = await AuthorAsync(userId, ct);

        var response = new ReviewResponse(
            review.Id, review.ListingId, author.PublicCode,
            author.DisplayName, BuildAvatarUrl(author.PublicCode, author.AvatarUrl, author.UpdatedAt),
            review.Rating, review.Text, review.CreatedAt, review.UpdatedAt,
            IsEditable: true);

        return Created((string?)null, response);
    }

    /// <summary>
    /// Отзывы о продавце: курсорная пагинация, свежие сверху, скрытые модератором
    /// не отдаются. Публичный эндпоинт.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.ProfileByCode)]
    [HttpGet("~/api/users/by-code/{code}/reviews")]
    public async Task<ActionResult<ReviewsPageResponse>> ForUserByCode(
        string code, [FromQuery] string? cursor, [FromQuery] int? limit, CancellationToken ct)
    {
        var id = await publicCodes.ResolveAsync(code, ct);
        return id is null
            ? Problem(title: "Профиль не найден", statusCode: StatusCodes.Status404NotFound)
            : await ForUser(id.Value, cursor, limit, ct);
    }

    /// <summary>Отзывы по Guid продавца — legacy-адрес, ради уже расшаренных ссылок.</summary>
    [AllowAnonymous]
    [HttpGet("~/api/users/{id:guid}/reviews")]
    public async Task<ActionResult<ReviewsPageResponse>> ForUser(
        Guid id, [FromQuery] string? cursor, [FromQuery] int? limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var viewer = CurrentUserId();

        var query = db.Reviews.AsNoTracking()
            .Where(r => r.TargetUserId == id && !r.IsHidden);

        if (cursor is { Length: > 0 })
        {
            if (!CatalogCursor.TryDecode(cursor, CursorToken, out var key, out var afterId)
                || !long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
                return Problem(title: "Некорректный курсор", statusCode: StatusCodes.Status400BadRequest);

            var after = new DateTimeOffset(ticks, TimeSpan.Zero);
            query = query.Where(r =>
                r.CreatedAt < after ||
                (r.CreatedAt == after && r.Id.CompareTo(afterId) < 0));
        }

        var rows = await query
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Take(take + 1)
            .Select(r => new ReviewRow(
                r.Id, r.ListingId, r.AuthorId, r.Author!.PublicCode,
                r.Author.Profile!.DisplayName,
                r.Author.Profile.AvatarUrl, r.Author.Profile.UpdatedAt,
                r.Rating, r.Text, r.CreatedAt, r.UpdatedAt, r.ReplyText, r.RepliedAt))
            .ToListAsync(ct);

        var hasMore = rows.Count > take;
        var page = rows.Take(take).ToList();
        var now = DateTimeOffset.UtcNow;

        var items = new List<ReviewResponse>(page.Count);
        foreach (var row in page)
        {
            items.Add(new ReviewResponse(
                row.Id, row.ListingId, row.AuthorPublicCode, row.AuthorName,
                BuildAvatarUrl(row.AuthorPublicCode, row.AuthorAvatarUrl, row.AuthorAvatarUpdatedAt),
                row.Rating, row.Text, row.CreatedAt, row.UpdatedAt,
                IsEditable: viewer == row.AuthorId && now - row.CreatedAt <= EditWindow,
                Reply: BuildReply(row.ReplyText, row.RepliedAt)));
        }

        var nextCursor = hasMore
            ? CatalogCursor.Encode(CursorToken,
                page[^1].CreatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture), page[^1].Id)
            : null;

        return Ok(new ReviewsPageResponse(items, nextCursor, hasMore));
    }

    /// <summary>
    /// Редактирование своего отзыва — только в течение 24 часов после публикации.
    /// Позже отзыв можно лишь скрыть модератором.
    /// </summary>
    [Authorize]
    [HttpPut("{id:guid}")]
    public async Task<ActionResult<ReviewResponse>> Update(
        Guid id, UpdateReviewRequest request, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;

        var review = await db.Reviews.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (review is null || review.IsHidden)
            return Problem(title: "Отзыв не найден", statusCode: StatusCodes.Status404NotFound);

        if (review.AuthorId != userId)
            return Forbid();

        if (DateTimeOffset.UtcNow - review.CreatedAt > EditWindow)
            return Problem(title: "Редактировать отзыв можно только в течение 24 часов после публикации",
                statusCode: StatusCodes.Status409Conflict);

        var text = request.Text.Trim();
        if (text.Length == 0)
            return Problem(title: "Текст отзыва не может быть пустым",
                statusCode: StatusCodes.Status400BadRequest);

        review.Rating = request.Rating;
        review.Text = text;
        review.UpdatedAt = DateTimeOffset.UtcNow;

        // Триггер пересчитывает агрегат (изменение оценки влияет на среднее).
        await db.SaveChangesAsync(ct);

        var author = await AuthorAsync(userId, ct);

        return Ok(new ReviewResponse(
            review.Id, review.ListingId, author.PublicCode,
            author.DisplayName, BuildAvatarUrl(author.PublicCode, author.AvatarUrl, author.UpdatedAt),
            review.Rating, review.Text, review.CreatedAt, review.UpdatedAt,
            IsEditable: true));
    }

    /// <summary>
    /// Скрыть отзыв (модерация). Идемпотентно. Скрытый отзыв уходит из публичной
    /// выдачи и из агрегата рейтинга (пересчёт триггером).
    /// </summary>
    [Authorize(Policy = Permissions.ReviewsModerate)]
    [HttpPost("{id:guid}/hide")]
    public async Task<IActionResult> Hide(Guid id, [FromServices] IModerationAudit audit, CancellationToken ct)
    {
        var moderatorId = CurrentUserId()!.Value;

        var review = await db.Reviews.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (review is null)
            return Problem(title: "Отзыв не найден", statusCode: StatusCodes.Status404NotFound);
        if (ConflictOfInterest.ReviewInvolves(review, moderatorId))
            return Problem(title: ConflictOfInterest.OwnReview,
                statusCode: StatusCodes.Status403Forbidden);

        if (review.IsHidden)
            return NoContent();

        review.IsHidden = true;
        review.HiddenByUserId = moderatorId;
        review.UpdatedAt = DateTimeOffset.UtcNow;

        // Решение модератора — в журнал той же транзакцией (SaveChanges ниже).
        audit.Record(ModerationLog.ActionHideReview, ModerationLog.TargetReview, id,
            payload: new { isHidden = true, review.TargetUserId, review.ListingId },
            before: new { isHidden = false });

        // Триггер уберёт отзыв из AverageRating/ReviewsCount продавца.
        await db.SaveChangesAsync(ct);

        return NoContent();
    }

    /// <summary>Проекция строки отзыва для выдачи (имя автора из профиля, не email).</summary>
    private sealed record ReviewRow(
        Guid Id,
        Guid ListingId,
        /// <summary>Нужен только внутри: по нему считается IsEditable. Наружу не уходит.</summary>
        Guid AuthorId,
        string AuthorPublicCode,
        string AuthorName,
        string? AuthorAvatarUrl,
        DateTimeOffset? AuthorAvatarUpdatedAt,
        int Rating,
        string Text,
        DateTimeOffset CreatedAt,
        DateTimeOffset? UpdatedAt,
        string? ReplyText,
        DateTimeOffset? RepliedAt);

    private sealed record AuthorRow(string PublicCode, string DisplayName, string? AvatarUrl, DateTimeOffset? UpdatedAt);

    private Task<AuthorRow> AuthorAsync(Guid userId, CancellationToken ct) =>
        db.Profiles.AsNoTracking()
            .Where(p => p.UserId == userId)
            .Select(p => new AuthorRow(p.User!.PublicCode, p.DisplayName, p.AvatarUrl, p.UpdatedAt))
            .FirstAsync(ct);

    private string? BuildAvatarUrl(string publicCode, string? avatarKey, DateTimeOffset? updatedAt) =>
        avatarKey is null ? null : AvatarUrl.Build(Request, publicCode, updatedAt);

    private static ReviewReplyDto? BuildReply(string? text, DateTimeOffset? repliedAt) =>
        text is null || repliedAt is null ? null : new ReviewReplyDto(HtmlEncoder.Default.Encode(text), repliedAt.Value);
}
