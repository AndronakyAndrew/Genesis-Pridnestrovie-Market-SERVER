using System.Globalization;
using System.Text.Json;
using FluentValidation;
using FluentValidation.Results;
using GenesisMarket.Api.Audit;
using GenesisMarket.Api.Auth;
using GenesisMarket.Api.Business;
using GenesisMarket.Api.Contracts;
using GenesisMarket.Api.Listings;
using GenesisMarket.Api.Moderation;
using GenesisMarket.Api.Outbox.Telegram;
using GenesisMarket.Api.Profiles;
using GenesisMarket.Api.Security;
using GenesisMarket.Api.Seo;
using GenesisMarket.Api.Telegram.Channel;
using GenesisMarket.Domain.Entities;
using GenesisMarket.Domain.Enums;
using GenesisMarket.Infrastructure.Invitations;
using GenesisMarket.Infrastructure.Persistence;
using GenesisMarket.Infrastructure.Scheduling;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace GenesisMarket.Api.Controllers;

/// <summary>
/// Жизненный цикл объявления: создание (черновик/публикация), карточка,
/// редактирование (владелец), снятие с публикации, отправка на публикацию,
/// свои объявления. Наружу — только DTO.
/// </summary>
public class ListingsController(
    AppDbContext db,
    IPublishingPolicy publishing,
    IAuthorizationService authorization,
    IListingModerationPolicy moderation,
    ICardBlocklist cardBlocklist,
    IListingViewCounter viewCounter,
    IContactRevealService contactReveal,
    IPublicCodeResolver publicCodes,
    IChannelPublisher channelPublisher,
    IValidator<CreateListingRequest> createValidator,
    IValidator<UpdateListingRequest> updateValidator,
    IMemoryCache cache,
    IOptions<ListingOptions> options,
    IOptions<CatalogHygieneOptions> hygiene,
    IOptions<SeoOptions> seo,
    ICatalogReferences references,
    IListingLifecycleService lifecycle) : ApiControllerBase
{
    // Статусы «в обороте» — учитываются в лимите и проверке дубликатов.
    private static readonly ListingStatus[] InCirculation =
        [ListingStatus.Active, ListingStatus.PendingReview];


    private const int DefaultLimit = 20;
    private const int MaxLimit = 50;
    private const int BusinessShowcaseLimit = 10;
    private static readonly TimeSpan BusinessShowcaseCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CountCacheTtl = TimeSpan.FromSeconds(60);

    /// <summary>До десяти новых активных объявлений проверенных бизнесов и магазинов, принявших приглашение.</summary>
    [AllowAnonymous]
    [HttpGet("business-showcase")]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Any)]
    public async Task<ActionResult<BusinessShowcaseResponse>> GetBusinessShowcase(CancellationToken ct)
    {
        const string key = "catalog:business-showcase:v3";
        if (!cache.TryGetValue(key, out BusinessShowcaseResponse? response) || response is null)
        {
            var eligibleCount = await db.Listings.AsNoTracking()
                .CountAsync(l => l.Status == ListingStatus.Active
                    && l.PublishedAt != null
                    && l.ApprovedAt != null
                    && l.Owner != null
                    && ((l.Owner.BusinessProfile != null
                            && l.Owner.BusinessProfile.AccountType == AccountType.Business
                            && l.Owner.BusinessProfile.Status == BusinessVerificationStatus.Verified)
                        || db.SellerInvitations.Any(i => i.Status == InvitationStatus.Accepted
                            && i.AcceptedByUserId == l.OwnerId)), ct);

            // SQL оставляет только две самые новые позиции каждого магазина и ограничивает
            // всю выборку десятью строками, чтобы продавец с большим каталогом не вытеснил остальных.
            var candidates = await db.Listings.AsNoTracking()
                .Where(l => l.Status == ListingStatus.Active
                    && l.PublishedAt != null
                    && l.ApprovedAt != null
                    && l.Owner != null
                    && ((l.Owner.BusinessProfile != null
                            && l.Owner.BusinessProfile.AccountType == AccountType.Business
                            && l.Owner.BusinessProfile.Status == BusinessVerificationStatus.Verified)
                        || db.SellerInvitations.Any(i => i.Status == InvitationStatus.Accepted
                            && i.AcceptedByUserId == l.OwnerId))
                    && db.Listings.Count(other => other.OwnerId == l.OwnerId
                        && other.Status == ListingStatus.Active
                        && other.PublishedAt != null
                        && other.ApprovedAt != null
                        && ((other.Owner != null
                                && other.Owner.BusinessProfile != null
                                && other.Owner.BusinessProfile.AccountType == AccountType.Business
                                && other.Owner.BusinessProfile.Status == BusinessVerificationStatus.Verified)
                            || db.SellerInvitations.Any(i => i.Status == InvitationStatus.Accepted
                                && i.AcceptedByUserId == other.OwnerId))
                        && (other.PublishedAt > l.PublishedAt
                            || (other.PublishedAt == l.PublishedAt
                                && other.Id.CompareTo(l.Id) > 0))) < 2)
                .OrderByDescending(l => l.PublishedAt).ThenByDescending(l => l.Id)
                .Select(l => new
                {
                    l.Id,
                    l.OwnerId,
                    l.Slug,
                    l.Title,
                    l.Price,
                    l.PriceType,
                    l.City,
                    l.Category,
                    l.PublishedAt,
                    l.BumpedAt,
                    l.ApprovedAt,
                    l.FavoritesCount,
                    l.IsExample,
                    FirstImageUrl = l.Images.OrderBy(i => i.SortOrder).Select(i => i.ThumbKey).FirstOrDefault(),
                    PublicCode = l.Owner!.PublicCode,
                    ShopName = l.Owner.BusinessProfile != null
                        && l.Owner.BusinessProfile.AccountType == AccountType.Business
                        && l.Owner.BusinessProfile.Status == BusinessVerificationStatus.Verified
                        ? l.Owner.BusinessProfile.ShopName
                        : db.SellerInvitations
                            .Where(i => i.Status == InvitationStatus.Accepted
                                && i.AcceptedByUserId == l.OwnerId)
                            .OrderByDescending(i => i.AcceptedAt)
                            .Select(i => i.ShopName)
                            .FirstOrDefault() ?? l.Owner.Profile!.DisplayName,
                    AvatarUrl = l.Owner.Profile!.AvatarUrl,
                    IsVerified = (l.Owner.BusinessProfile != null
                            && l.Owner.BusinessProfile.AccountType == AccountType.Business
                            && l.Owner.BusinessProfile.Status == BusinessVerificationStatus.Verified)
                        || db.SellerInvitations.Any(i => i.Status == InvitationStatus.Accepted
                            && i.AcceptedByUserId == l.OwnerId)
                })
                .Take(BusinessShowcaseLimit)
                .ToListAsync(ct);

            var items = candidates
                .OrderByDescending(x => x.PublishedAt)
                .ThenByDescending(x => x.Id)
                .Take(BusinessShowcaseLimit)
                .Select(x => new BusinessShowcaseItem(
                    x.Id, x.Slug, x.Title, x.Price,
                    x.PriceType, x.City, x.Category, x.FirstImageUrl,
                    x.PublishedAt,
                    IsBumped: !x.IsExample && x.BumpedAt is { } bumped
                        && x.PublishedAt is { } published && bumped > published
                        && bumped > (x.ApprovedAt ?? published),
                    x.FavoritesCount, x.IsExample,
                    TitleHighlight: null, IsFavorite: false, IsUnavailable: false,
                    x.PublicCode, x.ShopName, x.AvatarUrl, x.IsVerified))
                .ToList();
            response = new BusinessShowcaseResponse(items, eligibleCount);
            cache.Set(key, response, BusinessShowcaseCacheTtl);
        }

        return Ok(response);
    }

    /// <summary>
    /// Каталог: только Active, курсорная пагинация, сортировка из белого списка.
    /// При <c>q</c> — полнотекстовый поиск (см. <see cref="SearchAsync"/>).
    /// Отдаёт витринную карточку (без телефона/email/UserId владельца).
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Search)]
    [HttpGet]
    public async Task<ActionResult<CatalogPageResponse>> GetAll(
        [FromQuery] CatalogQuery query, CancellationToken ct)
    {
        var (normalized, bad) = await NormalizeFiltersAsync(query, ct);
        if (bad is not null)
            return bad;
        query = normalized;

        var q = CatalogQueryBuilder.NormalizeText(query.Q);

        if (CatalogQueryBuilder.ParseSort(query.Sort) is not { } sort)
            return Problem(title: "Неизвестная сортировка", statusCode: StatusCodes.Status400BadRequest);

        var sellerShowcase = await SellerShowcaseAsync(query.Seller, ct);
        if (sellerShowcase is not null && string.IsNullOrEmpty(query.Sort))
            sort = sellerShowcase.DefaultSort == "price_asc" ? CatalogSort.PriceAsc : CatalogSort.New;

        // Дефолт сортировки при поиске — по релевантности; relevance без q бессмысленна.
        if (q is not null && string.IsNullOrEmpty(query.Sort) && sellerShowcase is null)
            sort = CatalogSort.Relevance;
        if (sort == CatalogSort.Relevance && q is null)
            return Problem(title: "Сортировка relevance требует параметра q",
                statusCode: StatusCodes.Status400BadRequest);

        var limit = Math.Clamp(query.Limit ?? DefaultLimit, 1, MaxLimit);

        // Неизвестный продавец — пустая выдача, а не весь каталог.
        if (await CatalogSourceAsync(query, ct) is not { } source)
            return Ok(new CatalogPageResponse([], NextCursor: null, HasMore: false));

        if (q is not null)
            return await SearchAsync(source, query, q, sort, limit, sellerShowcase, ct);

        // ---- Обычный каталог (без q) ----
        var listings = CatalogQueryBuilder.Filter(source, query);

        if (sellerShowcase is not null)
        {
            if (query.Cursor is { Length: > 0 } showcaseCursor)
            {
                if (!CatalogCursor.TryDecode(showcaseCursor, ShowcaseSortToken(sort), out var cursorKey, out var afterId) ||
                    !TryApplyShowcaseKeyset(listings, sellerShowcase.OwnerId, sort, cursorKey, afterId, out listings))
                    return Problem(title: "Некорректный курсор", statusCode: StatusCodes.Status400BadRequest);
            }

            var showcaseRows = await CatalogQueryBuilder
                .Project(ApplyShowcaseOrder(listings, sellerShowcase.OwnerId, sort).Take(limit + 1))
                .ToListAsync(ct);
            var showcaseItems = showcaseRows.Take(limit).Select(r => r.ToCard()).ToList();
            return await OkPageAsync(await BuildShowcasePageAsync(
                showcaseRows, sort, limit, showcaseItems, sellerShowcase.OwnerId, ct), ct);
        }

        if (query.Cursor is { Length: > 0 } cursor)
        {
            if (!CatalogCursor.TryDecode(cursor, CatalogQueryBuilder.Token(sort), out var key, out var afterId))
                return Problem(title: "Некорректный курсор", statusCode: StatusCodes.Status400BadRequest);
            listings = CatalogQueryBuilder.ApplyKeyset(listings, sort, key, afterId);
        }

        // Тянем на одну запись больше лимита — так узнаём hasMore без отдельного запроса.
        var rows = await CatalogQueryBuilder
            .Project(CatalogQueryBuilder.ApplyOrder(listings, sort).Take(limit + 1))
            .ToListAsync(ct);

        return await OkPageAsync(
            BuildPage(rows, sort, limit, items: rows.Take(limit).Select(r => r.ToCard()).ToList()), ct);
    }

    /// <summary>
    /// Полнотекстовый поиск: websearch_to_tsquery('russian', q) по SearchVector + все фильтры.
    /// Сортировка relevance (ts_rank_cd) или любая из белого списка. Если FTS дал 0 на первой
    /// странице — fuzzy-fallback по опечаткам (pg_trgm), а окончательный ноль — в SearchMisses.
    /// </summary>
    private async Task<ActionResult<CatalogPageResponse>> SearchAsync(
        IQueryable<Listing> source, CatalogQuery query, string q, CatalogSort sort, int limit,
        SellerShowcase? sellerShowcase, CancellationToken ct)
    {
        var filtered = CatalogQueryBuilder.ApplyTextSearch(
            CatalogQueryBuilder.Filter(source, query), q);

        var isFirstPage = query.Cursor is not { Length: > 0 };
        if (!isFirstPage)
        {
            var cursorToken = sellerShowcase is null ? CatalogQueryBuilder.Token(sort) : ShowcaseSortToken(sort);
            if (!CatalogCursor.TryDecode(query.Cursor!, cursorToken, out var key, out var afterId))
                return Problem(title: "Некорректный курсор", statusCode: StatusCodes.Status400BadRequest);

            if (sellerShowcase is not null)
            {
                if (!TryApplyShowcaseKeyset(filtered, sellerShowcase.OwnerId, sort, key, afterId, out filtered, q))
                    return Problem(title: "Некорректный курсор", statusCode: StatusCodes.Status400BadRequest);
            }
            else if (sort == CatalogSort.Relevance)
            {
                if (!float.TryParse(key, NumberStyles.Float, CultureInfo.InvariantCulture, out var rank))
                    return Problem(title: "Некорректный курсор", statusCode: StatusCodes.Status400BadRequest);
                filtered = CatalogQueryBuilder.ApplyRelevanceKeyset(filtered, q, rank, afterId);
            }
            else
            {
                filtered = CatalogQueryBuilder.ApplyKeyset(filtered, sort, key, afterId);
            }
        }

        var projected = sellerShowcase is not null
            ? sort == CatalogSort.Relevance
                ? CatalogQueryBuilder.ProjectWithRank(ApplyShowcaseOrder(filtered, sellerShowcase.OwnerId, sort, q).Take(limit + 1), q)
                : CatalogQueryBuilder.Project(ApplyShowcaseOrder(filtered, sellerShowcase.OwnerId, sort).Take(limit + 1))
            : sort == CatalogSort.Relevance
                ? CatalogQueryBuilder.ProjectWithRank(CatalogQueryBuilder.ApplyRelevanceOrder(filtered, q).Take(limit + 1), q)
                : CatalogQueryBuilder.Project(CatalogQueryBuilder.ApplyOrder(filtered, sort).Take(limit + 1));

        var rows = await projected.ToListAsync(ct);

        // FTS вернул 0 на первой странице → отдельный fuzzy-режим (не смешиваем с FTS).
        if (rows.Count == 0 && isFirstPage)
            return await TrigramFallbackAsync(source, query, q, limit, sellerShowcase, ct);

        var selectedRows = rows.Take(limit).ToList();
        var items = await HighlightAsync(selectedRows, q, ct);
        var page = sellerShowcase is null
            ? BuildPage(rows, sort, limit, items)
            : await BuildShowcasePageAsync(rows, sort, limit, items, sellerShowcase.OwnerId, ct);
        return await OkPageAsync(page, ct);
    }

    /// <summary>Fuzzy-поиск по опечаткам, когда FTS ничего не нашёл. Без keyset (только первая страница).</summary>
    private async Task<ActionResult<CatalogPageResponse>> TrigramFallbackAsync(
        IQueryable<Listing> source, CatalogQuery query, string q, int limit,
        SellerShowcase? sellerShowcase, CancellationToken ct)
    {
        var filtered = CatalogQueryBuilder.Filter(source, query);
        var ordered = sellerShowcase is null
            ? CatalogQueryBuilder.ApplyTrigramFallback(filtered, q)
            : ApplyShowcaseOrder(filtered, sellerShowcase.OwnerId, CatalogSort.Relevance, q, trigramFallback: true);
        var rows = await CatalogQueryBuilder.Project(ordered.Take(limit))
            .ToListAsync(ct);

        // Промах поиска внутри ленты одного продавца — не пробел в каталоге.
        if (rows.Count == 0 && string.IsNullOrEmpty(query.Seller))
        {
            // Ни FTS, ни fuzzy — это пробел в каталоге, логируем для наполнения.
            db.SearchMisses.Add(new SearchMiss { Query = q });
            await db.SaveChangesAsync(ct);
        }

        var items = await HighlightAsync(rows, q, ct);
        var page = sellerShowcase is null
            ? new CatalogPageResponse(items, NextCursor: null, HasMore: false)
            : await BuildShowcasePageAsync(rows, CatalogSort.Relevance, limit, items, sellerShowcase.OwnerId, ct, hasMoreOverride: false);
        return await OkPageAsync(page, ct);
    }

    /// <summary>Достраивает подсвеченный заголовок (ts_headline) к карточкам страницы.</summary>
    private async Task<List<ListingCardResponse>> HighlightAsync(List<CatalogRow> rows, string q, CancellationToken ct)
    {
        if (rows.Count == 0)
            return [];

        var highlights = await SearchHighlighter.HighlightTitlesAsync(
            db, rows.Select(r => r.Id).ToList(), q, ct);

        return rows
            .Select(r => r.ToCard() with { TitleHighlight = highlights.GetValueOrDefault(r.Id) })
            .ToList();
    }

    /// <summary>
    /// Отдаёт страницу каталога, дозаполнив <c>isFavorite</c> для текущего пользователя
    /// ОДНИМ запросом на всю страницу (список Id + WHERE IN), не по одному на карточку.
    /// Аноним и пустая страница — без дополнительного запроса.
    /// </summary>
    private async Task<ActionResult<CatalogPageResponse>> OkPageAsync(CatalogPageResponse page, CancellationToken ct)
    {
        var userId = CurrentUserId();
        if (userId is null || page.Items.Count == 0)
            return Ok(page);

        var ids = page.Items.Select(i => i.Id).ToList();
        var favIds = await db.Favorites.AsNoTracking()
            .Where(f => f.UserId == userId.Value && ids.Contains(f.ListingId))
            .Select(f => f.ListingId)
            .ToHashSetAsync(ct);

        if (favIds.Count == 0)
            return Ok(page);

        var items = page.Items
            .Select(i => favIds.Contains(i.Id) ? i with { IsFavorite = true } : i)
            .ToList();
        return Ok(page with { Items = items });
    }

    private static CatalogPageResponse BuildPage(
        List<CatalogRow> rows, CatalogSort sort, int limit, List<ListingCardResponse> items)
    {
        var hasMore = rows.Count > limit;
        // Курсор нужен только когда есть следующая страница; тогда rows[limit-1] заведомо существует.
        var nextCursor = hasMore
            ? CatalogCursor.Encode(
                CatalogQueryBuilder.Token(sort),
                CatalogQueryBuilder.NextKey(sort, rows[limit - 1]),
                rows[limit - 1].Id)
            : null;
        return new CatalogPageResponse(items, nextCursor, hasMore);
    }

    private sealed record SellerShowcase(Guid OwnerId, string DefaultSort);

    private async Task<SellerShowcase?> SellerShowcaseAsync(string? sellerCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sellerCode) || await publicCodes.ResolveAsync(sellerCode, ct) is not { } ownerId)
            return null;
        var sort = await db.BusinessProfiles.AsNoTracking()
            .Where(x => x.UserId == ownerId && x.AccountType == AccountType.Business)
            .Select(x => x.DefaultSort)
            .FirstOrDefaultAsync(ct);
        return sort is null ? null : new SellerShowcase(ownerId, sort);
    }

    private static string ShowcaseSortToken(CatalogSort sort) => $"showcase-{CatalogQueryBuilder.Token(sort)}";

    private IQueryable<Listing> ApplyShowcaseOrder(
        IQueryable<Listing> query, Guid ownerId, CatalogSort sort, string? searchText = null, bool trigramFallback = false)
    {
        var pins = db.ShopPinnedListings.AsNoTracking().Where(x => x.OwnerId == ownerId);
        var ordered = query
            .OrderBy(l => pins.Where(p => p.ListingId == l.Id).Select(p => (int?)p.Position).FirstOrDefault() == null)
            .ThenBy(l => pins.Where(p => p.ListingId == l.Id).Select(p => (int?)p.Position).FirstOrDefault());

        if (trigramFallback && searchText is not null)
            return ordered.ThenByDescending(l => EF.Functions.TrigramsSimilarity(l.Title, searchText)).ThenByDescending(l => l.Id);

        return sort switch
        {
            CatalogSort.New => ordered.ThenByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id),
            CatalogSort.PriceAsc => ordered.ThenBy(l => l.Price == null).ThenBy(l => l.Price).ThenBy(l => l.Id),
            CatalogSort.PriceDesc => ordered.ThenBy(l => l.Price == null).ThenByDescending(l => l.Price).ThenBy(l => l.Id),
            CatalogSort.Popular => ordered.ThenByDescending(l => l.ViewsCount).ThenByDescending(l => l.Id),
            CatalogSort.Relevance when searchText is not null => ordered
                .ThenByDescending(l => EF.Property<NpgsqlTsVector>(l, "SearchVector")
                    .RankCoverDensity(EF.Functions.WebSearchToTsQuery("russian", searchText)))
                .ThenByDescending(l => l.Id),
            _ => ordered.ThenByDescending(l => l.BumpedAt ?? l.PublishedAt ?? l.CreatedAt).ThenByDescending(l => l.Id)
        };
    }

    private bool TryApplyShowcaseKeyset(
        IQueryable<Listing> query, Guid ownerId, CatalogSort sort, string cursorKey, Guid afterId,
        out IQueryable<Listing> result, string? searchText = null)
    {
        result = query;
        var parts = cursorKey.Split(':', 2);
        if (parts.Length != 2)
            return false;

        var pins = db.ShopPinnedListings.AsNoTracking().Where(x => x.OwnerId == ownerId);
        if (parts[0] == "p" && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var position))
        {
            result = query.Where(l => pins.Any(p => p.ListingId == l.Id && p.Position > position)
                || !pins.Any(p => p.ListingId == l.Id));
            return true;
        }
        if (parts[0] != "u")
            return false;

        var unpinned = query.Where(l => !pins.Any(p => p.ListingId == l.Id));
        if (sort == CatalogSort.Relevance)
        {
            if (searchText is null || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var rank))
                return false;
            result = CatalogQueryBuilder.ApplyRelevanceKeyset(unpinned, searchText, rank, afterId);
        }
        else
        {
            try
            {
                result = CatalogQueryBuilder.ApplyKeyset(unpinned, sort, parts[1], afterId);
            }
            catch (FormatException)
            {
                return false;
            }
        }
        return true;
    }

    private async Task<CatalogPageResponse> BuildShowcasePageAsync(
        List<CatalogRow> rows, CatalogSort sort, int limit, List<ListingCardResponse> items,
        Guid ownerId, CancellationToken ct, bool? hasMoreOverride = null)
    {
        var hasMore = hasMoreOverride ?? rows.Count > limit;
        string? nextCursor = null;
        if (hasMore)
        {
            var last = rows[limit - 1];
            var position = await db.ShopPinnedListings.AsNoTracking()
                .Where(x => x.OwnerId == ownerId && x.ListingId == last.Id)
                .Select(x => (int?)x.Position)
                .FirstOrDefaultAsync(ct);
            var key = position is { } pinPosition
                ? $"p:{pinPosition}"
                : $"u:{CatalogQueryBuilder.NextKey(sort, last)}";
            nextCursor = CatalogCursor.Encode(ShowcaseSortToken(sort), key, last.Id);
        }
        return new CatalogPageResponse(items, nextCursor, hasMore);
    }

    /// <summary>
    /// Общее количество по тем же фильтрам, что и каталог. Точный COUNT дорог,
    /// поэтому результат кэшируется на 60 секунд по набору фильтров.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("count")]
    public async Task<ActionResult<ListingCountResponse>> Count(
        [FromQuery] CatalogQuery query, CancellationToken ct)
    {
        var (normalized, bad) = await NormalizeFiltersAsync(query, ct);
        if (bad is not null)
            return bad;
        query = normalized;

        var cacheKey = CountCacheKey(query);
        if (!cache.TryGetValue(cacheKey, out long total))
        {
            // Неизвестный продавец — 0, а не размер всего каталога.
            total = await CatalogSourceAsync(query, ct) is { } source
                ? await CatalogQueryBuilder.Filter(source, query).LongCountAsync(ct)
                : 0;
            cache.Set(cacheKey, total, CountCacheTtl);
        }

        return Ok(new ListingCountResponse(total));
    }

    [AllowAnonymous]
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ListingResponse>> GetById(Guid id, CancellationToken ct)
    {
        var listing = await db.Listings.AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (listing is null || !CanSee(listing))
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        if (listing.Status == ListingStatus.Active)
            await viewCounter.RegisterAsync(listing.Id, ClientIp(), ct);

        return Ok(await ToResponseAsync(listing, await RevealCountAsync(listing.Id, ct), await IsFavoriteAsync(listing.Id, ct)));
    }

    [AllowAnonymous]
    [HttpGet("by-slug/{slug}")]
    public async Task<ActionResult<ListingResponse>> GetBySlug(string slug, CancellationToken ct)
    {
        var listing = await db.Listings.AsNoTracking().FirstOrDefaultAsync(l => l.Slug == slug, ct);
        if (listing is null || !CanSee(listing))
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        if (listing.Status == ListingStatus.Active)
            await viewCounter.RegisterAsync(listing.Id, ClientIp(), ct);

        return Ok(await ToResponseAsync(listing, await RevealCountAsync(listing.Id, ct), await IsFavoriteAsync(listing.Id, ct)));
    }

    /// <summary>
    /// Раскрытие контактов продавца — только для Active-объявления незабаненного продавца.
    /// Телефон и привязанные к нему Viber/WhatsApp отдаются, только если ShowPhoneInListing = true;
    /// при скрытом номере остаётся Telegram (строится из username, номер не раскрывает).
    /// Если показать нечего — единый 404 без объяснения причины. Телефон нигде больше в API не отдаётся.
    /// Демонстрационное объявление (IsExample) — сразу 404: без задержки и без записи в журнал.
    ///
    /// Анти-скрейпинг, по возрастанию цены обхода:
    /// <list type="number">
    /// <item>подтверждённая почта у авторизованного — иначе одноразовый аккаунт
    /// (регистрация ничего не проверяет) стоил бы ноль, а давал 30 контактов в час;</item>
    /// <item>rate-limit в памяти процесса (политика "contact"): аноним по IP, авторизованный
    /// по пользователю — дешёвая защита от всплеска;</item>
    /// <item>квота аккаунта по журналу в БД — она, в отличие от предыдущей, переживает
    /// рестарт контейнера и считает скользящее окно;</item>
    /// <item>задержка анонимам и журнал раскрытий с алертом по IpHash.</item>
    /// </list>
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Contact)]
    [HttpGet("{id:guid}/contact")]
    public async Task<ActionResult<SellerContactResponse>> GetContact(Guid id, CancellationToken ct)
    {
        var userId = CurrentUserId();

        // Подтверждённая почта обязательна: регистрация ничего не проверяет, поэтому
        // без этого условия одноразовый аккаунт давал бы 30 контактов в час, а завести
        // их можно пачками. Проверка стоит первой — она о том, КТО спрашивает, и потому
        // не зависит от судьбы объявления и ничего о нём не сообщает.
        if (userId is { } viewerId && !await IsEmailVerifiedAsync(viewerId, ct))
            return Problem(
                title: "Подтвердите электронную почту, чтобы увидеть контакты продавца",
                statusCode: StatusCodes.Status403Forbidden);

        // Первый лимит — на встроенном RateLimiter (политика "contact"): аноним по IP,
        // авторизованный по пользователю. Middleware отрабатывает ДО экшена, поэтому
        // запрос к примеру квоту всё же расходует. Здесь — квота по журналу, задержка
        // анонимам и сама запись в журнал.

        // Телефон/username продавца читаются ТОЛЬКО здесь и только для построения ссылок.
        // Запрос стоит до задержки: признак примера нужен раньше всей анти-скрейпинг логики.
        var seller = await db.Listings.AsNoTracking()
            .Where(l => l.Id == id && l.Status == ListingStatus.Active)
            .Select(l => new
            {
                l.IsExample,
                l.Owner!.IsBanned,
                l.Owner.PhoneE164,
                ShowPhone = l.Owner.Profile!.ShowPhoneInListing,
                l.Owner.Profile.TelegramUsername,
                l.Owner.Profile.ViberEnabled,
                l.Owner.Profile.WhatsappEnabled
            })
            .FirstOrDefaultAsync(ct);

        // Пример: настоящего продавца за ним нет. Тот же 404, что и для отсутствующего
        // объявления, и никакой записи в ContactReveals — пример не набирает раскрытий
        // и не открывает гейт отзывов (ReviewsController требует раскрытия).
        if (seller is { IsExample: true })
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        // Анонимов намеренно замедляем — массовый обход дороже единичного просмотра.
        if (userId is null)
            await contactReveal.DelayAnonymousAsync(ct);

        if (seller is null || seller.IsBanned)
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        // Квота аккаунта — по журналу в БД (переживает рестарт), в дополнение к
        // счётчику в памяти. Стоит до сборки ссылок: исчерпанная квота решается
        // по тому, КТО спрашивает, и контактов при этом касаться незачем.
        if (userId is { } quotaUserId &&
            await contactReveal.QuotaRetryAfterAsync(quotaUserId, ct) is { } retryAfter)
            return TooManyRequests(retryAfter);

        // Скрытый номер в построитель не попадает вовсе — вместе с ним отпадают
        // Viber и WhatsApp, чьи ссылки содержат номер.
        var visiblePhone = seller.ShowPhone ? seller.PhoneE164 : null;
        var contact = ContactLinkBuilder.Build(
            visiblePhone, seller.TelegramUsername, seller.ViberEnabled, seller.WhatsappEnabled);

        // Единый 404 без деталей и тогда, когда показать нечего: номер скрыт или
        // не задан, а Telegram не указан. Скрейпер не отличит «скрыто» от «нет».
        if (contact.Phone is null && contact.TelegramUrl is null)
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        await contactReveal.RecordAsync(id, userId, contactReveal.HashIp(ClientIp()), ct);

        return Ok(contact);
    }

    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.CreateListing)]
    [HttpPost]
    public async Task<ActionResult<ListingResponse>> Create(CreateListingRequest request, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;

        var validation = await createValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return Invalid(validation);

        if (await CatalogCodesAsync(request.Category, request.City, null, ct) is not { } codes)
            return Problem(title: "Неизвестная или выключенная категория либо город",
                statusCode: StatusCodes.Status400BadRequest);
        request = request with { Category = codes.Category, City = codes.City };

        if (!await SubcategoryValidAsync(request.Category, request.SubcategoryId, current: null, ct))
            return Problem(title: "Подкатегория не найдена или не соответствует категории",
                statusCode: StatusCodes.Status400BadRequest);

        if (await DuplicateExistsAsync(userId, request.Category, request.Title, ct))
            return Problem(title: "У вас уже есть объявление с таким названием в этой категории",
                statusCode: StatusCodes.Status409Conflict);

        var listing = new Listing
        {
            Slug = "", // проставим при сохранении (нужен Id)
            Title = request.Title,
            Description = request.Description,
            Price = request.Price,
            PriceType = request.PriceType,
            Category = request.Category,
            SubcategoryId = request.SubcategoryId,
            City = request.City,
            District = request.District,
            Condition = request.Condition,
            Status = ListingStatus.Draft,
            OwnerId = userId
        };

        if (request.Publish)
        {
            var (guard, author) = await PublishGuardAsync(userId, ct);
            if (guard is not null)
                return guard;

            // hasImages: true намеренно. Объявление создаётся одним запросом, фотографии
            // грузятся следующим — на этот момент их не может быть физически ни у кого,
            // и штраф «нет фото» ударил бы по всем без разбора. На редактировании и
            // восстановлении из архива признак уже считается по факту.
            var decision = await cardBlocklist.EnforceAsync(
                moderation.Resolve(author, request.Title, request.Description, request.Price, request.Category,
                    hasImages: true),
                request.Title, request.Description, ct);
            listing.Publish(decision.Mode, DateTimeOffset.UtcNow, decision.Priority);

            // Доверенный автор (Auto) — объявление одобрено сразу: в очередь канала в той же
            // транзакции. Пре- и постмодерация ждут решения модератора (см. ModerationController.Approve).
            await EnqueueChannelPublishAsync(listing, ct);
        }

        await SaveNewWithSlugAsync(listing, ct);
        return CreatedAtAction(nameof(GetById), new { id = listing.Id }, await ToResponseAsync(listing));
    }

    [Authorize]
    [HttpPatch("{id:guid}")]
    public async Task<ActionResult<ListingResponse>> Update(
        Guid id, UpdateListingRequest request, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;

        // Только владелец. Фильтр по OwnerId ⇒ «нет объекта» и «чужой» дают 404.
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == id && l.OwnerId == userId, ct);
        if (listing is null)
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        var validation = await updateValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return Invalid(validation);

        if (await CatalogCodesAsync(request.Category, request.City, listing, ct) is not { } codes)
            return Problem(title: "Неизвестная или выключенная категория либо город",
                statusCode: StatusCodes.Status400BadRequest);
        request = request with { Category = codes.Category, City = codes.City };

        if (!await SubcategoryValidAsync(request.Category, request.SubcategoryId, listing.SubcategoryId, ct))
            return Problem(title: "Подкатегория не найдена или не соответствует категории",
                statusCode: StatusCodes.Status400BadRequest);

        // Существенно ли меняется объявление — считаем ДО присваивания новых значений.
        var substantial = IsSubstantialEdit(listing, request);

        // Обновляем только редактируемые поля. Status/Slug/ViewsCount/PublishedAt не трогаем.
        listing.Title = request.Title;
        listing.Description = request.Description;
        listing.Price = request.Price;
        listing.PriceType = request.PriceType;
        listing.Category = request.Category;
        listing.SubcategoryId = request.SubcategoryId;
        listing.City = request.City;
        listing.District = request.District;
        listing.Condition = request.Condition;
        listing.UpdatedAt = DateTimeOffset.UtcNow;

        // Главный обходной путь автопубликации: опубликовать безобидное объявление,
        // дождаться выхода в каталог и переписать текст. Поэтому существенная правка
        // уже опубликованного объявления заново проходит политику модерации — и при
        // низком score уезжает из каталога обратно на премодерацию.
        if (substantial && listing.Status is ListingStatus.Active or ListingStatus.PendingReview)
        {
            var author = await db.Users.FirstAsync(u => u.Id == userId, ct);
            var decision = await ResolvePublishAsync(author, listing, ct);

            var wasInCatalog = listing.Status == ListingStatus.Active;
            listing.SendToReview(decision.Mode, DateTimeOffset.UtcNow, decision.Priority);

            // Ушло из каталога на повторную премодерацию — снимаем пост в канале.
            if (wasInCatalog && listing.Status == ListingStatus.PendingReview)
                EnqueueChannelMark(listing.Id, ChannelMark.Archived);
        }

        await db.SaveChangesAsync(ct);
        return Ok(await ToResponseAsync(listing, await RevealCountAsync(listing.Id, ct)));
    }

    [Authorize]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(
        Guid id, [FromQuery] string? reason, [FromServices] IModerationAudit audit, CancellationToken ct)
    {
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == id, ct);
        if (listing is null)
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        // Снять с публикации может владелец или модератор (существование публично → 403).
        var result = await authorization.AuthorizeAsync(User, listing, ResourceOwnerRequirement.Policy);
        if (!result.Succeeded)
            return Forbid();

        // Для владельца одиночная ручка и bulk-archive используют один переход.
        if (listing.OwnerId == CurrentUserId())
        {
            var archived = await lifecycle.ArchiveAsync(CurrentUserId()!.Value, id, ct);
            return archived.Reason is null
                ? NoContent()
                : Problem(title: archived.ErrorTitle, statusCode: archived.HttpStatus);
        }

        // Чужое объявление снимает сотрудник — это решение модерации: пишется в журнал
        // той же транзакцией, что и сам переход (SaveChanges ниже).
        if (listing.OwnerId != CurrentUserId())
            audit.Record(ModerationLog.ActionHideListing, ModerationLog.TargetListing, id,
                reason: string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
                payload: new { status = nameof(ListingStatus.Archived) },
                before: new { status = listing.Status.ToString() });

        // Снятие с публикации = уход в архив (переход — доменным методом).
        listing.Archive(DateTimeOffset.UtcNow);
        // Помечаем пост в канале «Снято с публикации» (обработчик стерпит отсутствие поста).
        EnqueueChannelMark(listing.Id, ChannelMark.Archived);
        await db.SaveChangesAsync(ct);

        return NoContent();
    }

    [Authorize]
    [HttpPost("{id:guid}/publish")]
    public async Task<ActionResult<ListingResponse>> Publish(Guid id, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;
        var result = await lifecycle.PublishAsync(userId, id, ct);
        if (result.Reason is not null && result.Reason != "moderation_required")
            return Problem(title: result.ErrorTitle, statusCode: result.HttpStatus);
        return Ok(await ToResponseAsync(result.Listing!, await RevealCountAsync(id, ct)));
    }

    /// <summary>
    /// Поднятие объявления: обновляет BumpedAt (объявление всплывает в начало каталога).
    /// Бесплатно, не чаще одного раза в N дней (платных услуг в MVP нет). Лимит проверяется
    /// на сервере под блокировкой строки (SELECT ... FOR UPDATE): два параллельных запроса
    /// не поднимут объявление дважды — второй дождётся первого и увидит свежий BumpedAt.
    /// </summary>
    [Authorize]
    [HttpPost("{id:guid}/bump")]
    public async Task<ActionResult<ListingResponse>> Bump(Guid id, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;
        var result = await lifecycle.BumpAsync(userId, id, ct);
        if (result.Reason == "bump_cooldown" && result.RetryAt is { } retryAt)
            return TooManyRequests((int)Math.Ceiling((retryAt - DateTimeOffset.UtcNow).TotalSeconds),
                result.ErrorTitle ?? "Поднятие пока недоступно");
        if (result.Reason is not null)
            return Problem(title: result.ErrorTitle, statusCode: result.HttpStatus);
        return Ok(await ToResponseAsync(result.Listing!, await RevealCountAsync(id, ct)));
    }

    /// <summary>Продлить срок активного объявления, не меняя его позицию в каталоге.</summary>
    [Authorize]
    [HttpPost("{id:guid}/extend")]
    public async Task<ActionResult<ListingResponse>> Extend(Guid id, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;
        var now = DateTimeOffset.UtcNow;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var listing = (await db.Listings
            .FromSql($"SELECT * FROM listings WHERE \"Id\" = {id} FOR UPDATE")
            .IgnoreQueryFilters()
            .ToListAsync(ct)).FirstOrDefault();

        if (listing is null || listing.DeletedAt is not null || listing.OwnerId != userId)
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);
        if (listing.Status != ListingStatus.Active)
            return Problem(title: "Продлить можно только активное объявление",
                statusCode: StatusCodes.Status409Conflict);

        var currentArchiveAt = listing.ArchiveAt ??
            (listing.BumpedAt ?? listing.PublishedAt ?? listing.CreatedAt).AddDays(hygiene.Value.ArchiveAfterDays);
        if (currentArchiveAt > now.AddDays(hygiene.Value.ExtendWindowDays))
            return Problem(title: $"Продлить срок можно за {hygiene.Value.ExtendWindowDays} дн. до архивации",
                statusCode: StatusCodes.Status409Conflict);

        listing.ExtendArchive(now.AddDays(hygiene.Value.ArchiveAfterDays), now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(await ToResponseAsync(listing, await RevealCountAsync(listing.Id, ct)));
    }

    /// <summary>
    /// Отметить объявление проданным: Active → Sold. Оно остаётся доступным по прямой
    /// ссылке (там отзывы и история), но уходит из каталога и получает noindex на фронте.
    /// Обратный переход Sold → Active разрешён в течение N дней (см. <see cref="Reactivate"/>).
    /// </summary>
    [Authorize]
    [HttpPost("{id:guid}/mark-sold")]
    public async Task<ActionResult<ListingResponse>> MarkSold(Guid id, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;

        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == id && l.OwnerId == userId, ct);
        if (listing is null)
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        if (listing.Status != ListingStatus.Active)
            return Problem(title: "Отметить проданным можно только активное объявление",
                statusCode: StatusCodes.Status409Conflict);

        listing.MarkSold(DateTimeOffset.UtcNow);
        // Помечаем пост в канале «Продано» (в той же транзакции; обработчик стерпит отсутствие поста).
        EnqueueChannelMark(listing.Id, ChannelMark.Sold);
        await db.SaveChangesAsync(ct);

        return Ok(await ToResponseAsync(listing, await RevealCountAsync(listing.Id, ct)));
    }

    /// <summary>
    /// Вернуть проданное объявление в продажу: Sold → Active. Разрешено только в течение
    /// <see cref="CatalogHygieneOptions.SoldReactivationDays"/> дней с момента продажи.
    /// </summary>
    [Authorize]
    [HttpPost("{id:guid}/reactivate")]
    public async Task<ActionResult<ListingResponse>> Reactivate(Guid id, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;

        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == id && l.OwnerId == userId, ct);
        if (listing is null)
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        if (listing.Status != ListingStatus.Sold)
            return Problem(title: "Вернуть в продажу можно только проданное объявление",
                statusCode: StatusCodes.Status409Conflict);

        var window = TimeSpan.FromDays(hygiene.Value.SoldReactivationDays);
        if (listing.SoldAt is { } soldAt && DateTimeOffset.UtcNow - soldAt > window)
            return Problem(
                title: $"Вернуть в продажу можно только в течение {hygiene.Value.SoldReactivationDays} дн. после продажи",
                statusCode: StatusCodes.Status409Conflict);

        listing.ReactivateFromSold(DateTimeOffset.UtcNow);
        // Вернулось в продажу — пост получает обратно полную подпись и кнопку (правку доставит outbox).
        await EnqueueChannelPublishAsync(listing, ct);
        await db.SaveChangesAsync(ct);

        return Ok(await ToResponseAsync(listing, await RevealCountAsync(listing.Id, ct)));
    }

    /// <summary>
    /// Восстановить объявление из архива: Archived → Active. Разрешено, если с момента
    /// архивации прошло не более <see cref="CatalogHygieneOptions.RestoreWithinDays"/> дней.
    /// Если автор получал reject за последние N дней — восстановление проходит премодерацию
    /// заново (Archived → PendingReview).
    /// </summary>
    [Authorize]
    [HttpPost("{id:guid}/restore")]
    public async Task<ActionResult<ListingResponse>> Restore(Guid id, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;

        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == id && l.OwnerId == userId, ct);
        if (listing is null)
            return Problem(title: "Объявление не найдено", statusCode: StatusCodes.Status404NotFound);

        if (listing.Status != ListingStatus.Archived)
            return Problem(title: "Восстановить можно только объявление из архива",
                statusCode: StatusCodes.Status409Conflict);

        var window = TimeSpan.FromDays(hygiene.Value.RestoreWithinDays);
        if (listing.ArchivedAt is { } archivedAt && DateTimeOffset.UtcNow - archivedAt > window)
            return Problem(
                title: $"Восстановить можно только в течение {hygiene.Value.RestoreWithinDays} дн. после архивации",
                statusCode: StatusCodes.Status409Conflict);

        // Восстановление — это возвращение в каталог, то есть публикация: те же ворота,
        // что у POST /publish (подтверждённый контакт, лимит «в обороте»). Без этой
        // проверки restore был бы обходом обоих ограничений.
        var (guard, author) = await PublishGuardAsync(userId, ct);
        if (guard is not null)
            return guard;

        // И та же политика модерации: свежий отказ модератора или рисковый текст
        // (объявление могли отредактировать, пока оно лежало в архиве) снова уводят
        // объявление на проверку.
        var decision = await ResolvePublishAsync(author, listing, ct);
        listing.RestoreFromArchive(decision.Mode, DateTimeOffset.UtcNow, decision.Priority);

        // Вернулось в каталог без проверки — снимаем пометку «Снято» с поста (или ставим в очередь,
        // если поста не было). Ушло на проверку — канал ждёт одобрения модератора.
        await EnqueueChannelPublishAsync(listing, ct);

        await db.SaveChangesAsync(ct);

        return Ok(await ToResponseAsync(listing, await RevealCountAsync(listing.Id, ct)));
    }

    [Authorize]
    [HttpGet("~/api/me/listings")]
    public async Task<ActionResult<IReadOnlyList<ListingResponse>>> MyListings(
        [FromQuery] ListingStatus? status, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;

        var query = db.Listings.AsNoTracking().Where(l => l.OwnerId == userId);
        if (status is { } s)
            query = query.Where(l => l.Status == s);

        var listings = await query
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync(ct);

        // Агрегат раскрытий — одним GROUP BY по всем id, без N+1.
        var ids = listings.Select(l => l.Id).ToList();
        var counts = await db.ContactReveals
            .Where(r => ids.Contains(r.ListingId))
            .GroupBy(r => r.ListingId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        // Владелец у всех строк один — код берётся из кеша ToResponseAsync, не запросом на строку.
        var items = new List<ListingResponse>(listings.Count);
        foreach (var l in listings)
            items.Add(await ToResponseAsync(l, counts.GetValueOrDefault(l.Id), ct: ct));

        return Ok(items);
    }

    /// <summary>
    /// Счётчики «моих объявлений» по статусам — для вкладок над списком.
    /// Ответ: <c>{ "all": 12, "Draft": 3, "PendingReview": 0, "Active": 7, ... }</c>.
    ///
    /// Ключи статусов — те же литералы, что принимает <c>?status=</c> у
    /// <see cref="MyListings"/>, поэтому вкладка подставляет ключ в фильтр как есть.
    /// Статусы с нулём тоже присутствуют: дорисовывать недостающие — не работа клиента.
    ///
    /// Условия выборки обязаны совпадать со списком. Здесь это тот же
    /// <c>db.Listings</c> без <c>IgnoreQueryFilters()</c>, поэтому глобальный фильтр
    /// мягкого удаления (<c>DeletedAt == null</c>) применяется к счётчикам так же,
    /// как и к списку — иначе сумма разошлась бы с выдачей на число удалённых.
    /// </summary>
    [Authorize]
    [HttpGet("~/api/me/listings/counts")]
    public async Task<ActionResult<IReadOnlyDictionary<string, int>>> MyListingCounts(
        CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;

        // Один запрос: GROUP BY по статусу. Покрывается IX_listings_OwnerId_Status.
        var groups = await db.Listings
            .AsNoTracking()
            .Where(l => l.OwnerId == userId)
            .GroupBy(l => l.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        // "all" — сумма уже полученных групп, а не второй COUNT(*): отдельный
        // запрос мог бы увидеть другое состояние таблицы и разойтись с частями.
        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["all"] = groups.Sum(g => g.Count)
        };

        foreach (var status in Enum.GetValues<ListingStatus>())
            counts[status.ToString()] = 0;

        foreach (var group in groups)
            counts[group.Status.ToString()] = group.Count;

        return Ok(counts);
    }

    /// <summary>
    /// Товары, перешедшие к владельцу из принятых приглашений продавца, — для экрана
    /// «Проверьте товары» в кабинете. Статус показывает, что уже отправлено на публикацию.
    /// </summary>
    [Authorize]
    [HttpGet("~/api/me/invited-drafts")]
    public async Task<ActionResult<InvitedDraftsResponse>> InvitedDrafts(
        [FromServices] IOptions<InvitationOptions> invitationOptions, CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;

        var rows = await db.Listings.AsNoTracking()
            .Where(l => l.OwnerId == userId && l.SourceInvitationId != null)
            .OrderBy(l => l.CreatedAt)
            .Select(l => new
            {
                l.Id, l.Slug, l.Title, l.PriceType, l.Price, l.Category, l.Status, l.CreatedAt,
                ShopName = db.SellerInvitations.Where(i => i.Id == l.SourceInvitationId).Select(i => i.ShopName).FirstOrDefault(),
                Thumb = db.ListingImages.Where(i => i.ListingId == l.Id).OrderBy(i => i.SortOrder)
                    .Select(i => i.ThumbKey).FirstOrDefault()
            })
            .ToListAsync(ct);

        var hasPassword = await db.Users.Where(u => u.Id == userId).Select(u => u.HasPassword).FirstAsync(ct);

        return Ok(new InvitedDraftsResponse(
            rows.ConvertAll(r => new InvitedDraftItem(
                r.Id, r.Slug, r.Title,
                r.Thumb is null ? null : $"{Request.Scheme}://{Request.Host}/api/images/{r.Thumb}",
                r.PriceType, r.Price, r.Category, r.Status, r.ShopName ?? "", r.CreatedAt)),
            invitationOptions.Value.ConsentVersion,
            hasPassword));
    }

    /// <summary>
    /// Публикация выбранных товаров из приглашения. Согласие владельца на публикацию товара
    /// и его контактных данных обязательно и должно быть дано к ТЕКУЩЕЙ версии текста —
    /// иначе запрос отклоняется целиком. На каждое объявление пишется строка согласия
    /// (факт, время, версия, HMAC адреса) и запись журнала, дальше — обычный путь публикации
    /// с модерацией. Каждое объявление сохраняется отдельно: лимит «в обороте» и отказ по
    /// одному товару не должны откатывать остальные.
    /// </summary>
    [Authorize]
    [HttpPost("~/api/me/invited-drafts/publish")]
    public async Task<ActionResult<PublishInvitedDraftsResponse>> PublishInvited(
        PublishInvitedDraftsRequest request,
        [FromServices] IOptions<InvitationOptions> invitationOptions,
        [FromServices] IAuditLog auditLog,
        [FromServices] IIpHasher ipHasher,
        CancellationToken ct)
    {
        var userId = CurrentUserId()!.Value;
        var version = invitationOptions.Value.ConsentVersion;

        if (!request.ConsentAccepted)
            return Problem(title: "Без согласия на публикацию товары не публикуются",
                statusCode: StatusCodes.Status400BadRequest);
        if (!string.Equals(request.ConsentVersion, version, StringComparison.Ordinal))
            return Problem(title: "Текст согласия обновился — обновите страницу и подтвердите его заново",
                statusCode: StatusCodes.Status409Conflict);

        var ids = request.ListingIds.Distinct().ToList();
        var ipHash = ipHasher.Hash(ClientIp());
        var results = new List<PublishInvitedResult>(ids.Count);

        foreach (var id in ids)
        {
            var listing = await db.Listings.FirstOrDefaultAsync(
                l => l.Id == id && l.OwnerId == userId && l.SourceInvitationId != null, ct);
            if (listing is null)
            {
                results.Add(new PublishInvitedResult(id, null, "Товар не найден"));
                continue;
            }
            if (listing.Status != ListingStatus.Draft)
            {
                results.Add(new PublishInvitedResult(id, listing.Status, "Уже отправлено на публикацию"));
                continue;
            }

            var (guard, author) = await PublishGuardAsync(userId, ct);
            if (guard is not null)
            {
                db.ChangeTracker.Clear();
                results.Add(new PublishInvitedResult(id, listing.Status, (guard.Value as ProblemDetails)?.Title));
                continue;
            }

            db.PublicationConsents.Add(new PublicationConsent
            {
                UserId = userId,
                ListingId = id,
                Version = version,
                IpHash = ipHash
            });

            var decision = await ResolvePublishAsync(author, listing, ct);
            listing.Publish(decision.Mode, DateTimeOffset.UtcNow, decision.Priority);
            await EnqueueChannelPublishAsync(listing, ct);

            auditLog.Record(AuditActions.InvitedPublish, AuditActions.TargetListing, id.ToString(),
                newValue: new
                {
                    invitationId = listing.SourceInvitationId,
                    preparedBy = listing.PreparedByUserId,
                    status = listing.Status.ToString(),
                    consentVersion = version
                });

            await db.SaveChangesAsync(ct);
            results.Add(new PublishInvitedResult(id, listing.Status, null));
        }

        return Ok(new PublishInvitedDraftsResponse(results));
    }

    // ---- helpers ----

    /// <summary>
    /// Канонические коды категории и города для записи. Выключенные допустимы только как
    /// текущее значение объявления (<paramref name="existing"/>). null — нельзя.
    /// </summary>
    private async Task<(string Category, string City)?> CatalogCodesAsync(
        string category, string city, Listing? existing, CancellationToken ct)
    {
        var catalog = await references.GetAsync(ct);
        var cat = catalog.WritableCategory(category, existing?.Category);
        var cty = catalog.WritableCity(city, existing?.City);
        return cat is null || cty is null ? null : (cat, cty);
    }

    /// <summary>
    /// Общие проверки фильтров каталога (для /listings и /listings/count) и приведение кодов
    /// категории и городов к каноническим («home» → «Home»): в БД сравнение точное.
    /// </summary>
    private async Task<(CatalogQuery Query, ObjectResult? Error)> NormalizeFiltersAsync(
        CatalogQuery query, CancellationToken ct)
    {
        if (CatalogQueryBuilder.ValidateFilters(query.Cities, query.PriceFrom, query.PriceTo) is { } error)
            return (query, Problem(title: error, statusCode: StatusCodes.Status400BadRequest));

        var catalog = await references.GetAsync(ct);
        if (catalog.NormalizeFilters(query.Category, query.Cities, out var category, out var cities) is { } unknown)
            return (query, Problem(title: unknown, statusCode: StatusCodes.Status400BadRequest));

        return (query with { Category = category, Cities = cities }, null);
    }

    /// <summary>
    /// Источник выборки каталога с учётом продавца. Без <c>seller</c> — все объявления
    /// (фильтр Active и остальные накладывает <see cref="CatalogQueryBuilder.Filter"/>).
    /// С <c>seller</c> — только объявления владельца этого «ID профиля».
    /// <para>
    /// null — код не той формы, не существует или аккаунт удалён: вызывающий отдаёт
    /// пустую выдачу. Раньше неизвестный параметр молча игнорировался, и профиль
    /// продавца показывал ВЕСЬ каталог. Ответ для несуществующего кода совпадает
    /// с ответом для продавца без активных объявлений — перебор кодов через каталог
    /// выдаёт лишь тех, чьи объявления и так видны в общей витрине.
    /// </para>
    /// </summary>
    private async Task<IQueryable<Listing>?> CatalogSourceAsync(CatalogQuery query, CancellationToken ct)
    {
        var source = db.Listings.AsNoTracking();
        if (string.IsNullOrEmpty(query.Seller))
            return source;

        return await publicCodes.ResolveAsync(query.Seller, ct) is { } ownerId
            ? source.Where(l => l.OwnerId == ownerId)
            : null;
    }

    /// <summary>Стабильный ключ кэша количества по набору фильтров (сорт/курсор/лимит не влияют).</summary>
    private static string CountCacheKey(CatalogQuery q)
    {
        var cities = q.Cities is { Count: > 0 }
            ? string.Join('.', q.Cities.Select(c => c.ToLowerInvariant()).OrderBy(c => c, StringComparer.Ordinal))
            : "-";
        return string.Join('|',
            "count",
            q.Category?.ToString() ?? "-",
            q.Subcategory?.ToString() ?? "-",
            cities,
            q.PriceFrom?.ToString() ?? "-",
            q.PriceTo?.ToString() ?? "-",
            q.Condition?.ToString() ?? "-",
            q.PriceType?.ToString() ?? "-",
            string.IsNullOrEmpty(q.Seller) ? "-" : q.Seller);
    }

    /// <summary>
    /// Проверки при публикации: подтверждённый контакт + лимит «в обороте».
    /// Error = null — публиковать можно; заодно отдаёт загруженного автора, чтобы
    /// политика модерации считала доверие по его денормализованным полям и не ходила
    /// в БД второй раз.
    /// </summary>
    private async Task<(ObjectResult? Error, User Author)> PublishGuardAsync(Guid userId, CancellationToken ct)
    {
        var user = await db.Users.FirstAsync(u => u.Id == userId, ct);
        var (canPublish, reason) = publishing.CanPublish(user);
        if (!canPublish)
            return (Problem(title: reason, statusCode: StatusCodes.Status403Forbidden), user);

        var inCirculation = await db.Listings
            .CountAsync(l => l.OwnerId == userId && InCirculation.Contains(l.Status), ct);
        if (inCirculation >= options.Value.MaxActivePerUser)
            return (Problem(title: "Достигнут лимит активных объявлений, архивируйте лишние",
                statusCode: StatusCodes.Status409Conflict), user);

        return (null, user);
    }

    /// <summary>Есть ли у объявления хотя бы одна фотография (вход риск-оценки).</summary>
    private Task<bool> HasImagesAsync(Guid listingId, CancellationToken ct) =>
        db.ListingImages.AnyAsync(i => i.ListingId == listingId, ct);

    /// <summary>
    /// Решение о проверке для уже существующего объявления: политика модерации плюс
    /// чёрный список карт поверх неё (жёсткое правило, сильнее доверия автора).
    /// </summary>
    private async Task<PublishDecision> ResolvePublishAsync(User author, Listing listing, CancellationToken ct) =>
        await cardBlocklist.EnforceAsync(
            moderation.Resolve(author, listing.Title, listing.Description, listing.Price, listing.Category,
                await HasImagesAsync(listing.Id, ct)),
            listing.Title, listing.Description, ct);

    /// <summary>
    /// Существенная ли правка — то есть меняет ли она то, что оценивала модерация:
    /// текст, цену и категорию. Город, район и состояние на решение не влияют,
    /// и гонять объявление по очереди из-за смены района незачем.
    /// </summary>
    private static bool IsSubstantialEdit(Listing listing, UpdateListingRequest request) =>
        !string.Equals(listing.Title, request.Title, StringComparison.Ordinal) ||
        !string.Equals(listing.Description, request.Description, StringComparison.Ordinal) ||
        listing.Price != request.Price ||
        listing.PriceType != request.PriceType ||
        listing.Category != request.Category ||
        listing.SubcategoryId != request.SubcategoryId;

    /// <summary>Подкатегория из этой категории и включена (выключенная — только если это текущее значение).</summary>
    private Task<bool> SubcategoryValidAsync(string category, int subcategoryId, int? current, CancellationToken ct) =>
        db.Subcategories.AnyAsync(s => s.Id == subcategoryId && s.Category == category
                                       && (s.IsActive || s.Id == current), ct);

    private async Task<bool> DuplicateExistsAsync(Guid userId, string category, string title, CancellationToken ct)
    {
        var normalized = ListingRules.NormalizeTitle(title);
        var titles = await db.Listings
            .Where(l => l.OwnerId == userId && l.Category == category && InCirculation.Contains(l.Status))
            .Select(l => l.Title)
            .ToListAsync(ct);
        return titles.Any(t => ListingRules.NormalizeTitle(t) == normalized);
    }

    /// <summary>Сохранение нового объявления с генерацией slug и повтором при коллизии.</summary>
    private async Task SaveNewWithSlugAsync(Listing listing, CancellationToken ct)
    {
        db.Listings.Add(listing);
        listing.Slug = SlugGenerator.Generate(listing.Title, SlugGenerator.SuffixFromId(listing.Id));

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateException ex)
                when (attempt < 3 && ex.InnerException is PostgresException { SqlState: "23505" })
            {
                // Коллизия уникального slug — перегенерируем со случайным суффиксом.
                listing.Slug = SlugGenerator.Generate(listing.Title, SlugGenerator.RandomSuffix());
            }
        }
    }

    /// <summary>
    /// Объявление стало одобренно-активным — в очередь публикации в Telegram-канал; если пост уже
    /// есть, вместо нового поста ему возвращается чистая подпись. Строки пишутся в текущий DbContext
    /// и сохраняются общим SaveChanges — в одной транзакции с доменным изменением.
    /// </summary>
    private async Task EnqueueChannelPublishAsync(Listing listing, CancellationToken ct)
    {
        if (ChannelPublisher.IsAnnounceable(listing))
            await channelPublisher.EnqueueAsync(listing.Id, ct);
    }

    /// <summary>Ставит в outbox правку поста в канале: пометка «Продано»/«Снято с публикации».</summary>
    private void EnqueueChannelMark(Guid listingId, string mark) =>
        db.OutboxMessages.Add(new OutboxMessage
        {
            Type = OutboxMessage.ListingChannelUpdate,
            Payload = JsonSerializer.Serialize(new { listingId, mark })
        });

    private ActionResult Invalid(ValidationResult validation)
    {
        foreach (var error in validation.Errors)
            ModelState.AddModelError(error.PropertyName, error.ErrorMessage);
        return ValidationProblem(ModelState);
    }

    /// <summary>Мапит сущность в DTO, досчитывая daysUntilArchive и канонический URL по конфигурации.</summary>
    private async Task<ListingResponse> ToResponseAsync(
        Listing l, int contactRevealCount = 0, bool isFavorite = false, CancellationToken ct = default) =>
        Map(l, await SellerAsync(l.OwnerId, ct),
            contactRevealCount, isFavorite, DaysUntilArchive(l), CanonicalUrl(l.Slug),
            // Причина отклонения — только владельцу. DTO один и для публичной
            // карточки, и для «моих объявлений», поэтому условие здесь явное.
            isOwner: CurrentUserId() == l.OwnerId,
            // Свой текст владелец видит как написал; модератору он нужен целиком,
            // чтобы решать по существу. Всем остальным — без контактов.
            showRawText: CurrentUserId() == l.OwnerId
                         || CurrentUser.Can(Permissions.ListingsModerate));

    private static ListingResponse Map(
        Listing l, SellerBadge seller,
        int contactRevealCount, bool isFavorite, int? daysUntilArchive, string? canonicalUrl,
        bool isOwner, bool showRawText) => new(
        l.Id, l.Slug, l.Title,
        // Телефоны и личные контакты скрываются, чтобы не обходить раскрытие
        // контактов через карточку. Обычные веб-ссылки остаются видны.
        showRawText ? l.Description : ListingContentRisk.RedactPrivateContactsKeepWebLinks(l.Description),
        l.Price, l.PriceType, l.Category,
        l.SubcategoryId, l.City, l.District, l.Condition, l.Status,
        l.ViewsCount, seller.PublicCode, l.CreatedAt, l.PublishedAt, contactRevealCount,
        l.FavoritesCount, isFavorite, daysUntilArchive,
        // Дальше — только именованные аргументы: хвост DTO состоит из
        // необязательных параметров, и позиционная передача молча уехала бы
        // в соседнее поле того же типа (string? рядом с string?).
        RejectionReasonCode: isOwner ? l.RejectionReasonCode?.ToString() : null,
        RejectionComment: isOwner ? l.RejectionComment : null,
        RejectedAt: isOwner ? l.RejectedAt : null,
        CanonicalUrl: canonicalUrl,
        IsExample: l.IsExample,
        SellerIsVerifiedBusiness: seller.IsVerifiedBusiness,
        SellerShopName: seller.ShopName,
        RevisionRequestedAt: isOwner ? l.RevisionRequestedAt : null);

    /// <summary>
    /// «ID профиля» владельца и бейдж бизнеса по его Guid — одним запросом. Кеш — на время
    /// запроса (контроллер scoped): в списке своих объявлений владелец один, и без кеша
    /// это был бы запрос на строку.
    /// </summary>
    private readonly Dictionary<Guid, SellerBadge> _sellers = [];

    private async Task<SellerBadge> SellerAsync(Guid ownerId, CancellationToken ct)
    {
        if (_sellers.TryGetValue(ownerId, out var cached))
            return cached;

        var seller = await db.Users.AsNoTracking()
            .Where(u => u.Id == ownerId)
            .Select(SellerBadge.FromUser)
            .FirstAsync(ct);

        _sellers[ownerId] = seller;
        return seller;
    }

    /// <summary>Канонический адрес карточки. null, если публичный адрес сайта не настроен.</summary>
    private string? CanonicalUrl(string slug) =>
        seo.Value.NormalizedBaseUrl is { } baseUrl ? SeoUrls.Listing(baseUrl, slug) : null;

    /// <summary>Сколько дней до автоархивации. null для не-Active (у них срок не идёт).</summary>
    private int? DaysUntilArchive(Listing l)
    {
        if (l.Status != ListingStatus.Active)
            return null;
        var archiveAt = l.ArchiveAt ??
            (l.BumpedAt ?? l.PublishedAt ?? l.CreatedAt).AddDays(hygiene.Value.ArchiveAfterDays);
        var remaining = (archiveAt - DateTimeOffset.UtcNow).TotalDays;
        return (int)Math.Max(0, Math.Ceiling(remaining));
    }

    // Факт свежего отказа больше не собирается джойном по журналу модерации: он
    // денормализован в users.LastRejectedAt (триггер listings_trust_sync) и читается
    // политикой из уже загруженной строки автора.

    /// <summary>Вправе ли текущий запрос видеть карточку (см. <see cref="ListingVisibility"/>).</summary>
    private bool CanSee(Listing listing) =>
        ListingVisibility.CanSee(listing.Status, listing.OwnerId, CurrentUserId(), CurrentUser.Can(Permissions.ListingsModerate));

    /// <summary>
    /// Подтверждена ли почта у текущего пользователя. Читается из БД, а не из claim'а
    /// токена: иначе подтвердившему пришлось бы ждать перевыпуска access-токена,
    /// чтобы увидеть контакты.
    /// </summary>
    private Task<bool> IsEmailVerifiedAsync(Guid userId, CancellationToken ct) =>
        db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.EmailVerified)
            .FirstOrDefaultAsync(ct);

    /// <summary>Число раскрытий контактов по объявлению — отдельным запросом (не N+1).</summary>
    private Task<int> RevealCountAsync(Guid listingId, CancellationToken ct) =>
        db.ContactReveals.CountAsync(r => r.ListingId == listingId, ct);

    /// <summary>В избранном ли объявление у текущего пользователя (false для анонима).</summary>
    private async Task<bool> IsFavoriteAsync(Guid listingId, CancellationToken ct)
    {
        var userId = CurrentUserId();
        return userId is not null && await db.Favorites.AsNoTracking()
            .AnyAsync(f => f.UserId == userId.Value && f.ListingId == listingId, ct);
    }
}
