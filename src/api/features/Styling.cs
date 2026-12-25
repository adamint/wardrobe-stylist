namespace Cloakroom.Api;

// Season is the calendar season where the weather is, so the southern hemisphere gets summer in December.
public sealed record WeatherContext(
    double TempHighC, double TempLowC, double PrecipChance, double WindKph, string Summary, bool IsForecast, string Assumption, string? Season = null)
{
    // "rain", "snow" or "rain or snow", so a snowy day never reads as a chance of rain.
    public string PrecipWord => WeatherService.PrecipWord(Summary, TempHighC, TempLowC);

    // Whole degrees the way the web app rounds them (Math.round, halves up), so a reason never names a different
    // temperature from the forecast beside it. Math.Round would send 2.5 to 2 while the page shows 3.
    public static int Degrees(double celsius) => (int)Math.Floor(celsius + 0.5);

    // Temperatures are kept in Celsius and shown in Fahrenheit, rounded the same way. Mirrors fahrenheit in js/weather.js.
    public static int Fahrenheit(double celsius) => Degrees(celsius * 9 / 5 + 32);
}

// Season stands in when there's no weather, so looks built without a forecast still suit the time of year.
public sealed record StyleRequest(
    string Occasion,
    WeatherContext? Weather,
    IReadOnlyList<Guid> Locked,
    int Seed = 0,
    int Count = 3,
    IReadOnlyCollection<Guid>? Exclude = null,
    string? Season = null,
    StyleHistory? Plan = null,
    bool FitToPins = true);

// What a run of looks has used so far, like the earlier days of a trip. Pieces from the day before are nudged out
// and tops are rotated, while bottoms, shoes, coats and accessories already packed are reused, so each day looks
// different without packing more. Pairs are the pieces already worn together, so the same top doesn't keep
// meeting the same pants.
public sealed record StyleHistory(IReadOnlyDictionary<Guid, int> Uses, IReadOnlySet<Guid> Yesterday, IReadOnlySet<string>? Pairs = null);

// Garment season tags against the day. A piece tagged only for summer sits out a cold December day; untagged and
// all-season pieces always fit.
public static class SeasonFit
{
    private static readonly string[] AllSeasons = ["spring", "summer", "fall", "winter"];

    // The calendar season where the day is, when the temperature agrees with it, so a 13° February day is still winter.
    // Spring and fall clothes swap freely. When the temperature disagrees (a hot winter day), it decides alone.
    public static IReadOnlySet<string>? Wanted(WeatherContext? weather, string? calendar)
    {
        var season = Normalize(weather?.Season ?? calendar);
        if (weather is null) return season is null ? null : Around(season);
        var high = weather.TempHighC;
        var fits = high switch
        {
            < 5 => new HashSet<string> { "winter" },
            < 16 => ["winter", "spring", "fall"],
            < 22 => ["spring", "fall"],
            < 27 => ["spring", "summer", "fall"],
            _ => new HashSet<string> { "summer" },
        };
        if (weather.TempLowC <= 2) fits.Add("winter");
        var wanted = season is not null && fits.Contains(season) ? Around(season) : fits;
        // A mild afternoon after a near-freezing morning still needs the winter coat on the way out and back.
        if (weather.TempLowC <= 5) wanted.Add("winter");
        return wanted;
    }

    private static HashSet<string> Around(string season) =>
        season is "spring" or "fall" ? ["spring", "fall"] : [season];

    public static bool InSeason(Garment g, IReadOnlySet<string>? wanted)
    {
        if (wanted is null) return true;
        var tags = g.Seasons.Select(Normalize).ToList();
        if (tags.Count == 0 || tags.Any(t => t is null)) return true;
        return tags.Any(t => wanted.Contains(t!));
    }

    // Null means "any season": all-season, year-round, or a word that isn't a season.
    private static string? Normalize(string? tag)
    {
        var t = tag?.Trim().ToLowerInvariant();
        if (t == "autumn") t = "fall";
        return t is not null && AllSeasons.Contains(t) ? t : null;
    }

    // Keeps only in-season pieces when there are any, so an out-of-season piece is a last resort.
    public static List<Garment> Prefer(IEnumerable<Garment> pool, IReadOnlySet<string>? wanted)
    {
        var all = pool.ToList();
        var fitting = all.Where(g => InSeason(g, wanted)).ToList();
        return fitting.Count > 0 ? fitting : all;
    }
}

public sealed record LookPiece(Guid GarmentId, string Slot, string Name, string Reason, string? Category = null);
// Caution is a warning that belongs with the look whoever ranks it, like shorts on a winter day. It's also the first note.
// Reserved looks are kept in the top picks whatever their score, like the suit offered next to separates for work.
public sealed record Look(string Key, List<LookPiece> Pieces, double Score, List<string> Notes, List<string> MissingSlots, List<string>? MissingItems = null, string? Caution = null, bool Reserved = false);

// One piece of specialty kit an activity needs. "When" limits it to "rain", "cold" or "rain or cold" weather.
// Categories: garment categories that count on their own, like "gloves" for the gloves item.
// AthleticOk: when nothing made for this sport is owned, athletic pieces from other sports can fill it.
public sealed record KitItem(
    string Slot, string Label, string[] Keywords, bool AthleticOk = false, bool Optional = false, string? When = null, string[]? Categories = null);

public static class Occasions
{
    public sealed record Profile(string Key, string Label, int MinFormality, int MaxFormality, bool WantsOuterwear, bool WantsAccessory, KitItem[]? Kit = null)
    {
        public bool IsActivity => Kit is not null;
    }

    private static readonly string[] Wicking = ["technical", "performance", "wicking", "quick-dry", "quick dry", "merino", "synthetic", "polyester", "athletic"];

    public static readonly Profile[] All =
    [
        new("casual", "Casual", 0, 2, false, false),
        new("errands", "Running errands", 0, 1, false, false),
        new("work-from-home", "Work from home", 0, 2, false, false),
        new("work", "Work", 2, 3, false, true),
        new("business", "Business", 3, 4, true, true),
        new("date", "Date", 1, 3, false, true),
        new("dinner-party", "Dinner party", 2, 3, false, true),
        // A party, trivia night, show or drinks: smart casual, put together without being formal.
        new("social", "Social event", 1, 3, false, true),
        new("winter-day", "Winter day", 0, 2, true, true),
        new("formal", "Formal", 4, 4, true, true),
        new("wedding", "Wedding", 3, 4, true, true),
        new("outdoor", "Outdoors", 0, 1, true, false),
        new("travel", "Travel day", 0, 2, true, false),

        // Activities that need specialty clothes. Each kit item must match a piece made for it.
        new("hiking", "Hiking", 0, 1, false, false,
        [
            new("shoes", "Hiking boots or trail shoes", ["hiking", "trail", "hiker", "approach shoe"]),
            new("top", "Moisture-wicking top", ["hiking", .. Wicking], AthleticOk: true),
            new("bottom", "Hiking pants or shorts", ["hiking", "trail", "convertible", "cargo", "technical", "softshell"], AthleticOk: true),
            new("layer", "Fleece or mid layer", ["fleece", "merino", "mid layer", "midlayer", "down"], When: "cold"),
            new("outerwear", "Rain shell", ["rain", "waterproof", "shell", "gore-tex", "hardshell"], AthleticOk: true, When: "rain"),
        ]),
        new("running", "Running", 0, 0, false, false,
        [
            new("shoes", "Running shoes", ["running", "runner", "trail running"]),
            new("top", "Running top", ["running", .. Wicking, "tank"], AthleticOk: true, Categories: ["running shirt"]),
            new("bottom", "Running shorts or tights", ["running", "tights", "leggings", "athletic shorts"], AthleticOk: true,
                Categories: ["running shorts", "running tights"]),
            new("outerwear", "Running jacket", ["running", "windbreaker", "wind", "shell"], AthleticOk: true, When: "rain or cold", Categories: ["running jacket"]),
            new("accessory", "Running gloves", ["glove", "mitten"], Optional: true, When: "cold", Categories: ["gloves"]),
            new("accessory", "Running hat", ["beanie", "headband", "ear warmer", "running cap", "running hat"], Optional: true, When: "cold", Categories: ["beanie"]),
        ]),
        new("gym", "Gym", 0, 0, false, false,
        [
            new("shoes", "Training shoes", ["training", "gym", "running", "cross"]),
            new("top", "Gym top", ["gym", "training", .. Wicking, "tank"], AthleticOk: true),
            new("bottom", "Gym shorts or sweatpants", ["gym", "training", "athletic", "joggers", "sweatpants", "leggings", "tights"], AthleticOk: true),
        ]),
        new("swim", "Swimming or beach", 0, 1, false, false,
        [
            new("swim", "Swimwear", ["swim", "trunks", "bikini", "swimsuit", "boardshorts", "board shorts"]),
            new("shoes", "Sandals or slides", ["sandal", "slide", "flip-flop", "flip flop"]),
            new("top", "Cover-up or light tee", ["linen", "t-shirt", "cover-up", "tank"], Optional: true),
        ]),
        new("ski", "Skiing or snow", 0, 1, false, false,
        [
            new("outerwear", "Ski jacket", ["ski", "snow", "snowboard", "insulated", "gore-tex"]),
            new("bottom", "Ski or snow pants", ["ski", "snow", "snowboard", "bib"]),
            new("layer", "Base or mid layer", ["thermal", "base layer", "baselayer", "merino", "fleece"]),
            new("accessory", "Gloves", ["glove", "mitten"], Categories: ["gloves"]),
            new("accessory", "Warm hat", ["beanie", "toque", "wool hat", "knit hat"], Categories: ["beanie", "hat", "cap"]),
        ]),
        new("cycling", "Cycling", 0, 0, false, false,
        [
            new("top", "Cycling jersey or wicking top", ["cycling", "cycling jersey", "bike", .. Wicking], AthleticOk: true,
                Categories: ["bike jersey"]),
            new("bottom", "Cycling shorts", ["cycling", "bike shorts", "bike", "bib", "padded", "chamois"], AthleticOk: true, Categories: ["bike shorts"]),
            new("shoes", "Cycling or training shoes", ["cycling", "training", "running"]),
            new("outerwear", "Wind or rain jacket", ["cycling", "wind", "rain", "shell"], AthleticOk: true, When: "rain or cold"),
            new("accessory", "Cycling gloves", ["cycling", "bike", "glove"], Optional: true, When: "cold", Categories: ["gloves"]),
        ]),
        new("yoga", "Yoga", 0, 0, false, false,
        [
            new("top", "Fitted athletic top", ["yoga", .. Wicking, "tank"], AthleticOk: true),
            new("bottom", "Leggings or sweatpants", ["yoga", "leggings", "tights", "joggers", "sweatpants"], AthleticOk: true),
        ]),
        new("tennis", "Tennis", 0, 0, false, false,
        [
            new("shoes", "Court shoes", ["tennis", "court"]),
            new("top", "Athletic top", ["tennis", .. Wicking, "polo"], AthleticOk: true),
            new("bottom", "Athletic shorts or skirt", ["tennis", "athletic", "shorts", "skort"], AthleticOk: true),
        ]),
        new("climbing", "Climbing", 0, 0, false, false,
        [
            new("shoes", "Climbing shoes", ["climbing", "bouldering", "climber"]),
            new("top", "Stretchy athletic top", ["climbing", "bouldering", .. Wicking, "tank", "stretch"], AthleticOk: true),
            new("bottom", "Climbing pants or shorts", ["climbing", "bouldering", "gusset"], AthleticOk: true),
            new("bag", "Chalk bag", ["chalk"], Optional: true),
        ]),
        new("dance", "Dance", 0, 1, false, false,
        [
            new("shoes", "Dance shoes", ["dance", "dancing", "ballet", "ballroom", "salsa", "tango", "jazz shoe", "latin"]),
            new("top", "Light top you can move in", ["dance", .. Wicking, "tank", "t-shirt", "tee"], AthleticOk: true),
            new("bottom", "Pants or shorts you can move in", ["dance", "joggers", "sweatpants", "leggings", "tights", "athletic shorts"], AthleticOk: true),
        ]),
    ];

    public static IEnumerable<Profile> Activities => All.Where(o => o.IsActivity);

    // Maps how people describe an activity to its occasion key.
    public static string? ActivityKey(string activity)
    {
        var a = activity.Trim().ToLowerInvariant();
        // Most specific first: "trail running" is running and "mountain bike trail" is cycling, so the broad
        // "trail" match for hiking comes after them.
        return a switch
        {
            _ when a.ContainsAny("running", "trail run", "jog", "5k", "10k", "marathon") || a == "run" || a.StartsWith("run ") => "running",
            _ when a.ContainsAny("cycl", "bike", "biking") => "cycling",
            _ when a.ContainsAny("hik", "trek", "trail") => "hiking",
            _ when a.ContainsAny("gym", "workout", "work out", "weights", "lifting", "crossfit") => "gym",
            _ when a.ContainsAny("swim", "beach", "pool", "snorkel") => "swim",
            _ when a.ContainsAny("ski", "snowboard", "snow") => "ski",
            _ when a.ContainsAny("yoga", "pilates") => "yoga",
            _ when a.ContainsAny("tennis", "pickleball", "squash", "padel") => "tennis",
            _ when a.ContainsAny("climb", "boulder") => "climbing",
            _ when a.ContainsAny("danc", "salsa", "ballet", "ballroom", "tango", "bachata", "zumba", "hip hop", "hip-hop") => "dance",
            _ => null,
        };
    }

    public static bool KitMatches(Garment g, KitItem item, Profile activity)
    {
        if (item.Slot != Slots.ForCategory(g.Category)) return false;
        if (!SameAccessoryKind(g, item)) return false;
        if (g.Occasions.Contains(activity.Key, StringComparer.OrdinalIgnoreCase)) return true;
        if (IsWrongFor(g, activity)) return false;
        // Shoes say what they're for even untagged: "Pegasus" is a running shoe, and dance sneakers are for dancing only.
        if (Specialty.Of(g) is { } use)
        {
            if (use.For.Contains(activity.Key)) return true;
            if (use.Strict) return false;
        }
        if (IsMadeFor(g, item, activity)) return true;
        // Athletic clothes cross over: a running shirt does for the gym, athletic shorts for tennis.
        return item.AthleticOk && IsAthletic(g);
    }

    // Gloves fill the gloves item and hats the hat item, even when both are tagged for the sport. A generic
    // accessory with no known kind can still fill either.
    private static bool SameAccessoryKind(Garment g, KitItem item)
    {
        if (item.Slot != "accessory" || item.Categories is not { Length: > 0 }) return true;
        var kind = Accessories.Kind(g).Kind;
        return kind == Accessories.Other.Kind || kind == Accessories.Kind(item.Categories[0]).Kind;
    }

    private static readonly string[] AthleticCategories =
    [
        "running shirt", "athletic top", "bike jersey", "jersey", "running shorts", "running tights", "athletic shorts", "bike shorts",
        "leggings", "tights", "joggers", "sweatpants", "running jacket",
    ];

    private static readonly string[] AthleticWords =
    [
        "running", "athletic", "wicking", "performance", "technical", "quick-dry", "quick dry", "dri-fit", "gym", "training",
        "cycling", "yoga", "tennis", "climbing", "hiking", "windbreaker", "shell", "leggings", "tights",
    ];

    // Made for some sport, even if not this one.
    public static bool IsAthletic(Garment g)
    {
        if (Formality(g.Formality) == 0) return true;
        if (g.Occasions.Any(o => Activities.Any(a => string.Equals(a.Key, o, StringComparison.OrdinalIgnoreCase)))) return true;
        var category = (g.Category ?? "").Trim().ToLowerInvariant();
        if (AthleticCategories.Contains(category)) return true;
        return $"{category} {g.Name} {g.Fabric} {g.Notes}".ToLowerInvariant().ContainsAny(AthleticWords);
    }

    // Gear that's plainly for something else: cleats anywhere, ski or swim gear outside those, a padded chamois off the bike.
    public static bool IsWrongFor(Garment g, Profile activity)
    {
        var text = $"{g.Category} {g.Name} {g.Fabric} {g.Notes}".ToLowerInvariant();
        bool Has(string pattern) => System.Text.RegularExpressions.Regex.IsMatch(text, pattern);
        if (Has(@"\b(cleats?|football boots?|spikes|studded)\b")) return true;
        if (activity.Key != "ski" && Has(@"\b(ski|skis|skiing|snowboard\w*|snow pants)\b")) return true;
        if (activity.Key != "swim" && Has(@"\b(swim\w*|bikini|trunks|board ?shorts|rash guard)\b")) return true;
        if (activity.Key != "cycling" && Slots.ForCategory(g.Category) == "bottom" && Has(@"\b(chamois|bib shorts)\b")) return true;
        if (activity.Key is not ("cycling" or "ski") && Slots.ForCategory(g.Category) == "bottom" && Has(@"\b(padded|bibs)\b")) return true;
        if (activity.Key == "ski" && Has(@"\b(straw|sun ?hats?|panamas?|visors?)\b")) return true;
        return false;
    }

    // Keywords match whole words, with common endings: "ski" finds "skis" and "skiing" but not "skirt", and "rain" isn't in "terrain".
    private static bool HasKeyword(string text, string keyword) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, $@"\b{System.Text.RegularExpressions.Regex.Escape(keyword)}(s|es|ing|er|ers|proof|wear)?\b");

    // True when the piece is clearly kit for this item, not just something athletic that will do.
    public static bool IsMadeFor(Garment g, KitItem item, Profile activity) =>
        g.Occasions.Contains(activity.Key, StringComparer.OrdinalIgnoreCase) || Specialty.IsFor(g, activity.Key) || IsBuiltFor(g, item);

    // What the piece is, not just how it's tagged: a ski jacket is built for the ski jacket item, a parka tagged
    // for skiing only stands in for one.
    public static bool IsBuiltFor(Garment g, KitItem item)
    {
        var category = (g.Category ?? "").Trim().ToLowerInvariant();
        if (item.Categories?.Contains(category) == true) return true;
        var text = $"{category} {g.Name} {g.Fabric} {g.StyleCode} {g.Notes}".ToLowerInvariant();
        return item.Keywords.Any(k => HasKeyword(text, k));
    }

    // The item's first keyword names the sport itself, so a "ski jacket" beats an insulated parka for the ski jacket.
    public static bool IsNamedFor(Garment g, KitItem item) =>
        item.Keywords.Length > 0 && HasKeyword($"{g.Category} {g.Name}".ToLowerInvariant(), item.Keywords[0]);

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

// Accessory kinds and how many of each one look can hold: one watch, belt, tie, hat or pair of sunglasses, but up to
// three necklaces, bracelets or rings, and six accessories in all. Mirrors accessoryKind in js/slots.js.
public static class Accessories
{
    public const int MaxPerLook = 6;

    public sealed record KindInfo(string Kind, int Limit, string Label);

    private static readonly KindInfo Band = new("watch band", 1, "watch band");

    private static readonly (string Word, KindInfo Kind)[] Words =
    [
        ("bow tie", new("neckwear", 1, "tie")), ("pocket square", new("pocket square", 1, "pocket square")),
        ("sunglasses", new("eyewear", 1, "pair of sunglasses")), ("glasses", new("glasses", 1, "pair of glasses")),
        ("eyeglasses", new("glasses", 1, "pair of glasses")), ("tie", new("neckwear", 1, "tie")),
        ("belt", new("belt", 1, "belt")), ("watch", new("watch", 1, "watch")),
        // A spare band goes on the watch: it never counts as a second watch.
        ("watch band", Band), ("watchband", Band), ("watch strap", Band), ("watch bracelet", Band), ("nato strap", Band),
        ("sport band", Band), ("sport loop", Band), ("solo loop", Band), ("milanese loop", Band),
        ("hat", new("hat", 1, "hat")), ("cap", new("hat", 1, "hat")), ("beanie", new("hat", 1, "hat")),
        ("gloves", new("gloves", 1, "pair of gloves")), ("glove", new("gloves", 1, "pair of gloves")), ("mittens", new("gloves", 1, "pair of gloves")),
        ("scarf", new("scarf", 1, "scarf")), ("scarves", new("scarf", 1, "scarf")), ("socks", new("socks", 1, "pair of socks")),
        ("cufflinks", new("cufflinks", 1, "pair of cufflinks")), ("earrings", new("earrings", 1, "pair of earrings")),
        ("necklace", new("necklace", 3, "necklace")), ("bracelet", new("bracelet", 3, "bracelet")), ("ring", new("ring", 3, "ring")),
        ("jewelry", new("jewelry", 3, "piece of jewelry")),
    ];

    private static readonly System.Text.RegularExpressions.Regex Word = new(
        $@"\b(?:{string.Join("|", Words.Select(w => System.Text.RegularExpressions.Regex.Escape(w.Word)).OrderByDescending(w => w.Length))})s?\b",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static readonly KindInfo Other = new("other", MaxPerLook, "accessory");

    // The category decides; the name only helps when the category is the generic "accessory".
    // Free text takes its last accessory word, so "watch strap belt" reads as a belt.
    public static KindInfo Kind(string? category, string? name = null)
    {
        foreach (var text in new[] { category, name })
        {
            if (Categories.BandForWatch.IsMatch(text ?? "")) return Band;
            var last = Word.Matches((text ?? "").Trim().ToLowerInvariant()).LastOrDefault()?.Value;
            if (last is null) continue;
            var hit = Words.FirstOrDefault(w => w.Word == last).Kind ?? Words.FirstOrDefault(w => w.Word == last.TrimEnd('s')).Kind;
            if (hit is not null) return hit;
        }
        return Other;
    }

    public static KindInfo Kind(Garment g) => Kind(g.Category, g.Name);

    public static int LimitOf(string kind) => Words.Select(w => w.Kind).FirstOrDefault(k => k.Kind == kind)?.Limit ?? MaxPerLook;

    public static bool IsAccessory(Garment g) => Slots.ForCategory(g.Category) == "accessory";

    // Why these accessories can't all be worn at once, or null when they can.
    public static string? Problem(IEnumerable<Garment> pieces)
    {
        var accessories = pieces.Where(IsAccessory).ToList();
        if (accessories.Count > MaxPerLook) return $"A look can hold up to {MaxPerLook} accessories.";
        foreach (var group in accessories.GroupBy(g => Kind(g).Kind))
        {
            var kind = Kind(group.First());
            if (kind.Kind != Other.Kind && group.Count() > kind.Limit)
                return kind.Limit == 1 ? $"A look can hold one {kind.Label}." : $"A look can hold up to {kind.Limit} {Plural(kind.Label)}.";
        }
        if (accessories.FirstOrDefault(g => Kind(g).Kind == "watch band") is { } band
            && accessories.FirstOrDefault(g => Kind(g).Kind == "watch") is { } watch && !BandFits(band, watch))
            return $"The {Lower(band)} doesn't fit the {Lower(watch)}.";
        return null;
    }

    private static string Lower(Garment g) => (string.IsNullOrWhiteSpace(g.Name) ? g.Category : g.Name.Trim()).ToLowerInvariant();

    // Watches that only take their own bands: an Apple Watch band fits no other watch, and no other band fits it.
    private static readonly string[] OwnBands = ["apple", "fitbit", "whoop"];
    private static readonly System.Text.RegularExpressions.Regex Millimeters = new(@"(?<!\d)(\d{2})\s?mm\b", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Whether a spare band goes on this watch. Bands and watches that say their size in millimeters have to agree;
    // Apple Watch sizes come in two families, 38–41 mm and 44–49 mm, with 42 mm in either depending on the year.
    public static bool BandFits(Garment band, Garment watch)
    {
        string Text(Garment g) => $"{g.Brand} {g.Name} {g.Category} {g.Size} {g.Notes}".ToLowerInvariant();
        var b = Text(band);
        var w = Text(watch);
        if (OwnBands.Any(s => b.Contains(s) != w.Contains(s))) return false;
        static int? Mm(Garment g) => Millimeters.Match($"{g.Size} {g.Name} {g.Notes}") is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;
        if (Mm(band) is not { } bandMm || Mm(watch) is not { } watchMm) return true;
        if (!w.Contains("apple")) return bandMm == watchMm;
        static int Family(int mm) => mm == 42 ? 0 : mm <= 41 ? 1 : 2;
        return Family(bandMm) == 0 || Family(watchMm) == 0 || Family(bandMm) == Family(watchMm);
    }

    private static string Plural(string label) => label.StartsWith("piece of ") ? "pieces" + label[5..] : label + "s";

    private static System.Text.RegularExpressions.Regex Any(params string[] words) => new(
        $@"(?<![\w-])(?:{string.Join("|", words.Select(System.Text.RegularExpressions.Regex.Escape))})(?![\w-])",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex KnitHat = Any("beanie", "toque", "knit hat", "wool hat", "ski hat", "ear warmer", "watch cap", "bobble hat");
    private static readonly System.Text.RegularExpressions.Regex SunHat = Any("straw", "panama", "sun hat", "bucket hat", "boonie", "wide brim", "wide-brim");
    private static readonly System.Text.RegularExpressions.Regex Cap = Any("cap", "baseball", "trucker", "snapback", "dad hat", "five panel", "5-panel");
    private static readonly System.Text.RegularExpressions.Regex SportBand = Any(
        "rubber", "silicone", "fluoroelastomer", "fkm", "sport band", "sport loop", "solo loop", "sport");
    private static readonly System.Text.RegularExpressions.Regex SportWatch = Any(
        "sport", "sports", "garmin", "forerunner", "fenix", "instinct", "coros", "suunto", "polar", "fitbit", "whoop", "g-shock", "smartwatch", "fitness", "gps");

    // Kinds the open accessory slot may fill. Weather pieces, ties, cufflinks and glasses come only from their own
    // slots or a pin: nobody wants a scarf, a tie or someone else's prescription picked at random.
    private static readonly HashSet<string> OpenSlotKinds = ["watch", "belt", "hat", "necklace", "bracelet", "ring", "earrings", "jewelry", "other"];

    public static bool OpenSlotFits(Garment g) => OpenSlotKinds.Contains(Kind(g).Kind);

    // A ball cap or a sports watch, which only go with casual clothes.
    public static bool IsSporty(Garment g)
    {
        var text = $"{g.Category} {g.Name} {g.Notes}".ToLowerInvariant();
        return Kind(g).Kind switch
        {
            "hat" => Cap.IsMatch(text) && !KnitHat.IsMatch(text),
            "watch" => SportWatch.IsMatch(text),
            "watch band" => SportBand.IsMatch(text),
            _ => false,
        };
    }

    // Whether the engine should suggest this accessory for the occasion and weather. Pinned pieces skip this.
    public static bool Suits(Garment g, Occasions.Profile occasion, bool cold, bool tailored = false)
    {
        var kind = Kind(g).Kind;
        var text = $"{g.Category} {g.Name} {g.Notes}".ToLowerInvariant();
        var dressy = occasion.MinFormality >= 3;
        return kind switch
        {
            // Prescription glasses are personal; the engine never adds them.
            "glasses" or "socks" => false,
            // A suit takes a tie even at a dinner party or the office.
            "neckwear" or "pocket square" or "cufflinks" => dressy || tailored,
            "scarf" or "gloves" => cold,
            // Jewelry stays home for workouts, hikes and swims.
            "necklace" or "bracelet" or "ring" or "earrings" or "jewelry" => !occasion.IsActivity,
            "eyewear" => occasion.Key is not ("formal" or "wedding" or "dinner-party"),
            // A beanie is for the cold, a straw hat for the sun, and a ball cap only for the most casual days.
            "hat" when KnitHat.IsMatch(text) || g.Category.Equals("beanie", StringComparison.OrdinalIgnoreCase) => cold,
            "hat" when SunHat.IsMatch(text) => !cold && occasion.MinFormality == 0,
            // A cap doesn't cover the ears, so the cold calls for a knit hat instead.
            "hat" when Cap.IsMatch(text) => occasion.MinFormality == 0 && !cold,
            "hat" => !dressy,
            "watch" when SportWatch.IsMatch(text) => occasion.MinFormality == 0,
            "watch band" when SportBand.IsMatch(text) => occasion.MinFormality == 0 || occasion.IsActivity,
            _ => true,
        };
    }

    private static readonly string[] BrownLeather = ["brown", "tan", "cognac", "chocolate", "walnut", "chestnut", "saddle", "caramel", "whiskey", "oxblood", "burgundy", "espresso", "mahogany"];

    // "black", "brown" or null, for matching a belt to leather shoes.
    public static string? LeatherTone(string? color)
    {
        var c = (color ?? "").ToLowerInvariant();
        if (c.Contains("black")) return "black";
        return BrownLeather.Any(c.Contains) ? "brown" : null;
    }

    // Plain-English list like "brown belt, watch and navy tie".
    public static string Describe(IEnumerable<Garment> accessories)
    {
        var names = accessories.Select(g => string.IsNullOrWhiteSpace(g.Name) ? g.Category : g.Name.Trim().ToLowerInvariant()).ToList();
        return names.Count <= 1 ? names.FirstOrDefault() ?? "" : $"{string.Join(", ", names[..^1])} and {names[^1]}";
    }
}

public static class Palette
{
    private static readonly string[] Neutrals =
        ["white", "off-white", "ivory", "cream", "ecru", "bone", "oatmeal", "natural", "black", "charcoal", "gray", "grey", "silver", "gold", "steel", "gunmetal", "navy", "beige", "tan", "camel", "brown", "khaki", "stone", "indigo", "denim", "olive", "taupe", "chocolate", "light blue"];

    public static bool IsNeutral(string? color) =>
        color is null || Neutrals.Any(n => color.Contains(n, StringComparison.OrdinalIgnoreCase));

    // Heathered, marled and slub knits read as texture, not pattern, so they don't count toward mixing patterns.
    public static bool IsPatterned(string? pattern) =>
        !string.IsNullOrWhiteSpace(pattern) && pattern.Trim().ToLowerInvariant() is not ("solid" or "plain" or "heather" or "heathered" or "marl" or "marled" or "melange" or "slub" or "textured" or "color block" or "colorblock" or "color-block" or "none");

    // Loud, large-scale patterns. One is a statement; two fight. Stripes, gingham, pinstripes and small checks are
    // quiet enough to pair with one of these at a different scale.
    private static readonly System.Text.RegularExpressions.Regex Loud = new(
        @"\b(buffalo|tartan|plaid|paisley|floral|flowers?|camo|camouflage|windowpane|graphic|leopard|zebra|animal|tropical|hawaiian|ikat|tie-dye|tie dye)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    public static bool IsBold(string? pattern) => IsPatterned(pattern) && Loud.IsMatch(pattern!);

    // How far a look strays from the basic rules of color and pattern: a neutral base with one accent color at most,
    // one bold pattern at most and two patterns at most. Zero means it follows them.
    public static int Breaks(IEnumerable<Garment> items)
    {
        var list = items.ToList();
        var accents = list.Count(g => Pairing.IsClothing(g) && !IsNeutral(g.Color));
        var bold = list.Count(g => IsBold(g.Pattern));
        var patterned = list.Count(g => IsPatterned(g.Pattern));
        return Math.Max(0, accents - 1) + Math.Max(0, bold - 1) + Math.Max(0, patterned - 2);
    }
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

        if (occasion.Kit is not null) return SuggestKit(occasion, available, locked, request, profile, lastWorn, today, random, dismissed);

        // A race cap pinned for work gets a casual look built around it, not office clothes with the cap added on.
        string? pinNotice = null;
        if (request.FitToPins) (occasion, pinNotice) = PinnedFit.Resolve(locked, occasion);
        var registers = locked.Select(PinnedFit.Of).Where(r => r != PinnedFit.Register.Any).ToHashSet();

        var seasons = SeasonFit.Wanted(request.Weather, request.Season);
        var characters = new Dictionary<Guid, Character>();
        Character CharacterOf(Garment g) => characters.TryGetValue(g.Id, out var c) ? c : characters[g.Id] = Pairing.Of(g);
        // Without a forecast the season stands in: winter is cold and summer is hot.
        var season = (request.Weather?.Season ?? request.Season)?.Trim().ToLowerInvariant();
        var cold = request.Weather is { } wc ? wc.TempHighC < 8 : season == "winter";
        var hot = request.Weather is { } wh ? wh.TempHighC > 24 : season == "summer";
        var shortsPinned = locked.Any(g => CharacterOf(g).Has("shorts"));
        bool LockedIn(params string[] slots) => locked.Any(g => slots.Contains(Slots.ForCategory(g.Category)));
        bool Owned(string slot) => available.Any(g => Slots.ForCategory(g.Category) == slot && SeasonFit.InSeason(g, seasons));
        var dressy = occasion.Key is "business" or "formal" or "wedding";
        var canSuit = Owned("suit") && !LockedIn("bottom", "dress") && !locked.Any(IsTailoredJacket);
        var shortsWeather = ShortsWeather(request.Weather, season);
        // A suit kept as a jacket and trousers is still a suit. When a dressy occasion would wear one and there's no
        // one-piece suit, the pair goes together and other blazers and trousers wait.
        var splitSuit = dressy && !canSuit && !LockedIn("bottom", "dress") && !locked.Any(IsTailoredJacket) ? MatchedSuit(available, CharacterOf) : null;
        // A locked suit forces the suit shape. Otherwise dressy occasions wear one when it's owned and nothing locked rules it out.
        var wantSuit = LockedIn("suit") || (dressy && canSuit);

        // A pinned layer or coat always gets its slot, whatever the weather says.
        // Pinned shorts skip the layer on a cool day but get a warm one in the cold, like a hoodie in December.
        var wantLayer = shortsPinned ? cold || request.Weather is { } wp && FeelsLike(wp) < 15 : NeedsLayer(request.Weather);
        // On a cool day a knit is offered but not forced: it goes in when it suits the shirt under it.
        var knitWeather = !shortsPinned && (request.Weather is { } wk ? wk.TempLowC < 10 && wk.TempHighC < 21 : season is "winter" or "autumn" or "fall");
        static string SlotOf(Garment g) => Slots.ForCategory(g.Category);

        // How a piece stands for this occasion and day. Fine pieces are the only ones tried when any fill the slot;
        // last-resort pieces stand in only when nothing fine does, and pieces that fight a pinned one only after them;
        // reserved ones never go in unless pinned.
        const int Fine = 0, LastResort = 1, Clash = 2, Reserved = 3;
        int Standing(Garment g, string shape)
        {
            var level = OccasionStanding(g, shape);
            return level < Clash && registers.Count > 0 && Pairing.IsClothing(g) && !locked.Contains(g) && PinnedFit.Clashes(CharacterOf(g), registers) ? Clash : level;
        }
        int OccasionStanding(Garment g, string shape)
        {
            if (!Pairing.IsClothing(g) || locked.Contains(g)) return Fine;
            var c = CharacterOf(g);
            var slot = SlotOf(g);
            // Dance sneakers are for dancing and cleats for the pitch. Running shoes and hiking boots can do in a pinch.
            if (Specialty.Of(g) is { } use && !use.For.Contains(occasion.Key) && !use.AlsoFine.Contains(occasion.Key))
                return use.Strict ? Reserved : LastResort;
            if ((c.Has("shorts") || c.Has("bare-legs") || c.Kind == "sandals") && !shortsWeather) return LastResort;
            if (OutOfSeasonCloth(g, request.Weather)) return LastResort;
            // Suede spots and white shoes show every splash: on a wet day they stay home when other shoes will do.
            if (slot == "shoes" && request.Weather is { PrecipChance: >= 0.5 }
                && $"{g.Category} {g.Name} {g.Fabric}".ToLowerInvariant() is var shoeText && !Waterproof.IsMatch(shoeText)
                && (Delicate.IsMatch(shoeText) || LightShoe.IsMatch(g.Color ?? ""))) return LastResort;
            if (dressy && DressyMisfit(c)) return LastResort;
            // A suit takes dress shoes. Chelsea boots, loafers and sneakers only stand in when there are none.
            if ((shape == "suit" || splitSuit is not null) && slot == "shoes" && !c.Has("dress-shoes")) return LastResort;
            if (splitSuit is var (jacket, trousers) && ((slot == "bottom" && g != trousers) || (IsTailoredJacket(g) && g != jacket))) return LastResort;
            // Gym clothes don't go on a date or to the office when anything else will do.
            if (occasion.MinFormality >= 1 && (c.Family == StyleFamily.Athletic || c.Has("sportswear"))) return LastResort;
            // The office and anything dressier skip the weekend basics: tees, denim skirts, sundresses, sneakers and sandals.
            if (occasion.MinFormality >= 2 && c.Formality <= 1) return LastResort;
            // A day that tops out at smart casual doesn't wear the office: no dress shirts, suit trousers, pencil skirts,
            // evening dresses or cap-toe oxfords when anything relaxed will do. Derbies and loafers still can.
            if (occasion.MaxFormality <= 2 && c.Formality >= (slot == "shoes" ? 3.5 : 3)) return LastResort;
            return Fine;
        }

        // A dress is worn when one is pinned, every other time for most occasions, and always for a wedding or a
        // formal event when one is dressy enough and there's no suit to wear instead.
        bool DressFits(Garment g) => SlotOf(g) == "dress" && SeasonFit.InSeason(g, seasons) && Standing(g, "dress") == Fine;
        var dressReady = available.Any(DressFits);
        var wantDress = !LockedIn("suit") && (LockedIn("dress")
            || (!LockedIn("top", "bottom") && dressReady
                && (request.Seed % 2 == 1 || (dressy && !canSuit && splitSuit is null && available.Any(g => DressFits(g) && CharacterOf(g).Formality >= occasion.MinFormality - 0.5)))));
        if (wantDress) wantSuit = false;
        // Work and dinner parties can go either way, so the suit gets its own set of looks next to the separates and
        // the best clean one is offered alongside them.
        var trySuit = !wantSuit && !wantDress && occasion.MinFormality >= 2 && occasion.MaxFormality >= 3 && canSuit;

        var lockedAccessories = locked.Where(Accessories.IsAccessory).Take(Accessories.MaxPerLook).ToList();
        bool Room(string kind) => lockedAccessories.Count(g => Accessories.Kind(g).Kind == kind) < Accessories.LimitOf(kind);

        bool Fits(Garment g, string slot, bool coatOnly, bool tie) => slot switch
        {
            _ when slot.StartsWith("pin:") => g.Id.ToString() == slot[4..],
            _ when slot.StartsWith("accessory:") => SlotOf(g) == "accessory" && Accessories.Kind(g).Kind == slot[10..] && Accessories.Suits(g, occasion, cold, tie),
            "jacket" => IsTailoredJacket(g),
            // Over a suit or a blazer, only a coat: a second tailored jacket would be one too many.
            "outerwear" when coatOnly => SlotOf(g) == "outerwear" && !IsTailoredJacket(g),
            "accessory" => SlotOf(g) == "accessory" && !locked.Contains(g) && Accessories.OpenSlotFits(g) && Accessories.Suits(g, occasion, cold, tie),
            _ => SlotOf(g) == slot,
        };

        var combos = new List<Look>();
        var worst = new Dictionary<string, double>();
        var suitLooks = new HashSet<string>();
        var missing = new List<string>();

        void Build(string shape, bool primary)
        {
            var slots = new List<string>(shape switch { "dress" => ["dress", "shoes"], "suit" => ["top", "suit", "shoes"], _ => ["top", "bottom", "shoes"] });
            var optional = new HashSet<string>();
            // A blazer has its own slot where the occasion suits one, so a coat for the weather can still go over it.
            var tailoring = shape == "separates" && ((occasion.MinFormality >= 1 && occasion.MaxFormality >= 3) || locked.Any(IsTailoredJacket));
            // A knit under a suit, or under a jacket with a tie, hides the tie and bulks out the jacket. Those looks
            // keep warm with an overcoat instead. Without a tie, a fine knit under a sport coat is smart casual.
            var tieUnderJacket = shape == "suit" || (tailoring && dressy);
            if (LockedIn("layer") || (wantLayer && !tieUnderJacket)) slots.Insert(1, "layer");
            else if (knitWeather && !tieUnderJacket) { slots.Insert(1, "layer"); optional.Add("layer"); }
            if (tailoring)
            {
                slots.Add("jacket");
                if (!dressy && !occasion.WantsOuterwear && !locked.Any(IsTailoredJacket)) optional.Add("jacket");
            }
            var coatOnly = shape == "suit" || tailoring;
            if (locked.Any(g => SlotOf(g) == "outerwear" && !(coatOnly && IsTailoredJacket(g)))
                || NeedsOuterwear(request.Weather)
                || (tieUnderJacket && wantLayer)
                || (occasion.WantsOuterwear && !coatOnly)) slots.Add("outerwear");

            // Accessories: one slot per kind that suits the occasion and weather, as "accessory:belt" and so on. Pinned
            // accessories always stay, each in its own slot, and a kind stops being suggested once its limit is reached.
            var tie = shape != "dress" && (dressy || shape == "suit");
            var ownedKinds = available.Where(g => Accessories.IsAccessory(g) && SeasonFit.InSeason(g, seasons) && Accessories.Suits(g, occasion, cold, tie)).Select(g => Accessories.Kind(g).Kind).ToHashSet();
            var kinds = new List<string>();
            void Want(string kind) { if (ownedKinds.Contains(kind) && Room(kind) && !kinds.Contains(kind)) kinds.Add(kind); }
            if (tie) Want("neckwear");
            // A belt finishes tucked shirts and tailored pants; a watch suits anything past casual.
            if (shape != "dress" && (dressy || occasion.Key is "work" or "date" or "dinner-party" or "social")) Want("belt");
            var pinnedBand = lockedAccessories.Any(g => Accessories.Kind(g).Kind == "watch band");
            if (dressy || occasion.Key is "work" or "dinner-party" || pinnedBand) Want("watch");
            // A spare band is an option on the watch, never a must: the look can keep the strap it has.
            if (kinds.Contains("watch") || lockedAccessories.Any(g => Accessories.Kind(g).Kind == "watch"))
            {
                Want("watch band");
                optional.Add("accessory:watch band");
            }
            var sunny = request.Weather is { } sky && sky.PrecipChance < 0.2 && sky.TempHighC >= 15;
            if (sunny && occasion.Key != "formal") Want("eyewear");
            if (sunny && request.Weather!.TempHighC >= 22 && occasion.MinFormality == 0) Want("hat");
            if (request.Weather is { TempHighC: < 8 }) { Want("hat"); Want("gloves"); }
            if (request.Weather is { TempHighC: < 4 }) Want("scarf");
            // Without a forecast, a winter coat gets a scarf, and a winter day gets the hat and gloves too.
            if (request.Weather is null && cold && slots.Contains("outerwear")) Want("scarf");
            if (request.Weather is null && cold && occasion.Key == "winter-day") { Want("hat"); Want("gloves"); }
            var accessorySlots = lockedAccessories.Select(g => $"pin:{g.Id}").Concat(kinds.Select(k => $"accessory:{k}")).ToList();
            if (occasion.WantsAccessory && kinds.Count == 0 && lockedAccessories.Count == 0) accessorySlots.Add("accessory");
            slots.AddRange(accessorySlots.Take(Accessories.MaxPerLook));

            // Every pinned piece stays in the look. One that no slot above takes, or a second piece for a slot that
            // already has a pinned one, gets a slot of its own. Accessories already have theirs, within the limits.
            var claimed = new HashSet<Guid>();
            foreach (var slot in slots.Where(s => !s.StartsWith("pin:")))
            {
                if (locked.FirstOrDefault(g => !Accessories.IsAccessory(g) && !claimed.Contains(g.Id) && Fits(g, slot, coatOnly, tie)) is { } first)
                {
                    claimed.Add(first.Id);
                    optional.Remove(slot);
                }
            }
            slots.AddRange(locked.Where(g => !Accessories.IsAccessory(g) && !claimed.Contains(g.Id)).Select(g => $"pin:{g.Id}"));

            // Score each candidate on its own, then search combinations of the best few per slot.
            var perSlot = new Dictionary<string, List<(Garment G, double Score, string Reason)>>();
            foreach (var slot in slots)
            {
                var pinned = locked.Where(g => Fits(g, slot, coatOnly, tie) && (slot.StartsWith("pin:") || (!Accessories.IsAccessory(g) && !slots.Contains($"pin:{g.Id}")))).ToList();
                if (pinned.Count > 0)
                {
                    perSlot[slot] = pinned.Select(g => (g, 100.0, "")).ToList();
                    continue;
                }

                var fitting = available.Where(g => Fits(g, slot, coatOnly, tie)).GroupBy(g => Standing(g, shape)).ToDictionary(x => x.Key, x => x.ToList());
                List<(Garment G, double Score, string Reason)> candidates = [];
                // Last-resort pieces are only tried when nothing fine is left after scoring. An optional knit or
                // blazer is never worth one, and neither is a technical shell over a suit: an umbrella does that job.
                foreach (var level in optional.Contains(slot) || (dressy && slot == "outerwear") ? [Fine] : new[] { Fine, LastResort, Clash })
                {
                    if (candidates.Count > 0) break;
                    candidates = SeasonFit.Prefer(fitting.GetValueOrDefault(level) ?? [], seasons)
                        .Select(g =>
                        {
                            var (score, reason) = ScoreItem(g, occasion, request.Weather, profile, lastWorn, today);
                            if (!SeasonFit.InSeason(g, seasons)) score -= 3;
                            // Ski and swim gear stays for the slopes and the beach unless it's tagged for this occasion.
                            if (Occasions.IsWrongFor(g, occasion) && !g.Occasions.Contains(occasion.Key, StringComparer.OrdinalIgnoreCase)) score -= 12;
                            score += CharacterFit(g, CharacterOf(g), occasion, request.Weather, cold, hot);
                            // An optional knit or blazer has to earn its place through the pieces it goes with.
                            if (optional.Contains(slot)) score -= 3;
                            return (G: g, Score: score + random.NextDouble() * 0.8, Reason: reason);
                        })
                        // Rotation only reorders pieces that suit the day; it never brings back one that doesn't.
                        .Where(c => c.Score > (optional.Contains(slot) ? -8 : -5))
                        .Select(c => (c.G, Score: c.Score + PlanFit(c.G, request.Plan), c.Reason))
                        // How well each one goes with the pinned pieces decides which few are kept, so a good partner for
                        // the pinned shorts isn't cut before the combinations are tried.
                        .OrderByDescending(c => c.Score + (Pairing.IsClothing(c.G) ? locked.Where(Pairing.IsClothing).Sum(l => Pairing.Score(CharacterOf(c.G), CharacterOf(l)).Score) : 0))
                        .Take(6)
                        .ToList();
                }

                if (candidates.Count == 0)
                {
                    if (primary && slot is "top" or "bottom" or "shoes" or "dress" or "suit") missing.Add(slot);
                    continue;
                }
                perSlot[slot] = candidates;
            }
            // The suit is an extra option. Without a shirt or shoes to wear with it, there's nothing to offer.
            if (!primary && slots.Any(s => s is "top" or "suit" or "shoes" && !perSlot.ContainsKey(s))) return;

            // A beam search: grow looks slot by slot and keep the best few hundred partial looks, scored by their
            // pieces and how every pair of them goes together. Every top gets tried with every bottom and shoe
            // before the beam narrows, so variety isn't lost to the order the slots are filled in.
            const int BeamWidth = 300;
            double Partial(List<(Garment G, double Score, string Reason)> pieces) =>
                pieces.Sum(p => p.Score) + Pairing.Fit(pieces.Select(p => p.G).ToList(), CharacterOf).Score - 6 * Palette.Breaks(pieces.Select(p => p.G));
            var beam = new List<(List<(Garment G, double Score, string Reason)> Pieces, double Score)> { ([], 0) };
            foreach (var slot in slots.Where(perSlot.ContainsKey))
            {
                var next = new List<(List<(Garment G, double Score, string Reason)> Pieces, double Score)>();
                foreach (var (pieces, partial) in beam)
                {
                    var placed = false;
                    foreach (var candidate in perSlot[slot])
                    {
                        if (pieces.Any(c => c.G.Id == candidate.G.Id)) continue;
                        var grown = new List<(Garment G, double Score, string Reason)>(pieces) { candidate };
                        // A belt that can't match the shoes, or a tie without a buttoned shirt to knot it under, is
                        // left out rather than worn wrong.
                        var items = grown.Select(p => p.G).ToList();
                        // A mismatch a pinned piece already brought in doesn't stop the rest of the look being added.
                        if (((LeatherMatch(items) == false && LeatherMatch(pieces.Select(p => p.G).ToList()) != false) || !TieFits(items, CharacterOf) || !SportyFits(items, CharacterOf) || !BandOnWatch(items)) && !slot.StartsWith("pin:")) continue;
                        placed = true;
                        next.Add((grown, Partial(grown)));
                    }
                    // Only the core pieces are required. A layer, coat or accessory with no piece left to give is left
                    // out, and an optional knit or blazer can always be left out.
                    if (optional.Contains(slot) || (!placed && slot is not ("top" or "bottom" or "shoes" or "dress" or "suit"))) next.Add((pieces, partial));
                }
                beam = next.OrderByDescending(b => b.Score).Take(BeamWidth).ToList();
            }

            foreach (var (pieces, _) in beam)
            {
                if (pieces.Count == 0) continue;
                var (bonus, notes, clash, caution) = ScoreCombination(pieces.Select(p => p.G).ToList(), pairsWorn, CharacterOf, cold, request.Weather, occasion);
                if (request.Plan?.Pairs is { Count: > 0 } planned)
                    bonus -= 2 * PairKeys(pieces.Where(p => SlotOf(p.G) is "top" or "bottom" or "dress" or "suit" or "shoes").Select(p => p.G.Id)).Count(planned.Contains);
                var key = string.Join('+', pieces.Select(p => p.G.Id).Order());
                if (dismissed.Contains(key) || worst.ContainsKey(key)) continue;
                worst[key] = clash;
                if (shape == "suit") suitLooks.Add(key);
                combos.Add(new Look(
                    key,
                    pieces.Select(p => new LookPiece(p.G.Id, Slots.ForCategory(p.G.Category), p.G.Name, p.Reason, p.G.Category)).ToList(),
                    Math.Round(pieces.Sum(p => p.Score) + bonus, 2),
                    notes,
                    missing,
                    Caution: caution));
            }
        }
        Build(wantDress ? "dress" : wantSuit ? "suit" : "separates", primary: true);
        if (trySuit) Build("suit", primary: false);

        // Prefer variety: each further look must differ in at least two pieces from the ones already picked. Looks
        // with a real clash (athletic shorts with work boots) only come back when nothing else can be built, and
        // fewer good looks beat padding the list with a bad one: after the varied ones, near-variants fill in.
        var picked = new List<Look>();
        var ordered = combos.OrderByDescending(c => c.Score).ToList();
        var clean = ordered.Where(c => worst[c.Key] > Pairing.Clash).ToList();
        int Differ(Look a, Look b) => a.Pieces.Select(x => x.GarmentId).Except(b.Pieces.Select(x => x.GarmentId)).Count();
        // First pass: each look is a different outfit, not the same one with another shirt. At least two core pieces
        // change, and one of them is the bottom, dress, suit or shoes.
        foreach (var look in clean.Count > 0 ? clean : ordered)
        {
            if (picked.Count >= request.Count) break;
            if (picked.All(p => Distinct(p, look))) picked.Add(look);
        }
        foreach (var need in new[] { 2, 1 })
        {
            foreach (var look in clean.Count > 0 ? clean : ordered)
            {
                if (picked.Count >= request.Count) break;
                if (picked.Contains(look)) continue;
                if (picked.All(p => Differ(p, look) >= Math.Min(need, look.Pieces.Count - locked.Count))) picked.Add(look);
            }
        }
        // The suit's place: when it was an option and none of the picks wears it, the best clean suit look replaces
        // the weakest pick. A suit and separates score on different pieces, so their totals don't compare fairly.
        if (trySuit && request.Count >= 2 && picked.Count > 0 && !picked.Any(p => suitLooks.Contains(p.Key))
            && (clean.FirstOrDefault(c => suitLooks.Contains(c.Key) && picked.All(p => Distinct(c, p)))
                ?? clean.FirstOrDefault(c => suitLooks.Contains(c.Key))) is { } suitLook)
        {
            if (picked.Count >= request.Count) picked.Remove(picked.MinBy(p => p.Score)!);
            picked.Add(suitLook with { Reserved = true });
        }
        picked = picked.OrderByDescending(p => p.Score).ToList();
        // The suit sits third, so it's in the usual three and a reranker's shortlist sees it.
        if (picked.FindIndex(p => p.Reserved) is var at and > 2)
        {
            var reserved = picked[at];
            picked.RemoveAt(at);
            picked.Insert(2, reserved);
        }
        if (locked.FirstOrDefault(g => PinnedFit.Of(g) != PinnedFit.Register.Any) is { } anchor)
            picked = picked.Select(l => WithPinNote(l, anchor, available)).ToList();
        if (pinNotice is not null)
            picked = picked.Select(l => l with { Notes = [pinNotice, .. l.Notes], Caution = l.Caution ?? pinNotice }).ToList();
        picked = Unrepeated(picked, available).ToList();

        if (picked.Count == 0 && missing.Count > 0)
        {
            picked.Add(new Look("empty", [], 0, ["Your wardrobe doesn't have enough pieces for this yet."], missing));
        }
        return picked;
    }

    private static readonly HashSet<string> CoreSlots = ["top", "layer", "bottom", "dress", "suit", "shoes", "outerwear"];

    // Why the look goes with the pinned piece comes right after any caution, ahead of what the other pieces do together.
    internal static Look WithPinNote(Look look, Garment pinned, IReadOnlyList<Garment> wardrobe)
    {
        var pieces = look.Pieces.Select(p => wardrobe.FirstOrDefault(g => g.Id == p.GarmentId)).OfType<Garment>().ToList();
        if (PinnedFit.Note(pinned, pieces) is not { } note || look.Notes.Contains(note)) return look;
        var cautions = look.Notes.TakeWhile(n => n == look.Caution).ToList();
        return look with { Notes = [.. cautions, note, .. look.Notes.Skip(cautions.Count)] };
    }

    // Looks that open with the same sentence read like filler: a repeated note gives way to what the colors are doing
    // in that look. Cautions stay on every look they apply to.
    internal static IReadOnlyList<Look> Unrepeated(IReadOnlyList<Look> looks, IReadOnlyList<Garment> wardrobe)
    {
        var said = new HashSet<string>();
        var byId = wardrobe.GroupBy(g => g.Id).ToDictionary(g => g.Key, g => g.First());
        var result = new List<Look>();
        foreach (var look in looks)
        {
            var next = look;
            if (look.Notes.Any(n => n != look.Caution && said.Contains(n)))
            {
                var kept = look.Notes.Where(n => n == look.Caution || !said.Contains(n)).ToList();
                if (ColorStory(look.Pieces.Where(p => byId.ContainsKey(p.GarmentId)).Select(p => byId[p.GarmentId]).ToList(), Pairing.Of) is { } story && !said.Contains(story))
                    kept.Add(story);
                // A repeated reason still beats a look that doesn't say why.
                if (kept.Any(n => n != look.Caution))
                    next = look with { Notes = kept };
            }
            foreach (var n in next.Notes) said.Add(n);
            result.Add(next);
        }
        return result;
    }

    // Whether two looks are different outfits: two or more core pieces change, one of them the base or the shoes.
    internal static bool Distinct(Look a, Look b)
    {
        var mine = b.Pieces.Select(p => p.GarmentId).ToHashSet();
        var changed = a.Pieces.Where(p => CoreSlots.Contains(p.Slot) && !mine.Contains(p.GarmentId)).ToList();
        return changed.Count >= 2 && changed.Any(p => p.Slot is "bottom" or "dress" or "suit" or "shoes");
    }

    // Untagged pieces are styled for a casual day and for work, unless one is sporty, like athletic shorts or a ball
    // cap: nobody wears those to the office.
    public static List<string> DefaultOccasions(IEnumerable<Garment> pieces) =>
        pieces.Any(g => PinnedFit.Of(g) == PinnedFit.Register.Sporty) ? ["casual"] : ["casual", "work"];

    // Activities: one slot per kit item, filled only by pieces made for it. Anything missing is named, not guessed.
    private static IReadOnlyList<Look> SuggestKit(
        Occasions.Profile activity, List<Garment> available, List<Garment> locked, StyleRequest request, StyleProfile? profile,
        Dictionary<Guid, DateOnly> lastWorn, DateOnly today, Random random, IReadOnlySet<string> dismissed)
    {
        var w = request.Weather;
        // Weather-only kit (a fleece, a rain shell) drops out on a warm dry day, unless a piece for it is pinned.
        var items = activity.Kit!.Where(k => k.When switch
        {
            "rain" => w is not null && w.PrecipChance >= 0.4,
            "cold" => w is not null && w.TempHighC < 12,
            "rain or cold" => w is not null && (w.PrecipChance >= 0.4 || w.TempHighC < 12),
            _ => true,
        } || locked.Any(g => Occasions.KitMatches(g, k, activity))).ToList();

        // Gym and yoga are indoors, so the season doesn't decide between a tank and a base layer.
        var seasons = activity.Key is "gym" or "yoga" ? null : SeasonFit.Wanted(w, request.Season);
        var options = new List<(List<(Garment G, double Score, string Reason)> Candidates, bool Optional)>();
        var missing = new List<string>();
        var claimed = new HashSet<Guid>();
        foreach (var item in items)
        {
            // A pinned piece fills the first kit item it matches, so it can't leave a later one empty.
            var pinned = locked.Where(g => !claimed.Contains(g.Id) && Occasions.KitMatches(g, item, activity)).Take(1).ToList();
            claimed.UnionWith(pinned.Select(g => g.Id));
            var matching = SeasonFit.Prefer(available.Where(g => Occasions.KitMatches(g, item, activity)), seasons);
            // Pieces made for this sport come first; borrowed athletic pieces only fill in when there are none.
            var madeFor = matching.Where(g => Occasions.IsMadeFor(g, item, activity)).ToList();
            var candidates = (pinned.Count > 0 ? pinned : madeFor.Count > 0 ? madeFor : matching)
                .Select(g =>
                {
                    var (score, why) = ScoreItem(g, activity, w, profile, lastWorn, today);
                    var specific = Occasions.IsMadeFor(g, item, activity);
                    var reason = pinned.Contains(g) ? ""
                        : specific ? $"Your {(item.Label.Contains(" or ") ? Categories.Normalize(g.Category) : item.Label.ToLowerInvariant())}."
                        : Occasions.IsAthletic(g) ? $"Your {BorrowedName(g)} works here."
                        : why;
                    if (w is not null && WeatherFit(g, w).Reason is { } weatherWhy && !pinned.Contains(g)) reason = reason.Contains(weatherWhy) ? reason : $"{reason} {weatherWhy}".Trim();
                    // Below shorts weather, legs stay covered: tights, leggings or joggers over shorts.
                    var legs = item.Slot == "bottom" && w is not null && !ShortsWeather(w, null) ? (IsShorts(g) ? -6 : 3) : 0;
                    return (G: g, Score: (pinned.Contains(g) ? 100 : score) + legs + (specific ? 3 : 0) + (Occasions.IsBuiltFor(g, item) ? 1.5 : 0) + (Occasions.IsNamedFor(g, item) ? 1.5 : 0) + random.NextDouble() * 0.8, Reason: reason);
                })
                .OrderByDescending(c => c.Score).ToList();
            // With tights or joggers to wear, a cold day doesn't offer the shorts at all.
            if (item.Slot == "bottom" && w is not null && !ShortsWeather(w, null) && candidates.Any(c => !IsShorts(c.G) && !pinned.Contains(c.G)))
                candidates = candidates.Where(c => !IsShorts(c.G) || pinned.Contains(c.G)).ToList();
            candidates = candidates.Take(4).ToList();
            if (candidates.Count == 0)
            {
                if (!item.Optional) missing.Add(item.Label);
                continue;
            }
            options.Add((candidates, item.Optional));
        }
        // Pinned pieces the kit has no item for, like a watch on a hike, still come along.
        foreach (var g in locked.Where(g => !claimed.Contains(g.Id)))
            options.Add(([(g, 100 + random.NextDouble() * 0.8, "")], false));

        var looks = new List<Look>();
        void Walk(int index, List<(Garment G, double Score, string Reason)> chosen)
        {
            if (looks.Count > 200) return;
            if (index == options.Count)
            {
                var key = string.Join('+', chosen.Select(c => c.G.Id).Order());
                if (dismissed.Contains(key)) return;
                var (notes, caution) = KitNotes(activity, chosen.Select(c => c.G).ToList(), w);
                looks.Add(new Look(key, chosen.Select(c => new LookPiece(c.G.Id, Slots.ForCategory(c.G.Category), c.G.Name, c.Reason, c.G.Category)).ToList(),
                    Math.Round(chosen.Sum(c => c.Score), 2), notes, [], missing, Caution: caution));
                return;
            }
            var placed = false;
            foreach (var c in options[index].Candidates)
            {
                if (chosen.Any(x => x.G.Id == c.G.Id)) continue;
                placed = true;
                chosen.Add(c);
                Walk(index + 1, chosen);
                chosen.RemoveAt(chosen.Count - 1);
            }
            // An optional extra never blocks a look: when its only candidates are already in it, go without.
            if (!placed && options[index].Optional) Walk(index + 1, chosen);
        }
        Walk(0, []);

        var picked = new List<Look>();
        foreach (var look in looks.OrderByDescending(l => l.Score))
        {
            if (picked.All(p => p.Pieces.Select(x => x.GarmentId).Except(look.Pieces.Select(x => x.GarmentId)).Any())) picked.Add(look);
            if (picked.Count >= request.Count) break;
        }
        if (picked.Count == 0)
            picked.Add(new Look("empty", [], 0, [$"Nothing in your wardrobe is made for {activity.Label.ToLowerInvariant()} yet."], [], missing));
        return picked;
    }

    // A caution when the kit leaves legs bare in the cold, and one line on what the kit is doing for the weather.
    private static (List<string> Notes, string? Caution) KitNotes(Occasions.Profile activity, List<Garment> kit, WeatherContext? w)
    {
        var notes = new List<string>();
        string? caution = null;
        var shorts = kit.FirstOrDefault(g => Slots.ForCategory(g.Category) == "bottom" && IsShorts(g));
        if (shorts is not null && w is not null && !ShortsWeather(w, null) && activity.Key is not ("gym" or "yoga" or "dance" or "swim"))
        {
            caution = $"Shorts are cold with a {WeatherContext.Fahrenheit(w.TempLowC)}° low. Running tights or leggings would keep your legs warm.";
            notes.Add(caution);
        }
        var shell = kit.FirstOrDefault(g => Slots.ForCategory(g.Category) == "outerwear");
        var label = activity.Label.ToLowerInvariant();
        if (shell is not null && w is not null && w.PrecipChance >= 0.4)
            notes.Add($"The {Categories.Normalize(shell.Category)} keeps the rain off without trapping heat once you're moving.");
        else if (shell is not null)
            notes.Add($"The {Categories.Normalize(shell.Category)} cuts the wind for the first cold minutes, then packs away.");
        else if (kit.FirstOrDefault(g => Slots.ForCategory(g.Category) == "shoes") is { } shoes)
            notes.Add($"The {shoes.Name} are the pair for {(activity.Key == "gym" ? "the gym" : label)}; the rest is light enough to move in.");
        return (notes, caution);
    }

    private static readonly System.Text.RegularExpressions.Regex ShortsWord = Words("shorts");
    private static readonly System.Text.RegularExpressions.Regex Heels = Words("heel", "heels", "pump", "pumps", "stiletto", "slingback");
    private static bool IsShorts(Garment g) => Pairing.Of(g).Has("shorts") || ShortsWord.IsMatch($"{g.Category} {g.Name}".ToLowerInvariant());

    private static string BorrowedName(Garment g)
    {
        var category = (g.Category ?? "").Trim().ToLowerInvariant();
        return category.Contains(' ') || string.IsNullOrWhiteSpace(g.Name) ? category : g.Name.Trim();
    }

    // One way to wear several chosen pieces together. Choice is what this version picked where the pieces clash.
    public sealed record PieceSet(IReadOnlyList<Garment> Pieces, IReadOnlyList<Garment> Choice);

    // Builds looks around every piece someone chose. Pieces that can share a look are all kept: a T-shirt under a
    // shirt, a blazer under a coat, any accessories. Pieces that can't (two pairs of pants, a dress and jeans, two
    // pairs of shoes) become alternatives, one look each, so nothing they picked is quietly dropped.
    public static (IReadOnlyList<PieceSet> Sets, IReadOnlyList<IReadOnlyList<Garment>> Clashes) Together(IReadOnlyList<Garment> chosen, int max = 3)
    {
        static string Group(Garment g) => Slots.ForCategory(g.Category) switch
        {
            "bottom" or "dress" or "suit" or "swim" => "base",
            "outerwear" when IsTailoredJacket(g) => "jacket",
            var slot => slot,
        };
        var fixedPieces = new List<Garment>();
        var options = new List<List<List<Garment>>>();
        var clashes = new List<IReadOnlyList<Garment>>();
        foreach (var group in chosen.DistinctBy(g => g.Id).GroupBy(Group))
        {
            var pieces = group.ToList();
            var fits = group.Key is "accessory" or "bag" || pieces.Count == 1
                // A T-shirt under a shirt or polo is a layer, not a clash.
                || (group.Key == "top" && pieces.Count == 2 && pieces.Count(IsBaseTee) == 1);
            if (fits) { fixedPieces.AddRange(pieces); continue; }
            clashes.Add(pieces);
            options.Add(pieces.Select(p => new List<Garment> { p }).ToList());
        }

        var sets = new List<PieceSet> { new(fixedPieces, []) };
        foreach (var option in options)
            sets = sets.SelectMany(set => option.Select(o => new PieceSet([.. set.Pieces, .. o], [.. set.Choice, .. o]))).Take(max).ToList();
        // Keep the order they were chosen in, so the first piece leads.
        var order = chosen.Select((g, i) => (g.Id, i)).GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.First().i);
        return (sets.Select(s => s with { Pieces = s.Pieces.OrderBy(g => order[g.Id]).ToList() }).ToList(), clashes);
    }

    private static bool IsBaseTee(Garment g) =>
        System.Text.RegularExpressions.Regex.IsMatch($"{g.Category} {g.Name}".ToLowerInvariant(), @"\b(?:t-shirt|tee|tank|vest top|camisole)\b");

    // Blazers and suit jackets are tailored: they never go with a suit, which has its own jacket.
    public static bool IsTailoredJacket(Garment g) =>
        Slots.ForCategory(g.Category) == "outerwear"
        && $"{g.Category} {g.Name}".ToLowerInvariant().ContainsAny("blazer", "suit jacket", "sport coat", "sports coat", "sports jacket", "tuxedo jacket", "dinner jacket");

    private static (Garment Jacket, Garment Trousers)? MatchedSuit(IEnumerable<Garment> available, Func<Garment, Character> character)
    {
        var jackets = available.Where(IsTailoredJacket).Select(g => (G: g, C: character(g))).Where(j => j.C.Tags.Any(t => t.StartsWith("suit-line:", StringComparison.Ordinal))).ToList();
        foreach (var t in available.Where(g => Slots.ForCategory(g.Category) == "bottom"))
        {
            var c = character(t);
            if (!c.Has("suit-trousers")) continue;
            var jacket = jackets.FirstOrDefault(j => c.Tags.Any(tag => tag.StartsWith("suit-line:", StringComparison.Ordinal) && j.C.Has(tag)));
            if (jacket.G is not null) return (jacket.G, t);
        }
        return null;
    }

    private static bool NeedsLayer(WeatherContext? w) => w is not null && w.TempHighC < 14;

    // What the day feels like for clothes worn from morning to evening: the high lasts a few hours, so the low pulls the
    // day down, and rain makes it feel a couple of degrees colder on bare skin.
    internal static double FeelsLike(WeatherContext w) =>
        0.65 * w.TempHighC + 0.35 * w.TempLowC - (w.PrecipChance >= 0.5 ? 2 : 0);

    // Shorts are for warm days: about 68°F through the day and no cold morning or evening unless the afternoon is hot.
    // A 67° high with a 42° low and rain isn't one. Without a forecast, winter and autumn aren't shorts seasons.
    internal static bool ShortsWeather(WeatherContext? w, string? season) =>
        w is not null ? FeelsLike(w) >= 20 && (w.TempLowC >= 12 || w.TempHighC >= 26) : season is not ("winter" or "autumn" or "fall");

    // Linen, seersucker and madras are summer cloth; tweed, flannel, corduroy and moleskin are winter cloth. Each looks
    // out of place, and feels it, in the other season.
    private static readonly System.Text.RegularExpressions.Regex SummerCloth = Words("linen", "seersucker", "madras");
    private static readonly System.Text.RegularExpressions.Regex WinterCloth = Words("tweed", "flannel", "corduroy", "cord", "cords", "moleskin", "shearling", "boucle", "bouclé");
    internal static bool OutOfSeasonCloth(Garment g, WeatherContext? w)
    {
        if (w is null || !Pairing.IsClothing(g)) return false;
        var text = $"{g.Category} {g.Name} {g.Fabric}".ToLowerInvariant();
        return (w.TempHighC < 18 && SummerCloth.IsMatch(text)) || (w.TempHighC > 24 && WinterCloth.IsMatch(text));
    }

    // Pieces that undercut a suit or dress at a wedding, a formal event or a business meeting: knit jerseys and sweats,
    // denim and shorts, sneakers and boots (even smart Chelsea boots sit below a suit's oxfords), and technical shells.
    private static readonly HashSet<string> DressyMisfits =
    [
        "polo", "tee", "henley", "breton", "hoodie", "sweatshirt", "athletic-top", "fleece", "flannel",
        "jeans", "shorts", "athletic-shorts", "joggers", "leggings", "tights", "hiking-pants",
        "sneakers", "running-shoes", "sandals", "hiking-boots", "work-boots", "boots", "chelsea",
        "shell", "parka", "denim-jacket", "chore-jacket",
        "sundress", "denim-skirt", "boat-shoes", "flats",
    ];
    private static bool DressyMisfit(Character c) =>
        DressyMisfits.Contains(c.Kind) || c.Has("shorts") || c.Has("sportswear") || c.Family == StyleFamily.Athletic;
    // A cold morning or evening needs a jacket even when the afternoon is mild.
    private static bool NeedsOuterwear(WeatherContext? w) => w is not null && (w.TempHighC < 12 || (w.TempLowC < 7 && w.TempHighC < 18) || w.PrecipChance >= 0.5 || w.WindKph > 35);

    private static (double Score, string Reason) ScoreItem(
        Garment g, Occasions.Profile occasion, WeatherContext? weather, StyleProfile? profile,
        Dictionary<Guid, DateOnly> lastWorn, DateOnly today)
    {
        var score = 0.0;
        var reasons = new List<string>();

        if (g.Occasions.Contains(occasion.Key, StringComparer.OrdinalIgnoreCase)) score += 4;

        // Shoes are scored on their kind in CharacterFit: a sneaker labelled smart casual is still a sneaker. Other
        // clothes count the label only as far as their kind stretches, so a polo labelled business casual stays a polo.
        double f = Slots.ForCategory(g.Category) == "shoes" ? -1 : Occasions.Formality(g.Formality);
        if (f >= 0 && Pairing.IsClothing(g)) f = Pairing.Of(g).Formality;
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

        // The coat is the biggest thing anyone sees, so a bright one sets the whole look. A neutral coat that suits the
        // day comes first; a bright shell still wins when it's the only thing that keeps the rain off.
        if (Slots.ForCategory(g.Category) == "outerwear" && !Palette.IsNeutral(g.Color)) score -= 1.5;

        if (profile is not null)
        {
            if (profile.LikedColors.Any(c => g.Color?.Contains(c, StringComparison.OrdinalIgnoreCase) == true)) score += 1.5;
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

        // No reason is better than a generic one: the occasion and weather are already on screen.
        return (score, reasons.Count > 0 ? reasons[0] : "");
    }

    private static readonly System.Text.RegularExpressions.Regex CasualShoe = Words(
        "sneaker", "sneakers", "canvas", "sandal", "sandals", "flip flops", "flip-flops", "slides", "running", "espadrilles");

    private static bool IsCasualShoe(Garment g) => CasualShoe.IsMatch($"{g.Category} {g.Name} {g.Fabric}".ToLowerInvariant());

    // Whole words only: "grain leather" isn't rain, a "button-down" shirt isn't down and a "macramé" bag isn't a mac.
    private static System.Text.RegularExpressions.Regex Words(params string[] words) => new(
        $@"(?<![\w-])(?:{string.Join("|", words.Select(System.Text.RegularExpressions.Regex.Escape))})(?![\w-])",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex Warm = Words(
        "wool", "merino", "cashmere", "sweater", "coat", "parka", "flannel", "fleece", "down", "puffer", "insulated", "boots",
        "tweed", "corduroy", "shearling", "thermal", "beanie", "gloves", "mittens", "scarf");
    private static readonly System.Text.RegularExpressions.Regex Light = Words(
        "linen", "shorts", "sandals", "t-shirt", "tee", "seersucker", "tank", "vest top", "camisole");
    private static readonly System.Text.RegularExpressions.Regex Waterproof = Words(
        "waterproof", "water-resistant", "water resistant", "gore-tex", "rain", "raincoat", "rain jacket", "rain boots", "wellies",
        "wellingtons", "leather boots", "trench", "mac", "mackintosh", "rubber", "anorak", "cagoule");
    private static readonly System.Text.RegularExpressions.Regex LightBottom = new(
        @"\b(khaki|tan|stone|beige|sand|camel|cream|ecru|bone|white|off-white|ivory)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex Delicate = Words("suede", "canvas", "silk", "velvet");
    private static readonly System.Text.RegularExpressions.Regex LightShoe = new(
        @"\b(white|off-white|cream|ivory|ecru|bone|chalk|light grey|light gray)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    // The weather only speaks for what it touches. Clothes keep you warm or cool; a coat, shoes or a hat keep the rain
    // off; a scarf, hat or gloves are for the cold. A belt, watch, bag or necklace gets no weather reason at all.
    private static (double Score, string? Reason) WeatherFit(Garment g, WeatherContext w)
    {
        var text = $"{g.Category} {g.Name} {g.Fabric}".ToLowerInvariant();
        var slot = Slots.ForCategory(g.Category);
        var kind = Accessories.IsAccessory(g) ? Accessories.Kind(g).Kind : null;
        var clothing = slot is "top" or "layer" or "bottom" or "dress" or "suit" or "outerwear" or "shoes" or "swim";
        var forCold = clothing || kind is "hat" or "gloves" or "scarf";
        var keepsDry = slot is "outerwear" or "shoes" || kind is "hat";
        if (!forCold && !keepsDry) return (0, null);

        var warm = forCold && Warm.IsMatch(text);
        var light = clothing && Light.IsMatch(text);
        var waterproof = keepsDry && Waterproof.IsMatch(text);
        var delicate = keepsDry && Delicate.IsMatch(text);
        double score = 0;
        string? reason = null;

        if (w.TempHighC < 8)
        {
            if (warm) { score += 3; reason = $"Warm for a {WeatherContext.Fahrenheit(w.TempHighC)}° high."; }
            if (light) score -= 6;
        }
        else if (clothing && Pairing.Of(g) is var c && (c.Has("shorts") || c.Kind == "sandals") && !ShortsWeather(w, null))
        {
            // Too cool for bare legs or feet for a day out: a warm afternoon doesn't make up for a cold morning.
            score -= 4;
        }
        else if (w.TempHighC > 24)
        {
            if (light) { score += 3; reason = $"Breathable for a {WeatherContext.Fahrenheit(w.TempHighC)}° day."; }
            if (warm && slot != "shoes") score -= 5;
        }

        if (w.PrecipChance >= 0.5)
        {
            if (waterproof) { score += 3; reason = slot == "shoes" ? "Water-resistant for a wet walk." : w.PrecipWord == "snow" ? "Keeps the snow off." : "Keeps the rain off."; }
            if (delicate) score -= 4;
            if (slot == "outerwear" && !waterproof && !Pairing.Of(g).Has("tailored")) score -= 1.5;
            // Leather boots shrug off wet streets; white shoes and open sandals don't.
            if (slot == "shoes")
            {
                var shoe = Pairing.Of(g);
                if (shoe.Has("boots") && !waterproof && !delicate) { score += 2; reason ??= "Boots handle wet streets."; }
                if (shoe.Kind == "sandals") score -= 4;
                // Suede spots in the wet, and these are the shoes most likely to be out on a wet street.
                if (delicate) score -= 4;
                if (LightShoe.IsMatch(g.Color ?? "")) score -= w.PrecipChance >= 0.8 ? 6 : 3;
            }
        }

        if (slot == "layer" && w.TempHighC - w.TempLowC > 8)
        {
            score += 1;
            reason ??= "A removable layer for a warmer afternoon.";
        }
        return (score, reason);
    }

    // Day to day: what was worn yesterday sits out, tops rotate, and bottoms, shoes and coats already packed come back.
    private static double PlanFit(Garment g, StyleHistory? plan)
    {
        if (plan is null) return 0;
        var slot = Slots.ForCategory(g.Category);
        var uses = plan.Uses.GetValueOrDefault(g.Id);
        var score = 0.0;
        if (plan.Yesterday.Contains(g.Id) && slot is "top" or "bottom" or "shoes" or "dress" or "suit" or "swim") score -= 4;
        score += slot switch
        {
            "top" or "dress" or "swim" => -3 * uses,
            // Packed bottoms and shoes earn their space for a few days, then give way.
            "bottom" or "shoes" or "suit" => uses is > 0 and <= 2 ? 2 : uses > 2 ? -1.5 * (uses - 2) : 0,
            _ => uses > 0 ? 2 : 0,
        };
        return score;
    }

    // A tie needs a buttoned shirt with a collar under it; a polo or a tee can't take one.
    private static readonly string[] TieShirts = ["dress-shirt", "oxford", "shirt", "linen-shirt"];
    private static bool TieFits(IReadOnlyList<Garment> items, Func<Garment, Character> character) =>
        !items.Any(i => Accessories.IsAccessory(i) && Accessories.Kind(i).Kind == "neckwear")
        || items.Any(i => Slots.ForCategory(i.Category) == "top" && TieShirts.Any(character(i).Has));

    // A ball cap or a sports watch goes with tees, hoodies and jeans, not with an oxford or a cashmere knit.
    // A spare band only comes along on a watch it fits.
    private static bool BandOnWatch(IReadOnlyList<Garment> items)
    {
        var band = items.FirstOrDefault(i => Accessories.IsAccessory(i) && Accessories.Kind(i).Kind == "watch band");
        if (band is null) return true;
        var watch = items.FirstOrDefault(i => Accessories.IsAccessory(i) && Accessories.Kind(i).Kind == "watch");
        return watch is not null && Accessories.BandFits(band, watch);
    }

    private static bool SportyFits(IReadOnlyList<Garment> items, Func<Garment, Character> character) =>
        !items.Any(Accessories.IsSporty)
        || !items.Any(i => Slots.ForCategory(i.Category) is "top" or "layer" or "bottom" or "suit" or "dress" && character(i).Formality >= 2);

    // Whether the belt's leather matches the shoes', or null when there's no belt, no leather shoe or no clear tone.
    private static bool? LeatherMatch(IReadOnlyList<Garment> items)
    {
        var shoe = items.FirstOrDefault(i => Slots.ForCategory(i.Category) == "shoes" && !IsCasualShoe(i));
        if (shoe is null || Accessories.LeatherTone(shoe.Color) is not { } shoeTone) return null;
        // The belt and a leather watch strap both follow the shoes. A metal bracelet or a canvas strap goes with either.
        var leather = items.Where(i => Accessories.IsAccessory(i)
            && (Accessories.Kind(i).Kind == "belt" || (Accessories.Kind(i).Kind is "watch" or "watch band" && LeatherStrap(i))))
            .Select(i => Accessories.LeatherTone(i.Color)).OfType<string>().ToList();
        if (leather.Count == 0) return null;
        return leather.All(t => t == shoeTone);
    }

    private static readonly System.Text.RegularExpressions.Regex Metal = Words("steel", "silver", "gold", "titanium", "bracelet", "metal", "mesh", "nato", "canvas", "nylon", "rubber", "silicone");
    private static bool LeatherStrap(Garment g)
    {
        var text = $"{g.Category} {g.Name} {g.Fabric}".ToLowerInvariant();
        return text.Contains("leather") || (!Metal.IsMatch(text) && Accessories.LeatherTone(g.Color) is not null);
    }

    // When nothing more specific applies, say what the colors are doing: why the shoes suit the suit, or how the
    // neutrals sit together.
    private static string? ColorStory(List<Garment> items, Func<Garment, Character> character)
    {
        string Of(Garment g) => (g.Color ?? "").ToLowerInvariant();
        string Name(Garment g) => Categories.Normalize(g.Category);
        var shoe = items.FirstOrDefault(i => Slots.ForCategory(i.Category) == "shoes");
        var suit = items.FirstOrDefault(i => Slots.ForCategory(i.Category) == "suit");
        var dress = items.FirstOrDefault(i => Slots.ForCategory(i.Category) == "dress");
        var tone = shoe is null ? null : Accessories.LeatherTone(shoe.Color);
        var belted = items.Any(i => Accessories.IsAccessory(i) && Accessories.Kind(i).Kind == "belt");
        var belt = belted ? ", and the belt matches them" : "";
        if (suit is not null && shoe is not null)
        {
            var color = Of(suit);
            if (tone == "black") return $"Black shoes with the {color} suit are the most formal way to wear it{belt}.";
            if (tone == "brown" && System.Text.RegularExpressions.Regex.IsMatch(color, @"\b(navy|blue|gray|grey|tan|olive)\b"))
                return $"Brown shoes warm up the {color} suit and keep it from looking severe{belt}.";
            if (tone == "brown") return $"Brown shoes with the {color} suit read less corporate than black{belt}.";
        }
        if (dress is not null && shoe is not null)
            return $"The {Name(shoe)} sit at the same level of dressy as the {Of(dress)} dress, so neither looks like an afterthought.".Replace("  ", " ");
        var clothes = items.Where(i => Pairing.IsClothing(i) && Slots.ForCategory(i.Category) is not "shoes").ToList();
        var colors = clothes.Select(Of).Where(c => c.Length > 0).Distinct().ToList();
        if (colors.Count == 0) return null;
        if (colors.Count == 1) return $"All {colors[0]}: one color in different textures looks considered, not matched by accident.";
        var dark = clothes.FirstOrDefault(i => System.Text.RegularExpressions.Regex.IsMatch(Of(i), @"\b(navy|charcoal|black|indigo|dark|brown|olive)\b"));
        var light = clothes.FirstOrDefault(i => System.Text.RegularExpressions.Regex.IsMatch(Of(i), @"\b(white|ivory|cream|ecru|light|stone|beige|khaki|oatmeal)\b"));
        if (dark is not null && light is not null)
            return $"The light {Name(light)} against the {Of(dark)} {Name(dark)} gives the look contrast without adding a color.";
        return $"{char.ToUpperInvariant(colors[0][0])}{colors[0][1..]} and {colors[1]} stay in one quiet range, so the cut does the talking.";
    }

    // One concrete note per look: a caution when there is one, then why the pieces go together, then color only
    // when nothing better can be said.
    private static (double Bonus, List<string> Notes, double Worst, string? Caution) ScoreCombination(
        List<Garment> items, HashSet<string> pairsWorn, Func<Garment, Character> character, bool cold, WeatherContext? weather = null, Occasions.Profile? occasion = null)
    {
        var notes = new List<string>();
        double bonus = 0;

        var fit = Pairing.Fit(items, character);
        bonus += fit.Score;

        string? caution = null;
        if (items.Any(i => Pairing.IsClothing(i) && character(i).Has("shorts")))
        {
            if (cold) caution = "Shorts in winter are for indoors or a quick trip out. Switch to pants for longer outside.";
            else if (weather is not null && !ShortsWeather(weather, null))
                caution = $"Shorts feel cold with a {WeatherContext.Fahrenheit(weather.TempLowC)}° low{(weather.PrecipChance >= 0.5 ? " and rain" : "")}. Switch to pants if you'll be out early or late.";
            if (caution is not null) notes.Add(caution);
        }
        // A wool coat in steady rain still works with an umbrella. Say so, since nothing else in the look keeps dry.
        var coat = items.FirstOrDefault(i => Slots.ForCategory(i.Category) == "outerwear" && !IsTailoredJacket(i));
        if (caution is null && weather is { PrecipChance: >= 0.5 } && weather.PrecipWord != "snow" && coat is not null
            && !Waterproof.IsMatch($"{coat.Category} {coat.Name} {coat.Fabric}".ToLowerInvariant()))
        {
            caution = $"Rain is likely and the {Categories.Normalize(coat.Category)} isn't waterproof, so take an umbrella.";
            notes.Add(caution);
        }
        else if (caution is null && weather is { PrecipChance: >= 0.5 } && weather.PrecipWord != "snow" && coat is null)
        {
            caution = "Rain is likely and nothing here keeps it off, so take an umbrella.";
            notes.Add(caution);
        }
        // Too many layers for a mild day: a knit, a blazer and a coat together are for real cold.
        var layers = items.Count(i => Slots.ForCategory(i.Category) is "layer" or "outerwear" or "suit");
        var mild = weather is { } wm ? wm.TempHighC >= 15 : !cold;
        if (mild && layers >= 3) bonus -= 14 * (layers - 2);
        // Black dress shoes are for gray, navy and charcoal. With khaki or stone they look borrowed from a suit.
        var dressShoe = items.FirstOrDefault(i => Slots.ForCategory(i.Category) == "shoes" && character(i).Kind == "dress-shoes");
        if (dressShoe is not null && Accessories.LeatherTone(dressShoe.Color) == "black"
            && items.Any(i => Slots.ForCategory(i.Category) == "bottom" && LightBottom.IsMatch(i.Color ?? "")))
            bonus -= 4;
        // A wedding or a business meeting wants dress shoes. Sneakers only come up when there's nothing dressier.
        if (occasion is { MinFormality: >= 3 } && items.FirstOrDefault(i => Slots.ForCategory(i.Category) == "shoes") is { } shoe && character(shoe).Formality < 3)
            bonus -= 8;
        // Cap-toe oxfords are suit shoes. Without a suit or a tie they make smart casual look stiff, so derbies, loafers
        // or boots go first.
        if (items.FirstOrDefault(i => Slots.ForCategory(i.Category) == "shoes") is { } oxford && character(oxford).Kind == "dress-shoes"
            && character(oxford).Formality >= 3.5 && !Heels.IsMatch($"{oxford.Category} {oxford.Name}".ToLowerInvariant())
            && !items.Any(i => Slots.ForCategory(i.Category) == "suit" || (Accessories.IsAccessory(i) && Accessories.Kind(i).Kind == "neckwear"))
            && occasion is { MinFormality: < 3 })
            bonus -= 3;
        if (fit.Note is not null) notes.Add(fit.Note);

        // A neutral base with one accent color. A second accent in the clothes, or a second loud pattern, fights the
        // first, so it counts as a clash and the look only comes back when nothing cleaner can be built. Accessories
        // can carry a second color, like a burgundy tie with a blue shirt.
        var worst = fit.Worst;
        var breaks = Palette.Breaks(items);
        if (breaks > 0) { bonus -= 6 * breaks; worst = Math.Min(worst, Pairing.Clash); }
        var statement = items.Where(i => Pairing.IsClothing(i) && !Palette.IsNeutral(i.Color)).ToList();
        if (statement.Count > 1) bonus -= 2 * (statement.Count - 1);
        else if (fit.Note is null && statement.Count == 1)
        {
            var what = Categories.Normalize(statement[0].Category);
            notes.Add($"The {statement[0].Color.ToLowerInvariant()} {what} {(what.EndsWith('s') && !what.EndsWith("ss") ? "are" : "is")} the one point of color against neutrals.");
        }

        var patterned = items.Where(i => Palette.IsPatterned(i.Pattern)).ToList();
        if (patterned.Count > 1)
        {
            bonus -= 1.5 * (patterned.Count - 1);
            var loud = patterned.FirstOrDefault(i => Palette.IsBold(i.Pattern));
            var quiet = patterned.FirstOrDefault(i => i != loud && !Palette.IsBold(i.Pattern));
            if (loud is not null && quiet is not null)
                notes.Add($"The {quiet.Pattern!.ToLowerInvariant()} is small enough to sit next to the {loud.Pattern!.ToLowerInvariant()} without fighting it.");
            else if (fit.Note is null)
                notes.Add($"The {patterned[0].Pattern!.ToLowerInvariant()} and the {patterned[1].Pattern!.ToLowerInvariant()} work because the rest is plain.");
        }

        // A leather belt matches leather shoes: brown with brown, black with black. A mismatch counts as a clash.
        if (LeatherMatch(items) is { } match)
        {
            if (!match) { bonus -= 3; worst = Math.Min(worst, Pairing.Clash); }
            else bonus += 0.5;
        }

        var unworn = PairKeys(items.Select(i => i.Id)).Count(p => !pairsWorn.Contains(p));
        if (pairsWorn.Count > 0 && unworn > 0) bonus += 0.4 * unworn;

        if (notes.All(n => n == caution) && ColorStory(items, character) is { } story) notes.Add(story);
        return (bonus, notes, worst, caution);
    }

    // What the piece's character says about the occasion and the season. Labels already scored in ScoreItem win;
    // this fills in when they're missing.
    private static double CharacterFit(Garment g, Character c, Occasions.Profile occasion, WeatherContext? weather, bool cold, bool hot)
    {
        if (!Pairing.IsClothing(g)) return 0;
        var score = 0.0;
        if (Slots.ForCategory(g.Category) == "shoes")
        {
            // Dressier occasions want shoes at the top of their range: oxfords for a dinner party, not sneakers.
            // Overdressed feet cost less than underdressed ones.
            var want = occasion.MinFormality >= 2 ? occasion.MaxFormality : (occasion.MinFormality + occasion.MaxFormality) / 2.0;
            score += 3 - 2.5 * Math.Max(0, want - c.Formality) - 1.5 * Math.Max(0, c.Formality - want - 0.5);
        }
        else if (Occasions.Formality(g.Formality) < 0)
        {
            var f = c.Formality;
            if (f >= occasion.MinFormality - 0.5 && f <= occasion.MaxFormality + 0.5) score += 1.5;
            else score -= 2 * Math.Min(Math.Abs(f - occasion.MinFormality), Math.Abs(f - occasion.MaxFormality));
        }
        // Hiking boots and other trail gear are for the trail, not a casual day in town.
        if (c.Has("technical") && Slots.ForCategory(g.Category) == "shoes" && occasion.Key is not ("outdoor" or "travel" or "winter-day")) score -= 6;
        // Running tights and performance tops are gym kit. The activity kits pick them; everyday looks shouldn't.
        if (c.Kind == "tights") score -= 8;
        // Shorts and sandals don't go to the office, a dinner party or anything dressier, however hot it is.
        if ((c.Has("shorts") || c.Kind is "sandals" or "running-shoes") && occasion.MinFormality >= 2) score -= 10;
        else if (c.Has("sportswear") && occasion.Key is not ("outdoor" or "travel" or "winter-day")) score -= 4;
        // Performance shorts are lounge and errand wear. A day out in town takes chino or tailored shorts first.
        if (c.Has("athletic-shorts") && occasion.MaxFormality >= 2) score -= 2;
        // Running shoes are for running and errands; a day out in town or a date takes sneakers or boots.
        if (c.Kind == "running-shoes" && occasion.Key is "casual" or "date" or "social") score -= 2;
        if (weather is null)
        {
            if (cold && (c.Has("shorts") || c.Kind == "sandals")) score -= 6;
            if (hot && c.Weight >= 2 && Slots.ForCategory(g.Category) != "shoes") score -= 2;
        }
        return score;
    }

    public static IEnumerable<string> PairKeys(IEnumerable<Guid> ids)
    {
        var list = ids.Distinct().Order().ToList();
        for (var i = 0; i < list.Count; i++)
            for (var j = i + 1; j < list.Count; j++)
                yield return $"{list[i]}:{list[j]}";
    }
}
