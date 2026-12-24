using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cloakroom;

public static class IntakeSchema
{
    public static readonly string[] Steps =
    [
        "IF COL_LENGTH('Garments', 'IntakeDetails') IS NULL ALTER TABLE [Garments] ADD [IntakeDetails] nvarchar(1000) NULL",
        "IF COL_LENGTH('Garments', 'SizeQuestion') IS NULL ALTER TABLE [Garments] ADD [SizeQuestion] nvarchar(20) NULL",
    ];
}

// What the person said about a piece when adding it: their own words, a product link, and a size, fit and color if they gave them.
public sealed record IntakeHint(string? Details, string? Link, string? Size, string? Fit = null, string? Color = null);

public static partial class IntakeHints
{
    public const int MaxDetails = 1000;
    public const int MaxLink = 1000;
    public const int MaxSize = 40;
    public const int MaxColor = 60;
    public const string LinkNote = "Link you gave.";

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    // "W32 L30", "W 32 / L 30".
    [GeneratedRegex(@"\bW\s?(\d{2})\s*(?:/|x|,)?\s*L\s?(\d{2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex WaistLegPattern();

    // "UK 10", "EU 42", "US 8.5".
    [GeneratedRegex(@"\b(UK|US|EU|IT|FR|JP)\s?(\d{1,2}(?:\.5)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RegionPattern();

    // "size M", "size XL/XXL", "size: 32x30", "sz 10", "size medium".
    [GeneratedRegex(@"\b(?:size|sz)\s*[:=]?\s*(extra[\s-]?small|extra[\s-]?large|small|medium|large|(?:[2-5]XL|XXXL|XXL|XXS|XS|XL|S|M|L)(?:\s?/\s?(?:[2-5]XL|XXXL|XXL|XXS|XS|XL|S|M|L))?|\d{1,3}(?:\.5)?(?:\s?[x/]\s?\d{2})?[A-Z]{0,2}|one size)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SizePattern();

    // "32x30" or "32/30" on its own reads as waist and leg.
    [GeneratedRegex(@"\b([2-5]\d)\s?[x/]\s?([2-3]\d)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BareWaistLegPattern();

    // "Runs small" is about the brand's sizing, not how this piece fits; "not too tight" says nothing either way.
    [GeneratedRegex(@"\b(?:runs?|running|sizes?\s+run)\s+(?:a\s+(?:bit|little)\s+|slightly\s+|quite\s+)?(?:small|large|big|tight|true\s+to\s+size|narrow|wide)\b|\b(?:not|isn't|wasn't|never)\s+(?:a\s+bit\s+|too\s+)?\w+", RegexOptions.IgnoreCase)]
    private static partial Regex NotAboutFitPattern();

    [GeneratedRegex(@"\bfits?\s+(?:me\s+)?(?:really\s+|very\s+)?(?:well|great|perfectly|perfect|nicely|fine|true\s+to\s+size|like\s+a\s+glove)\b|\b(?:perfect|good|great)\s+fit\b", RegexOptions.IgnoreCase)]
    private static partial Regex FitsWellPattern();

    [GeneratedRegex(@"\b(?:too|a\s+(?:bit|little)|slightly|quite)\s+(?:small|tight|snug)\b|\bfits?\s+(?:a\s+(?:bit|little)\s+|slightly\s+)?(?:tight|snug)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TooSmallPattern();

    [GeneratedRegex(@"\b(?:too|a\s+(?:bit|little)|slightly|quite)\s+(?:big|large|loose|baggy)\b|\bfits?\s+(?:a\s+(?:bit|little)\s+|slightly\s+)?(?:loose|baggy)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TooBigPattern();

    // Reads the obvious bits without a model: a product link and a stated size. Everything else stays as their words.
    public static IntakeHint Parse(string? details, string? link = null, string? size = null, string? color = null)
    {
        var text = Clean(details, MaxDetails);
        var url = Clean(link, MaxLink);
        if (url is not null) url = SafeFetch.IsWebUrl(url, out var given) ? given.ToString() : null;
        if (url is null && text is not null)
        {
            url = UrlPattern().Matches(text).Select(m => m.Value.TrimEnd('.', ',', ')', ';', '!', '?'))
                .FirstOrDefault(u => u.Length <= MaxLink && SafeFetch.IsWebUrl(u, out _));
        }
        var words = text is null ? null : UrlPattern().Replace(text, " ");
        var stated = Clean(size, MaxSize) ?? SizeFrom(words);
        return new IntakeHint(text, url, stated, FitFrom(words), Clean(color, MaxColor)?.ToLowerInvariant());
    }

    // "Fits well" is good, "too tight" is small, "a bit baggy" is large. Mixed signals give nothing.
    public static string? FitFrom(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var said = NotAboutFitPattern().Replace(text, " ");
        var fits = new[] { ("good", FitsWellPattern()), ("small", TooSmallPattern()), ("large", TooBigPattern()) }
            .Where(f => f.Item2.IsMatch(said)).Select(f => f.Item1).ToList();
        return fits.Count == 1 ? fits[0] : null;
    }

    public static string? SizeFrom(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (WaistLegPattern().Match(text) is { Success: true } wl) return $"W{wl.Groups[1].Value} L{wl.Groups[2].Value}";
        if (SizePattern().Match(text) is { Success: true } s) return NormalizeSize(s.Groups[1].Value);
        if (RegionPattern().Match(text) is { Success: true } r) return $"{r.Groups[1].Value.ToUpperInvariant()} {r.Groups[2].Value}";
        if (BareWaistLegPattern().Match(text) is { Success: true } b) return $"{b.Groups[1].Value}x{b.Groups[2].Value}";
        return null;
    }

    private static string NormalizeSize(string raw)
    {
        var v = Regex.Replace(raw.Trim(), @"\s+", " ");
        var lower = v.ToLowerInvariant().Replace("-", " ");
        return lower switch
        {
            "small" => "S",
            "medium" => "M",
            "large" => "L",
            "extra small" or "extrasmall" => "XS",
            "extra large" or "extralarge" => "XL",
            "one size" => "One size",
            // Only the x between waist and leg is lower case; letter sizes like XXL stay upper case.
            _ => Regex.Replace(Regex.Replace(v.ToUpperInvariant(), @"\s?/\s?", "/"), @"(\d)\s?X\s?(\d)", "$1x$2"),
        };
    }

    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        return v.Length <= max ? v : v[..max];
    }

    // Puts what the person said on a new draft. Their link becomes the confirmed match, so the listing lookup reads it
    // first, exactly like a link added from a product link. Their size is their own word, so it's confirmed.
    // Returns the link's evidence row for the caller to add.
    public static Evidence? ApplyToDraft(Garment g, IntakeHint hint)
    {
        g.IntakeDetails = hint.Details;
        if (hint.Details is { } details)
        {
            g.Notes ??= details;
            // A garment word in their description beats "unknown", but stays unconfirmed: "goes with my jeans" isn't jeans.
            if (g.Category is "unknown" or "" && !g.ConfirmedFields.Contains("category")
                && Listings.CategoryFromText(UrlPattern().Replace(details, " ")) is { } category)
                g.Category = Categories.Normalize(category);
        }
        if (hint.Size is { } size && !g.ConfirmedFields.Contains("size"))
        {
            g.Size = size.Length <= MaxSize ? size : size[..MaxSize];
            g.ConfirmedFields.Add("size");
            g.Suggestions.RemoveAll(s => s.Field == "size");
        }
        // Their color says which colorway it is, so the listing lookup picks that colorway's photos.
        if (hint.Color is { } color && !g.ConfirmedFields.Contains("color"))
        {
            g.Color = color;
            g.ConfirmedFields.Add("color");
            g.Suggestions.RemoveAll(s => s.Field == "color");
        }
        // Only people set fit, so a fit already there is theirs and stays.
        if (hint.Fit is { } fit && g.Fit is null) g.Fit = fit;
        if (hint.Link is not { } url) return null;
        g.MatchStatus = "confirmed";
        g.RetailerUrl = url;
        g.MatchReason = "From your link.";
        return new Evidence
        {
            OwnerId = g.OwnerId, GarmentId = g.Id, Kind = "url", Url = url, Retailer = Listings.Clip(Listings.HostOf(url), 100),
            Status = "confirmed", Notes = LinkNote,
        };
    }
}

// "What size is it?" for drafts. It's worked out from the garment rather than stored in the single question slot,
// so a shop listing question never pushes it out and it goes away by itself once a size is known.
public static class SizeQuestions
{
    public const string Question = "What size is it?";
    public const string Dismissed = "dismissed";
    public const string Answered = "answered";
    public const string TagOption = "tag|Add a tag photo";
    public const string UnsureOption = "unsure|Not sure";

    private static readonly string[] LetterSizes = ["XS", "S", "M", "L", "XL"];
    private static readonly HashSet<string> SizedAccessories = ["belt", "ring", "hat", "cap", "beanie", "gloves", "glove", "watch"];

    // Clothes and shoes have sizes. Of the accessories, only the ones bought by size; bags and most jewelry don't.
    public static bool IsSized(string? category)
    {
        var c = (category ?? "").Trim().ToLowerInvariant();
        if (c is "" or "unknown") return false;
        var slot = Slots.ForCategory(c);
        if (slot == "bag") return false;
        if (slot != "accessory") return true;
        return Regex.Split(c, @"[^a-z]+").Any(SizedAccessories.Contains);
    }

    // Asked once intake has settled: photo labels proposed and the shop lookup finished.
    public static bool ShouldAsk(Garment g, bool intakeRunning) =>
        g.Status == GarmentStatus.Draft && string.IsNullOrWhiteSpace(g.Size) && g.SizeQuestion is null
        && !intakeRunning && g.ListingStatus != "searching" && IsSized(g.Category);

    // Options are "value|label". A size read from the tag comes first, then the usual letter sizes where they fit.
    // A tag photo is only offered when a model can read it; otherwise it would never answer the question.
    public static List<string> Options(Garment g, bool canReadTags)
    {
        var options = new List<string>();
        if (g.Suggestions.FirstOrDefault(s => s.Field == "size") is { } suggested)
            options.Add($"{suggested.Value}|{suggested.Value} ({SourceLabel(suggested.Source)})");
        if (Slots.ForCategory(g.Category) is "top" or "layer" or "outerwear" or "dress" or "swim")
            options.AddRange(LetterSizes.Where(s => !options.Any(o => o.StartsWith(s + "|", StringComparison.OrdinalIgnoreCase))).Select(s => $"{s}|{s}"));
        if (canReadTags) options.Add(TagOption);
        options.Add(UnsureOption);
        return options;
    }

    public static string SourceLabel(string? source) => source switch
    {
        "tag" => "read from the tag photo",
        "purchase" => "from the order",
        "details" => "from what you said",
        _ => "suggested",
    };

    public static object? For(Garment g, bool intakeRunning, bool canReadTags) =>
        ShouldAsk(g, intakeRunning) ? new { question = Question, options = Options(g, canReadTags) } : null;

    // Saves the person's answer. Their size is confirmed; a good fit makes it verified sizing evidence.
    // "Not sure" stops the question for this piece without touching anything else.
    public static void Answer(Garment g, string? size, string? fit, bool unsure)
    {
        if (fit is not (null or "" or "good" or "small" or "large")) throw new ArgumentException("Fit is good, small or large.");
        if (unsure)
        {
            g.SizeQuestion = Dismissed;
            return;
        }
        var value = string.IsNullOrWhiteSpace(size) ? null : size.Trim();
        if (value is null) throw new ArgumentException("Type the size, or choose Not sure.");
        if (value.Length > IntakeHints.MaxSize) throw new ArgumentException("Sizes are up to 40 characters.");
        g.Size = value;
        if (!g.ConfirmedFields.Contains("size")) g.ConfirmedFields.Add("size");
        g.Suggestions.RemoveAll(s => s.Field == "size");
        if (!string.IsNullOrEmpty(fit)) g.Fit = fit;
        g.SizeQuestion = Answered;
    }
}

// Labels from a vision model, given the photos and the person's own words. Kept free of I/O so it can be tested.
public static class LabelAi
{
    public const string SystemPrompt = """
        You label clothing for a private wardrobe app. You get photos of one garment: the front first, then any label or tag close-ups.
        The person may also say what the piece is. Their words are true: never contradict them. Only fill in what they didn't say.
        Read the size, brand, fabric and style code from a label or tag photo when one is visible. Never guess a size from the garment itself.
        Use American English: "pants", "sneakers", "sweater", "vest", "jewelry", "gray", "color".
        Answer with one JSON object and nothing else, using these keys (null when unknown):
        name (short, like "Navy linen shirt"), category (one word or two, like "shirt", "jeans", "running shoes"; for accessories the specific kind: "tie", "bow tie", "belt",
        "glasses", "sunglasses", "hat", "cap", "beanie", "scarf", "gloves", "watch", "watch band" (a spare strap or bracelet for a watch), "necklace", "bracelet", "earrings", "ring",
        "cufflinks", "pocket square", "socks" or "bag", never just "accessory"), color (one plain color name),
        pattern (solid, striped, checked, floral, printed or similar), brand, fabric, styleCode,
        size (exactly as printed on the tag), sizeSource ("tag" when read from a tag photo, "details" when the person said it, otherwise null),
        fit ("good", "small" or "large", only when the person's words say how this piece fits them, like "fits well" or "a bit tight";
        "runs small" is about the brand, so it's null. Never judge fit from the photos).
        """;

    public static string UserText(string? details, string? category) =>
        string.Join("\n", new[]
        {
            details is null ? "The person didn't say anything about it." : $"What the person said about it: \"{details}\"",
            category is null or "unknown" ? null : $"They filed it as: {category}",
        }.Where(l => l is not null));

    private static readonly string[] Fields = ["name", "category", "color", "pattern", "brand", "fabric", "styleCode"];

    // ChatGPT labels a piece from its photos before adding it. When it passed everything the model would read, set
    // by the person or ChatGPT rather than guessed, the model has nothing left to fill and intake skips it. A tag photo
    // still gets read unless its brand and size were given too.
    public static bool AlreadyLabeled(Garment g, bool hasTagPhoto)
    {
        bool Given(string field) => g.ConfirmedFields.Contains(field) && !IsBlank(g, field);
        return Given("name") && Given("category") && Given("color") && Given("pattern")
            && (!hasTagPhoto || (Given("brand") && Given("size")));
    }

    private static bool IsBlank(Garment g, string field) => field switch
    {
        "name" => string.IsNullOrWhiteSpace(g.Name),
        "category" => g.Category is "unknown" or "",
        "color" => string.IsNullOrWhiteSpace(g.Color),
        "pattern" => string.IsNullOrWhiteSpace(g.Pattern),
        "brand" => string.IsNullOrWhiteSpace(g.Brand),
        "size" => string.IsNullOrWhiteSpace(g.Size),
        _ => true,
    };

    // Fills what the person hasn't confirmed and suggests the rest. A value the person said in their own words is confirmed.
    // A size read from a tag is only ever a suggestion, so they see where it came from before it counts.
    public static void Apply(Garment g, string json, string? details)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;
        string? Read(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : null;
        // Whole words only, so "Uniqlo" is said by "my Uniqlo sweater" but "S" isn't said by "shirts".
        bool Said(string value) => details is not null
            && Regex.IsMatch(details, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(value)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase);
        static string Squash(string v) => Regex.Replace(v, @"\s+", "").ToUpperInvariant();

        foreach (var field in Fields)
        {
            if (Read(field) is not { } value) continue;
            value = Listings.Clip(value, field == "name" ? 200 : field is "category" or "pattern" ? 40 : field == "color" ? 60 : 100)!;
            var said = Said(value);
            if (field is "color" or "pattern" or "fabric") value = value.ToLowerInvariant();
            if (field == "category") value = Categories.Normalize(value);
            // "accessory" says nothing; the name usually says which one.
            if (field == "category" && value == "accessory") value = Categories.SpecificAccessory(Read("name"), details) ?? value;
            // A name the model made up is a title, so it's sentence case. One the person said stays exactly as they said it.
            if (field == "name" && !said) value = Naming.SentenceCase(value, Read("brand") ?? g.Brand);
            if (field == "category" && !g.ConfirmedFields.Contains("category") && g.Category is not ("unknown" or "")) continue;
            if (field == "name" && g.ConfirmedFields.Contains("name")) continue;
            Offer(g, field, value, said ? "details" : "photo", said);
        }

        if (Read("size") is { } size && !g.ConfirmedFields.Contains("size"))
        {
            size = Listings.Clip(size, IntakeHints.MaxSize)!;
            var source = Read("sizeSource");
            // Only a size the person actually stated counts, read the same way as without a model.
            if (source == "details" && IntakeHints.SizeFrom(details) is { } stated && Squash(stated) == Squash(size))
            {
                g.Size = size;
                g.ConfirmedFields.Add("size");
                g.Suggestions.RemoveAll(s => s.Field == "size");
            }
            else if (source == "tag")
                AutoLabels.Apply(g, "size", size, "tag");
        }

        // Fit only ever comes from the person's words, so without any there's nothing to read.
        if (details is not null && g.Fit is null && Read("fit")?.ToLowerInvariant() is "good" or "small" or "large")
            g.Fit = Read("fit")!.ToLowerInvariant();

        // Dance sneakers, climbing shoes and running shoes say what they're for, so they're tagged for it.
        Specialty.Tag(g, "photo");
    }

    private static void Offer(Garment g, string field, string value, string source, bool confirm)
    {
        var current = Current(g, field);
        if (string.Equals(current, value, StringComparison.OrdinalIgnoreCase))
        {
            if (confirm && !g.ConfirmedFields.Contains(field)) g.ConfirmedFields.Add(field);
            return;
        }
        if (confirm && !g.ConfirmedFields.Contains(field))
        {
            // The person said it, so it's theirs rather than filled in.
            AutoLabels.Set(g, field, value);
            AutoLabels.Confirmed(g, field);
            g.Suggestions.RemoveAll(s => s.Field == field);
            g.ConfirmedFields.Add(field);
            return;
        }
        AutoLabels.Apply(g, field, value, source, 0.7);
    }

    private static string? Current(Garment g, string field) => field switch
    {
        "name" => g.Name, "category" => g.Category, "color" => g.Color, "pattern" => g.Pattern,
        "brand" => g.Brand, "fabric" => g.Fabric, "styleCode" => g.StyleCode, _ => null,
    };
}

// Names Cloakroom makes up are shown as titles, so they're sentence case: "Blue and white striped oxford shirt" rather
// than "blue and white striped oxford shirt". Brand names keep the spelling they were given, like "J.Crew".
// Names the person typed never come through here.
public static class Naming
{
    private static readonly HashSet<string> Small = ["a", "an", "and", "or", "of", "with", "in", "on", "for", "the", "to", "by"];

    public static string SentenceCase(string? name, string? brand = null)
    {
        var words = (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return "";
        var brandWords = (brand ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // "Blue And White Oxford Shirt" is title case: every word is capitalised apart from small joining words.
        static bool Capitalised(string w) => w.Length > 1 && char.IsUpper(w[0]) && w.Skip(1).All(c => !char.IsLetter(c) || char.IsLower(c));
        var lettered = words.Where(w => w.Any(char.IsLetter) && !brandWords.Contains(w)).ToList();
        var titleCase = lettered.Count > 1 && lettered.All(w => Capitalised(w) || Small.Contains(w)) && lettered.Count(Capitalised) > 1;
        if (titleCase)
        {
            for (var i = 1; i < words.Length; i++)
                if (Capitalised(words[i]) && !brandWords.Contains(words[i])) words[i] = words[i].ToLowerInvariant();
        }

        var first = words[0];
        // "iPhone case" and "eBay find" keep their own capitals.
        if (first.Length > 0 && char.IsLower(first[0]) && !first.Skip(1).Any(char.IsUpper))
            words[0] = char.ToUpperInvariant(first[0]) + first[1..];
        return string.Join(' ', words);
    }

    // The rule-based name when nothing better is known, like "Navy striped shirt".
    public static string Default(Garment g)
    {
        var parts = new[] { g.Color, g.Pattern is "solid" ? null : g.Pattern, g.Category is "unknown" ? "garment" : Categories.Normalize(g.Category) }
            .Where(p => !string.IsNullOrWhiteSpace(p));
        var name = SentenceCase(string.Join(' ', parts), g.Brand);
        return name.Length == 0 ? "Untitled garment" : name;
    }
}
