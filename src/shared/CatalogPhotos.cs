using System.Text;
using System.Text.Json;

namespace Cloakroom;

// The catalog photo pipeline's decisions, kept free of I/O so they can be tested: how each kind of item is styled,
// which photos the edit works from, what the image model is asked for, and when a result is good enough to show.
public static class CatalogMethod
{
    // An image model redrew the item from the references and the result passed the checks.
    public const string Generated = "generated";
    // The shop's own product photo, placed on the house background. Nothing generated.
    public const string Shop = "shop";
    // The person's photo with the background removed, without an image model. Labeled as such, never as a catalog photo,
    // and never approved on its own.
    public const string Cleanup = "cleanup";

    // Notes of the old framed edits that kept the photo's own background inside a matte. Those are never catalog photos.
    public static readonly string[] FramedNotes = ["background was kept", "Kept the original background", "Your photo with its background kept"];

    public static bool IsFramed(string? notes) => notes is not null && FramedNotes.Any(n => notes.Contains(n, StringComparison.OrdinalIgnoreCase));

    // Made by the pipeline and passed its checks, so it becomes the garment's photo without asking.
    public static bool AutoApproves(string? method) => method is Generated or Shop;

    // The thumbnail flattened onto white, for places that show transparency badly.
    public static string FlatView(Guid revisionId) => $"{revisionId}:flat";
}

public static class CatalogSchema
{
    public static readonly string[] Steps =
    [
        "IF COL_LENGTH('Revisions', 'Method') IS NULL ALTER TABLE [Revisions] ADD [Method] nvarchar(20) NULL",
        "IF COL_LENGTH('Revisions', 'SourceAssetId') IS NULL ALTER TABLE [Revisions] ADD [SourceAssetId] uniqueidentifier NULL",
        "IF COL_LENGTH('Jobs', 'Stage') IS NULL ALTER TABLE [Jobs] ADD [Stage] nvarchar(60) NULL",
        "IF COL_LENGTH('Jobs', 'Progress') IS NULL ALTER TABLE [Jobs] ADD [Progress] int NULL",
        "IF COL_LENGTH('Garments', 'CatalogNeeded') IS NULL ALTER TABLE [Garments] ADD [CatalogNeeded] bit NOT NULL CONSTRAINT [DF_Garments_CatalogNeeded] DEFAULT 0 WITH VALUES",
        "IF COL_LENGTH('Garments', 'AutoFilled') IS NULL ALTER TABLE [Garments] ADD [AutoFilled] nvarchar(max) NULL CONSTRAINT [DF_Garments_AutoFilled] DEFAULT N'[]' WITH VALUES",
    ];
}

public sealed record CatalogStyle(string Key, string Styling, string Size, bool Accessory);

public static class CatalogStyles
{
    // Declared before Table, which reads it during static initialization.
    private static readonly CatalogStyle Band = new("watch band", "The band on its own with no watch attached, laid flat and closed in a smooth loop, seen from slightly above with the lug ends or connectors at the top. Keep the real material, stitching, holes and hardware; don't add a watch case.", "1024x1024", true);

    private static readonly (string[] Words, CatalogStyle Style)[] Table =
    [
        (["tie", "ties", "bowtie"], new("tie", "Roll the tie into a neat, tight spiral lying flat, seen from directly above, with the wide tip finishing on the outside so the fabric and any pattern show.", "1024x1024", true)),
        (["glasses", "sunglasses", "eyeglasses", "spectacles"], new("glasses", "The glasses standing upright with the temples open, seen from the front and slightly to one side and above, lenses clean.", "1536x1024", true)),
        (["shoe", "shoes", "boot", "boots", "sneaker", "sneakers", "sandal", "sandals", "loafer", "loafers", "oxfords", "trainers", "heels", "slippers", "mules", "clogs"], new("shoes", "Show the matching pair side by side, both pointing to the left, seen from the side at a slight three-quarter angle from above, laces tied neatly.", "1536x1024", false)),
        (["necklace", "necklaces", "pendant", "chain", "locket", "choker"], new("necklace", "The necklace laid flat, clasp closed, the chain in a smooth symmetric loop or V, with the pendant or focal point centered at the bottom and facing up. Keep the real chain thickness and link pattern; don't add a pendant that isn't there.", "1024x1024", true)),
        (["ring", "rings", "signet"], new("ring", "The ring standing upright, seen from the front at a slight angle from above so the face or stone and the band both show. If it's a set, stand them side by side. Keep the real metal color, finish and band width.", "1024x1024", true)),
        (["earrings", "earring", "studs", "hoops"], new("earrings", "The pair side by side, facing the camera and mirrored, posts or hooks at the top.", "1024x1024", true)),
        (["bracelet", "bracelets", "bangle", "bangles"], new("bracelet", "The bracelet closed and laid flat in a round or oval loop, clasp at the back, seen from slightly above so its face shows.", "1024x1024", true)),
        (["cufflinks", "cufflink"], new("cufflinks", "The pair side by side, faces up toward the camera, backs hidden.", "1024x1024", true)),
        (["watchband", "watchbands"], Band),
        (["watch"], new("watch", "The watch lying flat with the strap closed in a smooth loop behind the case, dial facing up toward the camera and upright.", "1024x1024", true)),
        (["belt"], new("belt", "The belt coiled into a neat loose spiral lying flat, buckle on the outside and on top.", "1024x1024", true)),
        (["cap", "hat", "beanie", "toque"], new("hat", "The hat standing upright as if worn, front facing the camera at a slight three-quarter angle, crown full and not flattened.", "1024x1024", true)),
        (["socks"], new("socks", "The pair laid flat side by side, heels facing the same way, smooth and unstretched.", "1024x1024", true)),
        (["gloves", "mittens"], new("gloves", "The pair laid flat side by side, palms down, fingers straight and slightly apart.", "1024x1024", true)),
        (["scarf"], new("scarf", "The scarf folded lengthwise and laid in a neat, gentle S-shape so both ends and any fringe show.", "1024x1536", false)),
        (["shorts", "trunks", "swimwear"], new("shorts", "Laid flat front side up, legs side by side and straight, waistband straight across the top. If the shorts have a drawcord, tie it neatly with its ends as in the references (no added tips or aglets); never add one.", "1024x1024", false)),
        (["pants", "trousers", "jeans", "chinos", "joggers", "sweatpants", "tights", "leggings", "slacks"], new("pants", "Laid flat front side up, legs straight and side by side, waistband straight across the top, the full length in frame.", "1024x1536", false)),
        (["shirt", "oxford", "flannel", "poplin", "blouse", "overshirt"], new("shirt", "Laid flat front side up, buttoned all the way to the collar, pressed, collar crisp and symmetric, sleeves laid straight down along both sides of the body.", "1024x1536", false)),
        (["jacket", "coat", "blazer", "parka", "shell", "suit", "topcoat", "vest", "gilet", "fleece", "anorak", "windbreaker"], new("outerwear", "Laid flat front side up, closed (zipped or buttoned), collar and lapels symmetric, sleeves laid straight down along both sides of the body.", "1024x1536", false)),
        (["t-shirt", "tee", "polo", "sweater", "hoodie", "sweatshirt", "cardigan", "jumper", "top", "tank", "henley", "turtleneck", "pullover"], new("top", "Laid flat front side up, symmetric, sleeves laid straight down along both sides of the body, hem straight.", "1024x1536", false)),
    ];

    public static readonly CatalogStyle Default = new("default", "Laid flat front side up, symmetric, any sleeves laid straight down along both sides of the body, hem straight.", "1024x1536", false);

    // The name decides first: a piece labeled "chinos" that's named "Ponto Shorts" is shorts. Words split on spaces only,
    // so "tie-dye" and "t-shirt" stay whole words and don't read as a tie or a shirt.
    public static CatalogStyle For(string? category, string? name)
    {
        // "Apple Watch sport loop" and "watch strap" would otherwise read as a watch.
        if (Categories.SpecificAccessory(name, category) == "watch band" || Categories.Same(category, "watch band")) return Band;
        foreach (var text in new[] { name, category })
        {
            var words = Words(text);
            foreach (var (keys, style) in Table)
                if (words.Overlaps(keys)) return style;
        }
        return Default;
    }

    private static HashSet<string> Words(string? text) =>
        (text ?? "").ToLowerInvariant().Split([' ', ',', '/', '(', ')', '&'], StringSplitOptions.RemoveEmptyEntries).ToHashSet();
}

public enum ReferenceKind { Unknown, Product, OnModel, Lifestyle, Detail, Label, NotGarment }

// One photo the edit could work from. Shop photos come from the confirmed listing; the rest are the person's own.
public sealed record CatalogCandidate(Guid AssetId, bool Shop, int Width, int Height, bool Original = false,
    ReferenceKind Kind = ReferenceKind.Unknown, bool? Matches = null, bool PlainBorder = false)
{
    public int LongSide => Math.Max(Width, Height);
}

public static class CatalogReferences
{
    public const int MaxReferences = 3;

    // Exact product on a plain background beats the person's own photo, which beats anything on a person.
    // A shop photo of a different colorway, a tag close-up or something that isn't the garment is never used.
    public static int Score(CatalogCandidate c)
    {
        if (c.Kind is ReferenceKind.Label or ReferenceKind.NotGarment || c.Matches == false) return 0;
        return c.Kind switch
        {
            ReferenceKind.Product => c.Shop ? (c.Matches == true ? 100 : 85) : 90,
            ReferenceKind.OnModel => c.Shop ? 55 : 60,
            ReferenceKind.Lifestyle => 30,
            ReferenceKind.Detail => 20,
            _ => c.Shop ? (c.PlainBorder ? 85 : 50) : (c.Original ? 75 : 70),
        };
    }

    public static List<CatalogCandidate> Rank(IEnumerable<CatalogCandidate> candidates)
    {
        var list = candidates.ToList();
        // Next to the owner's photo, a shop photo counts only once it's confirmed to show the same colorway;
        // listings often default to another color. Without an own photo, the confirmed listing is all there is.
        var hasOwn = list.Any(c => !c.Shop);
        var picked = new List<CatalogCandidate>();
        foreach (var c in list.Where(c => Score(c) > 0 && !(hasOwn && c.Shop && c.Matches != true)).OrderByDescending(Score).ThenByDescending(c => (long)c.Width * c.Height))
        {
            // One close-up is useful for texture; more crowd out the photos that show the whole piece.
            if (c.Kind == ReferenceKind.Detail && picked.Any(p => p.Kind == ReferenceKind.Detail)) continue;
            picked.Add(c);
            if (picked.Count == MaxReferences) break;
        }
        return picked;
    }

    // The photo whose garment color the result is held to: an official packshot of the same colorway first, then the owner's
    // own photo (white-balanced, since phone photos carry the room's light), then the confirmed listing when that's all there is.
    public static CatalogCandidate? ColorTarget(IReadOnlyList<CatalogCandidate> ranked) =>
        ranked.FirstOrDefault(IsOfficial)
        ?? ranked.FirstOrDefault(c => !c.Shop && c.Original)
        ?? ranked.FirstOrDefault(c => !c.Shop)
        ?? ranked.FirstOrDefault();

    private static readonly string[] Neutrals = ["gray", "grey", "black", "white", "charcoal", "silver", "graphite"];
    private static readonly string[] Hues = ["green", "blue", "navy", "brown", "taupe", "beige", "tan", "khaki", "olive", "cream", "oatmeal",
        "ivory", "sand", "stone", "warm", "red", "pink", "purple", "yellow", "orange", "teal", "mauve", "camel"];

    // A color name with no hue, like "heather gray" or "black", but not "blue-gray" or "warm gray".
    public static bool IsNeutralColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return false;
        var words = color.ToLowerInvariant().Split([' ', '-', '/', ','], StringSplitOptions.RemoveEmptyEntries);
        return words.Any(w => Neutrals.Contains(w)) && !words.Any(w => Hues.Any(w.Contains));
    }

    // A shop photo of the item alone, confirmed to be the same colorway.
    public static bool IsOfficial(CatalogCandidate c) =>
        c.Shop && c.Matches == true && (c.Kind == ReferenceKind.Product || (c.Kind == ReferenceKind.Unknown && c.PlainBorder));

    public const string ClassifyPrompt = """
        You sort photos of one clothing item for a wardrobe catalog. Image 1 is the owner's own photo when they took one; the rest may be from a shop.
        For each image, say what it shows:
        "product": the item alone, on a plain background or as a flat lay or ghost mannequin.
        "on_model": worn by a person.
        "lifestyle": in a styled scene with other things around it.
        "detail": a close-up of part of the item.
        "label": a tag, care label or size label.
        "not_garment": something else, like a logo, a size chart or a different product.
        Also say whether each image shows the same item in the same color and pattern as image 1 ("matches": true or false, or null when unsure).
        Shops often show a different colorway of the same product; that's false. Heathered and solid versions of a color are different colorways.
        Answer in JSON: {"images": [{"index": 1, "kind": "...", "matches": true}]}.
        """;

    // Fills in kind and color match from the classifier's answer. Anything unreadable leaves the candidate as it was.
    public static List<CatalogCandidate> Apply(IReadOnlyList<CatalogCandidate> candidates, string json)
    {
        var result = candidates.ToList();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array) return result;
            foreach (var item in images.EnumerateArray())
            {
                if (!item.TryGetProperty("index", out var idx) || !idx.TryGetInt32(out var index) || index < 1 || index > result.Count) continue;
                var kind = item.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? ParseKind(k.GetString()) : ReferenceKind.Unknown;
                bool? matches = item.TryGetProperty("matches", out var m) && m.ValueKind is JsonValueKind.True or JsonValueKind.False ? m.GetBoolean() : null;
                var c = result[index - 1];
                // The owner's photo is the item by definition; only the shop's photos can fail to match it.
                result[index - 1] = c with { Kind = kind, Matches = c.Original ? true : matches };
            }
        }
        catch (JsonException) { }
        return result;
    }

    private static ReferenceKind ParseKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "product" => ReferenceKind.Product,
        "on_model" or "on-model" or "model" => ReferenceKind.OnModel,
        "lifestyle" => ReferenceKind.Lifestyle,
        "detail" => ReferenceKind.Detail,
        "label" => ReferenceKind.Label,
        "not_garment" => ReferenceKind.NotGarment,
        _ => ReferenceKind.Unknown,
    };
}

public sealed record CatalogItem(string Category, string? Name, string? Color, string? Pattern, string? Brand, string Presentation = "flat");

public enum CatalogRoute { Generate, Shop, Cleanup, Unavailable }

public static class CatalogPlan
{
    // A shop photo used as is has to be sharp at the catalog size. Smaller ones (an archived page's 440 px image) are redrawn instead.
    public const int MinShopSide = 1000;

    public const string RedoInstruction = "Redo catalog photo";

    private static readonly string[] Stock = ["", "initial catalog edit", "redo catalog photo", "switch to a flat lay", "switch to a shaped presentation", "use the shop's photo"];

    public static bool IsRedo(string? instruction) => string.Equals((instruction ?? "").Trim(), RedoInstruction, StringComparison.OrdinalIgnoreCase);

    // Requests that don't ask for anything specific, so a clean shop photo already answers them.
    public static bool IsStock(string? instruction) => Stock.Contains((instruction ?? "").Trim().TrimEnd('.').ToLowerInvariant());

    public static bool IsUsableShopPhoto(CatalogCandidate c, bool hasOwnPhoto) =>
        c.Shop && c.Matches != false && (c.Kind == ReferenceKind.Product || (c.Kind == ReferenceKind.Unknown && c.PlainBorder))
        // Without the owner's photo there's nothing to compare colorways against, so the confirmed listing stands.
        && (c.Matches == true || !hasOwnPhoto);

    public static CatalogRoute Choose(CatalogCandidate? primary, bool hasOwnPhoto, bool canGenerate, string? instruction)
    {
        if (primary is null) return CatalogRoute.Unavailable;
        var shopReady = IsUsableShopPhoto(primary, hasOwnPhoto);
        if (shopReady && primary.LongSide >= MinShopSide && IsStock(instruction)) return CatalogRoute.Shop;
        if (canGenerate) return CatalogRoute.Generate;
        // Without an image model: the owner's photo cleaned up, or a clean shop photo when there's no own photo.
        if (hasOwnPhoto) return CatalogRoute.Cleanup;
        return shopReady ? CatalogRoute.Shop : CatalogRoute.Unavailable;
    }
}

public static class CatalogPrompt
{
    public const string Background = "#F5F3EF";

    public const string SiblingText = "same product, different colorway: match this one's layout and construction, use the color and texture from the photo";

    // primaryIsShop: the main reference is the shop's photo, whose colorway may be named differently than the owner's label.
    // sibling: the last image is a finished catalog photo of the same product in another colorway, for layout only.
    public static string Build(CatalogItem item, CatalogStyle style, bool primaryIsShop, int references, string? instruction,
        IReadOnlyList<CatalogProblem>? feedback = null, bool sibling = false)
    {
        var pattern = item.Pattern is { Length: > 0 } p && !p.Equals("solid", StringComparison.OrdinalIgnoreCase) ? p : null;
        var name = string.IsNullOrWhiteSpace(item.Name) ? item.Category : item.Name!;
        var color = primaryIsShop || string.IsNullOrWhiteSpace(item.Color) || name.Contains(item.Color, StringComparison.OrdinalIgnoreCase) ? null : item.Color;
        var desc = string.Join(' ', new[] { color, pattern, name }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (!string.IsNullOrWhiteSpace(item.Brand) && !desc.Contains(item.Brand, StringComparison.OrdinalIgnoreCase)) desc += $", by {item.Brand}";

        var sb = new StringBuilder();
        sb.Append($"Turn the reference photo into a professional studio catalog photo of the same item ({desc}).\n");
        var own = sibling ? references - 1 : references;
        if (own > 1)
            sb.Append("Image 1 is the main reference. The other photos of the item show it from other angles or in use; use them only to understand its construction. Never copy a person, body, pose or background from them.\n");
        if (sibling)
            sb.Append($"The last image (image {references}) is the {SiblingText}. Never copy its color, shade or texture.\n");
        sb.Append("Copy the item's design exactly from the reference: shape, color and shade, pattern and its scale, fabric texture, neckline, collar, buttons, zips, pockets, seams, logos and proportions. ");
        sb.Append("The name and brand are context only; never add features from them that the reference doesn't show. Don't add logos, text, labels, patches, pockets, plackets, trims or accessories.\n");
        if (!primaryIsShop)
            sb.Append("The reference photo outranks the description: if they disagree on length, kind or color, follow the photo. Match the exact shade as seen in the photo, corrected for warm indoor light; color names are approximate, and a muted or heathered (melange) fabric must stay muted and heathered, not become a flat, saturated solid.\n");
        sb.Append("Show drawcords as the references do, tied or untied; don't add a drawcord, bow or cord end none of them show.\n");
        sb.Append("Keep every small logo, printed mark, woven label tab and embroidered emblem that shows on the outside, in the same place and at the same small size, even when it's tiny.\n");
        sb.Append($"Arrangement: {style.Styling}");
        if (item.Presentation == "shaped" && !style.Accessory) sb.Append(" Give it soft, natural volume, as if gently filled out, rather than pressed completely flat.");
        sb.Append('\n');
        sb.Append("Smooth out wrinkles, creases and untidy folds. Remove everything that isn't the item: hands, people, mannequins, hangers, loose hang tags, furniture, floor, other garments at the edges and other objects.\n");
        sb.Append("Lighting: bright, even, high-key studio light. Keep the item's real brightness and saturation from the reference; don't darken it or mute its colors for a moody look.\n");
        sb.Append($"Background: fully transparent, the item alone, with no shadow, floor, backdrop or props. If a background has to be drawn, make it one flat, plain off-white ({Background}) with no shadow, gradient or texture.\n");
        sb.Append("Framing: the whole item centered and upright, with generous empty space on every side; nothing touches or crosses the edges.");
        if (style.Accessory) sb.Append(" Keep it small in the frame, about half the frame's width, with wide empty space all around.");
        if (!CatalogPlan.IsStock(instruction))
            sb.Append($"\nThe owner asked for this change: \"{instruction!.Trim()}\". Follow it as long as it doesn't change the item itself.");
        if (feedback is { Count: > 0 })
            sb.Append(feedback.All(f => f.Minor) ? "\nA previous attempt was close. Improve these details: " : "\nA previous attempt was rejected. Fix these problems: ")
                .Append(string.Join(" ", feedback.Select(f => f.Detail.TrimEnd('.') + ".")));
        return sb.ToString();
    }
}

// Minor problems (texture, a slight shade, small wrinkles) are worth another try but never sink a photo on their own.
public sealed record CatalogProblem(string Code, string Detail)
{
    public bool Minor => CatalogReview.IsMinor(Code);
}

public sealed record CatalogVerdict(bool Pass, IReadOnlyList<CatalogProblem> Problems)
{
    // Good enough to keep when nothing better comes: every problem is minor.
    public bool Acceptable => Problems.All(p => p.Minor);
}

// Measurements of a finished image, from Imaging. Distance is from the house background color.
// ColorDelta is the garment's color difference (ΔE) from the color reference after correction, when the reference's color is clear.
// A transparent image has no background to measure; its edge is measured instead, as shares of the item's area
// (Fragments: detached bits; Holes: see-through gaps; Haze: faint leftovers) and Halo, a brightness jump at the rim (0 to 255).
public sealed record CatalogMetrics(double BackgroundDistance, double BorderSpread, double Coverage, bool Found, bool TouchesEdge, double? ColorDelta = null,
    bool Transparent = false, double Fragments = 0, double Holes = 0, double Halo = 0, double Haze = 0);

public static class CatalogReview
{
    public const string SystemPrompt = """
        You check product photos for an online wardrobe catalog. You get one or more reference photos of a real item, then a candidate catalog photo made from them.
        Decide whether the candidate is an acceptable catalog photo of the same item. Judge only what you can see. References may be phone photos, shop photos or simple drawings;
        a more realistic rendering of the same design is fine. A drawing only shows the rough shape and colors, so judge a candidate made from one on its kind, colors, pattern and main features.
        Report every problem you see, using these codes:
        wrong_item: a different kind of item, a different length (such as shorts turned into full-length pants) or a different model than the references.
        color: a different color family than the references, judged against the photos rather than the item's label: for example a muted taupe made into a rich brown, or a heathered green made into gray. Allow for warm indoor light in phone photos.
        invented_detail: a visible design feature that the references don't have or contradict, such as an added placket, buttons, pocket, logo, text, patch, stripe or hardware, or a feature the references clearly show is missing, including a small logo or label tab.
        pattern: the pattern is missing, changed or a different scale.
        extra_objects: anything besides the item: hands, people, mannequins, hangers, tags, props, a second item that doesn't belong.
        background: something besides the item is left around it: a backdrop patch, floor, rug, shadow or a light or dark rim. The candidate is shown on plain white, which is fine.
        clipped: part of the item is cut off by the frame or touches the edge.
        orientation: the item is sideways, upside down or tilted.
        styling: the item is badly arranged: messy, twisted, crumpled or asymmetric.
        These are minor, worth reporting but not failing on their own:
        texture: the same color, but the fabric texture differs, such as a heathered (melange) or slub fabric rendered as a flat solid, or the reverse.
        shade: the same color family, slightly lighter, darker, warmer or cooler.
        wrinkles: a few small wrinkles or folds, or a slightly uneven arrangement, including a drawcord tied or hanging differently than in the references.
        References marked as official product photos come from the item's own listing in the same colorway. They're the authority on color,
        logo placement, pockets, drawcords and silhouette: fail a candidate that contradicts them, using the codes above.
        A photo of the same product in another colorway, when given, shows its real construction: drawcords, pockets and logos on it belong to this item too, even where the item's own photos don't show them clearly. Never judge color against it.
        Small changes in texture, lighting, wrinkles or realism aren't problems. Pairs of shoes or gloves are expected even if a reference shows one.
        Ordinary construction that any such item has (seams, hems, cuffs, ribbing, a waistband, stitching) isn't an invented detail, and neither is a feature the item's name states, like a zip neck or a hood, even when a drawing leaves it out.
        Reply in JSON: {"pass": true|false, "problems": [{"code": "...", "detail": "short, specific"}]}. "pass" is true only when there are no problems at all.
        """;

    public static string UserText(CatalogItem item) =>
        $"The item's label, which may be approximate: {string.Join(' ', new[] { item.Color, item.Brand, string.IsNullOrWhiteSpace(item.Name) ? item.Category : item.Name }.Where(s => !string.IsNullOrWhiteSpace(s)))}.";

    // An answer that can't be read fails closed: nothing unchecked reaches the person as a passed photo.
    public static CatalogVerdict Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var problems = new List<CatalogProblem>();
            if (root.TryGetProperty("problems", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in list.EnumerateArray())
                {
                    var code = p.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "other";
                    var detail = p.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : code;
                    problems.Add(new CatalogProblem(code, detail));
                }
            }
            var pass = root.TryGetProperty("pass", out var v) && v.ValueKind == JsonValueKind.True;
            if (pass && problems.Count > 0) pass = false;
            if (!pass && problems.Count == 0) problems.Add(new CatalogProblem("other", "The check didn't accept it."));
            return new CatalogVerdict(pass, problems);
        }
        catch (JsonException)
        {
            return new CatalogVerdict(false, [new CatalogProblem("other", "The check's answer couldn't be read.")]);
        }
    }

    private static readonly HashSet<string> MinorCodes = ["texture", "shade", "wrinkles"];

    public static bool IsMinor(string code) => MinorCodes.Contains(code.Trim().ToLowerInvariant());

    // Up to this ΔE after correction the shade is slightly off, a minor problem; past MaxColorDelta it's another color.
    public const double ShadeDelta = 12;
    public const double MaxColorDelta = 25;

    // Cutout edge limits. Measured on a 400 px copy, so a pixel there is about four in the catalog photo.
    public const double MaxFragments = 0.006, MaxHoles = 0.004, MaxHalo = 40, MaxHaze = 0.03;

    // Cheap checks on the pixels, before paying for a visual review.
    public static List<CatalogProblem> Check(CatalogMetrics m)
    {
        var problems = new List<CatalogProblem>();
        if (m.Transparent)
        {
            if (m.Fragments > MaxFragments)
                problems.Add(new("background", "Bits of floor, rug or backdrop are left around the item; show the item alone."));
            if (m.Haze > MaxHaze)
                problems.Add(new("background", "A shadow or haze is left around the item; no shadow."));
            if (m.Holes > MaxHoles)
                problems.Add(new("background", "The item has see-through holes where it should be solid."));
            if (m.Halo > MaxHalo)
                problems.Add(new("background", "A light or dark rim shows around the item's edge."));
        }
        else if (m.BackgroundDistance > 45 || m.BorderSpread > 30)
            problems.Add(new("background", "The background isn't one plain, even off-white."));
        if (m.Found && m.TouchesEdge)
            problems.Add(new("clipped", "The item touches the edge of the frame; leave clear space on every side."));
        if (m.Found && m.Coverage < 0.04)
            problems.Add(new("framing", "The item is too small in the frame."));
        // Measured after the color correction, so only drift too large to correct within its limits gets here.
        if (m.ColorDelta > MaxColorDelta)
            problems.Add(new("color", "The item's color is clearly off from the reference; keep its exact shade, saturation and any heathering."));
        else if (m.ColorDelta > ShadeDelta)
            problems.Add(new("shade", "The shade is a little off from the reference; match it exactly."));
        return problems;
    }
}

// The image model, the pixel checks and the visual review, behind one seam so the retry rules can be tested.
public interface ICatalogStudio
{
    // Null when the month's image allowance is used up.
    Task<byte[]?> GenerateAsync(string prompt, CancellationToken ct);
    CatalogMetrics Inspect(byte[] image);
    // Null when no review could be made (no allowance left, or the model didn't answer).
    Task<CatalogVerdict?> ReviewAsync(byte[] image, CancellationToken ct);
}

// Problems on a returned image are the minor ones it was accepted with.
public sealed record CatalogOutcome(byte[]? Image, int Attempts, IReadOnlyList<CatalogProblem> Problems, bool OutOfBudget, bool Reviewed)
{
    public bool Passed => Image is not null;
}

// What the run is doing, for the progress bar.
public sealed record CatalogStep(string Stage, int Percent);

public static class CatalogRun
{
    public const int MaxAttempts = 3;

    // Generates, checks and retries with the reasons fed back. A result only comes back when it passed, or on the last
    // attempt when the best one so far had only minor problems (a flat render of a heathered knit, a slightly different
    // shade). A photo with a blocking problem is never offered as a catalog photo.
    public static async Task<CatalogOutcome> RunAsync(ICatalogStudio studio, Func<IReadOnlyList<CatalogProblem>?, string> prompt,
        Func<bool> hasTime, CancellationToken ct, int maxAttempts = MaxAttempts, Func<CatalogStep, Task>? progress = null, Func<CatalogProblem, bool>? blocks = null)
    {
        blocks ??= p => !p.Minor;
        IReadOnlyList<CatalogProblem> problems = [];
        (byte[] Image, IReadOnlyList<CatalogProblem> Problems, double Delta)? best = null;
        var attempts = 0;
        Task Report(string stage, int percent) => progress?.Invoke(new CatalogStep(stage, percent)) ?? Task.CompletedTask;
        while (attempts < maxAttempts && (attempts == 0 || hasTime()))
        {
            attempts++;
            var span = 60 / maxAttempts;
            await Report($"Making attempt {attempts} of {maxAttempts}", 20 + span * (attempts - 1));
            var image = await studio.GenerateAsync(prompt(attempts == 1 ? null : problems), ct);
            if (image is null)
                return best is { } b0 ? new CatalogOutcome(b0.Image, attempts - 1, b0.Problems, false, true) : new CatalogOutcome(null, attempts - 1, problems, true, false);

            await Report("Checking", 20 + span * attempts - span / 3);
            var metrics = studio.Inspect(image);
            var pixelProblems = CatalogReview.Check(metrics);
            if (pixelProblems.Any(blocks))
            {
                problems = pixelProblems;
                continue;
            }
            var verdict = await studio.ReviewAsync(image, ct);
            if (verdict is null) return new CatalogOutcome(image, attempts, pixelProblems, false, false);
            IReadOnlyList<CatalogProblem> all = [.. pixelProblems, .. verdict.Problems];
            if (verdict.Pass && pixelProblems.Count == 0) return new CatalogOutcome(image, attempts, [], false, true);
            problems = all;
            if (all.Any(blocks)) continue;
            var delta = metrics.ColorDelta ?? 0;
            if (best is not { } current || all.Count < current.Problems.Count || (all.Count == current.Problems.Count && delta < current.Delta))
                best = (image, all, delta);
        }
        if (best is { } b) return new CatalogOutcome(b.Image, attempts, b.Problems, false, true);
        return new CatalogOutcome(null, attempts, problems, false, true);
    }

    // A photo ChatGPT made is trusted as it is; it's only turned down when it shows something other than the piece.
    public static bool BlocksHandedIn(CatalogProblem p) => p.Code.Trim().ToLowerInvariant() is "wrong_item" or "extra_objects";

    public static string Describe(IReadOnlyList<CatalogProblem> problems) =>
        problems.Count == 0 ? "the result didn't pass the checks" : string.Join("; ", problems.Select(p => p.Detail.TrimEnd('.')).Distinct().Take(3));
}

// Another garment of the same product in a different colorway, with a passed catalog photo to follow for layout.
public sealed record CatalogSibling(Guid GarmentId, Guid AssetId, string Category, string? Name, string? Brand, string? StyleCode, string? Color);

public static class CatalogSiblings
{
    private static readonly HashSet<string> ColorWords =
    [
        "black", "white", "gray", "grey", "charcoal", "silver", "graphite", "heather", "heathered", "melange", "marl", "light", "dark", "deep",
        "pale", "bright", "green", "blue", "navy", "brown", "taupe", "beige", "tan", "khaki", "olive", "cream", "oatmeal", "ivory", "sand",
        "stone", "red", "pink", "purple", "yellow", "orange", "teal", "mauve", "camel", "ink", "slate", "chalk", "bone", "oat", "natural",
        "sage", "rust", "burgundy", "maroon", "wine", "coral", "mint", "lavender", "indigo", "denim", "espresso", "mocha", "chocolate", "salt",
    ];

    // The best sibling for the target: the same brand and style code, or the same brand and category with nearly the same name
    // once colors are left out. Without a brand, only a near-identical name in the same category counts.
    public static CatalogSibling? Pick(CatalogSibling target, IEnumerable<CatalogSibling> candidates)
    {
        var mine = Tokens(target);
        CatalogSibling? best = null;
        var bestScore = 0.0;
        foreach (var c in candidates)
        {
            if (c.GarmentId == target.GarmentId) continue;
            var score = Score(target, mine, c);
            if (score > bestScore) (best, bestScore) = (c, score);
        }
        return best;
    }

    private static double Score(CatalogSibling target, HashSet<string> mine, CatalogSibling c)
    {
        var brand = Same(target.Brand, c.Brand);
        if (brand && Same(target.StyleCode, c.StyleCode)) return 2;
        if (!string.Equals(target.Category, c.Category, StringComparison.OrdinalIgnoreCase)) return 0;
        var theirs = Tokens(c);
        if (mine.Count == 0 || theirs.Count == 0) return 0;
        var similarity = mine.Intersect(theirs).Count() / (double)mine.Union(theirs).Count();
        var hasBrand = !string.IsNullOrWhiteSpace(target.Brand) && !string.IsNullOrWhiteSpace(c.Brand);
        if (hasBrand) return brand && similarity >= 0.6 ? similarity : 0;
        return similarity >= 0.8 ? similarity : 0;
    }

    private static bool Same(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> Tokens(CatalogSibling s)
    {
        var skip = new HashSet<string>(ColorWords);
        foreach (var w in Split(s.Brand)) skip.Add(w);
        foreach (var w in Split(s.Color)) skip.Add(w);
        return Split(s.Name).Where(w => !skip.Contains(w) && w.Length > 1).ToHashSet();
    }

    private static IEnumerable<string> Split(string? text) =>
        (text ?? "").ToLowerInvariant().Split([' ', ',', '/', '(', ')', '&', '-', '\'', '"', '.', ':'], StringSplitOptions.RemoveEmptyEntries);
}
