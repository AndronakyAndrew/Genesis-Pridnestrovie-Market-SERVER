using Microsoft.AspNetCore.Http;

namespace GenesisMarket.Api.Profiles;

public static class ShopBannerUrl
{
    public static string Build(HttpRequest request, string publicCode, DateTimeOffset? updatedAt) =>
        $"{request.Scheme}://{request.Host}/api/users/by-code/{publicCode}/banner?v={updatedAt?.UtcTicks ?? 0}";
}
