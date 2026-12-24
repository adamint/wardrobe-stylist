using System.Text.RegularExpressions;

namespace Cloakroom.Api;

public enum StyleFamily { Athletic, Casual, Rugged, Outdoor, Smart, Dressy }

// What a piece is, read from its labels when they're set and from its name, category, brand and fabric when they
// aren't. Formality runs 0 (athletic) to 4 (formal); weight is 0 light, 1 mid, 2 heavy. Tags name the kind of piece
// ("athletic-shorts", "work-boots", "oxford") plus broad ones like "shorts", "boots" and "heavy".
public sealed record Character(string Kind, StyleFamily Family, double Formality, int Weight, IReadOnlySet<string> Tags)
{
    public bool Has(string tag) => Tags.Contains(tag);
}

// How pieces go together. Each piece gets a character, then every pair in a look is scored from two small tables:
// a family matrix (athletic and dressy pieces fight) and tag rules for the specific pairings people get right or
// wrong (athletic shorts with work boots, flannel with jeans). Notes on the rules explain the good pairings.
public static class Pairing
{
    private sealed record KindRule(string Kind, string[] Slots, Regex Words, StyleFamily Family, double Formality, int Weight, string[] Tags);

    private static Regex W(params string[] words) => new(
        $@"(?<![\w-])(?:{string.Join("|", words.Select(Regex.Escape))})(?:s|es)?(?![\w-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] Tops = ["top", "layer"];
    private static readonly string[] Bottoms = ["bottom"];
    private static readonly string[] Shoes = ["shoes"];
    private static readonly string[] Outer = ["outerwear"];
    private static readonly string[] Dresses = ["dress"];

    // First match wins, so the specific kinds come before the general ones: "chino shorts" are shorts, and
    // "moc toe boots" are work boots, not loafers.
    private static readonly KindRule[] Kinds =
    [
        new("hoodie", Tops, W("hoodie", "hoody", "hooded", "pullover hoodie", "zip hoodie"), StyleFamily.Athletic, 0.5, 1, ["lounge", "sweats"]),
        // A crewneck sweatshirt is weekend wear rather than gym wear: it goes with jeans and chinos as easily as with shorts.
        new("sweatshirt", Tops, W("sweatshirt", "crewneck sweatshirt", "crew sweatshirt", "sweat shirt"), StyleFamily.Casual, 1, 1, ["lounge", "sweats"]),
        new("athletic-top", Tops, W("running shirt", "running top", "performance", "dri-fit", "tech tee", "training", "athletic top", "jersey", "base layer"), StyleFamily.Athletic, 0, 0, ["sportswear"]),
        new("fleece", Tops, W("fleece", "r1", "polartec", "quarter zip", "quarter-zip", "half zip", "half-zip"), StyleFamily.Outdoor, 0.5, 1, ["technical"]),
        new("flannel", Tops, W("flannel", "plaid shirt", "buffalo check", "lumberjack", "overshirt", "shirt jacket", "shacket", "chamois shirt"), StyleFamily.Rugged, 1, 2, ["warm"]),
        new("sweater", Tops, W("sweater", "jumper", "merino", "cashmere", "cardigan", "knit", "knitwear", "cable", "lambswool", "shetland", "turtleneck", "rollneck", "roll neck"), StyleFamily.Smart, 2, 2, ["knit", "warm"]),
        new("dress-shirt", Tops, W("dress shirt", "poplin", "broadcloth", "bengal", "french cuff", "formal shirt", "tuxedo shirt", "twill shirt"), StyleFamily.Dressy, 3, 0, ["tailored"]),
        new("oxford", Tops, W("oxford", "button-down", "button down", "ocbd", "chambray"), StyleFamily.Smart, 2, 0, ["collared"]),
        new("linen-shirt", Tops, W("linen"), StyleFamily.Smart, 1.5, 0, ["collared"]),
        new("polo", Tops, W("polo", "pique", "piqué", "rugby"), StyleFamily.Casual, 1.5, 0, ["collared"]),
        new("breton", Tops, W("breton", "marinière", "mariniere", "long sleeve tee", "long-sleeve tee", "long sleeve t-shirt"), StyleFamily.Casual, 1, 1, []),
        new("henley", Tops, W("henley"), StyleFamily.Casual, 1, 1, []),
        new("tee", Tops, W("t-shirt", "tee", "tank", "tank top", "crew neck tee", "crewneck tee", "pocket tee", "vest top", "camisole"), StyleFamily.Casual, 1, 0, []),
        // A blouse sits between a tee and a dress shirt: smart enough for the office under a cardigan or a jacket.
        new("blouse", Tops, W("blouse", "silk shirt", "silk top"), StyleFamily.Smart, 2.5, 0, []),
        new("shirt", Tops, W("shirt"), StyleFamily.Casual, 1.5, 0, ["collared"]),

        // Skirts come first so a denim skirt isn't read as jeans. Of() refines the cut: pencil, denim, mini or midi.
        new("skirt", Bottoms, W("skirt", "miniskirt"), StyleFamily.Smart, 2, 0, ["skirt"]),
        new("tights", Bottoms, W("running tight", "tights", "compression"), StyleFamily.Athletic, 0, 0, ["athletic-bottom", "sportswear"]),
        // Leggings get worn everywhere, so they aren't treated as gym-only like running tights.
        new("leggings", Bottoms, W("legging"), StyleFamily.Athletic, 0.5, 1, ["lounge"]),
        new("joggers", Bottoms, W("jogger", "sweatpant", "sweat pant", "track pant", "lounge pant", "city sweat"), StyleFamily.Athletic, 0.5, 1, ["athletic-bottom"]),
        new("shorts", Bottoms, W("shorts", "short"), StyleFamily.Casual, 1, 0, ["shorts"]),
        new("hiking-pants", Bottoms, W("hiking", "trail", "cargo", "convertible", "softshell", "climbing"), StyleFamily.Outdoor, 0.5, 1, ["technical"]),
        new("jeans", Bottoms, W("jean", "denim", "selvedge", "selvage"), StyleFamily.Casual, 1, 1, []),
        new("trousers", Bottoms, W("trouser", "dress pant", "slacks", "wool pant", "suit pant", "pleated", "flannel trouser"), StyleFamily.Dressy, 3, 1, ["tailored"]),
        new("corduroy", Bottoms, W("corduroy", "cord", "cords"), StyleFamily.Smart, 1.5, 2, ["warm"]),
        new("chinos", Bottoms, W("chino", "khaki", "khakis", "five pocket", "5-pocket"), StyleFamily.Smart, 2, 1, []),

        new("hiking-boots", Shoes, W("hiking", "hiker", "trail", "approach", "gtx", "gore-tex", "x ultra", "mountain", "trek", "trekking"), StyleFamily.Outdoor, 0.5, 2, ["boots", "technical"]),
        new("running-shoes", Shoes, W("running", "runner", "running shoe", "clifton", "ghost", "pegasus", "gel", "training shoe", "gym", "cross trainer"), StyleFamily.Athletic, 0, 0, ["athletic-shoes"]),
        new("work-boots", Shoes, W("iron ranger", "moc toe", "moc-toe", "work boot", "service boot", "logger", "engineer", "blacksmith", "1000 mile", "beckman", "wolverine"), StyleFamily.Rugged, 1.5, 2, ["boots"]),
        new("chelsea", Shoes, W("chelsea", "chukka", "desert boot", "jodhpur"), StyleFamily.Smart, 2, 1, ["boots"]),
        // The shoe ladder, most formal first: oxfords and pumps (3.5), derbies, brogues and monks (3, set in Of), loafers
        // (2.5), flats and dress boots (2), boots (1.5), boat shoes and drivers (1.5, set in Of), sneakers (1).
        new("dress-shoes", Shoes, W("oxford", "derby", "derbies", "brogue", "wingtip", "monk", "monkstrap", "cap toe", "cap-toe", "park avenue", "dress shoe", "patent", "balmoral", "heels", "pumps", "stiletto", "slingback", "kitten heel", "block heel"), StyleFamily.Dressy, 3.5, 1, ["dress-shoes"]),
        new("loafers", Shoes, W("loafer", "penny", "horsebit", "driver", "driving shoe", "boat shoe", "moccasin", "espadrille"), StyleFamily.Smart, 2.5, 0, []),
        new("flats", Shoes, W("ballet flat", "flats", "flat", "mary jane", "mule"), StyleFamily.Smart, 2, 0, []),
        new("sandals", Shoes, W("sandal", "slide", "flip flop", "flip-flop", "birkenstock", "arizona", "boston clog", "clog"), StyleFamily.Casual, 0.5, 0, []),
        new("sneakers", Shoes, W("sneaker", "achilles", "trainer", "court", "plimsoll", "canvas", "low top", "high top", "stan smith", "common projects"), StyleFamily.Casual, 1, 0, []),
        new("boots", Shoes, W("boot"), StyleFamily.Rugged, 1.5, 2, ["boots"]),

        // Dresses, from a beach sundress to an evening gown. A dress with no cue in its name is smart casual.
        new("sundress", Dresses, W("sundress", "sun dress", "beach dress", "t-shirt dress", "tee dress", "jersey dress", "smock dress"), StyleFamily.Casual, 1, 0, ["casual-dress"]),
        new("evening-dress", Dresses, W("cocktail dress", "evening dress", "gown", "sheath", "sheath dress", "little black dress", "lbd", "satin dress", "velvet dress"), StyleFamily.Dressy, 3.5, 1, ["dressy-dress"]),
        new("day-dress", Dresses, W("wrap dress", "shirt dress", "shirtdress", "midi dress", "slip dress", "dress"), StyleFamily.Smart, 2.5, 0, []),

        new("blazer", Outer, W("blazer", "sport coat", "sports coat", "suit jacket", "sports jacket", "tuxedo jacket", "dinner jacket"), StyleFamily.Smart, 3, 1, ["tailored"]),
        new("shell", Outer, W("rain", "shell", "gore-tex", "windbreaker", "anorak", "hardshell", "softshell", "rain jacket"), StyleFamily.Outdoor, 0.5, 0, ["technical"]),
        new("parka", Outer, W("parka", "puffer", "down", "insulated", "duvet"), StyleFamily.Outdoor, 1, 2, ["coat"]),
        new("topcoat", Outer, W("topcoat", "top coat", "overcoat", "trench", "chesterfield", "wool coat", "car coat", "peacoat", "pea coat", "mac"), StyleFamily.Smart, 2.5, 2, ["coat"]),
        new("denim-jacket", Outer, W("denim", "trucker", "jean jacket"), StyleFamily.Rugged, 1, 1, ["denim"]),
        new("chore-jacket", Outer, W("chore", "field jacket", "work jacket", "waxed", "barbour", "harrington", "bomber", "flight jacket", "m-65"), StyleFamily.Rugged, 1.5, 1, []),
    ];

    // Brands that mostly make one kind of clothing. They only matter when the name leaves it open: shorts from an
    // athleisure brand are athletic shorts, boots from a workwear brand are work boots.
    private static readonly string[] AthleticBrands =
    [
        "vuori", "lululemon", "nike", "adidas", "under armour", "reigning champ", "outdoor voices", "alo", "rhone", "ten thousand",
        "gymshark", "puma", "tracksmith", "janji", "satisfy", "hoka", "asics", "brooks", "saucony", "champion", "fabletics", "on running",
        "new balance", "rabbit", "path projects", "bandit",
    ];
    private static readonly string[] WorkwearBrands = ["red wing", "carhartt", "filson", "wolverine", "thursday", "danner", "chippewa", "white's", "viberg"];
    private static readonly string[] OutdoorBrands = ["salomon", "merrell", "arc'teryx", "arcteryx", "the north face", "la sportiva", "scarpa", "keen", "lowa", "mammut"];

    private static readonly Regex AthleticWords = W(
        "running", "gym", "training", "athletic", "performance", "sport", "track", "active", "workout", "yoga", "lounge", "sweat",
        "dri-fit", "dreamknit", "ponto", "tech", "lined", "liner", "elastane", "spandex");

    public static Character Of(Garment g)
    {
        var slot = Slots.ForCategory(g.Category);
        var name = (g.Name ?? "").ToLowerInvariant();
        var category = (g.Category ?? "").Trim().ToLowerInvariant();
        var fabric = (g.Fabric ?? "").ToLowerInvariant();
        var brand = (g.Brand ?? "").Trim().ToLowerInvariant();

        // The name speaks first: a stale category ("chinos" on a pair of shorts) shouldn't outvote it.
        var rule = Find(slot, name) ?? Find(slot, category) ?? Find(slot, fabric);
        var kind = rule?.Kind ?? slot;
        var family = rule?.Family ?? (slot is "dress" ? StyleFamily.Smart : slot is "suit" ? StyleFamily.Dressy : StyleFamily.Casual);
        var formality = rule?.Formality ?? (slot is "suit" ? 3.5 : slot is "dress" ? 2 : 1.5);
        var weight = rule?.Weight ?? 1;
        var tags = new HashSet<string>(rule?.Tags ?? []) { kind };
        if (slot is "suit") tags.Add("tailored");

        var athletic = AthleticBrands.Any(b => brand == b || brand.StartsWith(b + " "))
            || AthleticWords.IsMatch($"{name} {category} {fabric}")
            || Occasions.Formality(g.Formality) == 0;
        if (kind == "shorts" && athletic)
        {
            kind = "athletic-shorts";
            family = StyleFamily.Athletic;
            formality = 0;
            tags.Add("athletic-shorts");
            tags.Add("athletic-bottom");
        }
        else if (kind is "tee" && athletic && AthleticBrands.Any(b => brand.StartsWith(b)))
        {
            kind = "athletic-top";
            family = StyleFamily.Athletic;
            formality = 0;
            tags.Add("athletic-top");
        }
        else if (kind is "boots" && WorkwearBrands.Any(b => brand.StartsWith(b)))
        {
            kind = "work-boots";
            tags.Add("work-boots");
        }
        else if (kind is "boots" or "sneakers" && OutdoorBrands.Any(b => brand.StartsWith(b)))
        {
            kind = "hiking-boots";
            family = StyleFamily.Outdoor;
            formality = 0.5;
            tags.Add("hiking-boots");
            tags.Add("technical");
        }
        else if (kind == "sweater" && Regex.IsMatch($"{name} {fabric}", @"\b(merino|fine|lightweight|cotton|silk)\b"))
        {
            weight = 1;
        }
        else if (kind == "dress-shoes" && Regex.IsMatch($"{name} {category}", @"\b(derby|derbies|brogues?|wingtips?|monks?|monkstraps?|blucher|block heels?|kitten heels?)\b"))
        {
            // Open lacing and broguing make a derby or a wingtip a step less formal than a plain or cap-toe oxford.
            formality = 3;
        }
        else if (kind == "loafers" && Regex.IsMatch($"{name} {category}", @"\b(boat|deck|drivers?|driving|moccasins?|espadrilles?)\b"))
        {
            // Boat shoes and drivers are summer weekend shoes, not the penny loafer you'd wear with trousers.
            kind = "boat-shoes";
            family = StyleFamily.Casual;
            formality = 1.5;
            tags.Remove("loafers");
            tags.Add("boat-shoes");
        }
        else if (kind == "skirt")
        {
            var cut = $"{name} {category} {fabric}";
            if (Regex.IsMatch(cut, @"\b(denim|jean)\b")) { kind = "denim-skirt"; family = StyleFamily.Casual; formality = 1; tags.Add("denim"); }
            else if (Regex.IsMatch(cut, @"\b(pencil|tailored|suit|wool)\b")) { kind = "pencil-skirt"; family = StyleFamily.Dressy; formality = 3; tags.Add("tailored"); }
            if (Regex.IsMatch(cut, @"\b(mini|miniskirt)\b")) { tags.Add("bare-legs"); if (kind == "skirt") formality = 1.5; }
            tags.Add(kind);
        }
        if (kind == "sundress" && !Regex.IsMatch($"{name} {fabric}", @"\b(jersey|knit|sweater|wool)\b")) tags.Add("bare-legs");
        // Chunky knits are too bulky to wear under a tailored jacket.
        if (kind == "sweater" && Regex.IsMatch($"{name} {fabric}", @"\b(cable|chunky|fisherman|aran|shawl)\b")) tags.Add("bulky-knit");
        if (slot == "dress") tags.Add("dress");

        // A label someone set beats the guess, except that casual kinds only stretch so far: white leather sneakers
        // labelled smart casual still aren't the shoe for tailored trousers, and a polo labelled business casual is
        // still a polo, not a shirt to wear under a suit.
        if (Occasions.Formality(g.Formality) is >= 0 and var labelled)
            formality = CappedKinds.Contains(kind) ? Math.Min(labelled, formality + 0.5) : labelled;
        // Suit trousers belong to their jacket. The suit's name ("charcoal lazio") marks which jacket that is.
        if (slot == "bottom" && SuitTrousers.IsMatch($"{name} {category}"))
        {
            tags.Add("suit-trousers");
            tags.Add("tailored");
            if (SuitLine(name) is { } line) tags.Add("suit-line:" + line);
        }
        if (kind == "blazer" && SuitLine(name) is { } jacketLine && name.Contains("suit")) tags.Add("suit-line:" + jacketLine);
        if (weight >= 2) tags.Add("heavy");
        if (kind is "dress-shirt" or "blazer" or "trousers") tags.Add("tailored");
        tags.Add("family:" + family.ToString().ToLowerInvariant());
        return new Character(kind, family, formality, weight, tags);
    }

    private static readonly HashSet<string> CappedKinds =
    [
        "sneakers", "sandals", "running-shoes", "hiking-boots", "polo", "tee", "henley", "breton", "hoodie", "sweatshirt", "athletic-top",
        "shorts", "athletic-shorts", "joggers", "leggings", "tights", "jeans",
    ];

    private static readonly Regex SuitTrousers = new(@"\bsuit (trouser|pant)s?\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // The words before "suit" in a name: "Charcoal Lazio suit trousers" and "Charcoal Lazio suit jacket" share "charcoal lazio".
    private static string? SuitLine(string name)
    {
        var at = name.IndexOf("suit", StringComparison.Ordinal);
        var line = at > 0 ? Regex.Replace(name[..at], @"[^a-z0-9 ]", " ").Trim() : "";
        return line.Length > 0 ? Regex.Replace(line, @"\s+", " ") : null;
    }

    private static KindRule? Find(string slot, string text) =>
        text.Length == 0 ? null : Kinds.FirstOrDefault(k => k.Slots.Contains(slot) && k.Words.IsMatch(text));

    public static bool IsClothing(Garment g) =>
        Slots.ForCategory(g.Category) is "top" or "layer" or "bottom" or "dress" or "suit" or "outerwear" or "shoes" or "swim";

    // A rule matches when one piece has A and the other has B. Clashes add up; of the good pairings only the best
    // one per pair counts, so overlapping rules (shorts and athletic shorts with sneakers) don't stack.
    private sealed record PairRule(string A, string B, double Score, string? Note = null);

    private static readonly PairRule[] Rules =
    [
        // Athletic and lounge shorts: tees, hoodies, sneakers and slides. Never work boots, hiking boots, dress shoes
        // or tailoring, and not with heavy winter fabrics.
        new("athletic-shorts", "work-boots", -12),
        new("athletic-shorts", "hiking-boots", -10),
        new("athletic-shorts", "chelsea", -8),
        new("athletic-shorts", "loafers", -6),
        new("athletic-shorts", "flannel", -8),
        new("athletic-shorts", "sweater", -5),
        new("athletic-shorts", "coat", -6),
        new("athletic-shorts", "collared", -2),
        new("athletic-bottom", "dress-shoes", -12),
        new("athletic-bottom", "tailored", -10),
        new("athletic-bottom", "oxford", -3),
        new("joggers", "flannel", -6),
        new("tights", "flannel", -6),
        new("joggers", "work-boots", -5),
        new("athletic-shorts", "tee", 3, "A plain tee keeps athletic shorts easy and relaxed, which is how they're meant to be worn."),
        new("athletic-shorts", "hoodie", 3.5, "The hoodie matches the soft, sporty feel of the shorts."),
        new("athletic-shorts", "sweatshirt", 3, "The sweatshirt matches the soft, sporty feel of the shorts."),
        new("athletic-shorts", "athletic-top", 2.5, "A performance top matches the sporty build of the shorts."),
        new("athletic-shorts", "sneakers", 3, "Clean low sneakers keep athletic shorts looking put together."),
        new("athletic-shorts", "running-shoes", 2.5, "Running shoes keep it sporty from top to bottom."),
        new("athletic-shorts", "sandals", 2, "Slides or sandals keep the shorts in easy lounge mode."),
        new("athletic-shorts", "fleece", 1.5, "A fleece adds warmth without stiffening the shorts."),
        new("joggers", "hoodie", 3, "Joggers and a hoodie share the same easy, comfortable feel."),
        new("joggers", "sweatshirt", 3, "Joggers and a sweatshirt share the same easy, comfortable feel."),
        new("joggers", "tee", 2, "A tee keeps the joggers relaxed."),
        new("joggers", "sneakers", 2.5, "Clean sneakers keep joggers from looking like gym clothes."),
        new("joggers", "running-shoes", 1.5),

        // Shorts in general: light tops, low shoes. Boots and heavy layers fight them.
        new("shorts", "boots", -7),
        new("shorts", "flannel", -4),
        new("shorts", "heavy", -4),
        new("shorts", "dress-shoes", -8),
        new("shorts", "tailored", -6),
        new("shorts", "polo", 2, "A polo is the classic partner for shorts."),
        new("shorts", "linen-shirt", 2, "Linen and shorts stay cool and still look sharp."),
        new("shorts", "oxford", 1.5, "An oxford with the sleeves rolled smartens up shorts."),
        new("shorts", "tee", 2, "A tee and shorts: the easy warm-weather basic."),
        new("shorts", "loafers", 2, "Loafers with shorts look deliberate, not lazy."),
        new("shorts", "sandals", 2, "Sandals keep shorts in summer mode."),
        new("shorts", "sneakers", 2, "Low sneakers are the easiest shoe with shorts."),

        // Dress shoes and tailoring want the rest of the look to rise to meet them.
        new("dress-shoes", "tee", -5),
        new("dress-shoes", "sweats", -10),
        new("dress-shoes", "athletic-top", -10),
        new("dress-shoes", "flannel", -5),
        new("dress-shoes", "fleece", -6),
        new("dress-shoes", "jeans", -1),
        new("sweats", "tailored", -8),
        new("athletic-top", "tailored", -8),
        new("fleece", "tailored", -6),
        new("flannel", "tailored", -5),
        new("running-shoes", "tailored", -8),
        new("running-shoes", "chinos", -3),
        new("running-shoes", "oxford", -2),
        new("running-shoes", "jeans", -1.5),
        new("running-shoes", "flannel", -4),
        new("sneakers", "trousers", -3),
        new("sneakers", "tailored", -2),
        new("suit-trousers", "sneakers", -6),
        new("suit-trousers", "boots", -4),
        new("suit-trousers", "flannel", -4),
        new("suit-trousers", "breton", -4),
        new("suit-trousers", "polo", -3),
        // A suit wants a buttoned shirt under it; knit and casual tops read as a mistake.
        new("suit", "polo", -6),
        new("suit", "tee", -8),
        new("suit", "breton", -6),
        new("suit", "henley", -6),
        new("suit", "flannel", -6),
        new("suit", "sportswear", -8),
        new("suit-trousers", "tee", -6),
        new("breton", "athletic-bottom", -3),

        // Technical and work boots belong with rugged, casual clothes, not with tailoring.
        new("hiking-boots", "tailored", -8),
        new("hiking-boots", "chinos", -3),
        new("hiking-boots", "collared", -2),
        new("work-boots", "tailored", -5),
        new("sandals", "heavy", -5),
        new("sandals", "jeans", -1),
        new("jeans", "denim-jacket", -1.5),

        new("jeans", "flannel", 3, "Flannel and denim are a classic cold-weather pair."),
        new("jeans", "work-boots", 3, "Leather work boots and jeans are built for each other."),
        new("flannel", "work-boots", 2, "Flannel and leather work boots are both built for cold, rough days."),
        new("jeans", "chelsea", 2, "Chelsea boots sharpen up jeans."),
        new("jeans", "breton", 1.5, "A Breton top and jeans: a casual pairing that never dates."),
        new("jeans", "oxford", 1.5, "An oxford shirt smartens up jeans without trying too hard."),
        new("jeans", "sweater", 1.5, "A knit over jeans is easy cold-weather polish."),
        new("jeans", "tee", 1.5, "Jeans and a tee: simple and hard to get wrong."),
        new("jeans", "sneakers", 1.5, "Clean sneakers keep jeans relaxed."),
        new("jeans", "hoodie", 1),
        new("jeans", "sweatshirt", 2, "A sweatshirt over jeans is the easy weekend standard."),
        new("chinos", "sweatshirt", 1, "A sweatshirt keeps chinos relaxed."),
        new("chinos", "oxford", 2.5, "An oxford and chinos: the smart-casual standard."),
        new("chinos", "polo", 2, "A polo and chinos look neat without trying."),
        new("chinos", "loafers", 2.5, "Loafers finish chinos neatly."),
        new("chinos", "sweater", 1.5, "A knit over chinos looks polished but relaxed."),
        new("chinos", "chelsea", 1.5, "Chelsea boots give chinos a sharper edge."),
        new("chinos", "blazer", 2, "A blazer over chinos is smart without being a suit."),
        new("chinos", "sneakers", 1, "Minimal sneakers keep chinos relaxed."),
        new("chinos", "breton", 1.5, "A Breton top with chinos has an easy, coastal feel."),
        new("trousers", "dress-shirt", 2.5, "A crisp shirt suits tailored trousers."),
        new("trousers", "oxford", 1.5, "An oxford with tailored trousers is smart but not stiff."),
        new("trousers", "dress-shoes", 3, "Dress shoes finish tailored trousers properly."),
        new("trousers", "loafers", 2.5, "Loafers with tailored trousers look sharp and easy."),
        new("trousers", "sweater", 1.5, "A fine knit with trousers is quietly smart."),
        new("trousers", "blazer", 2, "The blazer and trousers make a sharp, unmatched pair."),
        new("chinos", "dress-shoes", 1.5, "Dark dress shoes take chinos to the office."),
        new("trousers", "chelsea", 2, "Chelsea boots under tailored trousers are smart and handle wet streets."),
        new("chinos", "work-boots", 1, "Leather boots give chinos some weight for a wet day."),

        // Knitwear goes over a shirt or tee, not over another heavy layer or gym kit.
        new("sweater", "oxford", 2.5, "A shirt collar sitting over the knit is the classic cold-weather layer."),
        new("sweater", "dress-shirt", 2, "A crisp shirt collar over the knit keeps the sweater office-smart."),
        new("sweater", "tee", 2, "A tee under the knit keeps the neckline soft and clean."),
        new("sweater", "blazer", 1.5, "A fine knit fits under the blazer for a cold day."),
        new("bulky-knit", "blazer", -5),
        new("sweater", "breton", -1),
        new("sweater", "polo", -1),
        new("sweater", "flannel", -3),
        new("sweater", "sweats", -5),
        new("sweater", "athletic-top", -4),
        new("sweater", "fleece", -4),

        // The coat goes with what's under it: a wool topcoat over tailoring, a shell or parka over casual clothes.
        new("tailored", "topcoat", 3, "A long, structured coat sits cleanly over tailoring, where a sporty jacket would look borrowed."),
        new("tailored", "shell", -5),
        new("tailored", "parka", -3),
        new("tailored", "denim-jacket", -4),
        new("dress-shoes", "shell", -3),
        new("dress-shoes", "parka", -2),
        new("topcoat", "athletic-bottom", -6),
        new("topcoat", "hoodie", -3),
        // A crewneck sweatshirt and a camel coat is a deliberate high-low pairing, so it isn't penalized like a hoodie.
        new("topcoat", "fleece", -3),
        new("topcoat", "sneakers", -1),
        new("shell", "jeans", 1),
        new("shell", "work-boots", 1),

        // Boat shoes and drivers: shorts, chinos and summer shirts, never tailoring or wool.
        new("boat-shoes", "shorts", 2.5, "Boat shoes with shorts are the summer weekend classic."),
        new("boat-shoes", "chinos", 1.5, "Boat shoes keep chinos in summer weekend mode."),
        new("boat-shoes", "tailored", -5),
        new("boat-shoes", "heavy", -3),

        // Skirts, dresses and blouses.
        new("pencil-skirt", "blouse", 3, "A blouse tucked into a pencil skirt is the polished classic, at the office or out to dinner."),
        new("pencil-skirt", "dress-shoes", 2.5, "Pumps lengthen the line of a pencil skirt."),
        new("pencil-skirt", "sneakers", -4),
        new("pencil-skirt", "tee", -2),
        new("blouse", "trousers", 2.5, "A blouse with tailored trousers is sharp without needing a jacket."),
        new("blouse", "jeans", 2, "A silky blouse with jeans dresses denim up without trying."),
        new("blouse", "sweater", 1.5, "A soft knit over the blouse keeps the collar in view."),
        new("blouse", "dress-shoes", 1, "Heels finish the blouse for an evening."),
        new("skirt", "flats", 2, "Flats keep the skirt easy for a full day on your feet."),
        new("skirt", "boots", 2, "Ankle boots give the skirt weight for a cooler day."),
        new("denim-skirt", "tee", 2.5, "A tucked tee and a denim skirt: an easy warm-weather pair."),
        new("denim-skirt", "sneakers", 2, "Clean sneakers keep the denim skirt casual."),
        new("denim-skirt", "sandals", 2, "Sandals and a denim skirt are made for a warm day."),
        new("denim-skirt", "dress-shoes", -4),
        new("denim-skirt", "tailored", -4),
        new("casual-dress", "sandals", 2.5, "Sandals keep the sundress light and summery."),
        new("casual-dress", "sneakers", 2, "White sneakers make the sundress easy to walk in."),
        new("casual-dress", "dress-shoes", -3),
        new("casual-dress", "heavy", -3),
        new("dressy-dress", "dress-shoes", 3, "Pumps match the dress's formality, so nothing reads as an afterthought."),
        new("dressy-dress", "topcoat", 2, "A long coat covers the dress without crushing it."),
        new("dressy-dress", "sneakers", -6),
        new("dressy-dress", "boots", -3),
        new("dress", "flats", 2, "Flats keep the dress comfortable from day into evening."),
        new("dress", "dress-shoes", 2, "Heels finish the dress properly."),
        new("dress", "sweater", 1.5, "A knit over the dress is the easy layer for a cool day."),
        new("dress", "chelsea", 1.5, "Ankle boots give the dress weight on a cooler day."),

        new("hiking-pants", "hiking-boots", 3, "Trail pants and boots are made for the same job."),
        new("hiking-boots", "fleece", 2, "Built for the outdoors, top to bottom."),
        new("hiking-boots", "shell", 2, "Built for the outdoors, top to bottom."),
    ];

    // Families that fight each other, before the specific rules. Symmetric.
    private static double FamilyClash(StyleFamily a, StyleFamily b) => (a, b) switch
    {
        _ when a == b => 0,
        (StyleFamily.Athletic, StyleFamily.Dressy) or (StyleFamily.Dressy, StyleFamily.Athletic) => -6,
        (StyleFamily.Outdoor, StyleFamily.Dressy) or (StyleFamily.Dressy, StyleFamily.Outdoor) => -5,
        (StyleFamily.Athletic, StyleFamily.Rugged) or (StyleFamily.Rugged, StyleFamily.Athletic) => -2,
        (StyleFamily.Rugged, StyleFamily.Dressy) or (StyleFamily.Dressy, StyleFamily.Rugged) => -2,
        (StyleFamily.Athletic, StyleFamily.Smart) or (StyleFamily.Smart, StyleFamily.Athletic) => -1.5,
        _ => 0,
    };

    public sealed record PairScore(double Score, double Clash, double Best, string? Note);

    public static PairScore Score(Character a, Character b)
    {
        double clash = 0, best = 0;
        string? note = null;
        foreach (var rule in Rules)
        {
            if (!(a.Has(rule.A) && b.Has(rule.B)) && !(a.Has(rule.B) && b.Has(rule.A))) continue;
            if (rule.Score < 0) clash += rule.Score;
            else if (rule.Score > best) (best, note) = (rule.Score, rule.Note);
        }
        // Suit trousers under somebody else's jacket look like a suit split up by accident; with their own jacket they're the suit.
        if (SplitSuit(a, b) || SplitSuit(b, a)) clash -= 10;
        else if (MatchedSuit(a, b) || MatchedSuit(b, a)) (best, note) = (Math.Max(best, 5), best >= 5 ? note : "The jacket and trousers are cut from the same cloth: worn together, they're the suit.");
        clash += FamilyClash(a.Family, b.Family);
        // Pieces far apart in formality look like two outfits at once.
        var gap = Math.Abs(a.Formality - b.Formality);
        if (gap > 2) clash -= (gap - 2) * 4;
        return new(clash + best, clash, best, note);
    }

    private static bool MatchedSuit(Character trousers, Character jacket) =>
        trousers.Has("suit-trousers") && jacket.Kind == "blazer"
        && trousers.Tags.Any(t => t.StartsWith("suit-line:", StringComparison.Ordinal) && jacket.Has(t));

    private static bool SplitSuit(Character trousers, Character jacket) =>
        trousers.Has("suit-trousers") && jacket.Kind == "blazer"
        && !trousers.Tags.Any(t => t.StartsWith("suit-line:", StringComparison.Ordinal) && jacket.Has(t));

    // Scores every pair of clothing pieces. Worst is the single worst clash, so one bad pairing can't hide behind
    // several good ones.
    public sealed record LookFit(double Score, double Worst, string? Note);

    public static LookFit Fit(IReadOnlyList<Garment> items, Func<Garment, Character> character)
    {
        var clothes = items.Where(IsClothing).ToList();
        double total = 0, worst = 0, bestNote = 0;
        string? note = null;
        for (var i = 0; i < clothes.Count; i++)
            for (var j = i + 1; j < clothes.Count; j++)
            {
                var pair = Score(character(clothes[i]), character(clothes[j]));
                total += pair.Score;
                worst = Math.Min(worst, pair.Clash);
                if (pair.Note is not null && pair.Best > bestNote) (bestNote, note) = (pair.Best, pair.Note);
            }
        return new(total, worst, note);
    }

    // A clash this bad means the look shouldn't be offered when anything better exists.
    public const double Clash = -6;
}
