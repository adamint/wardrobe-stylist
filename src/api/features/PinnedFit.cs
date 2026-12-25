namespace Cloakroom.Api;

// What a pinned piece asks of the rest of the look. A race cap or running shoes set a sporty register: the look
// around them is casual, never a dress shirt with the cap stuck on. Dress shoes, tailoring or a tie set a dressy one,
// so nothing athletic goes with them. Most pieces set neither and go wherever the occasion says.
public static class PinnedFit
{
    public enum Register { Any, Sporty, Dressy }

    public static Register Of(Garment g)
    {
        if (Accessories.IsAccessory(g))
        {
            if (Accessories.IsSporty(g)) return Register.Sporty;
            return Accessories.Kind(g).Kind is "neckwear" or "cufflinks" or "pocket square" ? Register.Dressy : Register.Any;
        }
        if (!Pairing.IsClothing(g)) return Register.Any;
        var c = Pairing.Of(g);
        if (c.Family == StyleFamily.Athletic || c.Has("sportswear") || Occasions.Formality(g.Formality) == 0) return Register.Sporty;
        return c.Formality >= 3 ? Register.Dressy : Register.Any;
    }

    // Whether a companion fights the pinned pieces: anything office-smart next to sporty kit, or gym and trail
    // pieces next to tailoring.
    public static bool Clashes(Character companion, IReadOnlyCollection<Register> pinned) =>
        (pinned.Contains(Register.Sporty) && companion.Formality >= 2)
        || (pinned.Contains(Register.Dressy) && (companion.Family == StyleFamily.Athletic || companion.Has("sportswear") || companion.Formality <= 0.5));

    // Whether the piece belongs at the occasion. Tags the person set win; otherwise sporty pieces are for the most
    // casual days and dressy ones for days that dress up. A cap doesn't cover the ears, so it skips a winter day.
    public static bool Suits(Garment g, Occasions.Profile occasion)
    {
        if (occasion.IsActivity || g.Occasions.Contains(occasion.Key, StringComparer.OrdinalIgnoreCase)) return true;
        return Of(g) switch
        {
            Register.Sporty => occasion.MinFormality == 0 && (!Accessories.IsAccessory(g) || Accessories.Suits(g, occasion, occasion.Key == "winter-day")),
            Register.Dressy => occasion.MaxFormality >= 3,
            _ => true,
        };
    }

    // The everyday occasions the piece suits, in the usual order.
    public static List<Occasions.Profile> SuitedOccasions(Garment g) => Occasions.All.Where(o => !o.IsActivity && Suits(g, o)).ToList();

    // The occasion to build for: the one asked for when the pinned pieces suit it, otherwise the closest one in
    // formality that suits them all, with a note saying why. Activities and pins that pull both ways stay as asked.
    public static (Occasions.Profile Occasion, string? Notice) Resolve(IReadOnlyList<Garment> pinned, Occasions.Profile asked)
    {
        if (asked.IsActivity) return (asked, null);
        var misfit = pinned.FirstOrDefault(g => !Suits(g, asked));
        if (misfit is null) return (asked, null);
        var closest = Closest(asked, o => pinned.All(g => Suits(g, o)));
        if (closest is null) return (asked, null);
        var why = Of(misfit) == Register.Dressy ? "dressy" : "sporty";
        return (closest, $"The {Categories.Normalize(misfit.Category)} is too {why} for {Phrase(asked)}, so these looks are built for {Phrase(closest)} instead.");
    }

    // The occasion closest in formality to the one asked for, among those that pass the test.
    public static Occasions.Profile? Closest(Occasions.Profile asked, Func<Occasions.Profile, bool> fits)
    {
        double Mid(Occasions.Profile o) => (o.MinFormality + o.MaxFormality) / 2.0;
        return Occasions.All.Where(o => !o.IsActivity && fits(o)).OrderBy(o => Math.Abs(Mid(o) - Mid(asked))).FirstOrDefault();
    }

    // A pinned cap or sun hat on a cold day, or a piece tagged for another season. The looks still get built, since
    // the page is about the piece, but the person hears that today isn't its day.
    public static string? WeatherNote(Garment g, WeatherContext? weather, string? season)
    {
        if (weather is not null && Accessories.IsAccessory(g) && Accessories.Kind(g).Kind == "hat"
            && Accessories.Suits(g, Occasions.Get("casual"), cold: false) && !Accessories.Suits(g, Occasions.Get("casual"), cold: true)
            && weather.TempHighC < 8)
        {
            var precip = weather.PrecipChance >= 0.5 ? $" with {weather.PrecipWord} likely" : "";
            return $"It's {WeatherContext.Fahrenheit(weather.TempHighC)}°F today{precip}, and a {Categories.Normalize(g.Category)} won't keep your ears warm. These looks are for a milder day, or wear a beanie today.";
        }
        var wanted = SeasonFit.Wanted(weather, season);
        if (wanted is null || SeasonFit.InSeason(g, wanted)) return null;
        var tags = string.Join(" and ", g.Seasons.Select(s => s.Trim().ToLowerInvariant()).Distinct());
        return $"The {Categories.Normalize(g.Category)} is tagged for {tags}, so these looks suit that time of year more than today.";
    }

    // Why the rest of the look goes with a pinned piece that sets a register, naming the pieces in this look so the
    // note changes from one look to the next.
    public static string? Note(Garment pinned, IReadOnlyList<Garment> look)
    {
        var register = Of(pinned);
        if (register == Register.Any) return null;
        var named = look.Where(g => g.Id != pinned.Id && Pairing.IsClothing(g))
            .OrderBy(g => Slots.ForCategory(g.Category) switch { "top" or "dress" or "suit" => 0, "bottom" => 1, "shoes" => 2, _ => 3 })
            .Take(3).Select(Describe).ToList();
        if (named.Count == 0) return null;
        var list = named.Count == 1 ? named[0] : $"{string.Join(", ", named[..^1])} and {named[^1]}";
        var pin = Categories.Normalize(pinned.Category);
        return register == Register.Sporty
            ? $"The {list} stay as relaxed as the {pin}, so it looks like part of the outfit rather than an add-on."
            : $"The {list} are dressed up enough to stand next to the {pin}.";
    }

    private static string Describe(Garment g)
    {
        var color = (g.Color ?? "").Trim().ToLowerInvariant();
        var what = Categories.Normalize(g.Category);
        return color.Length > 0 && !what.Contains(color) ? $"{color} {what}" : what;
    }

    public static string Phrase(Occasions.Profile o) => o.Key switch
    {
        "casual" => "a casual day",
        "errands" => "running errands",
        "work-from-home" => "working from home",
        "date" => "a date",
        "dinner-party" => "a dinner party",
        "social" => "a social event",
        "winter-day" => "a winter day",
        "formal" => "a formal event",
        "wedding" => "a wedding",
        "outdoor" => "a day outdoors",
        "travel" => "a travel day",
        _ => o.Label.ToLowerInvariant(),
    };
}
