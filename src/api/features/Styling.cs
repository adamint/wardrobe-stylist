namespace Cloakroom.Api;

public sealed record WeatherContext(double TempHighC, double TempLowC, double PrecipChance, double WindKph, string Summary, bool IsForecast, string Assumption);

public sealed record StyleRequest(
    string Occasion,
    WeatherContext? Weather,
    IReadOnlyList<Guid> Locked,
    int Seed = 0,
    int Count = 3,
    IReadOnlyCollection<Guid>? Exclude = null);

public sealed record LookPiece(Guid GarmentId, string Slot, string Name, string Reason);
public sealed record Look(string Key, List<LookPiece> Pieces, double Score, List<string> Notes, List<string> MissingSlots);

public static class Occasions
{
    public sealed record Profile(string Key, string Label, int MinFormality, int MaxFormality, bool WantsOuterwear, bool WantsAccessory);

    public static readonly Profile[] All =
    [
        new("casual", "Casual", 0, 2, false, false),
        new("errands", "Running errands", 0, 1, false, false),
        new("work-from-home", "Work from home", 0, 2, false, false),
        new("work", "Work", 2, 3, false, true),
        new("business", "Business", 3, 4, true, true),
        new("date", "Date", 1, 3, false, true),
        new("dinner-party", "Dinner party", 2, 3, false, true),
        new("winter-day", "Winter day", 0, 2, true, true),
        new("formal", "Formal", 4, 4, true, true),
        new("wedding", "Wedding", 3, 4, true, true),
        new("outdoor", "Outdoors", 0, 1, true, false),
        new("travel", "Travel day", 0, 2, true, false),
    ];

    public static Profile Get(string? key) =>
        All.FirstOrDefault(o => string.Equals(o.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? All.FirstOrDefault(o => string.Equals(o.Label, key?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? All[0];

    public static int Formality(string? value) => value?.ToLowerInvariant() switch
    {
        "athletic" => 0,
        "casual" => 1,
        "smart casual" or "smart-casual" => 2,
        "business" or "business casual" => 3,
        "formal" or "black tie" => 4,
        _ => -1,
    };
}

public static class Palette
{
    private static readonly string[] Neutrals =
        ["white", "ivory", "cream", "black", "charcoal", "grey", "gray", "navy", "beige", "tan", "camel", "brown", "khaki", "stone", "indigo", "denim", "olive", "taupe", "chocolate", "light blue"];

    public static bool IsNeutral(string? color) =>
        color is null || Neutrals.Any(n => color.Contains(n, StringComparison.OrdinalIgnoreCase));

    public static bool IsPatterned(string? pattern) =>
        pattern is not null && pattern is not "solid" and not "plain";
}

public static class StyleEngine
{
    public static IReadOnlyList<Look> Suggest(
        IReadOnlyList<Garment> wardrobe,
        StyleRequest request,
        StyleProfile? profile,
        IReadOnlyList<WearEvent> history,
        IReadOnlySet<string> dismissed)
    {
        var occasion = Occasions.Get(request.Occasion);
        var exclude = request.Exclude ?? [];
        var available = wardrobe.Where(g => g.Status == GarmentStatus.Active && !exclude.Contains(g.Id)).ToList();
        var locked = request.Locked.Select(id => wardrobe.FirstOrDefault(g => g.Id == id)).OfType<Garment>().ToList();
        var lastWorn = history.SelectMany(w => w.Items.Where(i => i.GarmentId is not null).Select(i => (Id: i.GarmentId!.Value, w.Date)))
            .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Max(x => x.Date));
        var pairsWorn = history.SelectMany(w => PairKeys(w.Items.Where(i => i.GarmentId is not null).Select(i => i.GarmentId!.Value))).ToHashSet();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var random = new Random(request.Seed);

        var wantDress = locked.Any(g => Slots.ForCategory(g.Category) == "dress")
            || (!locked.Any(g => Slots.ForCategory(g.Category) is "top" or "bottom") && available.Any(g => Slots.ForCategory(g.Category) == "dress") && request.Seed % 2 == 1);

        var slots = new List<string>(wantDress ? ["dress", "shoes"] : ["top", "bottom", "shoes"]);
        if (NeedsLayer(request.Weather)) slots.Insert(1, "layer");
        if (occasion.WantsOuterwear || NeedsOuterwear(request.Weather)) slots.Add("outerwear");
        if (occasion.WantsAccessory) slots.Add("accessory");

        // Score each candidate on its own, then search combinations of the best few per slot.
        var perSlot = new Dictionary<string, List<(Garment G, double Score, string Reason)>>();
        var missing = new List<string>();
        foreach (var slot in slots)
        {
            var pinned = locked.Where(g => Slots.ForCategory(g.Category) == slot).ToList();
            if (pinned.Count > 0)
            {
                perSlot[slot] = pinned.Select(g => (g, 100.0, "Pinned by you.")).ToList();
                continue;
            }

            var candidates = available.Where(g => Slots.ForCategory(g.Category) == slot)
                .Select(g =>
                {
                    var (score, reason) = ScoreItem(g, occasion, request.Weather, profile, lastWorn, today);
                    return (G: g, Score: score + random.NextDouble() * 0.8, Reason: reason);
                })
                .Where(c => c.Score > -5)
                .OrderByDescending(c => c.Score)
                .Take(5)
                .ToList();

            if (candidates.Count == 0)
            {
                if (slot is "top" or "bottom" or "shoes" or "dress") missing.Add(slot);
                continue;
            }
            perSlot[slot] = candidates;
        }

        var combos = new List<Look>();
        var keys = perSlot.Keys.ToList();
        void Walk(int index, List<(Garment G, double Score, string Reason)> chosen)
        {
            if (combos.Count > 400) return;
            if (index == keys.Count)
            {
                var pieces = chosen.ToList();
                var (bonus, notes) = ScoreCombination(pieces.Select(p => p.G).ToList(), pairsWorn, profile);
                var key = string.Join('+', pieces.Select(p => p.G.Id).Order());
                if (dismissed.Contains(key)) return;
                combos.Add(new Look(
                    key,
                    pieces.Select(p => new LookPiece(p.G.Id, Slots.ForCategory(p.G.Category), p.G.Name, p.Reason)).ToList(),
                    Math.Round(pieces.Sum(p => p.Score) + bonus, 2),
                    notes,
                    missing));
                return;
            }
            foreach (var candidate in perSlot[keys[index]])
            {
                chosen.Add(candidate);
                Walk(index + 1, chosen);
                chosen.RemoveAt(chosen.Count - 1);
            }
        }
        Walk(0, []);

        // Prefer variety: each further look must differ in at least two pieces from the ones already picked.
        var picked = new List<Look>();
        foreach (var look in combos.OrderByDescending(c => c.Score))
        {
            if (picked.All(p => p.Pieces.Select(x => x.GarmentId).Except(look.Pieces.Select(x => x.GarmentId)).Count() >= Math.Min(2, look.Pieces.Count - locked.Count)))
            {
                picked.Add(look);
            }
            if (picked.Count >= request.Count) break;
        }

        if (picked.Count == 0 && missing.Count > 0)
        {
            picked.Add(new Look("empty", [], 0, ["Your wardrobe doesn't have enough pieces for this yet."], missing));
        }
        return picked;
    }

    private static bool NeedsLayer(WeatherContext? w) => w is not null && w.TempHighC < 14;
    private static bool NeedsOuterwear(WeatherContext? w) => w is not null && (w.TempHighC < 12 || w.PrecipChance >= 0.5 || w.WindKph > 35);

    private static (double Score, string Reason) ScoreItem(
        Garment g, Occasions.Profile occasion, WeatherContext? weather, StyleProfile? profile,
        Dictionary<Guid, DateOnly> lastWorn, DateOnly today)
    {
        var score = 0.0;
        var reasons = new List<string>();

        if (g.Occasions.Contains(occasion.Key, StringComparer.OrdinalIgnoreCase))
        {
            score += 4;
            reasons.Add($"Tagged for {occasion.Label.ToLowerInvariant()}.");
        }

        var f = Occasions.Formality(g.Formality);
        if (f >= 0)
        {
            if (f >= occasion.MinFormality && f <= occasion.MaxFormality) score += 3;
            else score -= 2.5 * Math.Min(Math.Abs(f - occasion.MinFormality), Math.Abs(f - occasion.MaxFormality));
        }

        if (weather is not null)
        {
            var (fit, why) = WeatherFit(g, weather);
            score += fit;
            if (why is not null) reasons.Insert(0, why);
        }

        if (profile is not null)
        {
            if (profile.LikedColors.Any(c => g.Color?.Contains(c, StringComparison.OrdinalIgnoreCase) == true)) { score += 1.5; reasons.Add("A colour you like."); }
            if (profile.AvoidedColors.Any(c => g.Color?.Contains(c, StringComparison.OrdinalIgnoreCase) == true)) score -= 6;
            if (profile.Palette.Any(c => g.Color?.Contains(c, StringComparison.OrdinalIgnoreCase) == true)) score += 1;
        }

        if (lastWorn.TryGetValue(g.Id, out var date))
        {
            var days = today.DayNumber - date.DayNumber;
            if (days < 3) { score -= 3; }
            else if (days > 30) { score += 1; reasons.Add("You haven't worn this in a while."); }
        }
        else
        {
            score += 0.5;
        }

        if (reasons.Count == 0) reasons.Add(occasion.Key is "casual" or "errands" ? "Easy and comfortable." : $"Right level of dress for {occasion.Label.ToLowerInvariant()}.");
        return (score, reasons[0]);
    }

    private static (double Score, string? Reason) WeatherFit(Garment g, WeatherContext w)
    {
        var text = $"{g.Category} {g.Name} {g.Fabric}".ToLowerInvariant();
        var slot = Slots.ForCategory(g.Category);
        var warm = text.ContainsAny("wool", "cashmere", "sweater", "coat", "parka", "flannel", "fleece", "down", "boots", "tweed", "corduroy");
        var light = text.ContainsAny("linen", "shorts", "sandals", "t-shirt", "seersucker", "tank");
        var waterproof = text.ContainsAny("waterproof", "water-resistant", "gore-tex", "rain", "leather boots", "trench", "mac", "rubber");
        var delicate = text.ContainsAny("suede", "canvas", "silk", "velvet");
        double score = 0;
        string? reason = null;

        if (w.TempHighC < 8)
        {
            if (warm) { score += 3; reason = $"Warm for a {Math.Round(w.TempHighC)}° high."; }
            if (light) score -= 6;
        }
        else if (w.TempHighC > 24)
        {
            if (light) { score += 3; reason = $"Breathable for a {Math.Round(w.TempHighC)}° day."; }
            if (warm && slot != "shoes") score -= 5;
        }

        if (w.PrecipChance >= 0.5)
        {
            if (waterproof) { score += 3; reason = slot == "shoes" ? "Water-resistant for a wet walk." : "Keeps the rain off."; }
            if (delicate && slot is "shoes" or "outerwear") score -= 4;
        }

        if (slot == "layer" && w.TempHighC - w.TempLowC > 8)
        {
            score += 1;
            reason ??= "A removable layer for a warmer afternoon.";
        }
        return (score, reason);
    }

    private static (double Bonus, List<string> Notes) ScoreCombination(List<Garment> items, HashSet<string> pairsWorn, StyleProfile? profile)
    {
        var notes = new List<string>();
        double bonus = 0;

        var statement = items.Where(i => !Palette.IsNeutral(i.Color)).ToList();
        if (statement.Count > 1) bonus -= 2 * (statement.Count - 1);
        else if (statement.Count == 1) notes.Add($"The {statement[0].Color} {statement[0].Category} is the one point of colour.");
        else notes.Add("A calm, neutral palette.");

        var patterns = items.Count(i => Palette.IsPatterned(i.Pattern));
        if (patterns > 1) { bonus -= 1.5 * (patterns - 1); notes.Add("Two patterns. Keep their scales different."); }

        var formalities = items.Select(i => Occasions.Formality(i.Formality)).Where(f => f >= 0).ToList();
        if (formalities.Count > 1 && formalities.Max() - formalities.Min() >= 3) bonus -= 3;

        var unworn = PairKeys(items.Select(i => i.Id)).Count(p => !pairsWorn.Contains(p));
        if (pairsWorn.Count > 0 && unworn > 0) { bonus += 0.4 * unworn; notes.Add("Includes pairings you haven't logged together yet."); }

        return (bonus, notes);
    }

    public static IEnumerable<string> PairKeys(IEnumerable<Guid> ids)
    {
        var list = ids.Distinct().Order().ToList();
        for (var i = 0; i < list.Count; i++)
            for (var j = i + 1; j < list.Count; j++)
                yield return $"{list[i]}:{list[j]}";
    }
}
