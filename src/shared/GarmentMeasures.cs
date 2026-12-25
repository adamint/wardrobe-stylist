using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cloakroom;

// What a kind of garment is measured by and what its size label means. Names are a garment's own flat measurements
// for the size the person owns, as a retailer's size chart lists them. Required ones drive the "missing measurements"
// to-do; when SizeIsEnough, a size label alone (52-18-145 glasses, a 34 belt) is enough to stop asking.
public sealed record GarmentMeasureGuide(string[] Names, string[] Required, string SizeMeaning, string SizeExample, bool SizeIsEnough = false,
    Func<string, string?>? Decode = null, string SizeWord = "size")
{
    // "size 40R (chest 40 in, regular length)": the label in the category's own terms.
    public string? SizePhrase(string? size)
    {
        if (string.IsNullOrWhiteSpace(size)) return null;
        var s = size.Trim();
        var meaning = Decode?.Invoke(s);
        var label = SizeWord.Length == 0 ? s : $"{SizeWord} {s}";
        return meaning is null ? label : $"{label} ({meaning})";
    }
}

public static class GarmentMeasures
{
    private static readonly string[] None = [];
    private const string Letter = "A letter size, like S, M or L.";

    private static readonly Regex NeckSleeve = new(@"^(\d{2}(?:\.5)?)\s*/\s*(\d{2}(?:\s*/\s*\d{2})?)$", RegexOptions.Compiled);
    private static readonly Regex ChestLength = new(@"^(\d{2})\s*(S|R|L|XL)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WaistInseam = new(@"^W?\s*(\d{2})\s*(?:[xX×/]|L)\s*(\d{2})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Waist = new(@"^W?\s*(\d{2})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Frame = new(@"^(\d{2})\s*[-–□ ]\s*(\d{2})\s*[-– ]\s*(\d{3})$", RegexOptions.Compiled);

    private static string? DecodeShirt(string s) =>
        NeckSleeve.Match(s) is { Success: true } m ? $"neck {m.Groups[1].Value} in, sleeve {Regex.Replace(m.Groups[2].Value, @"\s", "")} in" : null;

    private static string? DecodeJacket(string s) =>
        ChestLength.Match(s) is { Success: true } m
            ? $"chest {m.Groups[1].Value} in, {m.Groups[2].Value.ToUpperInvariant() switch { "S" => "short", "L" => "long", "XL" => "extra long", _ => "regular" }} length"
            : null;

    private static string? DecodePants(string s) =>
        WaistInseam.Match(s) is { Success: true } m ? $"waist {m.Groups[1].Value} in, inseam {m.Groups[2].Value} in"
        : Waist.Match(s) is { Success: true } w ? $"waist {w.Groups[1].Value} in" : null;

    private static string? DecodeSuit(string s)
    {
        var parts = s.Split(['/', ','], 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && DecodeJacket(parts[0]) is { } jacket)
            return Waist.Match(parts[1]) is { Success: true } w ? $"jacket {jacket}; trousers waist {w.Groups[1].Value} in" : $"jacket {jacket}";
        return DecodeJacket(s) is { } only ? $"jacket {only}" : null;
    }

    private static readonly GarmentMeasureGuide Shirt = new(["length", "chest", "shoulder", "sleeve"], ["length", "chest"],
        "A letter size, or neck and sleeve in inches: 15.5/33 is a 15.5 in neck and a 33 in sleeve.", "M or 15.5/33", Decode: DecodeShirt);
    private static readonly GarmentMeasureGuide Knit = new(["length", "chest", "shoulder", "sleeve"], ["length", "chest"], Letter, "M");
    private static readonly GarmentMeasureGuide Jacket = new(["back length", "chest", "shoulder", "sleeve"], ["back length", "chest"],
        "A letter size, or chest in inches plus length: 40R is a 40 in chest in regular length (S short, L long).", "40R or M", Decode: DecodeJacket);
    private static readonly GarmentMeasureGuide Shell = new(["back length", "chest", "shoulder", "sleeve"], ["back length", "chest"], Letter, "M");
    private static readonly GarmentMeasureGuide Pants = new(["waist", "inseam", "rise", "leg opening"], ["waist", "inseam"],
        "Waist by inseam in inches (32x30 is a 32 in waist and 30 in inseam), or a letter size.", "32x30", Decode: DecodePants);
    private static readonly GarmentMeasureGuide Shorts = new(["waist", "inseam", "rise", "leg opening"], ["waist", "inseam"],
        "The waist in inches (32), or a letter size.", "32 or M", Decode: DecodePants);
    private static readonly GarmentMeasureGuide SportShorts = new(["waist", "inseam"], ["inseam"], "A letter size, or the waist in inches.", "M", Decode: DecodePants);
    private static readonly GarmentMeasureGuide Tights = new(["waist", "inseam"], ["waist", "inseam"], Letter, "M");
    private static readonly GarmentMeasureGuide Shoes = new(["width"], None,
        "The shoe size with its system and width, like US 10.5 D (D regular, 2E wide).", "US 10.5 D", SizeWord: "shoe size");
    private static readonly GarmentMeasureGuide Swim = new(["waist", "inseam"], None, "A letter size, or the waist in inches for trunks.", "M or 32", Decode: DecodePants);
    private static readonly GarmentMeasureGuide Hat = new(["head"], ["head"],
        "A letter size, a fitted size like 7 1/4, or one size.", "7 1/4 or M", SizeIsEnough: true);
    private static readonly GarmentMeasureGuide Eyewear = new(["lens width", "bridge width", "temple length", "lens height"], ["lens width"],
        "Lens width, bridge and temple length in millimeters: 52-18-145 is 52 mm lenses, an 18 mm bridge and 145 mm temples.", "52-18-145",
        SizeIsEnough: true, Decode: s => Frame.Match(s) is { Success: true } m
            ? $"{m.Groups[1].Value} mm lenses, {m.Groups[2].Value} mm bridge, {m.Groups[3].Value} mm temples" : null, SizeWord: "");
    private static readonly GarmentMeasureGuide Plain = new(None, None, "Any size label it has, or one size.", "One size");

    // One entry for each of Slots.KnownCategories.
    public static readonly IReadOnlyDictionary<string, GarmentMeasureGuide> ByCategory = new Dictionary<string, GarmentMeasureGuide>
    {
        ["shirt"] = Shirt, ["blouse"] = Shirt, ["long sleeve shirt"] = Knit, ["running shirt"] = Knit, ["athletic top"] = Knit,
        ["bike jersey"] = Knit, ["jersey"] = Knit, ["top"] = Knit, ["t-shirt"] = Knit, ["tee"] = Knit, ["polo"] = Knit,
        ["sweater"] = Knit, ["knitwear"] = Knit, ["fleece"] = Knit, ["hoodie"] = Knit, ["sweatshirt"] = Knit, ["cardigan"] = Knit,
        ["jacket"] = Jacket, ["coat"] = Jacket, ["blazer"] = Jacket, ["suit jacket"] = Jacket, ["parka"] = Jacket,
        ["rain jacket"] = Shell, ["running jacket"] = Shell,
        ["vest"] = new(["length", "chest"], ["length", "chest"], Letter + " Tailored vests may use the chest in inches, like 40.", "M or 40"),
        ["pants"] = Pants, ["trousers"] = Pants, ["slacks"] = Pants, ["chinos"] = Pants, ["jeans"] = Pants, ["suit pants"] = Pants,
        ["sweatpants"] = new(["waist", "inseam", "rise", "leg opening"], ["inseam"], Letter, "M"),
        ["joggers"] = new(["waist", "inseam", "rise", "leg opening"], ["inseam"], Letter, "M"),
        ["shorts"] = Shorts,
        ["running shorts"] = SportShorts, ["athletic shorts"] = SportShorts, ["bike shorts"] = SportShorts,
        ["leggings"] = Tights, ["running tights"] = Tights,
        ["tights"] = new(["waist", "inseam"], None, "A letter size or a height and weight band from the pack.", "M"),
        ["skirt"] = new(["waist", "length"], ["waist", "length"], "A letter size, a numeric size like 8, or the waist in inches.", "M or 8"),
        ["dress"] = new(["length", "chest", "waist"], ["length", "chest"], "A letter size or a numeric size like 8.", "M or 8"),
        ["jumpsuit"] = new(["length", "chest", "waist", "inseam"], ["length", "chest"], "A letter size or a numeric size like 8.", "M or 8"),
        ["suit"] = new(["jacket length", "chest", "shoulder", "sleeve", "waist", "inseam"], ["jacket length", "chest", "waist"],
            "The jacket's chest and length plus the trousers' waist: 40R / 34 is a 40 in regular jacket with 34 in waist trousers.", "40R / 34", Decode: DecodeSuit),
        ["swimsuit"] = Swim, ["swimwear"] = Swim,
        ["sneakers"] = Shoes, ["boots"] = Shoes, ["loafers"] = Shoes, ["heels"] = Shoes, ["sandals"] = Shoes, ["shoes"] = Shoes,
        ["running shoes"] = Shoes, ["hiking boots"] = Shoes,
        ["bag"] = new(["width", "height", "depth"], None, "Bags rarely have a size; leave it blank or use the shop's name for it.", "Medium"),
        ["belt"] = new(["length", "width"], ["length"], "The waist it's made for in inches: a 34 belt fits a 34 in waist.", "34", SizeIsEnough: true,
            Decode: s => Waist.Match(s) is { Success: true } m ? $"fits a {m.Groups[1].Value} in waist" : null),
        ["tie"] = new(["width", "length"], None, "Usually one size; extra long ties say so.", "One size"),
        ["bow tie"] = new(["neck range"], None, "The neck range it adjusts to, like 14-18 in.", "14-18 in"),
        ["pocket square"] = Plain, ["cufflinks"] = Plain, ["earrings"] = Plain, ["jewelry"] = Plain,
        ["socks"] = new(None, None, "A letter size or the shoe sizes they fit, like 8-12.", "M or 8-12"),
        ["scarf"] = new(["length", "width"], None, "Usually one size.", "One size"),
        ["hat"] = Hat, ["cap"] = Hat, ["beanie"] = Hat,
        ["gloves"] = new(["hand", "length"], ["hand"], "A letter size, or the hand's circumference in inches, like 8.5.", "M or 8.5", SizeIsEnough: true),
        ["watch"] = new(["case diameter", "case thickness", "lug width"], ["case diameter"], "The case diameter, like 40 mm.", "40 mm", SizeIsEnough: true, SizeWord: "case"),
        ["watch band"] = new(["width", "wrist range"], ["width"], "The lug width it fits and the wrists it fits, like 20 mm, 6-8 in.", "20 mm", SizeIsEnough: true),
        ["sunglasses"] = Eyewear, ["glasses"] = Eyewear,
        ["necklace"] = new(["length"], None, "The chain length, like 20 in.", "20 in"),
        ["bracelet"] = new(["length"], None, "The length or wrist size, like 7.5 in or M.", "7.5 in"),
        ["ring"] = new(None, None, "The ring size, like US 10.", "10", SizeWord: "ring size"),
    };

    private static readonly IReadOnlyDictionary<string, GarmentMeasureGuide> BySlot = new Dictionary<string, GarmentMeasureGuide>
    {
        ["top"] = Knit, ["layer"] = Knit, ["outerwear"] = Shell, ["bottom"] = Pants, ["dress"] = ByCategory["dress"], ["suit"] = ByCategory["suit"],
        ["shoes"] = Shoes, ["swim"] = Swim, ["bag"] = ByCategory["bag"], ["accessory"] = Plain,
    };

    // The known category a free-text one reads as ("wool overcoat" is a coat, "eyeglasses" are glasses), or null.
    public static string? KnownCategory(string? category)
    {
        var c = Categories.Normalize(category);
        if (ByCategory.ContainsKey(c)) return c;
        return Listings.CategoryFromText(c) ?? Categories.SpecificAccessory(c);
    }

    public static GarmentMeasureGuide For(string? category) =>
        KnownCategory(category) is { } known && ByCategory.TryGetValue(known, out var guide) ? guide : BySlot[Slots.ForCategory(category ?? "")];

    public static bool Has(IEnumerable<GarmentMeasurement> measurements, string name) =>
        measurements.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Value));

    // Counts toward "missing measurements" when the kind has required ones and none of them is saved, unless a size label
    // already says enough for it.
    public static bool Missing(Garment g)
    {
        var guide = For(g.Category);
        if (guide.Required.Length == 0) return false;
        if (guide.SizeIsEnough && !string.IsNullOrWhiteSpace(g.Size)) return false;
        return !guide.Required.Any(r => Has(g.Measurements, r));
    }

    public static string Placeholder(string name) => name switch
    {
        "lens width" => "e.g. 52 mm", "bridge width" => "e.g. 18 mm", "temple length" => "e.g. 145 mm", "lens height" => "e.g. 42 mm",
        "case diameter" => "e.g. 40 mm", "case thickness" => "e.g. 11 mm", "lug width" => "e.g. 20 mm",
        "wrist range" => "e.g. 6-8 in", "neck range" => "e.g. 14-18 in", "head" => "e.g. 22.5 in", "hand" => "e.g. 8.5 in",
        "back length" or "jacket length" => "e.g. 30 in", "length" => "e.g. 28 in", "inseam" => "e.g. 30 in", "rise" => "e.g. 10 in",
        "leg opening" => "e.g. 7.5 in", "width" => "e.g. 1.4 in", "sleeve" => "e.g. 25 in", "shoulder" => "e.g. 18 in",
        "chest" => "e.g. 21 in", "waist" => "e.g. 32 in",
        _ => "e.g. 10 in",
    };

    // "back length 33 in, sleeve 25 in" in the guide's order, for the try-on prompt.
    public static string? Describe(string? category, IEnumerable<GarmentMeasurement>? measurements)
    {
        var saved = (measurements ?? []).Where(m => !string.IsNullOrWhiteSpace(m.Name) && !string.IsNullOrWhiteSpace(m.Value)).ToList();
        if (saved.Count == 0) return null;
        var order = For(category).Names.ToList();
        var parts = saved
            .OrderBy(m => order.FindIndex(n => n.Equals(m.Name, StringComparison.OrdinalIgnoreCase)) is var i && i < 0 ? int.MaxValue : i)
            .Select(m => $"{m.Name.Trim().ToLowerInvariant()} {m.Value.Trim()}");
        return string.Join(", ", parts);
    }

    // Replaces the list from a form or tool call. A value sent back unchanged keeps where it came from, so an untouched
    // value from the shop's size chart still says so.
    public static List<GarmentMeasurement> Replace(IEnumerable<GarmentMeasurement> current, IEnumerable<Measurement> input) =>
        input.Where(m => !string.IsNullOrWhiteSpace(m.Name) && !string.IsNullOrWhiteSpace(m.Value))
            .GroupBy(m => m.Name.Trim().ToLowerInvariant())
            .Select(g =>
            {
                var name = g.Key[..Math.Min(40, g.Key.Length)];
                var value = g.Last().Value.Trim();
                value = value[..Math.Min(60, value.Length)];
                var kept = current.FirstOrDefault(c => c.Name == name && c.Value == value);
                return new GarmentMeasurement { Name = name, Value = value, Source = kept?.Source };
            })
            .Take(20).ToList();
}

// Reads one size's row from a shop page's size chart with a text model. Only numbers that are on the page are kept.
public static class SizeChartReading
{
    public const string System =
        "You read a clothing size chart from a shop page. Return JSON {\"measurements\":[{\"name\":\"...\",\"value\":\"...\"}]} " +
        "with the garment's own measurements for the one size asked about. Use only the measurement names asked for, and only values " +
        "the chart states for that size, with their unit (for example \"28 in\" or \"71 cm\"). If the chart lists body measurements " +
        "(the wearer's chest or waist, not the garment's), or has no row for that size, or the size is ambiguous, return an empty list. " +
        "Never estimate or convert.";

    public static object Prompt(string category, string size, GarmentMeasureGuide guide, IReadOnlyCollection<string> names, string chart) => new
    {
        category,
        size,
        sizeMeaning = guide.SizeMeaning,
        names,
        chart,
    };

    public static List<GarmentMeasurement> Parse(string? json, IReadOnlyCollection<string> wanted, string chart)
    {
        var found = new List<GarmentMeasurement>();
        if (string.IsNullOrWhiteSpace(json)) return found;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("measurements", out var list) || list.ValueKind != JsonValueKind.Array) return found;
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = Text(item, "name")?.Trim().ToLowerInvariant();
                var value = Text(item, "value")?.Trim();
                if (name is null || value is null or { Length: 0 or > 60 }) continue;
                if (!wanted.Contains(name, StringComparer.OrdinalIgnoreCase) || found.Any(f => f.Name == name)) continue;
                if (!OnPage(value, chart)) continue;
                found.Add(new GarmentMeasurement { Name = name, Value = value, Source = "listing" });
            }
        }
        catch (JsonException) { }
        return found;
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Every number in the value has to appear in the chart, so a guessed or converted value is dropped.
    private static bool OnPage(string value, string chart)
    {
        var numbers = Regex.Matches(value, @"\d+(?:[.,]\d+)?").Select(m => m.Value).ToList();
        if (numbers.Count == 0) return false;
        var onPage = Regex.Matches(chart, @"\d+(?:[.,]\d+)?").Select(m => m.Value.Replace(',', '.')).ToHashSet();
        return numbers.All(n => onPage.Contains(n.Replace(',', '.')));
    }
}
