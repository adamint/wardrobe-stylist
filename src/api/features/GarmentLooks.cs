using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

// "Ways to wear it" on a garment page: a few complete looks built around one piece, plus the saved outfits it's in.
public sealed class GarmentLooksService(CloakroomDb db, OutfitService outfits, WeatherService weather, LinkBuilder links)
{
    public async Task<object> LooksAsync(Guid garmentId, string? occasion, IReadOnlyCollection<Guid>? avoid, int seed)
    {
        var g = await db.Garments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == garmentId) ?? throw new ServiceException("Garment not found.", 404);
        if (g.Status != GarmentStatus.Active) throw new ServiceException("Only pieces in your wardrobe can be styled. Save or restore this one first.", 409);

        var (wardrobe, profile, history, dismissed) = await outfits.ContextAsync();
        WeatherContext? context = null;
        string? season = null;
        DateOnly date;
        try { (context, _, date, _) = await weather.HereAsync(); }
        catch (Exception ex) when (ex is ServiceException or HttpRequestException or TaskCanceledException)
        {
            date = DateOnly.FromDateTime(DateTime.UtcNow);
            season = await weather.SeasonNowAsync();
        }

        var key = occasion is { Length: > 0 } ? Occasions.Get(occasion).Key : DefaultFor(g, date, context);
        var looks = GarmentLooks.Around(wardrobe, g, new StyleRequest(key, context, [g.Id], seed, 3, avoid, season), profile, history, dismissed);
        var saved = await SavedAsync(g.Id);
        // Said once for the page rather than on every look: the piece is wrong for the occasion asked for, or for today.
        var mismatch = PinnedFit.Resolve([g], Occasions.Get(key)).Notice;
        string?[] notices = [mismatch, PinnedFit.WeatherNote(g, context, season)];
        return new
        {
            garment = new { g.Id, g.Name },
            occasion = key,
            occasionLabel = Occasions.Get(key).Label,
            suited = PinnedFit.SuitedOccasions(g).Select(o => o.Key),
            notices = notices.OfType<string>(),
            weather = context,
            looks = looks.Select(l => new
            {
                reason = l.Notes.FirstOrDefault(n => n != mismatch),
                look = outfits.LookView(l, wardrobe),
            }),
            saved,
        };
    }

    // The person's usual default for today (as on Today), unless this piece is tagged only for other occasions or
    // doesn't belong there: a race cap on a weekday is styled for a casual day, not for work.
    internal static string DefaultFor(Garment g, DateOnly date, WeatherContext? weather)
    {
        var usual = weather is null ? "casual" : TodayService.DefaultOccasion(date, weather);
        var tagged = Occasions.All.Where(o => !o.IsActivity && g.Occasions.Contains(o.Key, StringComparer.OrdinalIgnoreCase)).Select(o => o.Key).ToList();
        var key = tagged.Count == 0 || tagged.Contains(usual) ? usual : tagged[0];
        return PinnedFit.Suits(g, Occasions.Get(key)) ? key : PinnedFit.Closest(Occasions.Get(key), o => PinnedFit.Suits(g, o))?.Key ?? key;
    }

    private async Task<object> SavedAsync(Guid garmentId)
    {
        var found = await db.Outfits.AsNoTracking().Where(o => o.Items.Any(i => i.GarmentId == garmentId))
            .OrderByDescending(o => o.UpdatedAt).ToListAsync();
        var ids = found.SelectMany(o => o.Items.Select(i => i.GarmentId)).Distinct().ToList();
        // Deleted pieces drop out through the query filter; archived ones stay, as they do on the outfit itself.
        var garments = await db.Garments.AsNoTracking().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id);
        return new
        {
            count = found.Count,
            outfits = found.Take(6).Select(o => new
            {
                o.Id,
                o.Name,
                o.Occasion,
                pieces = o.Items.OrderBy(i => i.Order).Where(i => garments.ContainsKey(i.GarmentId)).Select(i => garments[i.GarmentId]).Select(x => new
                {
                    garmentId = x.Id,
                    x.Name,
                    image = (x.ThumbnailAssetId ?? x.DisplayAssetId) is { } a ? links.Media(a) : null,
                }),
            }),
        };
    }
}

public static class GarmentLooks
{
    private static readonly string[] Core = ["top", "bottom", "dress", "suit", "shoes"];

    // Looks around one pinned piece where, as far as the wardrobe allows, no companion repeats across looks.
    // request.Exclude holds companions already shown (for "more ideas"); they're avoided the same way.
    public static IReadOnlyList<Look> Around(
        IReadOnlyList<Garment> wardrobe, Garment piece, StyleRequest request, StyleProfile? profile,
        IReadOnlyList<WearEvent> history, IReadOnlySet<string> dismissed)
    {
        var active = wardrobe.Where(g => g.Status == GarmentStatus.Active).ToList();
        if (!active.Any(g => g.Id == piece.Id)) return [];
        var used = new HashSet<Guid>(request.Exclude ?? []);
        used.Remove(piece.Id);
        var shown = request.Exclude?.Where(id => id != piece.Id).ToHashSet() ?? [];
        var picked = new List<Look>();
        bool Usable(Look l) => l.Pieces.Count > 1 && l.Pieces.Any(p => p.GarmentId == piece.Id) && picked.All(p => p.Key != l.Key);
        // Companions that fight the piece, like a dress shirt under a race cap. Repeating a good companion beats that.
        PinnedFit.Register[] register = [PinnedFit.Of(piece)];
        var byId = active.ToDictionary(g => g.Id);
        int Clashes(Look l) => l.Pieces.Count(p => p.GarmentId != piece.Id && byId.TryGetValue(p.GarmentId, out var g)
            && Pairing.IsClothing(g) && PinnedFit.Clashes(Pairing.Of(g), register));
        bool Good(Look l) => Usable(l) && Clashes(l) == 0;
        IReadOnlyList<Look> Suggest(IReadOnlyCollection<Guid> exclude, int seed, int count) =>
            StyleEngine.Suggest(active, request with { Locked = [piece.Id], Exclude = exclude, Seed = seed, Count = count }, profile, history, dismissed);

        // What the wardrobe can do with nothing held back: anything an exclusion leaves missing beyond this is the
        // exclusion's fault, so that slot gets to repeat.
        var open = Suggest([], request.Seed, 6).Where(Usable).ToList();
        var baseline = open.Select(l => l.MissingSlots.Count).DefaultIfEmpty(0).Min();

        for (var i = 0; i < request.Count; i++)
        {
            var seed = request.Seed * 31 + i;
            // Hold back every companion used so far, except in a slot with nothing else left to wear.
            var hold = used.Where(id => active.FirstOrDefault(g => g.Id == id) is { } g && Spare(active, g, piece, used)).ToHashSet();
            var look = Suggest(hold, seed, 3).FirstOrDefault(l => Good(l) && l.MissingSlots.Count <= baseline);
            look ??= Suggest(hold.Where(id => !Core.Contains(SlotOf(active, id))).ToHashSet(), seed, 3).FirstOrDefault(l => Good(l) && l.MissingSlots.Count <= baseline);
            // A small wardrobe: take the option that fights the piece least and shares the fewest pieces with what's
            // already shown.
            look ??= Suggest([], seed, 6).Where(Usable).OrderBy(Clashes).ThenBy(l => l.Pieces.Count(p => used.Contains(p.GarmentId))).ThenByDescending(l => l.Score).FirstOrDefault();
            if (look is null) break;
            picked.Add(look);
            used.UnionWith(look.Pieces.Select(p => p.GarmentId).Where(id => id != piece.Id));
        }
        // Every option already shown and nothing new: start over rather than come back empty.
        if (picked.Count == 0 && shown.Count > 0) return Around(wardrobe, piece, request with { Exclude = null }, profile, history, dismissed);
        // Each look was built on its own, so a note can repeat across them until it's checked here.
        return StyleEngine.Unrepeated(picked, active);
    }

    private static string SlotOf(List<Garment> active, Guid id) =>
        active.FirstOrDefault(g => g.Id == id) is { } g ? Slots.ForCategory(g.Category) : "";

    // Another piece for the same slot (and for an accessory, the same kind) that hasn't been used yet and goes with the
    // pinned piece. Sneakers repeat under a race cap rather than giving way to cap-toe oxfords.
    private static bool Spare(List<Garment> active, Garment used, Garment piece, HashSet<Guid> taken)
    {
        var slot = Slots.ForCategory(used.Category);
        PinnedFit.Register[] register = [PinnedFit.Of(piece)];
        return active.Any(g => g.Id != piece.Id && !taken.Contains(g.Id) && Slots.ForCategory(g.Category) == slot
            && (slot != "accessory" || Accessories.Kind(g).Kind == Accessories.Kind(used).Kind)
            && !(Pairing.IsClothing(g) && PinnedFit.Clashes(Pairing.Of(g), register)));
    }
}

public static class GarmentLookEndpoints
{
    public static void MapGarmentLookEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Auth.Policy);
        api.MapGet("/garments/{id:guid}/looks", (Guid id, string? occasion, string? avoid, int? seed, GarmentLooksService s) =>
            s.LooksAsync(id, occasion, ParseIds(avoid), seed ?? 0));
    }

    internal static List<Guid> ParseIds(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Guid.TryParse(s, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().Take(60).ToList();
}
