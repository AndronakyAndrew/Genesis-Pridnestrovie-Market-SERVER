using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GenesisMarket.Domain.Entities;
using GenesisMarket.Domain.Enums;
using GenesisMarket.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace GenesisMarket.Tests;

public sealed class ShopShowcaseTests(AuthApiFactory factory) : IClassFixture<AuthApiFactory>
{
    private const string Password = "CorrectHorse7";

    [Fact]
    public async Task Showcase_settings_and_public_seller_list_apply_pins_then_default_sort()
    {
        var (ownerId, _, client) = await CreateShopAsync();
        var cheapest = await factory.SeedListingAsync(ownerId, title: "Самый дешёвый", price: 100);
        var pinnedFirst = await factory.SeedListingAsync(ownerId, title: "Закреплён первым", price: 900);
        var nextCheapest = await factory.SeedListingAsync(ownerId, title: "Следующий дешёвый", price: 200);
        var pinnedSecond = await factory.SeedListingAsync(ownerId, title: "Закреплён вторым", price: 800);

        var update = await client.PutAsJsonAsync("/api/shop/showcase", new
        {
            defaultSort = "price_asc", showContactsBlock = false, showReviewsBlock = true,
            bannerUrl = "https://attacker.invalid/banner.webp"
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        using var updated = JsonDocument.Parse(await update.Content.ReadAsStringAsync());
        Assert.Null(updated.RootElement.GetProperty("bannerUrl").GetString());

        var pins = await client.PutAsJsonAsync("/api/shop/showcase/pinned-listings", new
        {
            listingIds = new[] { pinnedFirst, pinnedSecond }
        });
        Assert.Equal(HttpStatusCode.OK, pins.StatusCode);

        var publicCode = await PublicCodeAsync(ownerId);
        using var showcase = JsonDocument.Parse(await (await client.GetAsync("/api/shop/showcase")).Content.ReadAsStringAsync());
        Assert.Equal("price_asc", showcase.RootElement.GetProperty("defaultSort").GetString());
        Assert.False(showcase.RootElement.GetProperty("showContactsBlock").GetBoolean());
        Assert.True(showcase.RootElement.GetProperty("showReviewsBlock").GetBoolean());
        Assert.Equal(new[] { pinnedFirst, pinnedSecond }, showcase.RootElement.GetProperty("pinnedListingIds").EnumerateArray().Select(x => x.GetGuid()));

        using var publicProfile = JsonDocument.Parse(await (await factory.CreateClient()
            .GetAsync($"/api/users/by-code/{publicCode}/public")).Content.ReadAsStringAsync());
        var publicShowcase = publicProfile.RootElement.GetProperty("showcase");
        Assert.Equal("price_asc", publicShowcase.GetProperty("defaultSort").GetString());
        Assert.Equal(new[] { pinnedFirst, pinnedSecond }, publicShowcase.GetProperty("pinnedListingIds").EnumerateArray().Select(x => x.GetGuid()));

        using var sellerListings = JsonDocument.Parse(await (await factory.CreateClient()
            .GetAsync($"/api/listings?seller={publicCode}&limit=4")).Content.ReadAsStringAsync());
        var sellerItems = sellerListings.RootElement.GetProperty("items").EnumerateArray().ToArray();
        var sellerIds = sellerItems.Select(x => x.GetProperty("id").GetGuid()).ToArray();
        Assert.True(new[] { pinnedFirst, pinnedSecond, cheapest, nextCheapest }.SequenceEqual(sellerIds),
            string.Join(", ", sellerItems.Select(x => $"{x.GetProperty("title").GetString()}:{x.GetProperty("price").GetDecimal()}")));

        using var me = JsonDocument.Parse(await (await client.GetAsync("/api/shop/me")).Content.ReadAsStringAsync());
        Assert.Equal(2, me.RootElement.GetProperty("pinnedCount").GetInt32());
        using var overview = JsonDocument.Parse(await (await client.GetAsync("/api/shop/overview")).Content.ReadAsStringAsync());
        Assert.Equal(new[] { pinnedFirst, pinnedSecond, nextCheapest }, overview.RootElement.GetProperty("previewListings")
            .EnumerateArray().Select(x => x.GetProperty("id").GetGuid()));

        var invalid = await client.PutAsJsonAsync("/api/shop/showcase", new
        {
            defaultSort = "popular", showContactsBlock = true, showReviewsBlock = true
        });
        await AssertProblemCode(invalid, HttpStatusCode.BadRequest, "invalid_showcase_sort");
    }

    [Fact]
    public async Task Pins_reject_foreign_inactive_and_fourth_listing_and_auto_unpin_on_lifecycle_changes()
    {
        var (ownerId, _, client) = await CreateShopAsync();
        var first = await factory.SeedListingAsync(ownerId, title: "Для архива");
        var second = await factory.SeedListingAsync(ownerId, title: "Для bulk delete");
        var third = await factory.SeedListingAsync(ownerId, title: "Для продажи");
        var fourth = await factory.SeedListingAsync(ownerId, title: "Четвёртый");
        var draft = await factory.SeedListingAsync(ownerId, ListingStatus.Draft, "Черновик");
        var (otherId, _, _) = await CreateShopAsync();
        var foreign = await factory.SeedListingAsync(otherId, title: "Чужой товар");

        await AssertNotFoundAsync(client, new[] { foreign });
        await AssertNotFoundAsync(client, new[] { draft });
        await AssertProblemCode(await PinAsync(client, first, second, third, fourth), HttpStatusCode.BadRequest, "pinned_limit");
        await AssertProblemCode(await PinAsync(client, first, first), HttpStatusCode.BadRequest, "duplicate_listing_id");
        Assert.Equal(HttpStatusCode.OK, (await PinAsync(client, first, second, third)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/listings/{first}")).StatusCode);
        Assert.Equal(new[] { second, third }, await PinnedIdsAsync(ownerId));

        var bulkDelete = await client.PostAsJsonAsync("/api/shop/listings/bulk-delete", new { ids = new[] { second } });
        Assert.Equal(HttpStatusCode.OK, bulkDelete.StatusCode);
        Assert.Equal(new[] { third }, await PinnedIdsAsync(ownerId));

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/listings/{third}/mark-sold", null)).StatusCode);
        Assert.Empty(await PinnedIdsAsync(ownerId));
    }

    [Fact]
    public async Task Banner_upload_checks_file_type_and_size_then_serves_processed_image()
    {
        var (_, _, client) = await CreateShopAsync();

        using (var invalidForm = new MultipartFormDataContent())
        {
            invalidForm.Add(new ByteArrayContent("not an image"u8.ToArray()), "file", "bad.jpg");
            var invalid = await client.PostAsync("/api/shop/media/banner", invalidForm);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }

        using (var largeForm = new MultipartFormDataContent())
        {
            largeForm.Add(new ByteArrayContent(new byte[5 * 1024 * 1024 + 1]), "file", "large.jpg");
            var large = await client.PostAsync("/api/shop/media/banner", largeForm);
            Assert.Equal(HttpStatusCode.BadRequest, large.StatusCode);
        }

        using var image = new Image<Rgba32>(200, 100);
        using var imageStream = new MemoryStream();
        await image.SaveAsJpegAsync(imageStream);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(imageStream.ToArray()), "file", "banner.jpg");
        var upload = await client.PostAsync("/api/shop/media/banner", form);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        using var response = JsonDocument.Parse(await upload.Content.ReadAsStringAsync());
        var bannerUrl = response.RootElement.GetProperty("bannerUrl").GetString()!;
        var uri = new Uri(bannerUrl);
        var imageResponse = await client.GetAsync(uri.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, imageResponse.StatusCode);
        Assert.Equal("image/webp", imageResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains(factory.Storage.Keys, key => key.StartsWith("shop-banners/", StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/shop/media/banner")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(uri.PathAndQuery)).StatusCode);
    }

    [Fact]
    public async Task Personal_account_cannot_read_or_change_shop_showcase_or_banner()
    {
        var email = $"personal-{Guid.NewGuid():N}@test.io";
        await factory.SeedUserAsync(email, Password);
        var client = await LoginAsync(email);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/shop/showcase")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/shop/showcase", new
        {
            defaultSort = "new", showContactsBlock = true, showReviewsBlock = true
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("/api/shop/media/banner")).StatusCode);
    }

    [Fact]
    public async Task Account_anonymization_cascades_pins_and_queues_banner_deletion()
    {
        var (ownerId, _, _) = await CreateShopAsync();
        var listingId = await factory.SeedListingAsync(ownerId, title: "Закреплён перед удалением аккаунта");
        var bannerKey = $"shop-banners/{ownerId}/{Guid.NewGuid():N}.webp";
        await using (var image = new MemoryStream([1, 2, 3]))
            await factory.Storage.PutAsync(bannerKey, image, image.Length, "image/webp");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var business = await db.BusinessProfiles.SingleAsync(x => x.UserId == ownerId);
            business.SetBannerUrl(bannerKey, DateTimeOffset.UtcNow);
            db.ShopPinnedListings.Add(new ShopPinnedListing { OwnerId = ownerId, ListingId = listingId, Position = 0 });
            await db.SaveChangesAsync();
        }

        using (var scope = factory.Services.CreateScope())
        {
            var deletion = scope.ServiceProvider.GetRequiredService<GenesisMarket.Api.Accounts.IAccountDeletionService>();
            Assert.True(await deletion.DeleteAsync(ownerId, default));
        }

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await verifyDb.BusinessProfiles.AnyAsync(x => x.UserId == ownerId));
        Assert.False(await verifyDb.ShopPinnedListings.AnyAsync(x => x.OwnerId == ownerId));
        Assert.True(await verifyDb.OutboxMessages.AnyAsync(x => x.Type == OutboxMessage.DeleteImages && x.Payload.Contains(bannerKey)));
    }

    private async Task<(Guid UserId, string Email, HttpClient Client)> CreateShopAsync()
    {
        var email = $"showcase-{Guid.NewGuid():N}@test.io";
        var userId = await factory.SeedUserAsync(email, Password);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.BusinessProfiles.Add(BusinessProfile.CreateInvitedStore(userId, "Тестовый магазин", "Tiraspol", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }
        return (userId, email, await LoginAsync(email));
    }

    private async Task<HttpClient> LoginAsync(string email)
    {
        var client = factory.CreateClient();
        var login = await factory.LoginAsync(client, email, Password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.RootElement.GetProperty("accessToken").GetString());
        return client;
    }

    private Task<HttpResponseMessage> PinAsync(HttpClient client, params Guid[] ids) =>
        client.PutAsJsonAsync("/api/shop/showcase/pinned-listings", new { listingIds = ids });

    private async Task AssertNotFoundAsync(HttpClient client, Guid[] ids) =>
        await AssertProblemCode(await PinAsync(client, ids), HttpStatusCode.NotFound, "not_found");

    private async Task<Guid[]> PinnedIdsAsync(Guid ownerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ShopPinnedListings.AsNoTracking().Where(x => x.OwnerId == ownerId)
            .OrderBy(x => x.Position).Select(x => x.ListingId).ToArrayAsync();
    }

    private async Task<string> PublicCodeAsync(Guid ownerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Users.Where(x => x.Id == ownerId).Select(x => x.PublicCode).SingleAsync();
    }

    private static async Task AssertProblemCode(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
    }
}
