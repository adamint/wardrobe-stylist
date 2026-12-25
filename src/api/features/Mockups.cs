using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Cloakroom.Api;

// Renders a look as its pieces arranged on an invisible body (see OutfitMockup). Mockups are kept in memory only, keyed by
// the exact photos they're made of, so a changed or deleted photo never shows in an old one.
public sealed class MockupService(CloakroomDb db, MediaStore media, ShareService shares, MockupCache cache)
{
    public const int MaxPieces = 10;

    public sealed record Mockup(byte[] Image, string ETag, bool Shared);

    // The pieces of a look, in the order given. Your own, or all from one owner's outfit or trip shared with you.
    public async Task<(List<Garment> Garments, bool Shared)?> PiecesAsync(IReadOnlyList<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0 || ids.Count > MaxPieces) return null;
        var mine = await db.Garments.AsNoTracking().Where(g => ids.Contains(g.Id)).ToListAsync(ct);
        if (mine.Count == ids.Distinct().Count()) return (Order(mine, ids), false);
        if (mine.Count > 0) return null;
        return await shares.SharedGarmentsAsync(ids) is { } shared ? (Order(shared, ids), true) : null;
    }

    private static List<Garment> Order(List<Garment> garments, IReadOnlyList<Guid> ids)
    {
        var byId = garments.ToDictionary(g => g.Id);
        return [.. ids.Distinct().Where(byId.ContainsKey).Select(id => byId[id])];
    }

    public static string Key(IEnumerable<Garment> garments)
    {
        var text = $"v{OutfitMockup.Version}|" + string.Join("|", garments.Select(g => $"{g.Id:N}:{g.DisplayAssetId ?? g.ThumbnailAssetId:N}:{g.Category}:{g.Name}"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    public async Task<Mockup?> RenderAsync(IReadOnlyList<Guid> ids, CancellationToken ct = default)
    {
        if (await PiecesAsync(ids, ct) is not var (garments, shared)) return null;
        var withPhotos = garments.Where(g => (g.DisplayAssetId ?? g.ThumbnailAssetId) is not null).ToList();
        if (withPhotos.Count == 0) return null;
        var key = Key(withPhotos);
        var image = await cache.GetOrRenderAsync(key, async () =>
        {
            var assetIds = withPhotos.Select(g => (g.DisplayAssetId ?? g.ThumbnailAssetId)!.Value).ToList();
            var assets = await db.Media.IgnoreQueryFilters([QueryFilters.Owner]).AsNoTracking()
                .Where(m => assetIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
            var sources = new List<MockupSource>();
            foreach (var g in withPhotos)
            {
                if (!assets.TryGetValue((g.DisplayAssetId ?? g.ThumbnailAssetId)!.Value, out var asset) || asset.OwnerId != g.OwnerId) continue;
                await using var stream = await media.OpenAsync(asset.BlobName, ct);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                var slot = Slots.ForCategory(g.Category);
                var kind = slot is "outerwear" ? OutfitMockup.KindFromName(g.Name) : Categories.SpecificAccessory(g.Name, g.Category);
                sources.Add(new MockupSource(slot, g.Category, kind, buffer.ToArray()));
            }
            return sources.Count == 0 ? null : OutfitMockup.Render(sources);
        }, ct);
        return image is null ? null : new Mockup(image, key, shared);
    }

    public static List<Guid>? ParseItems(string? items)
    {
        var parts = (items ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Length > MaxPieces) return null;
        var ids = new List<Guid>();
        foreach (var part in parts)
        {
            if (!Guid.TryParse(part, out var id)) return null;
            ids.Add(id);
        }
        return ids;
    }
}

// A few dozen recent mockups, and no more than two rendering at once so a page full of looks can't swamp the api.
public sealed class MockupCache
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 64L * 1024 * 1024 });
    private readonly SemaphoreSlim renders = new(2);

    public async Task<byte[]?> GetOrRenderAsync(string key, Func<Task<byte[]?>> render, CancellationToken ct)
    {
        if (cache.TryGetValue(key, out byte[]? hit)) return hit;
        await renders.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(key, out hit)) return hit;
            var image = await render();
            if (image is not null)
                cache.Set(key, image, new MemoryCacheEntryOptions { Size = image.Length, SlidingExpiration = TimeSpan.FromHours(6) });
            return image;
        }
        finally
        {
            renders.Release();
        }
    }
}

public static class MockupEndpoints
{
    public static void MapMockupEndpoints(this WebApplication app)
    {
        // Beside the photos at /media, outside /api, for the same reason: a page of looks shouldn't spend the /api rate limit.
        app.MapGet("/media/mockup", MockupAsync).RequireAuthorization(Auth.Policy);
        app.MapGroup("/api").RequireAuthorization(Auth.Policy).MapGet("/media/mockup", MockupAsync);
    }

    private static async Task<IResult> MockupAsync(string? items, MockupService mockups, HttpContext http, CancellationToken ct)
    {
        if (MockupService.ParseItems(items) is not { } ids) return Results.BadRequest(new { error = $"Ask for 1 to {MockupService.MaxPieces} pieces." });
        if (await mockups.RenderAsync(ids, ct) is not { } mockup) return Results.NotFound();
        var etag = $"\"{mockup.ETag}\"";
        // Yours can be revalidated cheaply; one seen through a share must disappear the moment the share is revoked.
        http.Response.Headers.CacheControl = mockup.Shared ? "no-store" : "private, no-cache";
        if (!mockup.Shared)
        {
            http.Response.Headers.ETag = etag;
            if (http.Request.Headers.IfNoneMatch.ToString().Split(',').Any(t => t.Trim() == etag)) return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(mockup.Image, "image/webp");
    }
}
