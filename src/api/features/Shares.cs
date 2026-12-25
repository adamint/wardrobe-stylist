using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

// Sharing is explicit and per item. Grantees get a read-only view of that outfit or list and the photos it shows, nothing else.
public sealed class ShareService(CloakroomDb db, CurrentAccount current, LinkBuilder links)
{
    // Newest first, with the item's own name so "Beach weekend" reads better than "Outfit with Mum". Shares of
    // something since deleted are left out.
    public async Task<object> MineAsync()
    {
        var shares = await db.Shares.AsNoTracking().Where(s => s.RevokedAt == null).OrderByDescending(s => s.CreatedAt).ToListAsync();
        var people = await db.Accounts.AsNoTracking().Where(a => shares.Select(s => s.GranteeId).Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.DisplayName);
        var names = await NamesAsync(shares, ignoreOwner: false);
        return shares.Where(s => names.ContainsKey(s.ResourceId)).Select(s => new
        {
            s.Id, s.ResourceType, s.ResourceId, name = names[s.ResourceId], grantee = people.GetValueOrDefault(s.GranteeId), s.CreatedAt,
            link = s.ResourceType == "outfit" ? links.Outfit(s.ResourceId) : links.Trip(s.ResourceId),
        });
    }

    public async Task<object> WithMeAsync()
    {
        var shares = (await ActiveGrantsAsync().ToListAsync()).OrderByDescending(s => s.CreatedAt).ToList();
        var owners = await db.Accounts.AsNoTracking().Where(a => shares.Select(s => s.OwnerId).Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.DisplayName);
        var names = await NamesAsync(shares, ignoreOwner: true);
        return shares.Where(s => names.ContainsKey(s.ResourceId)).Select(s => new
        {
            s.Id, s.ResourceType, s.ResourceId, name = names[s.ResourceId], from = owners.GetValueOrDefault(s.OwnerId), s.CreatedAt,
            link = links.Shared(s.ResourceType, s.ResourceId),
        });
    }

    // Outfit and trip names by id. A grantee reads past the owner filter, but only rows the share's owner still has.
    private async Task<Dictionary<Guid, string>> NamesAsync(List<Share> shares, bool ignoreOwner)
    {
        var outfitIds = shares.Where(s => s.ResourceType == "outfit").Select(s => s.ResourceId).ToList();
        var tripIds = shares.Where(s => s.ResourceType == "trip").Select(s => s.ResourceId).ToList();
        var ownerOf = shares.GroupBy(s => s.ResourceId).ToDictionary(g => g.Key, g => g.First().OwnerId);
        var outfits = ignoreOwner ? db.Outfits.IgnoreQueryFilters() : db.Outfits;
        var trips = ignoreOwner ? db.Trips.IgnoreQueryFilters() : db.Trips;
        var rows = (await outfits.AsNoTracking().Where(o => outfitIds.Contains(o.Id)).Select(o => new { o.Id, o.OwnerId, o.Name }).ToListAsync())
            .Concat(await trips.AsNoTracking().Where(t => tripIds.Contains(t.Id)).Select(t => new { t.Id, t.OwnerId, t.Name }).ToListAsync());
        return rows.Where(r => ownerOf.GetValueOrDefault(r.Id) == r.OwnerId).ToDictionary(r => r.Id, r => r.Name);
    }

    // People someone can share with: signed-up accounts whose access isn't revoked, once each by email. Two people
    // called "Mum" are told apart by their email; everyone else is just their name.
    public async Task<List<HouseholdPerson>> HouseholdAsync()
    {
        var people = await db.Accounts.AsNoTracking()
            .Where(a => a.RevokedAt == null && a.Id != current.Id && a.PasswordHash != "")
            .Select(a => new { a.DisplayName, a.Email }).ToListAsync();
        return Household(people.Select(p => (p.DisplayName, p.Email)));
    }

    public static List<HouseholdPerson> Household(IEnumerable<(string Name, string Email)> people)
    {
        var unique = people
            .Select(p => (Name: string.IsNullOrWhiteSpace(p.Name) ? p.Email.Trim() : p.Name.Trim(), Email: p.Email.Trim().ToLowerInvariant()))
            .DistinctBy(p => p.Email).ToList();
        var shared = unique.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return unique.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Email)
            .Select(p => new HouseholdPerson(p.Name, p.Email, shared.Contains(p.Name) ? $"{p.Name} ({p.Email})" : p.Name)).ToList();
    }

    // A grantee can't share or edit a packing list, but can copy its checklist lines into a reusable list of their
    // own. The owner's wardrobe pieces stay behind, since they're someone else's clothes.
    public async Task<object> CopySharedTripAsync(Guid id, string? name)
    {
        var grant = await ActiveGrantsAsync().FirstOrDefaultAsync(s => s.ResourceType == "trip" && s.ResourceId == id)
            ?? throw new ServiceException("Not found.", 404);
        var t = await db.Trips.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == id && x.OwnerId == grant.OwnerId);
        var list = new PackingList { OwnerId = current.Id, Name = PackingLists.CleanName(string.IsNullOrWhiteSpace(name) ? t.Name : name) };
        foreach (var item in PackingLists.FromTrip(t).Where(i => i.GarmentId is null))
        {
            item.PackingListId = list.Id;
            item.Order = list.Items.Count;
            list.Items.Add(item);
        }
        if (list.Items.Count == 0) throw new ServiceException("This list has no checklist items to copy, only clothes.");
        db.Add(list);
        await db.SaveChangesAsync();
        return new { list.Id, list.Name, items = list.Items.Count };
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
        var garments = await db.Garments.IgnoreQueryFilters([QueryFilters.Owner]).AsNoTracking().Where(g => ids.Contains(g.Id) && g.OwnerId == grant.OwnerId).ToDictionaryAsync(g => g.Id);
        return new
        {
            o.Id, o.Name, o.Occasion, readOnly = true,
            items = o.Items.Where(i => garments.ContainsKey(i.GarmentId)).Select(i => new
            {
                i.GarmentId, i.Slot, garments[i.GarmentId].Name, garments[i.GarmentId].Color, garments[i.GarmentId].Category,
                image = (garments[i.GarmentId].ThumbnailAssetId ?? garments[i.GarmentId].DisplayAssetId) is { } a ? links.Media(a) : null,
            }),
        };
    }

    public async Task<object> SharedTripAsync(Guid id)
    {
        var grant = await ActiveGrantsAsync().FirstOrDefaultAsync(s => s.ResourceType == "trip" && s.ResourceId == id)
            ?? throw new ServiceException("Not found.", 404);
        var t = await db.Trips.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == id && x.OwnerId == grant.OwnerId);
        var ids = t.Entries.Where(e => e.GarmentId != null).Select(e => e.GarmentId!.Value).ToList();
        var visible = (await db.Garments.IgnoreQueryFilters([QueryFilters.Owner]).AsNoTracking()
            .Where(g => ids.Contains(g.Id) && g.OwnerId == grant.OwnerId).Select(g => g.Id).ToListAsync()).ToHashSet();
        return new
        {
            t.Id, t.Name, t.Destination, t.StartDate, t.EndDate, t.WeatherSummary, readOnly = true,
            // Lines for a piece in Recently deleted are left out, as they are for the owner.
            entries = t.Entries.Where(e => e.GarmentId is not { } gid || visible.Contains(gid)).Select(e => new { e.Label, e.Kind, e.Day, e.Event, e.Packed }),
        };
    }

    // The pieces of a look a grantee may see together: all from one owner, each in an outfit or trip that owner shares with them.
    public async Task<List<Garment>?> SharedGarmentsAsync(IReadOnlyList<Guid> garmentIds)
    {
        if (!current.IsSignedIn || garmentIds.Count == 0) return null;
        var grants = await ActiveGrantsAsync().ToListAsync();
        if (grants.Count == 0) return null;
        var ids = garmentIds.Distinct().ToList();
        var garments = await db.Garments.IgnoreQueryFilters([QueryFilters.Owner]).AsNoTracking().Where(g => ids.Contains(g.Id)).ToListAsync();
        if (garments.Count != ids.Count || garments.Select(g => g.OwnerId).Distinct().Count() != 1) return null;
        var ownerId = garments[0].OwnerId;
        var outfitIds = grants.Where(g => g.OwnerId == ownerId && g.ResourceType == "outfit").Select(g => g.ResourceId).ToList();
        var tripIds = grants.Where(g => g.OwnerId == ownerId && g.ResourceType == "trip").Select(g => g.ResourceId).ToList();
        var visible = new HashSet<Guid>();
        foreach (var o in await db.Outfits.IgnoreQueryFilters().AsNoTracking().Where(o => outfitIds.Contains(o.Id) && o.OwnerId == ownerId).ToListAsync())
            visible.UnionWith(o.Items.Select(i => i.GarmentId));
        foreach (var t in await db.Trips.IgnoreQueryFilters().AsNoTracking().Where(t => tripIds.Contains(t.Id) && t.OwnerId == ownerId).ToListAsync())
            visible.UnionWith(t.Entries.Where(e => e.GarmentId != null).Select(e => e.GarmentId!.Value));
        return ids.All(visible.Contains) ? garments : null;
    }

    // A grantee may load a photo only when it is the display or thumbnail image of a piece in something shared with them.
    public async Task<MediaAsset?> SharedMediaAsync(Guid assetId)
    {
        if (!current.IsSignedIn) return null;
        var grants = await ActiveGrantsAsync().ToListAsync();
        if (grants.Count == 0) return null;
        var asset = await db.Media.IgnoreQueryFilters([QueryFilters.Owner]).AsNoTracking().FirstOrDefaultAsync(m => m.Id == assetId);
        if (asset?.GarmentId is not { } garmentId || !grants.Any(g => g.OwnerId == asset.OwnerId)) return null;
        var garment = await db.Garments.IgnoreQueryFilters([QueryFilters.Owner]).AsNoTracking().FirstOrDefaultAsync(g => g.Id == garmentId && g.OwnerId == asset.OwnerId);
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

public sealed record HouseholdPerson(string DisplayName, string Email, string Label);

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
        api.MapPost("/shared/trips/{id:guid}/save-as-list", (Guid id, SaveAsListInput input, ShareService s) => s.CopySharedTripAsync(id, input.Name));
        api.MapGet("/household", (ShareService s) => s.HouseholdAsync());
    }

    public sealed record ShareInput(string Type, Guid ResourceId, string Email);
}
