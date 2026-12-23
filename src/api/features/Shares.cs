using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

// Sharing is explicit and per item. Grantees get a read-only view of that outfit or list and the photos it shows, nothing else.
public sealed class ShareService(CloakroomDb db, CurrentAccount current, LinkBuilder links)
{
    public async Task<object> MineAsync()
    {
        var shares = await db.Shares.AsNoTracking().Where(s => s.RevokedAt == null).ToListAsync();
        var people = await db.Accounts.AsNoTracking().Where(a => shares.Select(s => s.GranteeId).Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.DisplayName);
        return shares.Select(s => new
        {
            s.Id, s.ResourceType, s.ResourceId, grantee = people.GetValueOrDefault(s.GranteeId), s.CreatedAt,
            link = s.ResourceType == "outfit" ? links.Outfit(s.ResourceId) : links.Trip(s.ResourceId),
        });
    }

    public async Task<object> WithMeAsync()
    {
        var shares = await ActiveGrantsAsync().ToListAsync();
        var owners = await db.Accounts.AsNoTracking().Where(a => shares.Select(s => s.OwnerId).Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.DisplayName);
        var outfitIds = shares.Where(s => s.ResourceType == "outfit").Select(s => s.ResourceId).ToList();
        var tripIds = shares.Where(s => s.ResourceType == "trip").Select(s => s.ResourceId).ToList();
        var outfits = await db.Outfits.IgnoreQueryFilters().AsNoTracking().Where(o => outfitIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Name);
        var trips = await db.Trips.IgnoreQueryFilters().AsNoTracking().Where(t => tripIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name);
        return shares.Select(s => new
        {
            s.Id, s.ResourceType, s.ResourceId,
            name = s.ResourceType == "outfit" ? outfits.GetValueOrDefault(s.ResourceId) : trips.GetValueOrDefault(s.ResourceId),
            from = owners.GetValueOrDefault(s.OwnerId),
            link = links.Shared(s.ResourceType, s.ResourceId),
        }).Where(s => s.name is not null);
    }

    private IQueryable<Share> ActiveGrantsAsync() =>
        db.Shares.IgnoreQueryFilters().AsNoTracking().Where(s => s.GranteeId == current.Id && s.RevokedAt == null);

    public async Task<object> ShareAsync(string type, Guid resourceId, string email)
    {
        if (type is not ("outfit" or "trip")) throw new ServiceException("You can share outfits and packing lists.");
        var exists = type == "outfit" ? await db.Outfits.AnyAsync(o => o.Id == resourceId) : await db.Trips.AnyAsync(t => t.Id == resourceId);
        if (!exists) throw new ServiceException("Not found.", 404);
        var normalized = email.Trim().ToLowerInvariant();
        var grantee = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Email == normalized && a.RevokedAt == null)
            ?? throw new ServiceException("Nobody in the household uses that email.", 404);
        if (grantee.Id == current.Id) throw new ServiceException("That's you.");
        if (!await db.Shares.AnyAsync(s => s.ResourceId == resourceId && s.GranteeId == grantee.Id && s.RevokedAt == null))
        {
            db.Shares.Add(new Share { OwnerId = current.Id, ResourceType = type, ResourceId = resourceId, GranteeId = grantee.Id });
            await db.SaveChangesAsync();
        }
        return new { shared = true, with = grantee.DisplayName };
    }

    public async Task RevokeAsync(Guid shareId)
    {
        var share = await db.Shares.FirstOrDefaultAsync(s => s.Id == shareId) ?? throw new ServiceException("Not found.", 404);
        share.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task<object> SharedOutfitAsync(Guid id)
    {
        var grant = await ActiveGrantsAsync().FirstOrDefaultAsync(s => s.ResourceType == "outfit" && s.ResourceId == id)
            ?? throw new ServiceException("Not found.", 404);
        var o = await db.Outfits.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == id && x.OwnerId == grant.OwnerId);
        var ids = o.Items.Select(i => i.GarmentId).ToList();
        var garments = await db.Garments.IgnoreQueryFilters().AsNoTracking().Where(g => ids.Contains(g.Id) && g.OwnerId == grant.OwnerId).ToDictionaryAsync(g => g.Id);
        return new
        {
            o.Id, o.Name, o.Occasion, readOnly = true,
            items = o.Items.Where(i => garments.ContainsKey(i.GarmentId)).Select(i => new
            {
                i.Slot, garments[i.GarmentId].Name, garments[i.GarmentId].Color,
                image = (garments[i.GarmentId].ThumbnailAssetId ?? garments[i.GarmentId].DisplayAssetId) is { } a ? links.Media(a) : null,
            }),
        };
    }

    public async Task<object> SharedTripAsync(Guid id)
    {
        var grant = await ActiveGrantsAsync().FirstOrDefaultAsync(s => s.ResourceType == "trip" && s.ResourceId == id)
            ?? throw new ServiceException("Not found.", 404);
        var t = await db.Trips.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == id && x.OwnerId == grant.OwnerId);
        return new
        {
            t.Id, t.Name, t.Destination, t.StartDate, t.EndDate, t.WeatherSummary, readOnly = true,
            entries = t.Entries.Select(e => new { e.Label, e.Kind, e.Day, e.Event, e.Packed }),
        };
    }

    // A grantee may load a photo only when it is the display or thumbnail image of a piece in something shared with them.
    public async Task<MediaAsset?> SharedMediaAsync(Guid assetId)
    {
        if (!current.IsSignedIn) return null;
        var grants = await ActiveGrantsAsync().ToListAsync();
        if (grants.Count == 0) return null;
        var asset = await db.Media.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(m => m.Id == assetId);
        if (asset?.GarmentId is not { } garmentId || !grants.Any(g => g.OwnerId == asset.OwnerId)) return null;
        var garment = await db.Garments.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(g => g.Id == garmentId && g.OwnerId == asset.OwnerId);
        if (garment is null || (garment.DisplayAssetId != assetId && garment.ThumbnailAssetId != assetId)) return null;

        foreach (var grant in grants.Where(g => g.OwnerId == asset.OwnerId))
        {
            if (grant.ResourceType == "outfit"
                && await db.Outfits.IgnoreQueryFilters().AsNoTracking().AnyAsync(o => o.Id == grant.ResourceId && o.OwnerId == grant.OwnerId && o.Items.Any(i => i.GarmentId == garmentId)))
                return asset;
            if (grant.ResourceType == "trip"
                && await db.Trips.IgnoreQueryFilters().AsNoTracking().AnyAsync(t => t.Id == grant.ResourceId && t.OwnerId == grant.OwnerId && t.Entries.Any(e => e.GarmentId == garmentId)))
                return asset;
        }
        return null;
    }
}

public static class ShareEndpoints
{
    public static void MapShareEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Auth.Policy);
        api.MapGet("/shares", (ShareService s) => s.MineAsync());
        api.MapGet("/shared", (ShareService s) => s.WithMeAsync());
        api.MapPost("/shares", (ShareInput input, ShareService s) => s.ShareAsync(input.Type, input.ResourceId, input.Email));
        api.MapDelete("/shares/{id:guid}", async (Guid id, ShareService s) => { await s.RevokeAsync(id); return Results.NoContent(); });
        api.MapGet("/shared/outfits/{id:guid}", (Guid id, ShareService s) => s.SharedOutfitAsync(id));
        api.MapGet("/shared/trips/{id:guid}", (Guid id, ShareService s) => s.SharedTripAsync(id));
        api.MapGet("/household", async (CloakroomDb db, CurrentAccount current) =>
            await db.Accounts.AsNoTracking().Where(a => a.RevokedAt == null && a.Id != current.Id).Select(a => new { a.DisplayName, a.Email }).ToListAsync());
    }

    public sealed record ShareInput(string Type, Guid ResourceId, string Email);
}
