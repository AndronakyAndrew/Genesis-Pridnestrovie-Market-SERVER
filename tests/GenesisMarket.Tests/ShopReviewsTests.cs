using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GenesisMarket.Api.Accounts;
using GenesisMarket.Domain.Entities;
using GenesisMarket.Domain.Enums;
using GenesisMarket.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GenesisMarket.Tests;

public sealed class ShopReviewsTests(AuthApiFactory factory) : IClassFixture<AuthApiFactory>
{
    private const string Password = "CorrectHorse7";

    [Fact]
    public async Task Reply_can_be_replaced_deleted_and_is_added_to_public_reviews()
    {
        var (shopId, _, client) = await CreateShopAsync();
        var authorId = await CreateUserAsync("reply-author");
        var listingId = await factory.SeedListingAsync(shopId, title: "Доступный товар", price: 450);
        var reviewId = await SeedReviewAsync(authorId, shopId, listingId, 5, "Хороший товар");

        var first = await client.PutAsJsonAsync($"/api/shop/reviews/{reviewId}/reply", new
        {
            text = "Спасибо за покупку! Рады видеть вас: «Лавка» & сыновья"
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using (var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Спасибо за покупку! Рады видеть вас: «Лавка» & сыновья",
                firstBody.RootElement.GetProperty("text").GetString());
            Assert.True(firstBody.RootElement.GetProperty("repliedAt").GetDateTimeOffset() > DateTimeOffset.MinValue);
        }

        using (var shopReviews = JsonDocument.Parse(await (await client.GetAsync("/api/shop/reviews"))
                   .Content.ReadAsStringAsync()))
        {
            var item = shopReviews.RootElement.GetProperty("items")[0];
            Assert.Equal(listingId, item.GetProperty("listing").GetProperty("id").GetGuid());
            Assert.Equal("Доступный товар", item.GetProperty("listing").GetProperty("title").GetString());
            Assert.Equal(450m, item.GetProperty("listing").GetProperty("price").GetDecimal());
        }

        using (var shopReviews = JsonDocument.Parse(await (await client.GetAsync("/api/shop/reviews"))
                   .Content.ReadAsStringAsync()))
        {
            Assert.Equal("Спасибо за покупку! Рады видеть вас: «Лавка» & сыновья",
                shopReviews.RootElement.GetProperty("items")[0].GetProperty("reply")
                    .GetProperty("text").GetString());
        }

        var code = await PublicCodeAsync(shopId);
        var publicClient = factory.CreateClient();
        using (var publicReviews = JsonDocument.Parse(await (await publicClient
                   .GetAsync($"/api/users/by-code/{code}/reviews")).Content.ReadAsStringAsync()))
        {
            var reply = publicReviews.RootElement.GetProperty("items")[0].GetProperty("reply");
            Assert.Equal("Спасибо за покупку! Рады видеть вас: «Лавка» & сыновья",
                reply.GetProperty("text").GetString());
        }
        using (var publicGuidReviews = JsonDocument.Parse(await (await publicClient
                   .GetAsync($"/api/users/{shopId:D}/reviews")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("Спасибо за покупку! Рады видеть вас: «Лавка» & сыновья",
                publicGuidReviews.RootElement.GetProperty("items")[0].GetProperty("reply")
                    .GetProperty("text").GetString());
        }

        const string scriptText = "<script>alert('x')</script>";
        var scriptReply = await client.PutAsJsonAsync(
            $"/api/shop/reviews/{reviewId}/reply", new { text = scriptText });
        Assert.Equal(HttpStatusCode.OK, scriptReply.StatusCode);
        using (var scriptPutBody = JsonDocument.Parse(await scriptReply.Content.ReadAsStringAsync()))
            Assert.Equal(scriptText, scriptPutBody.RootElement.GetProperty("text").GetString());

        using (var shopScriptReviews = JsonDocument.Parse(await (await client.GetAsync("/api/shop/reviews"))
                   .Content.ReadAsStringAsync()))
            Assert.Equal(scriptText, shopScriptReviews.RootElement.GetProperty("items")[0]
                .GetProperty("reply").GetProperty("text").GetString());

        using (var publicScriptReviews = JsonDocument.Parse(await (await publicClient
                   .GetAsync($"/api/users/by-code/{code}/reviews")).Content.ReadAsStringAsync()))
            Assert.Equal(scriptText, publicScriptReviews.RootElement.GetProperty("items")[0]
                .GetProperty("reply").GetProperty("text").GetString());

        using (var publicScriptGuidReviews = JsonDocument.Parse(await (await publicClient
                   .GetAsync($"/api/users/{shopId:D}/reviews")).Content.ReadAsStringAsync()))
            Assert.Equal(scriptText, publicScriptGuidReviews.RootElement.GetProperty("items")[0]
                .GetProperty("reply").GetProperty("text").GetString());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var saved = await db.Reviews.SingleAsync(r => r.Id == reviewId);
            Assert.Equal(scriptText, saved.ReplyText);
        }

        var replacement = await client.PutAsJsonAsync($"/api/shop/reviews/{reviewId}/reply", new { text = "Новый ответ" });
        Assert.Equal(HttpStatusCode.OK, replacement.StatusCode);
        using (var replacementBody = JsonDocument.Parse(await replacement.Content.ReadAsStringAsync()))
            Assert.Equal("Новый ответ", replacementBody.RootElement.GetProperty("text").GetString());

        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"/api/shop/reviews/{reviewId}/reply")).StatusCode);
        using var afterDelete = JsonDocument.Parse(await (await factory.CreateClient()
            .GetAsync($"/api/users/by-code/{code}/reviews")).Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, afterDelete.RootElement.GetProperty("items")[0].GetProperty("reply").ValueKind);

        var (otherShopId, _, otherShop) = await CreateShopAsync();
        var foreign = await otherShop.PutAsJsonAsync($"/api/shop/reviews/{reviewId}/reply", new { text = "Чужой ответ" });
        await AssertProblemCode(foreign, HttpStatusCode.NotFound, "not_found");
        Assert.NotEqual(shopId, otherShopId);
    }

    [Fact]
    public async Task Filters_summary_and_unavailable_listing_follow_contract()
    {
        var (shopId, _, client) = await CreateShopAsync();
        var ratings = new[] { 5, 4, 5, 2 };
        var reviewIds = new List<Guid>();
        var listingIds = new List<Guid>();
        for (var i = 0; i < ratings.Length; i++)
        {
            var authorId = await CreateUserAsync($"summary-author-{i}");
            var listingId = await factory.SeedListingAsync(shopId, title: $"Товар {i}", price: i * 100);
            listingIds.Add(listingId);
            reviewIds.Add(await SeedReviewAsync(authorId, shopId, listingId, ratings[i], $"Отзыв {i}"));
        }

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/shop/reviews/{reviewIds[0]}/reply", new { text = "Ответ" })).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var listing = await db.Listings.SingleAsync(x => x.Id == listingIds[3]);
            listing.DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        using var all = JsonDocument.Parse(await (await client.GetAsync("/api/shop/reviews?page=1&pageSize=50"))
            .Content.ReadAsStringAsync());
        var summary = all.RootElement.GetProperty("summary");
        Assert.Equal(4, summary.GetProperty("count").GetInt32());
        Assert.Equal(4d, summary.GetProperty("average").GetDouble());
        Assert.Equal(2, summary.GetProperty("distribution").GetProperty("5").GetInt32());
        Assert.Equal(1, summary.GetProperty("distribution").GetProperty("4").GetInt32());
        Assert.Equal(1, summary.GetProperty("distribution").GetProperty("2").GetInt32());
        Assert.Equal(1, summary.GetProperty("answeredCount").GetInt32());
        Assert.Equal(3, summary.GetProperty("unansweredCount").GetInt32());
        foreach (var metric in new[] { "recommendPercent", "responseTime", "descriptionAccuracy", "packagingQuality" })
            Assert.Equal(JsonValueKind.Null, summary.GetProperty(metric).ValueKind);
        Assert.False(all.RootElement.GetProperty("items")[0].TryGetProperty("authorCity", out _));
        var shopViewOfDeletedListing = all.RootElement.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("id").GetGuid() == reviewIds[3]);
        Assert.Equal(JsonValueKind.Null, shopViewOfDeletedListing.GetProperty("listing").ValueKind);

        using var unanswered = JsonDocument.Parse(await (await client.GetAsync("/api/shop/reviews?filter=unanswered"))
            .Content.ReadAsStringAsync());
        Assert.Equal(3, unanswered.RootElement.GetProperty("items").GetArrayLength());
        using var rating5 = JsonDocument.Parse(await (await client.GetAsync("/api/shop/reviews?filter=rating5"))
            .Content.ReadAsStringAsync());
        Assert.Equal(2, rating5.RootElement.GetProperty("items").GetArrayLength());
        using var rating4 = JsonDocument.Parse(await (await client.GetAsync("/api/shop/reviews?filter=rating4"))
            .Content.ReadAsStringAsync());
        Assert.Single(rating4.RootElement.GetProperty("items").EnumerateArray());

        using var publicReviews = JsonDocument.Parse(await (await factory.CreateClient()
            .GetAsync($"/api/users/by-code/{await PublicCodeAsync(shopId)}/reviews")).Content.ReadAsStringAsync());
        var deletedListingReview = publicReviews.RootElement.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("id").GetGuid() == reviewIds[3]);
        Assert.Equal(JsonValueKind.Null, deletedListingReview.GetProperty("reply").ValueKind);
    }

    [Fact]
    public async Task Personal_account_is_forbidden_from_shop_reviews()
    {
        var email = $"personal-{Guid.NewGuid():N}@test.io";
        await factory.SeedUserAsync(email, Password);
        var client = await LoginAsync(email);

        await AssertProblemCode(await client.GetAsync("/api/shop/reviews"), HttpStatusCode.Forbidden,
            "business_account_required");
        await AssertProblemCode(await client.PutAsJsonAsync($"/api/shop/reviews/{Guid.NewGuid()}/reply", new { text = "ответ" }),
            HttpStatusCode.Forbidden, "business_account_required");
        await AssertProblemCode(await client.DeleteAsync($"/api/shop/reviews/{Guid.NewGuid()}/reply"),
            HttpStatusCode.Forbidden, "business_account_required");
    }

    [Fact]
    public async Task Replies_remain_attached_when_shop_and_author_accounts_are_anonymized()
    {
        var (shopId, _, shop) = await CreateShopAsync();
        var authorId = await CreateUserAsync("anonymized-author");
        var listingId = await factory.SeedListingAsync(shopId, title: "Исторический товар");
        var reviewId = await SeedReviewAsync(authorId, shopId, listingId, 5, "Отзыв остаётся");
        Assert.Equal(HttpStatusCode.OK, (await shop.PutAsJsonAsync(
            $"/api/shop/reviews/{reviewId}/reply", new { text = "Ответ остаётся" })).StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var deletion = scope.ServiceProvider.GetRequiredService<IAccountDeletionService>();
            Assert.True(await deletion.DeleteAsync(authorId, default));
            Assert.True(await deletion.DeleteAsync(shopId, default));
        }

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await verifyDb.Reviews.SingleAsync(r => r.Id == reviewId);
        Assert.Equal(authorId, saved.AuthorId);
        Assert.Equal(shopId, saved.TargetUserId);
        Assert.Equal("Ответ остаётся", saved.ReplyText);
        Assert.NotNull(saved.RepliedAt);
    }

    private async Task<(Guid UserId, string Email, HttpClient Client)> CreateShopAsync()
    {
        var email = $"shop-reviews-{Guid.NewGuid():N}@test.io";
        var userId = await factory.SeedUserAsync(email, Password);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.BusinessProfiles.Add(BusinessProfile.CreateInvitedStore(
                userId, "Тестовый магазин", "Tiraspol", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }
        return (userId, email, await LoginAsync(email));
    }

    private Task<Guid> CreateUserAsync(string suffix) =>
        factory.SeedUserAsync($"{suffix}-{Guid.NewGuid():N}@test.io", Password);

    private async Task<Guid> SeedReviewAsync(Guid authorId, Guid targetId, Guid listingId, int rating, string text)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var review = new Review
        {
            AuthorId = authorId,
            TargetUserId = targetId,
            ListingId = listingId,
            Rating = rating,
            Text = text
        };
        db.Reviews.Add(review);
        await db.SaveChangesAsync();
        return review.Id;
    }

    private async Task<string> PublicCodeAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Users.Where(x => x.Id == userId).Select(x => x.PublicCode).SingleAsync();
    }

    private async Task<HttpClient> LoginAsync(string email)
    {
        var client = factory.CreateClient();
        var login = await factory.LoginAsync(client, email, Password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", body.RootElement.GetProperty("accessToken").GetString());
        return client;
    }

    private static async Task AssertProblemCode(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
    }
}
