using System.Text.Json;
using GenesisMarket.Api.Contracts;
using GenesisMarket.Api.Profiles;
using GenesisMarket.Domain.Entities;
using GenesisMarket.Domain.Enums;
using GenesisMarket.Infrastructure.Imaging;
using GenesisMarket.Infrastructure.Persistence;
using GenesisMarket.Infrastructure.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GenesisMarket.Api.Controllers;

[Authorize]
[Route("api/shop/media")]
public sealed class ShopMediaController(AppDbContext db, IObjectStorage storage, IImageProcessor imageProcessor) : ApiControllerBase
{
    private const long MaxBannerBytes = 5L * 1024 * 1024;

    [HttpPost("banner")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxBannerBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxBannerBytes)]
    public async Task<ActionResult<ShopBannerResponse>> UploadBanner([FromForm] IFormFile? file, CancellationToken ct)
    {
        var ownerId = CurrentUserId()!.Value;
        var business = await db.BusinessProfiles.Include(x => x.User)
            .FirstOrDefaultAsync(x => x.UserId == ownerId && x.AccountType == AccountType.Business, ct);
        if (business is null)
            return BusinessRequired();
        if (file is null || file.Length == 0)
            return Problem(title: "Файл не передан", statusCode: StatusCodes.Status400BadRequest);
        if (file.Length > MaxBannerBytes)
            return Problem(title: "Файл больше 5 МБ", statusCode: StatusCodes.Status400BadRequest);

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        ProcessedImage processed;
        try
        {
            processed = await imageProcessor.ProcessAsync(buffer, ct);
        }
        catch (UnsupportedImageFormatException)
        {
            return Problem(title: "Поддерживаются JPEG/JPG, PNG, WebP и HEIC/HEIF",
                statusCode: StatusCodes.Status400BadRequest);
        }
        catch (ImageTooLargeException)
        {
            return Problem(title: "Изображение слишком большое", statusCode: StatusCodes.Status400BadRequest);
        }

        var key = $"shop-banners/{ownerId}/{Guid.CreateVersion7()}.webp";
        await using (var image = new MemoryStream(processed.Original))
            await storage.PutAsync(key, image, image.Length, "image/webp", ct);

        EnqueueDeletion(business.BannerUrl);
        business.SetBannerUrl(key, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
        return Ok(new ShopBannerResponse(ShopBannerUrl.Build(Request, business.User!.PublicCode, business.UpdatedAt)));
    }

    [HttpDelete("banner")]
    public async Task<IActionResult> DeleteBanner(CancellationToken ct)
    {
        var ownerId = CurrentUserId()!.Value;
        var business = await db.BusinessProfiles.FirstOrDefaultAsync(
            x => x.UserId == ownerId && x.AccountType == AccountType.Business, ct);
        if (business is null)
            return BusinessRequired();
        if (business.BannerUrl is null)
            return NoContent();

        EnqueueDeletion(business.BannerUrl);
        business.SetBannerUrl(null, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private void EnqueueDeletion(string? objectKey)
    {
        if (objectKey is null)
            return;
        db.OutboxMessages.Add(new OutboxMessage
        {
            Type = OutboxMessage.DeleteImages,
            Payload = JsonSerializer.Serialize(new[] { objectKey })
        });
    }

    private ObjectResult BusinessRequired()
    {
        var problem = new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = "Функция доступна только бизнес-аккаунту." };
        problem.Extensions["code"] = "business_account_required";
        return new ObjectResult(problem) { StatusCode = StatusCodes.Status403Forbidden };
    }
}
