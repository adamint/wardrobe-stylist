using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

public sealed record OutfitInput(string? Name, string? Occasion, List<OutfitSlot>? Items, bool? Favorite, string? Notes, string? Source, int? ExpectedVersion);
public sealed record GenerateInput(string? Occasion, List<Guid>? Locked, int? Seed, int? Count, bool? UseWeather);
public sealed record WearInput(DateOnly? Date, int? Rating, string? Notes);

// The ranker is optional so tests can build the service without the AI plumbing.
public sealed class OutfitService(CloakroomDb db, CurrentAccount current, LinkBuilder links, WeatherService weather, LookRanker? ranker = null)
{
    public async Task<object> ListAsync(string? occasion, bool? favorites)
    {
        var q = db.Outfits.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(occasion)) q = q.Where(o => o.Occasion == occasion);
        if (favorites == true) q = q.Where(o => o.Favorite);
        var outfits = await q.OrderByDescending(o => o.UpdatedAt).Take(300).ToListAsync();
        var garments = await GarmentMapAsync(outfits.SelectMany(o => o.Items.Select(i => i.GarmentId)));
        var lastWorn = await db.WearEvents.AsNoTracking().Where(w => w.OutfitId != null)
            .GroupBy(w => w.OutfitId).Select(g => new { Id = g.Key, Last = g.Max(w => w.Date), Count = g.Count() }).ToListAsync();
        return outfits.Select(o => View(o, garments, lastWorn.FirstOrDefault(l => l.Id == o.Id) is { } lw ? (lw.Last, lw.Count) : null)).ToList();
    }

    public async Task<object> GetAsync(Guid id)
    {
        var o = await FindAsync(id);
        var garments = await GarmentMapAsync(o.Items.Select(i => i.GarmentId));
        var worn = await db.WearEvents.AsNoTracking().Where(w => w.OutfitId == id).OrderByDescending(w => w.Date).ToListAsync();
        return new
        {
            outfit = View(o, garments, worn.Count > 0 ? (worn[0].Date, worn.Count) : null),
            wearHistory = worn.Select(w => new { w.Id, w.Date, w.Rating, w.Notes }),
        };
    }

    private async Task<Outfit> FindAsync(Guid id) =>
        await db.Outfits.FirstOrDefaultAsync(o => o.Id == id) ?? throw new ServiceException("Outfit not found.", 404);

    private async Task<Dictionary<Guid, Garment>> GarmentMapAsync(IEnumerable<Guid> ids)
    {
        var list = ids.Distinct().ToList();
        return await db.Garments.AsNoTracking().Where(g => list.Contains(g.Id)).ToDictionaryAsync(g => g.Id);
    }

    public object View(Outfit o, Dictionary<Guid, Garment> garments, (DateOnly Last, int Count)? worn = null) => new
    {
        o.Id,
        o.Name,
        o.Occasion,
        o.Favorite,
        o.Source,
        o.Notes,
        // A piece in Recently deleted is left out until it's restored. Purging it removes it from the look for good.
        items = o.Items.OrderBy(i => i.Order).Where(i => garments.ContainsKey(i.GarmentId)).Select(i => (Item: i, Garment: garments[i.GarmentId])).Select(x => new
        {
            x.Item.GarmentId, x.Item.Slot, x.Item.Locked, x.Garment.Name, x.Garment.Category, x.Garment.Color,
            image = (x.Garment.ThumbnailAssetId ?? x.Garment.DisplayAssetId) is { } a ? links.Media(a) : null,
            archived = x.Garment.Status == GarmentStatus.Archived,
        }),
        deletedPieces = o.Items.Count(i => !garments.ContainsKey(i.GarmentId)),
        lastWorn = worn?.Last,
        wornCount = worn?.Count ?? 0,
        o.Version,
        o.UpdatedAt,
        link = links.Outfit(o.Id),
    };

    public async Task<Outfit> CreateAsync(OutfitInput input)
    {
        CheckText(input);
        var items = await ValidateItemsAsync(input.Items ?? []);
        var outfit = new Outfit
        {
            OwnerId = current.Id,
            Name = string.IsNullOrWhiteSpace(input.Name) ? await DefaultNameAsync(input.Occasion) : input.Name.Trim(),
            Occasion = input.Occasion?.Trim().ToLowerInvariant(),
            Items = items,
            Favorite = input.Favorite ?? false,
            Notes = input.Notes,
            Source = input.Source is "generated" or "stylist" or "today" or "trip" ? input.Source : "manual",
        };
        db.Outfits.Add(outfit);
        await db.SaveChangesAsync();
        return outfit;
    }

    private async Task<string> DefaultNameAsync(string? occasion)
    {
        var label = Occasions.Get(occasion).Label;
        var count = await db.Outfits.CountAsync() + 1;
        return $"{label} look {count}";
    }

    private async Task<List<OutfitSlot>> ValidateItemsAsync(List<OutfitSlot> items)
    {
        var ids = items.Select(i => i.GarmentId).Distinct().ToList();
        var owned = await db.Garments.Where(g => ids.Contains(g.Id)).ToDictionaryAsync(g => g.Id);
        if (owned.Count != ids.Count) throw new ServiceException("Outfits can only use garments from your own wardrobe.", 400);
        // Several accessories are fine, within the per-kind limits: one belt, one tie, up to three rings.
        if (Accessories.Problem(owned.Values) is { } problem) throw new ServiceException(problem, 400);
        return items.DistinctBy(i => i.GarmentId).Select((i, index) => new OutfitSlot
        {
            GarmentId = i.GarmentId,
            Slot = string.IsNullOrWhiteSpace(i.Slot) ? Slots.ForCategory(owned[i.GarmentId].Category) : i.Slot,
            Locked = i.Locked,
            Order = index,
        }).ToList();
    }

    // The app never sees pieces in Recently deleted, so an edit keeps them where they were, ready for a restore, unless
    // the edit has since filled their place.
    private async Task<List<OutfitSlot>> KeepDeletedAsync(List<OutfitSlot> before, List<OutfitSlot> after)
    {
        var ids = before.Select(i => i.GarmentId).ToList();
        var deleted = (await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).Where(g => g.DeletedAt != null && ids.Contains(g.Id))
            .Select(g => g.Id).ToListAsync()).ToHashSet();
        var items = await ValidateItemsAsync(after.Where(i => !deleted.Contains(i.GarmentId)).ToList());
        foreach (var held in before.Where(i => deleted.Contains(i.GarmentId)).OrderBy(i => i.Order))
        {
            string[] taken = held.Slot switch { "accessory" => [], "suit" => ["suit", "bottom"], "bottom" => ["bottom", "suit"], _ => [held.Slot] };
            if (items.Any(i => taken.Contains(i.Slot))) continue;
            items.Insert(Math.Min(held.Order, items.Count), new OutfitSlot { GarmentId = held.GarmentId, Slot = held.Slot, Locked = held.Locked });
        }
        for (var i = 0; i < items.Count; i++) items[i].Order = i;
        return items;
    }

    public const int MaxName = 200;
    public const int MaxNotes = 2000;

    internal static void CheckText(OutfitInput input)
    {
        if (input.Name?.Trim().Length > MaxName) throw new ServiceException($"Keep the outfit name under {MaxName} characters.");
        if (input.Notes?.Length > MaxNotes) throw new ServiceException($"Keep the notes under {MaxNotes} characters.");
        if (input.Occasion?.Trim().Length > 60) throw new ServiceException("Pick an occasion from the list.");
    }

    public async Task<Outfit> UpdateAsync(Guid id, OutfitInput input)
    {
        var o = await FindAsync(id);
        if (input.ExpectedVersion is int v && v != o.Version)
            throw new ServiceException("This outfit changed on another device. Reload to see the latest version.", 409);
        CheckText(input);
        if (input.Name is { Length: > 0 }) o.Name = input.Name.Trim();
        if (input.Occasion is not null) o.Occasion = input.Occasion.Trim().ToLowerInvariant();
        if (input.Items is not null) o.Items = await KeepDeletedAsync(o.Items, input.Items);
        if (input.Favorite is bool f) o.Favorite = f;
        if (input.Notes is not null) o.Notes = input.Notes;
        o.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ServiceException("This outfit changed on another device. Reload to see the latest version.", 409);
        }
        return o;
    }

    // `replace` names the piece to swap out, which matters for accessories since a look can hold several.
    public async Task<Outfit> SwapAsync(Guid id, string slot, Guid garmentId, int? expectedVersion, Guid? replace = null)
    {
        var o = await FindAsync(id);
        var items = o.Items.Select(i => new OutfitSlot { GarmentId = i.GarmentId, Slot = i.Slot, Locked = i.Locked, Order = i.Order }).ToList();
        if (slot == "accessory")
        {
            var target = items.FirstOrDefault(i => i.GarmentId == replace && i.Slot == "accessory");
            if (target is null)
            {
                var incoming = await db.Garments.FirstOrDefaultAsync(g => g.Id == garmentId) ?? throw new ServiceException("Garment not found.", 404);
                var kind = Accessories.Kind(incoming);
                var accessoryIds = items.Where(i => i.Slot == "accessory").Select(i => i.GarmentId).ToList();
                var current = await db.Garments.Where(g => accessoryIds.Contains(g.Id)).ToListAsync();
                var sameKind = current.Where(g => Accessories.Kind(g).Kind == kind.Kind).ToList();
                // A second belt replaces the first; a second ring joins the first until the limit.
                if ((sameKind.Count >= kind.Limit && kind.Kind != Accessories.Other.Kind) || current.Count >= Accessories.MaxPerLook)
                    target = items.First(i => i.GarmentId == (sameKind.FirstOrDefault() ?? current[0]).Id);
            }
            if (target is not null) target.GarmentId = garmentId;
            else items.Add(new OutfitSlot { GarmentId = garmentId, Slot = slot, Order = items.Count });
            return await UpdateAsync(id, new OutfitInput(null, null, items, null, null, null, expectedVersion));
        }
        // A suit replaces separate pants and a tailored jacket; separate pants replace a suit.
        string[] conflicting = slot switch { "suit" => ["bottom"], "bottom" => ["suit"], _ => [] };
        items.RemoveAll(i => conflicting.Contains(i.Slot));
        if (slot == "suit")
        {
            var outerIds = items.Where(i => i.Slot == "outerwear").Select(i => i.GarmentId).ToList();
            var tailored = await db.Garments.Where(g => outerIds.Contains(g.Id)).ToListAsync();
            items.RemoveAll(i => tailored.Any(g => g.Id == i.GarmentId && StyleEngine.IsTailoredJacket(g)));
        }
        var existing = items.FirstOrDefault(i => i.Slot == slot);
        if (existing is not null) existing.GarmentId = garmentId;
        else items.Add(new OutfitSlot { GarmentId = garmentId, Slot = slot, Order = items.Count });
        return await UpdateAsync(id, new OutfitInput(null, null, items, null, null, null, expectedVersion));
    }

    public async Task<Outfit> DuplicateAsync(Guid id)
    {
        var o = await FindAsync(id);
        var copy = new Outfit
        {
            OwnerId = current.Id,
            Name = $"{o.Name} (copy)",
            Occasion = o.Occasion,
            Items = o.Items.Select(i => new OutfitSlot { GarmentId = i.GarmentId, Slot = i.Slot, Locked = i.Locked, Order = i.Order }).ToList(),
            Notes = o.Notes,
        };
        db.Outfits.Add(copy);
        await db.SaveChangesAsync();
        return copy;
    }

    public async Task DeleteAsync(Guid id)
    {
        var o = await FindAsync(id);
        db.Outfits.Remove(o);
        // Wear history stays readable. It just no longer links to the deleted look.
        await db.WearEvents.Where(w => w.OutfitId == id).ExecuteUpdateAsync(s => s.SetProperty(w => w.OutfitId, (Guid?)null));
        await db.Shares.Where(s => s.ResourceType == "outfit" && s.ResourceId == id).ExecuteDeleteAsync();
        await db.SaveChangesAsync();
    }

    public async Task<WearEvent> WoreItAsync(Guid id, WearInput input)
    {
        var o = await FindAsync(id);
        var garments = await GarmentMapAsync(o.Items.Select(i => i.GarmentId));
        var date = input.Date ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var wear = new WearEvent
        {
            OwnerId = current.Id,
            OutfitId = o.Id,
            OutfitName = o.Name,
            Date = date,
            Rating = input.Rating is >= 1 and <= 5 ? input.Rating : null,
            Notes = input.Notes,
            Items = o.Items.Where(i => garments.ContainsKey(i.GarmentId))
                .Select(i => new WornItem { GarmentId = i.GarmentId, Name = garments[i.GarmentId].Name, Slot = i.Slot }).ToList(),
        };
        db.WearEvents.Add(wear);
        var tracked = await db.Garments.Where(g => garments.Keys.Contains(g.Id)).ToListAsync();
        foreach (var g in tracked)
        {
            g.WearCount++;
            if (g.LastWornAt is null || g.LastWornAt < date.ToDateTime(TimeOnly.MinValue)) g.LastWornAt = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        }
        await db.SaveChangesAsync();
        return wear;
    }

    public async Task<WearEvent> RateWearAsync(Guid wearId, int? rating, string? notes)
    {
        var w = await db.WearEvents.FirstOrDefaultAsync(x => x.Id == wearId) ?? throw new ServiceException("Wear entry not found.", 404);
        if (rating is >= 1 and <= 5) w.Rating = rating;
        if (notes is not null) w.Notes = notes;
        await db.SaveChangesAsync();
        return w;
    }

    public async Task DeleteWearAsync(Guid wearId)
    {
        var w = await db.WearEvents.FirstOrDefaultAsync(x => x.Id == wearId) ?? throw new ServiceException("Wear entry not found.", 404);
        db.WearEvents.Remove(w);
        var ids = w.Items.Where(i => i.GarmentId is not null).Select(i => i.GarmentId!.Value).ToList();
        // Pieces in Recently deleted are counted too, so they come back with the right wear count.
        var tracked = await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).Where(g => ids.Contains(g.Id)).ToListAsync();
        foreach (var g in tracked) g.WearCount = Math.Max(0, g.WearCount - 1);
        // When this was the latest wear, "last worn" falls back to the newest one left, or clears.
        var deleted = new DateTimeOffset(w.Date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var stale = tracked.Where(g => g.LastWornAt is { } last && last <= deleted).ToList();
        if (stale.Count > 0)
        {
            var remaining = await db.WearEvents.AsNoTracking().Where(x => x.Id != w.Id && x.Date <= w.Date).OrderByDescending(x => x.Date).ToListAsync();
            foreach (var g in stale) g.LastWornAt = LastWorn(g.Id, remaining);
        }
        await db.SaveChangesAsync();
    }

    internal static DateTimeOffset? LastWorn(Guid garmentId, IEnumerable<WearEvent> events) =>
        events.Where(e => e.Items.Any(i => i.GarmentId == garmentId)).Select(e => (DateOnly?)e.Date).Max() is { } date
            ? new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : null;

    public async Task<object> HistoryAsync(DateOnly? from, DateOnly? to)
    {
        var start = from ?? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-60));
        var end = to ?? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1));
        var events = await db.WearEvents.AsNoTracking().Where(w => w.Date >= start && w.Date <= end).OrderByDescending(w => w.Date).ToListAsync();
        var garments = await GarmentMapAsync(events.SelectMany(e => e.Items.Where(i => i.GarmentId != null).Select(i => i.GarmentId!.Value)));
        return events.Select(e => new
        {
            e.Id, e.Date, e.OutfitId, e.OutfitName, e.Rating, e.Notes,
            items = e.Items.Select(i => new
            {
                i.GarmentId, i.Name, i.Slot,
                image = i.GarmentId is { } gid && garments.TryGetValue(gid, out var g) && (g.ThumbnailAssetId ?? g.DisplayAssetId) is { } a ? links.Media(a) : null,
                removed = i.GarmentId is not { } id || !garments.ContainsKey(id),
            }),
        });
    }

    public async Task<(List<Garment> Wardrobe, StyleProfile? Profile, List<WearEvent> History, HashSet<string> Dismissed)> ContextAsync()
    {
        var wardrobe = await db.Garments.AsNoTracking().Where(g => g.Status == GarmentStatus.Active).ToListAsync();
        var profile = await db.StyleProfiles.AsNoTracking().FirstOrDefaultAsync();
        var history = await db.WearEvents.AsNoTracking().Where(w => w.Date > DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-180))).ToListAsync();
        var dismissed = (await db.Dismissed.AsNoTracking().Select(d => d.Key).ToListAsync()).ToHashSet();
        return (wardrobe, profile, history, dismissed);
    }

    // Rerank is off for MCP callers, where ChatGPT is already the stylist.
    public async Task<object> GenerateAsync(GenerateInput input, bool rerank = true)
    {
        var (wardrobe, profile, history, dismissed) = await ContextAsync();
        var locked = input.Locked ?? [];
        var foreign = locked.Except(wardrobe.Select(g => g.Id)).ToList();
        if (foreign.Count > 0) throw new ServiceException("Pinned pieces must be active garments in your wardrobe.");

        WeatherContext? context = null;
        if (input.UseWeather == true) context = (await weather.TodayAsync()).Context;
        var season = context is null ? await weather.SeasonNowAsync() : null;
        var count = Math.Clamp(input.Count ?? 3, 1, 6);
        var ranked = rerank && ranker is not null;
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest(input.Occasion ?? "casual", context, locked, input.Seed ?? 0, ranked ? LookRanker.Candidates : count, Season: season), profile, history, dismissed);
        if (ranked && looks.Any(l => l.Pieces.Count > 0))
        {
            var label = Occasions.Get(input.Occasion).Label;
            var about = context is null ? $"{label}, {season ?? "any season"}" : $"{label}, {WeatherContext.Fahrenheit(context.TempHighC)}°F high, {context.Summary}";
            looks = (await ranker!.RankAsync([new RankGroup(label, looks, count, Occasions.Get(input.Occasion).IsActivity)], wardrobe, about))[0];
        }
        else looks = looks.Take(count).ToList();
        return new { occasion = Occasions.Get(input.Occasion).Key, weather = context, looks = looks.Select(l => LookView(l, wardrobe)) };
    }

    public object LookView(Look look, IReadOnlyList<Garment> wardrobe) => new
    {
        look.Key,
        look.Score,
        look.Notes,
        look.MissingSlots,
        missingItems = look.MissingItems ?? [],
        pieces = look.Pieces.Select(p =>
        {
            var g = wardrobe.First(x => x.Id == p.GarmentId);
            return new
            {
                p.GarmentId, p.Slot, p.Name, p.Reason, g.Category, g.Color,
                image = (g.ThumbnailAssetId ?? g.DisplayAssetId) is { } a ? links.Media(a) : null,
            };
        }),
    };

    public async Task<object> StylePieceAsync(Guid garmentId, string? occasion)
    {
        var g = await db.Garments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == garmentId) ?? throw new ServiceException("Garment not found.", 404);
        var (wardrobe, profile, history, dismissed) = await ContextAsync();
        if (!wardrobe.Any(x => x.Id == g.Id)) wardrobe.Add(g);
        var occasions = occasion is not null ? [occasion] : g.Occasions.Count > 0 ? g.Occasions.Take(2).ToList() : StyleEngine.DefaultOccasions([g]);
        var season = await weather.SeasonNowAsync();
        var groups = occasions.Select(o => new RankGroup(Occasions.Get(o).Label,
            StyleEngine.Suggest(wardrobe, new StyleRequest(o, null, [g.Id], 0, ranker is null ? 3 : LookRanker.Candidates, Season: season), profile, history, dismissed), 3,
            Occasions.Get(o).IsActivity)).ToList();
        var picked = await PickAsync(groups, wardrobe, $"Built around the {g.Name}, {season ?? "any season"}");
        var results = occasions.Select((o, i) =>
            new { occasion = Occasions.Get(o).Key, label = Occasions.Get(o).Label, looks = picked[i].Select(l => LookView(l, wardrobe)) });
        return new { garment = new { g.Id, g.Name }, results };
    }

    // The rules' looks in order, or the model's pick of them when a ranker is set up. One model call covers every group.
    private async Task<IReadOnlyList<IReadOnlyList<Look>>> PickAsync(IReadOnlyList<RankGroup> groups, IReadOnlyList<Garment> wardrobe, string about) =>
        ranker is null || groups.All(x => x.Candidates.All(l => l.Pieces.Count == 0))
            ? LookRanker.RuleOrder(groups)
            : await ranker.RankAsync(groups, wardrobe, about);

    // Mid-sentence, "Navy chinos" reads as "the navy chinos", while "Uniqlo jeans" keeps its brand's capital.
    public static string NameOf(Garment g)
    {
        var name = string.IsNullOrWhiteSpace(g.Name) ? Categories.Normalize(g.Category) : g.Name.Trim();
        var first = name.Split(' ')[0];
        var proper = first.Skip(1).Any(char.IsUpper) || first.Contains('.') || string.Equals(first, g.Brand?.Split(' ')[0], StringComparison.OrdinalIgnoreCase);
        return proper || name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];
    }

    // Looks built around all the chosen pieces at once. Pieces that can't share a look, like two pairs of pants, get
    // a look each rather than one of them being dropped.
    public async Task<(IReadOnlyList<Garment> Chosen, IReadOnlyList<IReadOnlyList<Garment>> Clashes, object Results)> StyleTogetherAsync(IReadOnlyList<Guid> ids, string? occasion)
    {
        var (wardrobe, profile, history, dismissed) = await ContextAsync();
        var found = await db.Garments.AsNoTracking().Where(g => ids.Contains(g.Id)).ToListAsync();
        var chosen = ids.Distinct().Select(id => found.FirstOrDefault(g => g.Id == id)).OfType<Garment>().ToList();
        if (chosen.Count == 0) throw new ServiceException("Garment not found.", 404);
        foreach (var g in chosen.Where(g => !wardrobe.Any(w => w.Id == g.Id))) wardrobe.Add(g);

        var (sets, clashes) = StyleEngine.Together(chosen);
        // The occasions the pieces share, most common first, so a work shirt and work pants are styled for work.
        var occasions = occasion is not null ? [occasion]
            : chosen.SelectMany(g => g.Occasions.Select(o => o.ToLowerInvariant())).GroupBy(o => o).OrderByDescending(o => o.Count()).Select(o => o.Key).Take(2).ToList()
                is { Count: > 0 } tagged ? tagged : StyleEngine.DefaultOccasions(chosen);
        var season = await weather.SeasonNowAsync();
        var show = sets.Count > 1 ? 2 : 3;
        var groups = occasions.SelectMany(o => sets.Select(set => (Occasion: o, Group: new RankGroup(
            Occasions.Get(o).Label + (set.Choice.Count > 0 ? $", with the {string.Join(" and ", set.Choice.Select(NameOf))}" : ""),
            StyleEngine.Suggest(wardrobe, new StyleRequest(o, null, set.Pieces.Select(g => g.Id).ToList(), 0, ranker is null ? show : LookRanker.Candidates, Season: season), profile, history, dismissed),
            show, Occasions.Get(o).IsActivity)))).ToList();
        var picked = await PickAsync(groups.Select(x => x.Group).ToList(), wardrobe,
            $"Built around the {string.Join(" and the ", chosen.Select(NameOf))}, {season ?? "any season"}");
        var results = groups.Select((x, i) => new { occasion = Occasions.Get(x.Occasion).Key, label = x.Group.Label, looks = picked[i].Select(l => LookView(l, wardrobe)) }).ToList();
        return (chosen, clashes, results);
    }

    public async Task<object> CompareAsync(Guid a, Guid b, string? slot)
    {
        var left = await FindAsync(a);
        var right = await FindAsync(b);
        var garments = await GarmentMapAsync(left.Items.Concat(right.Items).Select(i => i.GarmentId));
        var slots = left.Items.Select(i => i.Slot).Union(right.Items.Select(i => i.Slot)).ToList();
        return new
        {
            left = View(left, garments),
            right = View(right, garments),
            slots = slots.Select(s => new
            {
                slot = s,
                same = left.Items.Where(i => i.Slot == s).Select(i => i.GarmentId).ToHashSet()
                    .SetEquals(right.Items.Where(i => i.Slot == s).Select(i => i.GarmentId)),
            }),
            focus = slot,
        };
    }

    public static readonly string[] IdeaOccasions = ["casual", "errands", "work-from-home", "work", "date", "social", "dinner-party", "winter-day", "formal"];

    // One look for each everyday occasion, dressed for today's weather.
    public async Task<object> IdeasAsync(int seed, string[]? occasions)
    {
        var (wardrobe, profile, history, dismissed) = await ContextAsync();
        var context = (await weather.TodayAsync()).Context;
        var shown = new HashSet<string>();
        var keys = occasions is { Length: > 0 } ? occasions.Where(o => Occasions.All.Any(x => x.Key == o)).ToArray() : IdeaOccasions;
        return new
        {
            weather = context,
            ideas = keys.Select(key =>
            {
                // Prefer a look not already shown for another category, so a small wardrobe still gets some variety.
                var options = StyleEngine.Suggest(wardrobe, new StyleRequest(key, context, [], seed, 3), profile, history, dismissed);
                var look = options.FirstOrDefault(l => !shown.Contains(l.Key)) ?? options.FirstOrDefault();
                if (look is not null) shown.Add(look.Key);
                return new { occasion = key, label = Occasions.Get(key).Label, look = look is null ? null : LookView(look, wardrobe) };
            }).ToList(),
        };
    }

    // Saved looks that share pieces with this one, plus looks one swap away from it.
    public async Task<object> RelatedAsync(Guid id)
    {
        var o = await FindAsync(id);
        var ids = o.Items.Select(i => i.GarmentId).ToHashSet();
        var others = await db.Outfits.AsNoTracking().Where(x => x.Id != id).ToListAsync();
        var saved = others.Select(x => (Outfit: x, Shared: x.Items.Count(i => ids.Contains(i.GarmentId))))
            .Where(t => t.Shared > 0).OrderByDescending(t => t.Shared).ThenByDescending(t => t.Outfit.UpdatedAt).Take(4).ToList();
        var garments = await GarmentMapAsync(saved.SelectMany(t => t.Outfit.Items.Select(i => i.GarmentId)));

        var (wardrobe, profile, history, dismissed) = await ContextAsync();
        var active = o.Items.Select(i => i.GarmentId).Where(g => wardrobe.Any(w => w.Id == g)).ToList();
        var swaps = new List<object>();
        var seen = new HashSet<string>();
        foreach (var item in o.Items.Where(i => active.Contains(i.GarmentId)))
        {
            var keep = active.Where(g => g != item.GarmentId).ToList();
            var look = StyleEngine.Suggest(wardrobe, new StyleRequest(o.Occasion ?? "casual", null, keep, swaps.Count, 1, [item.GarmentId]), profile, history, dismissed).FirstOrDefault();
            var swapped = look is null ? null : SwapIn(look, ids, wardrobe.First(w => w.Id == item.GarmentId), wardrobe);
            if (look is null || swapped is null || !seen.Add(look.Key)) continue;
            var before = wardrobe.First(w => w.Id == item.GarmentId);
            var reason = string.Equals(before.Name, swapped.Name, StringComparison.OrdinalIgnoreCase)
                ? $"Try your other {swapped.Name.ToLowerInvariant()}."
                : $"Swap the {before.Name.ToLowerInvariant()} for the {swapped.Name.ToLowerInvariant()}.";
            swaps.Add(new { reason, from = item.GarmentId, to = swapped.GarmentId, look = LookView(look, wardrobe) });
            if (swaps.Count == 4) break;
        }
        return new
        {
            saved = saved.Select(t => new { shared = t.Shared, outfit = View(t.Outfit, garments) }),
            swaps,
        };
    }

    // A look is one swap away only when its single new piece fills the slot of the piece it replaces, and for an
    // accessory, is the same kind: a belt for a belt, not a watch. A look that adds a coat or trades the pants
    // for a suit is a different outfit, not a swap, and so is one that quietly drops a piece it was asked to keep.
    internal static LookPiece? SwapIn(Look look, IReadOnlySet<Guid> current, Garment replaced, IReadOnlyList<Garment> wardrobe)
    {
        var kept = look.Pieces.Select(p => p.GarmentId).ToHashSet();
        if (current.Any(id => id != replaced.Id && wardrobe.Any(g => g.Id == id) && !kept.Contains(id))) return null;
        var slot = Slots.ForCategory(replaced.Category);
        var added = look.Pieces.Where(p => !current.Contains(p.GarmentId)).ToList();
        if (added is not [var only] || only.Slot != slot) return null;
        if (slot != "accessory") return only;
        var garment = wardrobe.FirstOrDefault(g => g.Id == only.GarmentId);
        return garment is not null && Accessories.Kind(garment).Kind == Accessories.Kind(replaced).Kind ? only : null;
    }

    public async Task<object> DiscoverAsync()
    {
        var (wardrobe, profile, history, dismissed) = await ContextAsync();
        var worn = history.SelectMany(w => StyleEngine.PairKeys(w.Items.Where(i => i.GarmentId != null).Select(i => i.GarmentId!.Value))).ToHashSet();
        var favorites = history.Where(h => h.Rating >= 4).SelectMany(h => h.Items).Where(i => i.GarmentId != null).Select(i => i.GarmentId!.Value).Distinct().ToList();

        // Start from pieces people rated well and find complete looks with pairings they haven't logged together.
        var seeds = favorites.Count > 0 ? favorites : wardrobe.OrderByDescending(g => g.WearCount).Take(4).Select(g => g.Id).ToList();
        var suggestions = new List<object>();
        var season = await weather.SeasonNowAsync();
        foreach (var seed in seeds.Where(s => wardrobe.Any(g => g.Id == s)).Take(4))
        {
            var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", null, [seed], suggestions.Count, 2, Season: season), profile, history, dismissed);
            foreach (var look in looks.Where(l => l.Pieces.Count > 0 && StyleEngine.PairKeys(l.Pieces.Select(p => p.GarmentId)).Any(p => !worn.Contains(p))))
            {
                suggestions.Add(new { reason = "Pairings you haven't logged together yet.", look = LookView(look, wardrobe) });
            }
        }
        return suggestions.Take(6);
    }

    public async Task DismissAsync(string key)
    {
        if (!await db.Dismissed.AnyAsync(d => d.Key == key))
        {
            db.Dismissed.Add(new DismissedSuggestion { OwnerId = current.Id, Key = key });
            await db.SaveChangesAsync();
        }
    }
}

public static class OutfitEndpoints
{
    public static void MapOutfitEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Auth.Policy);
        api.MapGet("/outfits", (string? occasion, bool? favorites, OutfitService s) => s.ListAsync(occasion, favorites));
        api.MapGet("/outfits/{id:guid}", (Guid id, OutfitService s) => s.GetAsync(id));
        api.MapPost("/outfits", async (OutfitInput input, OutfitService s) => Results.Ok(await s.GetAsync((await s.CreateAsync(input)).Id)));
        api.MapPatch("/outfits/{id:guid}", async (Guid id, OutfitInput input, OutfitService s) => Results.Ok(await s.GetAsync((await s.UpdateAsync(id, input)).Id)));
        api.MapPost("/outfits/{id:guid}/swap", async (Guid id, SwapInput input, OutfitService s) =>
            Results.Ok(await s.GetAsync((await s.SwapAsync(id, input.Slot, input.GarmentId, input.ExpectedVersion, input.Replace)).Id)));
        api.MapGet("/outfits/ideas", (int? seed, string? occasions, OutfitService s) => s.IdeasAsync(seed ?? 0, occasions?.Split(',', StringSplitOptions.RemoveEmptyEntries)));
        api.MapGet("/outfits/{id:guid}/related", (Guid id, OutfitService s) => s.RelatedAsync(id));
        api.MapPost("/outfits/{id:guid}/duplicate", async (Guid id, OutfitService s) => Results.Ok(await s.GetAsync((await s.DuplicateAsync(id)).Id)));
        api.MapDelete("/outfits/{id:guid}", async (Guid id, OutfitService s) => { await s.DeleteAsync(id); return Results.NoContent(); });
        api.MapPost("/outfits/{id:guid}/wore", async (Guid id, WearInput input, OutfitService s) => { var w = await s.WoreItAsync(id, input); return Results.Ok(new { w.Id, w.Date }); });
        api.MapPost("/outfits/generate", (GenerateInput input, OutfitService s) => s.GenerateAsync(input));
        api.MapGet("/outfits/compare", (Guid a, Guid b, string? slot, OutfitService s) => s.CompareAsync(a, b, slot));
        api.MapGet("/garments/{id:guid}/style", (Guid id, string? occasion, OutfitService s) => s.StylePieceAsync(id, occasion));
        api.MapGet("/discover", (OutfitService s) => s.DiscoverAsync());
        api.MapPost("/discover/dismiss", async (DismissInput input, OutfitService s) => { await s.DismissAsync(input.Key); return Results.NoContent(); });
        api.MapGet("/wear", (DateOnly? from, DateOnly? to, OutfitService s) => s.HistoryAsync(from, to));
        api.MapPatch("/wear/{id:guid}", async (Guid id, WearInput input, OutfitService s) => { await s.RateWearAsync(id, input.Rating, input.Notes); return Results.NoContent(); });
        api.MapDelete("/wear/{id:guid}", async (Guid id, OutfitService s) => { await s.DeleteWearAsync(id); return Results.NoContent(); });
        api.MapGet("/occasions", () => Occasions.All.Select(o => new { o.Key, o.Label, activity = o.IsActivity }));
    }

    public sealed record SwapInput(string Slot, Guid GarmentId, int? ExpectedVersion, Guid? Replace = null);
    public sealed record DismissInput(string Key);
}
